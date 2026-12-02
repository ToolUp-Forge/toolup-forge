namespace ToolUp.PublicRendering

open System
open Giraffe
open Giraffe.ViewEngine
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Primitives
open ToolUp.Platform
open ToolUp.Platform.Metrics
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Compose

/// Phase 1039 — why a page's layout could not be resolved. Every site that
/// frames a page (the page handler, `/preview`, `/search`, static export,
/// compose) refuses through this one type rather than substituting another
/// layout's frame.
[<RequireQualifiedAccess>]
type LayoutRefusal =
    /// No layout is registered at all.
    | NoLayoutRegistered
    /// The page names a layout nobody registered.
    | UnknownLayout of requested: LayoutName * registered: LayoutName list
    /// The page names no layout, two or more are registered, and none was
    /// declared the default.
    | NoDefaultLayout of registered: LayoutName list
    /// The declared default names a layout nobody registered.
    | UnknownDefaultLayout of declared: LayoutName * registered: LayoutName list

[<RequireQualifiedAccess>]
module LayoutRefusal =
    let private names (registered: LayoutName list) =
        match registered with
        | [] -> "none"
        | _ -> registered |> List.map LayoutName.value |> String.concat ", "

    /// One sentence naming the refusal and the registered layouts.
    let describe (refusal: LayoutRefusal) : string =
        match refusal with
        | LayoutRefusal.NoLayoutRegistered -> "no layout registered"
        | LayoutRefusal.UnknownLayout(requested, registered) ->
            sprintf "layout '%s' is not registered (registered: %s)" (LayoutName.value requested) (names registered)
        | LayoutRefusal.NoDefaultLayout registered ->
            sprintf
                "the page names no layout and no default layout is declared among the registered layouts (%s); declare one with PublicRenderingOptions.withDefaultLayout"
                (names registered)
        | LayoutRefusal.UnknownDefaultLayout(declared, registered) ->
            sprintf
                "the declared default layout '%s' is not registered (registered: %s)"
                (LayoutName.value declared)
                (names registered)

    /// Each `(subject, refusal)` pair as `subject: description`, joined.
    let describeAll (refusals: (string * LayoutRefusal) list) : string =
        refusals
        |> List.map (fun (subject, refusal) -> sprintf "%s: %s" subject (describe refusal))
        |> String.concat "; "

/// Phase 1039 — raised where a layout refusal cannot be answered with a
/// response: at compose, and by a static export. Each refusal is paired
/// with the subject it concerns (a page, a site, the compose root).
type LayoutRefusedException(refusals: (string * LayoutRefusal) list) =
    inherit InvalidOperationException("PublicRendering: " + LayoutRefusal.describeAll refusals)
    member _.Refusals = refusals

/// Phase 1039 — the one layout resolver. A layout map resolved by
/// `withDefault` binds the declared default under `unnamed`, so a page
/// naming no layout is a plain lookup; nothing resolves by map order.
[<RequireQualifiedAccess>]
module PublicLayouts =
    /// The name a page carries when it names no layout, and the key the
    /// declared default is bound under in a resolved layout map.
    let unnamed = LayoutName ""

    /// The registered layout names, excluding the default binding.
    let registered (layouts: Map<LayoutName, PublicPage -> XmlNode>) : LayoutName list =
        layouts |> Map.toList |> List.map fst |> List.filter ((<>) unnamed)

    /// Bind the default layout under `unnamed`. A declared default must be
    /// registered. Undeclared, a single registered layout is the default
    /// implicitly; two or more are refused unless the map already binds
    /// `unnamed`. An empty map is returned unchanged.
    let withDefault
        (declared: LayoutName option)
        (layouts: Map<LayoutName, PublicPage -> XmlNode>)
        : Result<Map<LayoutName, PublicPage -> XmlNode>, LayoutRefusal> =
        match declared with
        | Some name ->
            match Map.tryFind name layouts with
            | Some layout when name <> unnamed -> Ok(Map.add unnamed layout layouts)
            | _ -> Error(LayoutRefusal.UnknownDefaultLayout(name, registered layouts))
        | None when Map.containsKey unnamed layouts -> Ok layouts
        | None ->
            match registered layouts with
            | [] -> Ok layouts
            | [ only ] -> Ok(Map.add unnamed (Map.find only layouts) layouts)
            | names -> Error(LayoutRefusal.NoDefaultLayout names)

    /// Resolve a layout name: the registered layout of that name, or for
    /// `unnamed` the declared (or single, implicit) default; otherwise a
    /// typed refusal.
    let resolve
        (layouts: Map<LayoutName, PublicPage -> XmlNode>)
        (name: LayoutName)
        : Result<PublicPage -> XmlNode, LayoutRefusal> =
        match Map.tryFind name layouts with
        | Some layout -> Ok layout
        | None ->
            match registered layouts with
            | [] -> Error LayoutRefusal.NoLayoutRegistered
            | [ only ] when name = unnamed -> Ok(Map.find only layouts)
            | names when name = unnamed -> Error(LayoutRefusal.NoDefaultLayout names)
            | names -> Error(LayoutRefusal.UnknownLayout(name, names))

    /// `resolve` over the layout the page names.
    let resolvePage
        (layouts: Map<LayoutName, PublicPage -> XmlNode>)
        (page: PublicPage)
        : Result<PublicPage -> XmlNode, LayoutRefusal> =
        resolve layouts page.Layout

    /// Every page whose layout is refused, as `("page '<slug>'", refusal)`.
    let refusedPages
        (layouts: Map<LayoutName, PublicPage -> XmlNode>)
        (pages: PublicPage list)
        : (string * LayoutRefusal) list =
        pages
        |> List.choose (fun page ->
            match resolvePage layouts page with
            | Ok _ -> None
            | Error refusal -> Some(sprintf "page '%s'" (Slug.value page.Slug), refusal))

/// Catch-all `GET /{slug}` handler. The slug derives from the
/// request path with leading `/` stripped; root path `/` resolves
/// against the page slug `"index"`. Resolution goes through
/// `IPublicContentApi.GetPageInContext` (Phase 83) so request-time
/// `IContentSource` resolvers are consulted after the file + entity-
/// overlay tiers — the per-request `AccessContext` is resolved from
/// `ctx.RequestServices` and handed to each source. When resolution
/// returns `None`, the handler falls through to `next` — the
/// `RedirectMap` handler is expected to own the 301 fall-through
/// before a 404 lands.
///
/// Layout resolution (Phase 1039): `PublicLayouts.resolvePage`. A page
/// naming a registered layout gets it; a page naming none gets the
/// declared default; anything else (an unknown name, no default among
/// several layouts, no layouts at all) is a typed `LayoutRefusal`
/// served as a 500 naming it, never another layout's frame.
///
/// Phase 84 — when an `IRenderCache` is registered in DI (the deployment
/// called `withRenderCache`), the handler activates the ISR tier: it
/// looks up the cached render, serves a fresh hit without re-resolving,
/// serves a stale hit while refreshing in the background
/// (stale-while-revalidate), and emits `ETag` / `Last-Modified` /
/// `Cache-Control` headers — honouring `If-None-Match` with a `304`. When
/// no cache is registered the handler is byte-for-byte the pre-84 path
/// (no headers, no lookup, no allocation) per GP 11 / GP 13.
module PublicPageHandler =
    /// Phase 199 — a process-shared default coalescer, used only when a
    /// render cache is composed without its DI-registered coalescer (a
    /// custom-wired cache). `withRenderCache` always registers a per-app
    /// coalescer, so this is a defensive fallback; it is `lazy` so a
    /// deployment that never composes a cache allocates nothing (GP 13).
    let private fallbackCoalescer: Lazy<IRenderCoalescer> =
        lazy (InProcessRenderCoalescer.create ())

    // ─── Phase 84 — render-cache helpers ─────────────────────────────

    /// Outcome of resolving + rendering a slug, independent of the
    /// `HttpContext` so a stale-while-revalidate background refresh can
    /// run it after the request has completed (it captures only `api`,
    /// `layouts`, the slug, and the `AccessContext` — all values).
    type private RenderOutcome =
        | Rendered of html: string * page: PublicPage
        /// Phase 1039 - the page's layout is refused (500 naming it).
        | LayoutRefused of LayoutRefusal
        | PageNotFound
        /// Phase 86 — audience requires a resolved principal (→ 401).
        | Unauthorized
        /// Phase 86 — principal failed the audience role / relationship
        /// gate (→ 403).
        | AccessForbidden

    /// Phase 199 — the shareable result of the coalesced produce-and-store
    /// step: the **principal-independent** part of a cold-key miss (the
    /// freshly-stored render + its policy, or a terminal non-render
    /// outcome), which every coalesced caller for the key observes
    /// identically. The principal-*dependent* audience gate runs per caller
    /// *after* coalescing (mirroring the cache-hit path), so two same-scope
    /// principals with different roles still gate independently against the
    /// produced page's stored `Audience`. The produce is therefore rendered
    /// gate-free (a forbidden caller that happens to win the single-flight
    /// still warms the cache for the role-holders in its scope, then gets
    /// its own 401/403); the render is a pure function of the cache key
    /// within its scope, exactly the invariant the Phase 84 cache already
    /// relies on.
    type private CoalescedMiss =
        | MissRendered of page: RenderedPage * policy: CachePolicy
        | MissLayoutRefused of LayoutRefusal
        | MissNotFound

    /// Phase 996 — `AudienceGate.evaluate`, audited. Every decision on a
    /// `Publication` page, and every decision for a publication reader, is
    /// written to the publication audit (`PublicationAudit`) with the
    /// reader's identity, the publishing scope and the slug, and awaited so
    /// the row exists before the response does. `events = None` (no store
    /// composed, or the stale-while-revalidate refresh, which serves no
    /// one) records nothing; every other page decision is exactly
    /// `evaluate`'s.
    let private decide
        (events: IEventStore option)
        (accessContext: AccessContext)
        (slug: string)
        (audience: PageAudience)
        : Async<AudienceDecision> =
        async {
            let decision = AudienceGate.evaluate accessContext audience

            if PublicationAudit.concerns accessContext audience then
                do! PublicationAudit.record events (PublicationAudit.pageRow accessContext slug audience decision)

            return decision
        }

    /// Resolve a slug through the Phase 83 chain, apply the Phase 89
    /// publish-visibility filter, run the Phase 86 audience authorization
    /// gate, and render the layout to an HTML document. Pure with respect
    /// to the `HttpContext` (used both on the request thread and on the SWR
    /// background path). The audience gate runs *before* rendering so a
    /// forbidden request never pays the render cost.
    let private resolveAndRender
        (api: IPublicContentApi)
        (layouts: Map<LayoutName, PublicPage -> XmlNode>)
        (slug: string)
        (accessContext: AccessContext)
        (events: IEventStore option)
        : Async<RenderOutcome> =
        async {
            let! pageOpt = api.GetPageInContext(slug, accessContext)

            let visiblePage =
                pageOpt |> Option.filter (PublicPage.isPubliclyVisible DateTimeOffset.UtcNow)

            match visiblePage with
            | Some page ->
                match! decide events accessContext slug page.Audience with
                | AudienceDecision.RequireAuthentication -> return Unauthorized
                | AudienceDecision.Forbidden -> return AccessForbidden
                | AudienceDecision.Allow ->
                    match PublicLayouts.resolvePage layouts page with
                    | Ok layout ->
                        // Phase 111 — inject any per-request head metadata
                        // (the `head:*` frontmatter envelope a resolved-
                        // content source attached) into the rendered
                        // document. Pages without the envelope pass
                        // through untouched (GP 11), and because this
                        // runs inside `resolveAndRender` the cached /
                        // stale-while-revalidate copies store the
                        // injected document — forge's render cache owns
                        // the fragment path end to end.
                        let html =
                            layout page
                            |> RenderView.AsString.htmlDocument
                            |> PageHeadInjection.injectFromPage page

                        return Rendered(html, page)
                    | Error refusal -> return LayoutRefused refusal
            | None -> return PageNotFound
        }

    /// Resolve the cache policy for a freshly-rendered page: an explicit
    /// `cache:` frontmatter key wins; otherwise the compose-level default
    /// (which is `NoCache` unless the deployment raised it).
    let private policyForPage (settings: RenderCacheSettings) (page: PublicPage) : CachePolicy =
        match page.Frontmatter.TryFind "cache" with
        | Some raw -> CachePolicy.parse (Some raw)
        | None -> settings.DefaultPolicy

    /// The storage-scope id a request caches under. Anonymous requests
    /// share the `"public"` partition; authenticated / team / claim
    /// requests cache under their resolved scope container so one
    /// deployment's tenants never share a cache entry (GP 4).
    let private scopeIdOf (accessContext: AccessContext) : string =
        AccessContext.configScope accessContext
        |> Option.map _.Container
        |> Option.defaultValue "public"

    // Phase 155 — `etagOf` / the `If-None-Match` gate / the validator-
    // header emission moved to the handler-agnostic `ConditionalGet`
    // combinator; the page handler now calls
    // `ConditionalGet.isNotModified` / `ConditionalGet.setValidators`
    // inline (see the cached + uncached serve paths below).

    /// Phase 147 — the content-stable `Last-Modified` for a page: its
    /// explicit `PublishedAt` when present, otherwise the deploy-generation
    /// stamp — NOT the wall-clock render moment. Truncated to whole seconds
    /// so the emitted header round-trips equal against the
    /// `If-Modified-Since` a crawler echoes back, and coherent with the
    /// sitemap `<lastmod>` (which also derives from `PublishedAt`). A
    /// deterministic page must present the same `Last-Modified` across
    /// refreshes / restarts or `If-Modified-Since` can never `304`.
    let private contentStableLastModified (page: PublicPage) : DateTimeOffset =
        page.PublishedAt
        |> Option.defaultValue ConditionalGet.deployStamp
        |> ConditionalGet.toHttpSeconds

    /// Phase 147 — the `Last-Modified` a stored entry presents: the
    /// content-stable value persisted with it. Entries written before
    /// Phase 147 deserialise `LastModified` to the default (pre-epoch);
    /// fall back to `RenderedAt` for those so an upgraded deployment's
    /// pre-existing cache entries still emit a sane header.
    let private entryLastModified (entry: RenderedPage) : DateTimeOffset =
        if entry.LastModified < DateTimeOffset.UnixEpoch then
            entry.RenderedAt
        else
            entry.LastModified

    let private cacheControlValue (policy: CachePolicy) : string =
        match policy with
        | CachePolicy.NoCache -> "no-cache"
        | CachePolicy.Cache(ttl, swr) ->
            if swr then
                $"public, max-age=%d{ttl}, stale-while-revalidate=%d{ttl}"
            else
                $"public, max-age=%d{ttl}"

    /// Reconstruct the wire `Cache-Control` a stored entry was written
    /// under (the cache never stores a `NoCache` policy, so the entry's
    /// remaining TTL window + SWR flag reproduce its policy).
    let private cacheControlForEntry (entry: RenderedPage) : string =
        let ttl = (entry.ExpiresAt - entry.RenderedAt).TotalSeconds |> max 0.0 |> int

        cacheControlValue (CachePolicy.Cache(ttl, entry.StaleWhileRevalidate))

    let private emitCacheMetric (metrics: IMetricsSink) (outcome: string) = RenderMetrics.emitCache metrics outcome

    /// Phase 86 — write a bare audience-denial response. Gated pages set
    /// `X-Robots-Tag: noindex` and `Cache-Control: no-store` so a denied
    /// response is never indexed or shared-cached.
    ///
    /// Phase 987 — a `401` to a browser navigation becomes a sign-in when the
    /// deployment registered an `InteractiveSignIn`: a `302` to its
    /// `SignInPath`, carrying this page's path and query as the return URL.
    /// Only for `GET` / `HEAD` requests that accept `text/html` (a page
    /// navigation, not a script or a crawler fetching a resource), and never
    /// for a `403` — a signed-in principal who is refused would only be sent
    /// round the sign-in again. For the same reason a navigation that is `401`
    /// only because a signed-in principal fell back to anonymous is answered
    /// `403`, never redirected.
    /// Phase 1039 — a refused layout is a server misconfiguration: a 500
    /// naming the refusal, never another layout's frame. The one write
    /// shared by every serve path (uncached, conditional, cached).
    let private writeLayoutRefused
        (ctx: HttpContext)
        (refusal: LayoutRefusal)
        : System.Threading.Tasks.Task<HttpContext option> =
        ctx.Response.StatusCode <- 500
        ctx.WriteStringAsync("PublicRendering: " + LayoutRefusal.describe refusal)

    let private writeDenied
        (ctx: HttpContext)
        (code: int)
        (body: string)
        : System.Threading.Tasks.Task<HttpContext option> =
        ctx.Response.Headers["X-Robots-Tag"] <- StringValues "noindex"
        ctx.Response.Headers["Cache-Control"] <- StringValues "no-store"

        // A refused credential is recorded with its class, whether the 401 is
        // answered as a sign-in redirect or as a bare 401.
        if code = 401 && not (isNull ctx.RequestServices) then
            ToolUp.Platform.Scope.SurfaceEnforcement.recordRefusedCredential ctx

        let signIn =
            match ctx.RequestServices with
            | null -> None
            | services ->
                match services.GetService(typeof<InteractiveSignIn>) with
                | :? InteractiveSignIn as s -> Some s
                | _ -> None

        let isNavigation =
            (HttpMethods.IsGet ctx.Request.Method || HttpMethods.IsHead ctx.Request.Method)
            && (string ctx.Request.Headers.Accept).Contains("text/html", StringComparison.OrdinalIgnoreCase)

        // A signed-in principal the deployment serves no subject shape for reaches
        // here as anonymous. Another trip through sign-in would bring it back with
        // the same token, and the identity provider's live session would complete
        // that trip silently, so a redirect here is a loop.
        let signedIn =
            match AccessContext.userOf ctx.Items with
            | Some user -> not (ToolUp.Platform.Auth.AuthenticatedUser.isAnonymous user)
            | _ -> false

        match signIn with
        | Some _ when code = 401 && isNavigation && signedIn ->
            ctx.Response.StatusCode <- 403
            ctx.WriteStringAsync "This account is signed in but has no access to this page."
        | Some s when code = 401 && isNavigation ->
            let returnUrl =
                string ctx.Request.PathBase
                + string ctx.Request.Path
                + string ctx.Request.QueryString

            ctx.Response.StatusCode <- 302
            ctx.Response.Headers["Location"] <- StringValues(InteractiveSignIn.redirectFor s returnUrl)
            System.Threading.Tasks.Task.FromResult(Some ctx)
        | _ ->
            ctx.Response.StatusCode <- code
            ctx.WriteStringAsync body

    /// The pre-84 path: resolve, filter, render, write — no cache lookup,
    /// no cache headers. Byte-for-byte identical to the handler before
    /// Phase 84, so a deployment that never composes `withRenderCache`
    /// is unchanged (GP 11 / GP 13).
    let private serveUncached
        (api: IPublicContentApi)
        (layouts: Map<LayoutName, PublicPage -> XmlNode>)
        (slug: string)
        (accessContext: AccessContext)
        (ctx: HttpContext)
        : System.Threading.Tasks.Task<HttpContext option> =
        task {
            let! outcome =
                resolveAndRender api layouts slug accessContext (PublicationAudit.eventsIn ctx.RequestServices)

            match outcome with
            | Rendered(html, _page) ->
                ctx.Response.ContentType <- "text/html; charset=utf-8"
                return! ctx.WriteStringAsync html
            | LayoutRefused refusal -> return! writeLayoutRefused ctx refusal
            | Unauthorized -> return! writeDenied ctx 401 "Unauthorized"
            | AccessForbidden -> return! writeDenied ctx 403 "Forbidden"
            | PageNotFound -> return None
        }

    /// Phase 147 — the cache-independent conditional-GET path: resolve,
    /// filter, render, then emit the conditional-GET validators (weak
    /// `ETag` + content-stable `Last-Modified` + `Cache-Control`) and
    /// honour `If-None-Match` / `If-Modified-Since` with a `304` — with NO
    /// render cache registered. Active only when the deployment composed
    /// `withConditionalGet` (a `ConditionalGetSettings` is in DI); without
    /// it, the handler runs `serveUncached`, byte-for-byte the pre-147 path
    /// (GP 11). Crawl-budget revalidation is orthogonal to ISR caching and
    /// available without it.
    let private serveUncachedConditional
        (api: IPublicContentApi)
        (layouts: Map<LayoutName, PublicPage -> XmlNode>)
        (settings: ConditionalGetSettings)
        (slug: string)
        (accessContext: AccessContext)
        (ctx: HttpContext)
        : System.Threading.Tasks.Task<HttpContext option> =
        task {
            let! outcome =
                resolveAndRender api layouts slug accessContext (PublicationAudit.eventsIn ctx.RequestServices)

            match outcome with
            | Rendered(html, page) ->
                let hash = RenderedPage.hash html
                let lastModified = contentStableLastModified page

                if ConditionalGet.isNotModified ctx hash lastModified then
                    ConditionalGet.setValidators ctx hash lastModified settings.CacheControl
                    ctx.Response.StatusCode <- 304
                    return Some ctx
                else
                    ConditionalGet.setValidators ctx hash lastModified settings.CacheControl
                    ctx.Response.ContentType <- "text/html; charset=utf-8"
                    return! ctx.WriteStringAsync html
            | LayoutRefused refusal -> return! writeLayoutRefused ctx refusal
            | Unauthorized -> return! writeDenied ctx 401 "Unauthorized"
            | AccessForbidden -> return! writeDenied ctx 403 "Forbidden"
            | PageNotFound -> return None
        }

    /// The Phase 84 cached path: cache lookup, stale-while-revalidate,
    /// HTTP cache headers, and `If-None-Match` / `If-Modified-Since` →
    /// `304`.
    ///
    /// Phase 199 — when the deployment opted a cacheable *default* policy in
    /// (`withRenderCacheDefaultPolicy (Cache …)`), the cold-key miss path
    /// (the produce-and-store step) routes through `coalescer` so M
    /// concurrent misses for one key collapse to a single render. Under the
    /// SDK-default `NoCache` default policy the miss path is byte-for-byte
    /// the pre-199 per-request path — the coalescer is never touched (GP 11
    /// / GP 13).
    let private serveCached
        (api: IPublicContentApi)
        (layouts: Map<LayoutName, PublicPage -> XmlNode>)
        (cache: IRenderCache)
        (coalescer: IRenderCoalescer)
        (settings: RenderCacheSettings)
        (metrics: IMetricsSink)
        (cacheKeySlug: string)
        (slug: string)
        (accessContext: AccessContext)
        (ctx: HttpContext)
        : System.Threading.Tasks.Task<HttpContext option> =
        task {
            /// Emit the conditional-GET validators + serve `304` or the body
            /// (shared by the Phase 199 coalesced miss-serve path).
            let serveEntry
                (html: string)
                (contentHash: string)
                (lastModified: DateTimeOffset)
                (cacheControl: string)
                : System.Threading.Tasks.Task<HttpContext option> =
                task {
                    if ConditionalGet.isNotModified ctx contentHash lastModified then
                        ConditionalGet.setValidators ctx contentHash lastModified cacheControl
                        ctx.Response.StatusCode <- 304
                        return Some ctx
                    else
                        ConditionalGet.setValidators ctx contentHash lastModified cacheControl
                        ctx.Response.ContentType <- "text/html; charset=utf-8"
                        return! ctx.WriteStringAsync html
                }
            // Phase 114 — `cacheKeySlug` may carry a per-site prefix so two
            // sites sharing a slug (e.g. "index") never share a cache
            // entry; single-site pipelines pass the slug through unchanged.
            let key: RenderKey = {
                Slug = cacheKeySlug
                ScopeId = scopeIdOf accessContext
                ContentVersion = ""
            }

            let! cached = cache.TryGet key

            match cached with
            | Some entry ->
                // Phase 86 — re-run the audience gate on the cache hit using
                // the entry's stored audience. Entries are keyed by scope,
                // so a gated page is cached per-scope; re-gating here still
                // enforces role differentiation *within* a scope (two team
                // members where only one holds the gating role) on every
                // hit. `Public` entries always `Allow`, so a public cached
                // page is unaffected.
                let! decision =
                    decide (PublicationAudit.eventsIn ctx.RequestServices) accessContext slug entry.Audience
                    |> Async.StartAsTask

                match decision with
                | AudienceDecision.RequireAuthentication -> return! writeDenied ctx 401 "Unauthorized"
                | AudienceDecision.Forbidden -> return! writeDenied ctx 403 "Forbidden"
                | AudienceDecision.Allow ->
                    let stale = DateTimeOffset.UtcNow >= entry.ExpiresAt
                    emitCacheMetric metrics (if stale then "stale" else "hit")

                    // Stale-while-revalidate: serve the stale render now and
                    // refresh the entry on a detached background task. The
                    // refresh captures only values (api / layouts / key /
                    // settings / accessContext) so it is safe after the
                    // request's `HttpContext` is gone.
                    if stale && entry.StaleWhileRevalidate then
                        Async.Start(
                            async {
                                try
                                    match! resolveAndRender api layouts slug accessContext None with
                                    | Rendered(html, page) ->
                                        // Phase 147 — the refresh recomputes the same
                                        // content-stable `Last-Modified` for the page, so
                                        // a stale-while-revalidate refresh never churns
                                        // the validator.
                                        let refreshed = {
                                            RenderedPage.forStore html DateTimeOffset.UtcNow with
                                                Audience = page.Audience
                                                LastModified = contentStableLastModified page
                                        }

                                        do! cache.Set key refreshed (policyForPage settings page)
                                    | _ -> ()
                                with _ ->
                                    ()
                            }
                        )

                    let entryLm = entryLastModified entry

                    if ConditionalGet.isNotModified ctx entry.ContentHash entryLm then
                        ConditionalGet.setValidators ctx entry.ContentHash entryLm (cacheControlForEntry entry)
                        ctx.Response.StatusCode <- 304
                        return Some ctx
                    else
                        ConditionalGet.setValidators ctx entry.ContentHash entryLm (cacheControlForEntry entry)
                        ctx.Response.ContentType <- "text/html; charset=utf-8"
                        return! ctx.WriteStringAsync entry.Html

            | None ->
                emitCacheMetric metrics "miss"

                // Phase 199 — the cold-key miss path. When the deployment
                // opted a cacheable default policy in, route the
                // produce-and-store step through the coalescer so M
                // concurrent misses for this key collapse to one render
                // (stampede protection). Under the SDK-default `NoCache`
                // default policy the pre-199 per-request path runs
                // byte-for-byte — the coalescer is never touched (GP 11 /
                // GP 13). A page whose own `cache:` frontmatter overrides
                // the default is stored/served per its own policy either
                // way; only the *engage-the-coalescer* decision keys off the
                // deployment-level default (the pre-resolve signal available
                // without paying the very resolve we mean to collapse).
                match settings.DefaultPolicy with
                | CachePolicy.NoCache ->
                    let! outcome =
                        resolveAndRender api layouts slug accessContext (PublicationAudit.eventsIn ctx.RequestServices)

                    match outcome with
                    | Rendered(html, page) ->
                        let renderedAt = DateTimeOffset.UtcNow
                        let policy = policyForPage settings page

                        // Phase 86 — carry the page's audience into the stored
                        // entry so a cache hit can re-gate without re-resolving.
                        // Phase 147 — stamp the content-stable `Last-Modified`
                        // so a later cache hit reproduces this render's exact
                        // validator (and a SWR refresh never churns it).
                        let lastModified = contentStableLastModified page

                        let rendered = {
                            RenderedPage.forStore html renderedAt with
                                Audience = page.Audience
                                LastModified = lastModified
                        }

                        // Store only when the policy opts in (Set is a no-op
                        // for NoCache, but skip the await to keep the off
                        // path allocation-light).
                        match policy with
                        | CachePolicy.NoCache -> ()
                        | CachePolicy.Cache _ -> do! cache.Set key rendered policy

                        if ConditionalGet.isNotModified ctx rendered.ContentHash lastModified then
                            ConditionalGet.setValidators
                                ctx
                                rendered.ContentHash
                                lastModified
                                (cacheControlValue policy)

                            ctx.Response.StatusCode <- 304
                            return Some ctx
                        else
                            ConditionalGet.setValidators
                                ctx
                                rendered.ContentHash
                                lastModified
                                (cacheControlValue policy)

                            ctx.Response.ContentType <- "text/html; charset=utf-8"
                            return! ctx.WriteStringAsync html
                    | LayoutRefused refusal -> return! writeLayoutRefused ctx refusal
                    | Unauthorized -> return! writeDenied ctx 401 "Unauthorized"
                    | AccessForbidden -> return! writeDenied ctx 403 "Forbidden"
                    | PageNotFound -> return None

                | CachePolicy.Cache _ ->
                    // The coalesced produce is rendered *gate-free* and
                    // shared across concurrent same-key misses; the audience
                    // gate then runs per caller below (mirroring the cache-
                    // hit path), so two same-scope principals with different
                    // roles still gate independently against the produced
                    // page's stored `Audience`.
                    let produce () : Async<CoalescedMiss> = async {
                        let! pageOpt = api.GetPageInContext(slug, accessContext)

                        let visiblePage =
                            pageOpt |> Option.filter (PublicPage.isPubliclyVisible DateTimeOffset.UtcNow)

                        match visiblePage with
                        | None -> return MissNotFound
                        | Some page ->
                            match PublicLayouts.resolvePage layouts page with
                            | Error refusal -> return MissLayoutRefused refusal
                            | Ok layout ->
                                let html =
                                    layout page
                                    |> RenderView.AsString.htmlDocument
                                    |> PageHeadInjection.injectFromPage page

                                let renderedAt = DateTimeOffset.UtcNow
                                let policy = policyForPage settings page
                                let lastModified = contentStableLastModified page

                                let rendered = {
                                    RenderedPage.forStore html renderedAt with
                                        Audience = page.Audience
                                        LastModified = lastModified
                                }

                                match policy with
                                | CachePolicy.NoCache -> ()
                                | CachePolicy.Cache _ -> do! cache.Set key rendered policy

                                return MissRendered(rendered, policy)
                    }

                    let! produced = coalescer.Coalesce key produce

                    match produced with
                    | MissRendered(rendered, policy) ->
                        // Phase 199 / Phase 86 — re-gate per caller against
                        // the produced page's stored audience.
                        let! decision =
                            decide (PublicationAudit.eventsIn ctx.RequestServices) accessContext slug rendered.Audience
                            |> Async.StartAsTask

                        match decision with
                        | AudienceDecision.RequireAuthentication -> return! writeDenied ctx 401 "Unauthorized"
                        | AudienceDecision.Forbidden -> return! writeDenied ctx 403 "Forbidden"
                        | AudienceDecision.Allow ->
                            return!
                                serveEntry
                                    rendered.Html
                                    rendered.ContentHash
                                    (entryLastModified rendered)
                                    (cacheControlValue policy)
                    | MissLayoutRefused refusal -> return! writeLayoutRefused ctx refusal
                    | MissNotFound -> return None
        }

    /// Phase 114 — handler variant whose render-cache entries are
    /// namespaced by `cacheKeyPrefix` (the multi-site compose passes the
    /// site name). `None` reproduces the pre-114 key exactly, so
    /// single-site deployments' cache entries are untouched (GP 11).
    let handlerKeyed
        (cacheKeyPrefix: string option)
        (api: IPublicContentApi)
        (layouts: Map<LayoutName, PublicPage -> XmlNode>)
        : HttpHandler =
        fun _next (ctx: HttpContext) ->
            let rawPath = ctx.Request.Path.Value
            let slug = rawPath.TrimStart('/')
            let slugOrIndex = if slug = "" then "index" else slug

            let cacheKeySlug =
                match cacheKeyPrefix with
                | Some prefix -> prefix + "::" + slugOrIndex
                | None -> slugOrIndex

            // Phase 83 — resolve the per-request `AccessContext` from DI
            // (registered scoped by the SDK middleware). Fall back to an
            // unrestricted anonymous context when absent, matching the
            // convention in `BuildRouteHandlers` — a public content site
            // running without auth resolves every request as anonymous.
            //
            // Phase 989 — the fallback is ANONYMOUS, so it fails closed: the
            // audience gate refuses it every non-`Public` page. When the SDK
            // pipeline is composed, `ScopeResolutionMiddleware` has already
            // resolved this request's principal (page routes included) and
            // the registered factory builds the context from it.
            let accessContext =
                AccessContext.tryResolve ctx.RequestServices
                |> Option.defaultWith (fun () -> AccessContext.unresolved "PublicPageHandler")

            // Phase 93 — render observability. Resolve the sink once
            // (NoOp when none composed → every emit is free, GP 13) and
            // wrap the serve with a render-duration + outcome metric. The
            // Stopwatch is the only always-on cost (negligible; the same
            // trade-off as RequestTimingMiddleware).
            let metrics =
                match ctx.RequestServices.GetService(typeof<IMetricsSink>) with
                | :? IMetricsSink as m -> m
                | _ -> NoOpMetricsSink() :> IMetricsSink

            let sw = System.Diagnostics.Stopwatch.StartNew()

            task {
                // Phase 84 — the render cache is active only when registered
                // (the deployment called `withRenderCache`). Absent → the
                // pre-84 path runs unchanged (GP 11 / GP 13).
                let! result =
                    match ctx.RequestServices.GetService(typeof<IRenderCache>) with
                    | :? IRenderCache as cache ->
                        let settings =
                            match ctx.RequestServices.GetService(typeof<RenderCacheSettings>) with
                            | :? RenderCacheSettings as s -> s
                            | _ -> RenderCacheSettings.defaults

                        // Phase 199 — the render coalescer is registered as a
                        // DI singleton alongside the cache (so its in-flight
                        // map is shared across requests). Fall back to a
                        // process-shared default if a custom cache was wired
                        // without one — a defensive branch; `withRenderCache`
                        // always registers it.
                        let coalescer =
                            match ctx.RequestServices.GetService(typeof<IRenderCoalescer>) with
                            | :? IRenderCoalescer as c -> c
                            | _ -> fallbackCoalescer.Value

                        serveCached
                            api
                            layouts
                            cache
                            coalescer
                            settings
                            metrics
                            cacheKeySlug
                            slugOrIndex
                            accessContext
                            ctx
                    | _ ->
                        // Phase 147 — no render cache, but the deployment may
                        // have opted into cache-independent conditional-GET
                        // (`withConditionalGet`). When a `ConditionalGetSettings`
                        // is in DI, emit validators + honour 304 on the uncached
                        // path; otherwise the pre-147 path runs unchanged (GP 11).
                        match ctx.RequestServices.GetService(typeof<ConditionalGetSettings>) with
                        | :? ConditionalGetSettings as cgSettings ->
                            serveUncachedConditional api layouts cgSettings slugOrIndex accessContext ctx
                        | _ -> serveUncached api layouts slugOrIndex accessContext ctx

                sw.Stop()
                let outcomeTag = RenderMetrics.classifyOutcome ctx result
                RenderMetrics.emitRender metrics outcomeTag sw.Elapsed.TotalMilliseconds

                // Phase 153 — crawler / SEO observability. Gate the
                // User-Agent classification + the new emits on a live sink
                // so the substring scan + UA read are free under the NoOp
                // sink (GP 13). The conditional-GET counter is emitted only
                // for a real page response (200 / 304); not-found
                // fall-throughs increment the soft-404 counter instead.
                if not (metrics :? NoOpMetricsSink) then
                    let ua = ctx.Request.Headers.UserAgent.ToString()
                    RenderMetrics.emitAgent metrics (RenderMetrics.classifyAgent ua)

                    match outcomeTag with
                    | RenderMetrics.OutcomeNotModified ->
                        RenderMetrics.emitConditionalGet metrics RenderMetrics.CondGet304
                    | RenderMetrics.OutcomeRendered -> RenderMetrics.emitConditionalGet metrics RenderMetrics.CondGet200
                    | RenderMetrics.OutcomeNotFound -> RenderMetrics.emitNotFound metrics
                    | _ -> ()

                return result
            }

    let handler (api: IPublicContentApi) (layouts: Map<LayoutName, PublicPage -> XmlNode>) : HttpHandler =
        handlerKeyed None api layouts