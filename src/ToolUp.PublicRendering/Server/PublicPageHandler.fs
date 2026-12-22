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

/// Why a page's layout could not be resolved. Every site that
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

/// Raised where a layout refusal cannot be answered with a
/// response: at compose, and by a static export. Each refusal is paired
/// with the subject it concerns (a page, a site, the compose root).
type LayoutRefusedException(refusals: (string * LayoutRefusal) list) =
    inherit InvalidOperationException("PublicRendering: " + LayoutRefusal.describeAll refusals)
    member _.Refusals = refusals

/// The one layout resolver. A layout map resolved by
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
/// `IPublicContentApi.GetPageInContext` so request-time
/// `IContentSource` resolvers are consulted after the file + entity-
/// overlay tiers — the per-request `AccessContext` is resolved from
/// `ctx.RequestServices` and handed to each source. When resolution
/// returns `None`, the handler falls through to `next` — the
/// `RedirectMap` handler is expected to own the 301 fall-through
/// before a 404 lands.
///
/// Layout resolution: `PublicLayouts.resolvePage`. A page naming a
/// registered layout gets it; a page naming none gets the declared
/// default; anything else (an unknown name, no default among several
/// layouts, no layouts at all) is a typed `LayoutRefusal` served as a 500
/// naming it, never another layout's frame.
///
/// When an `IRenderCache` is registered in DI (the deployment called
/// `withRenderCache`), the handler activates the ISR tier: it looks up the
/// cached render, serves a fresh hit without re-resolving, serves a stale
/// hit while refreshing in the background (stale-while-revalidate), and
/// emits `ETag` / `Last-Modified` / `Cache-Control` headers — honouring
/// `If-None-Match` with a `304`. When no cache is registered the handler
/// performs no lookup and emits no cache headers on a public page (GP 11 /
/// GP 13).
///
/// A page whose audience is not `Public` is one principal's page, on
/// every path: its response is `Cache-Control: private, no-store` with
/// `Vary: Cookie, Authorization`, so no shared cache (a CDN, a proxy) and
/// no browser cache keeps it; the audience gate runs before its render
/// and before anything is stored, so a refused request renders nothing
/// and warms nothing; and its render is cached only in the requesting
/// principal's own partition.
module PublicPageHandler =
    /// A process-shared default coalescer, used only when a render cache is
    /// composed without its DI-registered coalescer (a custom-wired cache).
    /// `withRenderCache` always registers a per-app coalescer, so this is a
    /// defensive fallback; it is `lazy` so a deployment that never composes
    /// a cache allocates nothing (GP 13).
    let private fallbackCoalescer: Lazy<IRenderCoalescer> =
        lazy (InProcessRenderCoalescer.create ())

    // ─── Render-cache helpers ────────────────────────────────────────

    /// Outcome of resolving + rendering a slug, independent of the
    /// `HttpContext` so a stale-while-revalidate background refresh can
    /// run it after the request has completed (it captures only `api`,
    /// `layouts`, the slug, and the `AccessContext` — all values).
    type private RenderOutcome =
        | Rendered of html: string * page: PublicPage
        /// The page's layout is refused (500 naming it).
        | LayoutRefused of LayoutRefusal
        | PageNotFound
        /// The audience requires a resolved principal (→ 401).
        | Unauthorized
        /// The principal failed the audience role / relationship gate
        /// (→ 403).
        | AccessForbidden

    /// The shareable result of the coalesced produce-and-store step for a
    /// cold-key miss, which every coalesced caller for the key observes
    /// identically. The produce runs the audience gate for the caller that
    /// won the single flight BEFORE it renders or stores: a page that
    /// caller may not read is neither rendered nor cached
    /// (`MissRefused`), so a refused request can never warm the entry a
    /// later caller in the same partition would be served. Every caller
    /// is then judged on its own (mirroring the cache-hit path): two
    /// principals with different roles in one partition gate
    /// independently, and an admitted caller whose flight was won by a
    /// refused one renders for itself.
    type private CoalescedMiss =
        | MissRendered of page: RenderedPage * policy: CachePolicy
        | MissRefused of audience: PageAudience
        | MissLayoutRefused of LayoutRefusal
        | MissNotFound

    /// `AudienceGate.evaluate`, audited. Every decision on a `Publication`
    /// page, and every decision for a publication reader, is written to the
    /// publication audit (`PublicationAudit`) with the reader's identity,
    /// the publishing scope and the slug, and awaited so the row exists
    /// before the response does. `events = None` (no store composed, or the
    /// stale-while-revalidate refresh, which serves no one) records nothing;
    /// every other page decision is exactly `evaluate`'s.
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

    /// Render a resolved page through its layout and inject any per-request
    /// head metadata (the `head:*` frontmatter envelope a resolved-content
    /// source attached). Pages without the envelope pass through untouched
    /// (GP 11); because every serve path renders through here, the cached
    /// and stale-while-revalidate copies store the injected document.
    let private renderDocument (layout: PublicPage -> XmlNode) (page: PublicPage) : string =
        layout page
        |> RenderView.AsString.htmlDocument
        |> PageHeadInjection.injectFromPage page

    /// Resolve a slug, apply the publish-visibility filter, run the
    /// audience authorization gate, and render the layout to an HTML
    /// document. Pure with respect to the `HttpContext` (used both on the
    /// request thread and on the stale-while-revalidate background path).
    /// The audience gate runs *before* rendering so a forbidden request
    /// never pays the render cost.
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
                    | Ok layout -> return Rendered(renderDocument layout page, page)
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

    /// The partition anonymous requests share: the only partition two
    /// principals read from.
    [<Literal>]
    let private SharedPartition = "public"

    /// The content version a render of a page that words notes is cached
    /// under when its notes read in a locale other than the deployment's
    /// default: this prefix and that locale.
    [<Literal>]
    let private NotesVersion = "notes:"

    /// The render-cache partition a request reads and writes. Anonymous
    /// requests share `SharedPartition`; a team member or a signed-in user
    /// caches under its resolved scope container (`team-…` / `user-…`), so
    /// one deployment's tenants never share a cache entry (GP 4); a
    /// share-token bearer caches under its claim's scope; and every other
    /// principal — a publication reader, which holds no scope of its own,
    /// or any subject without one — under a partition named by its kind and
    /// its own identity. Only an anonymous request ever reaches the shared
    /// partition, and no rendering of the other kinds can collide with it
    /// or with each other.
    let private scopeIdOf (accessContext: AccessContext) : string =
        match accessContext.Subject, AccessContext.configScope accessContext with
        | AnonymousSession _, _ -> SharedPartition
        | ClaimBearer claim, _ -> "claim-bearer:" + claim.ScopeId
        | (AuthenticatedUser _ | TeamMember _), Some scope -> scope.Container
        | _ -> AccessContext.kindLabel accessContext + ":" + accessContext.UserId

    /// The content-stable `Last-Modified` for a page: its explicit
    /// `PublishedAt` when present, otherwise the deploy-generation stamp —
    /// NOT the wall-clock render moment. Truncated to whole seconds so the
    /// emitted header round-trips equal against the `If-Modified-Since` a
    /// crawler echoes back, and coherent with the sitemap `<lastmod>`
    /// (which also derives from `PublishedAt`). A deterministic page must
    /// present the same `Last-Modified` across refreshes / restarts or
    /// `If-Modified-Since` can never `304`.
    let private contentStableLastModified (page: PublicPage) : DateTimeOffset =
        page.PublishedAt
        |> Option.defaultValue ConditionalGet.deployStamp
        |> ConditionalGet.toHttpSeconds

    /// The `Last-Modified` a stored entry presents: the content-stable value
    /// persisted with it. Entries written before that value was stored
    /// deserialise `LastModified` to the default (pre-epoch); fall back to
    /// `RenderedAt` for those so an upgraded deployment's pre-existing
    /// cache entries still emit a sane header.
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

    /// The `Cache-Control` of a response that belongs to one principal: no
    /// cache — shared or private — keeps it.
    [<Literal>]
    let private PrincipalCacheControl = "private, no-store"

    /// The request headers a principal's response depends on: the session
    /// cookie and the bearer credential.
    [<Literal>]
    let private PrincipalVary = "Cookie, Authorization"

    /// Mark the response as one principal's: `Cache-Control: private,
    /// no-store`, replacing any shared-cache value already set, and `Vary:
    /// Cookie, Authorization`, appended to any `Vary` an earlier middleware
    /// set.
    let private markPrincipalResponse (ctx: HttpContext) : unit =
        ctx.Response.Headers["Cache-Control"] <- StringValues PrincipalCacheControl
        ctx.Response.Headers.Append("Vary", StringValues PrincipalVary)

    /// `markPrincipalResponse` for every page whose audience is not
    /// `Public`. A public page's response is left as its serve path set it.
    let private isolateByAudience (ctx: HttpContext) (audience: PageAudience) : unit =
        match audience with
        | PageAudience.Public -> ()
        | _ -> markPrincipalResponse ctx

    /// Serve a rendered document with its conditional-GET validators: a
    /// `304` when the request's validators match, else the body. The
    /// `Cache-Control` is `cacheControl` for a public page and
    /// `PrincipalCacheControl` for any other audience. The one write shared
    /// by the conditional uncached path and every cached path.
    let private serveValidated
        (ctx: HttpContext)
        (audience: PageAudience)
        (html: string)
        (contentHash: string)
        (lastModified: DateTimeOffset)
        (cacheControl: string)
        : System.Threading.Tasks.Task<HttpContext option> =
        ConditionalGet.setValidators ctx contentHash lastModified cacheControl
        isolateByAudience ctx audience

        if ConditionalGet.isNotModified ctx contentHash lastModified then
            ctx.Response.StatusCode <- 304
            System.Threading.Tasks.Task.FromResult(Some ctx)
        else
            ctx.Response.ContentType <- "text/html; charset=utf-8"
            ctx.WriteStringAsync html

    /// A refused layout is a server misconfiguration: a 500 naming the
    /// refusal, never another layout's frame. The one write shared by every
    /// serve path (uncached, conditional, cached).
    let private writeLayoutRefused
        (ctx: HttpContext)
        (refusal: LayoutRefusal)
        : System.Threading.Tasks.Task<HttpContext option> =
        ctx.Response.StatusCode <- 500
        ctx.WriteStringAsync("PublicRendering: " + LayoutRefusal.describe refusal)

    /// Write a bare audience-denial response. A denial is marked as the
    /// principal's own (`markPrincipalResponse`) and `X-Robots-Tag:
    /// noindex`, so a denied response is never indexed or kept by a cache.
    ///
    /// A `401` to a browser navigation becomes a sign-in when the deployment
    /// registered an `InteractiveSignIn`: a `302` to its `SignInPath`,
    /// carrying this page's path and query as the return URL. Only for
    /// `GET` / `HEAD` requests that accept `text/html` (a page navigation,
    /// not a script or a crawler fetching a resource), and never for a
    /// `403` — a signed-in principal who is refused would only be sent
    /// round the sign-in again. For the same reason a navigation that is
    /// `401` only because a signed-in principal fell back to anonymous is
    /// answered `403`, never redirected.
    ///
    /// A navigation refused `403` in either of those ways is answered with the
    /// deployment's `InteractiveSignInRefusal` page when one is registered, so
    /// the reader can choose another account. The status stays `403`.
    let private writeDenied
        (ctx: HttpContext)
        (code: int)
        (body: string)
        : System.Threading.Tasks.Task<HttpContext option> =
        ctx.Response.Headers["X-Robots-Tag"] <- StringValues "noindex"
        markPrincipalResponse ctx

        let signIn, refusal =
            match ctx.RequestServices with
            | null -> None, None
            | services ->
                // A refused credential is recorded with its class, whether the 401 is
                // answered as a sign-in redirect or as a bare 401.
                if code = 401 then
                    ToolUp.Platform.Scope.SurfaceEnforcement.recordRefusedCredential ctx

                (match services.GetService(typeof<InteractiveSignIn>) with
                 | :? InteractiveSignIn as s -> Some s
                 | _ -> None),
                (match services.GetService(typeof<InteractiveSignInRefusal>) with
                 | :? InteractiveSignInRefusal as r -> Some r
                 | _ -> None)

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

        let returnUrl =
            string ctx.Request.PathBase
            + string ctx.Request.Path
            + string ctx.Request.QueryString

        match signIn, refusal with
        | _, Some page when isNavigation && (code = 403 || signedIn) ->
            ctx.Response.StatusCode <- 403
            ctx.Response.ContentType <- "text/html; charset=utf-8"
            ctx.WriteStringAsync(InteractiveSignInRefusal.render page returnUrl)
        | Some _, _ when code = 401 && isNavigation && signedIn ->
            ctx.Response.StatusCode <- 403
            ctx.WriteStringAsync "This account is signed in but has no access to this page."
        | Some s, _ when code = 401 && isNavigation ->
            ctx.Response.StatusCode <- 302
            ctx.Response.Headers["Location"] <- StringValues(InteractiveSignIn.redirectFor s returnUrl)
            System.Threading.Tasks.Task.FromResult(Some ctx)
        | _ ->
            ctx.Response.StatusCode <- code
            ctx.WriteStringAsync body

    /// The non-render outcomes of `resolveAndRender`, written. Shared by
    /// every serve path that renders through it. A missing page falls
    /// through (`None`, so the next handler owns the 404); `Rendered` is
    /// the caller's to write and never reaches here, and is answered the
    /// same way rather than written as an empty page.
    let private writeUnrendered
        (ctx: HttpContext)
        (outcome: RenderOutcome)
        : System.Threading.Tasks.Task<HttpContext option> =
        match outcome with
        | LayoutRefused refusal -> writeLayoutRefused ctx refusal
        | Unauthorized -> writeDenied ctx 401 "Unauthorized"
        | AccessForbidden -> writeDenied ctx 403 "Forbidden"
        | PageNotFound
        | Rendered _ -> System.Threading.Tasks.Task.FromResult None

    /// The path with no render cache: resolve, filter, render, write.
    ///
    /// With `conditionalGet = Some settings` (the deployment composed
    /// `withConditionalGet`, so a `ConditionalGetSettings` is in DI) it
    /// emits the conditional-GET validators (weak `ETag` + content-stable
    /// `Last-Modified` + `Cache-Control`) and honours `If-None-Match` /
    /// `If-Modified-Since` with a `304`: crawl-budget revalidation is
    /// orthogonal to ISR caching and available without it. With `None` a
    /// public page carries no cache headers, so a deployment that composes
    /// neither serves it unchanged (GP 11 / GP 13). Either way any other
    /// audience is marked as its principal's.
    let private serveUncached
        (api: IPublicContentApi)
        (layouts: Map<LayoutName, PublicPage -> XmlNode>)
        (conditionalGet: ConditionalGetSettings option)
        (slug: string)
        (accessContext: AccessContext)
        (ctx: HttpContext)
        : System.Threading.Tasks.Task<HttpContext option> =
        task {
            let! outcome =
                resolveAndRender api layouts slug accessContext (PublicationAudit.eventsIn ctx.RequestServices)

            match outcome, conditionalGet with
            | Rendered(html, page), Some settings ->
                return!
                    serveValidated
                        ctx
                        page.Audience
                        html
                        (RenderedPage.hash html)
                        (contentStableLastModified page)
                        settings.CacheControl
            | Rendered(html, page), None ->
                isolateByAudience ctx page.Audience
                ctx.Response.ContentType <- "text/html; charset=utf-8"
                return! ctx.WriteStringAsync html
            | _ -> return! writeUnrendered ctx outcome
        }

    /// The cached path: cache lookup, stale-while-revalidate, HTTP cache
    /// headers, and `If-None-Match` / `If-Modified-Since` → `304`.
    ///
    /// When the deployment opted a cacheable *default* policy in
    /// (`withRenderCacheDefaultPolicy (Cache …)`), the cold-key miss path
    /// (the produce-and-store step) routes through `coalescer` so M
    /// concurrent misses for one key collapse to a single render. Under the
    /// SDK-default `NoCache` default policy the miss path runs per request
    /// and the coalescer is never touched (GP 11 / GP 13).
    ///
    /// A `Publication` page words notes into the narrative it serves, in the
    /// locale of the request (`RenderLanguage`), so its render is cached and
    /// coalesced per locale its notes read in: under the partition's key when
    /// that is the deployment's default locale, or one the deployment's
    /// translations do not word, and otherwise under the locale the
    /// translations word them in (`NarrativeNoteWording.wordedIn`) as the
    /// key's content version. Every other page, and every page in the shared
    /// partition (an anonymous request is admitted to no `Publication` page),
    /// keeps the one key for every locale. Every render carries the request's
    /// language as a value, the stale-while-revalidate refresh included.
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
            // `cacheKeySlug` may carry a per-site prefix so two sites
            // sharing a slug (e.g. "index") never share a cache entry;
            // single-site pipelines pass the slug through unchanged.
            let key: RenderKey = {
                Slug = cacheKeySlug
                ScopeId = scopeIdOf accessContext
                ContentVersion = ""
            }

            let services = ctx.RequestServices
            let events = PublicationAudit.eventsIn services
            let acceptLanguage = NarrativeNoteWording.acceptLanguageOf ctx.Request

            /// The key this request's render of a page that words notes is
            /// cached and coalesced under; worked out only when it is asked
            /// for, so a hit on a page that words none never reads the wording.
            let notedKey =
                lazy
                    (if key.ScopeId = SharedPartition then
                         key
                     else
                         match
                             NarrativeNoteWording.forReader services accessContext acceptLanguage
                             |> NarrativeNoteWording.wordedIn
                         with
                         | Some locale -> {
                             key with
                                 ContentVersion = NotesVersion + locale
                           }
                         | None -> key)

            let keyFor (audience: PageAudience) : RenderKey =
                match audience with
                | PageAudience.Publication _ -> notedKey.Value
                | _ -> key

            /// Store a fresh render under its policy, carrying the page's
            /// audience (so a cache hit can re-gate without re-resolving)
            /// and its content-stable `Last-Modified` (so a later hit
            /// reproduces this render's validator and a stale-while-
            /// revalidate refresh never churns it).
            let storeRender (html: string) (page: PublicPage) : Async<RenderedPage * CachePolicy> = async {
                let policy = policyForPage settings page

                let rendered = {
                    RenderedPage.forStore html DateTimeOffset.UtcNow with
                        Audience = page.Audience
                        LastModified = contentStableLastModified page
                }

                // `Set` is a no-op for NoCache; skip the await to keep the
                // off path allocation-light.
                match policy with
                | CachePolicy.NoCache -> ()
                | CachePolicy.Cache _ -> do! cache.Set (keyFor page.Audience) rendered policy

                return rendered, policy
            }

            /// Resolve, gate, render and store for this caller alone — the
            /// miss path under a `NoCache` default, and the path of an
            /// admitted caller whose coalesced flight was refused. The gate
            /// runs inside `resolveAndRender`, before the render and before
            /// the store.
            let renderForCaller (events: IEventStore option) : System.Threading.Tasks.Task<HttpContext option> = task {
                let! outcome =
                    resolveAndRender api layouts slug accessContext events
                    |> RenderLanguage.carrying acceptLanguage

                match outcome with
                | Rendered(html, page) ->
                    let! rendered, policy = storeRender html page

                    return!
                        serveValidated
                            ctx
                            page.Audience
                            html
                            rendered.ContentHash
                            rendered.LastModified
                            (cacheControlValue policy)
                | _ -> return! writeUnrendered ctx outcome
            }

            // The partition's entry serves every locale unless it words
            // notes; a page that does is read at this request's own key.
            let! cached = async {
                match! cache.TryGet key with
                | Some entry when keyFor entry.Audience = key -> return Some entry
                | _ when notedKey.Value = key -> return None
                | _ -> return! cache.TryGet notedKey.Value
            }

            match cached with
            | Some entry ->
                // Re-run the audience gate on the cache hit using the
                // entry's stored audience. Entries are keyed by partition,
                // so a gated page is cached per principal partition;
                // re-gating here still enforces role differentiation
                // *within* a partition (two team members where only one
                // holds the gating role) on every hit. `Public` entries
                // always `Allow`, so a public cached page is unaffected.
                match! decide events accessContext slug entry.Audience with
                | AudienceDecision.RequireAuthentication -> return! writeDenied ctx 401 "Unauthorized"
                | AudienceDecision.Forbidden -> return! writeDenied ctx 403 "Forbidden"
                | AudienceDecision.Allow ->
                    let stale = DateTimeOffset.UtcNow >= entry.ExpiresAt
                    emitCacheMetric metrics (if stale then "stale" else "hit")

                    // Stale-while-revalidate: serve the stale render now and
                    // refresh the entry on a detached background task. The
                    // refresh captures only values (api / layouts / keys /
                    // settings / accessContext / the request's language) so it
                    // is safe after the request's `HttpContext` is gone; it
                    // gates before it renders, exactly as a request does.
                    if stale && entry.StaleWhileRevalidate then
                        notedKey.Force() |> ignore

                        Async.Start(
                            async {
                                try
                                    match!
                                        resolveAndRender api layouts slug accessContext None
                                        |> RenderLanguage.carrying acceptLanguage
                                    with
                                    | Rendered(html, page) -> do! storeRender html page |> Async.Ignore
                                    | _ -> ()
                                with _ ->
                                    ()
                            }
                        )

                    return!
                        serveValidated
                            ctx
                            entry.Audience
                            entry.Html
                            entry.ContentHash
                            (entryLastModified entry)
                            (cacheControlForEntry entry)

            | None ->
                emitCacheMetric metrics "miss"

                // The cold-key miss path. When the deployment opted a
                // cacheable default policy in, route the produce-and-store
                // step through the coalescer so M concurrent misses for
                // this key collapse to one render (stampede protection).
                // Under the SDK-default `NoCache` default policy each
                // request renders for itself and the coalescer is never
                // touched (GP 11 / GP 13). A page whose own `cache:`
                // frontmatter overrides the default is stored/served per
                // its own policy either way; only the *engage-the-
                // coalescer* decision keys off the deployment-level
                // default (the pre-resolve signal available without paying
                // the very resolve we mean to collapse).
                match settings.DefaultPolicy with
                | CachePolicy.NoCache -> return! renderForCaller events
                | CachePolicy.Cache _ ->
                    let produce () : Async<CoalescedMiss> = async {
                        let! pageOpt = api.GetPageInContext(slug, accessContext)

                        let visiblePage =
                            pageOpt |> Option.filter (PublicPage.isPubliclyVisible DateTimeOffset.UtcNow)

                        match visiblePage with
                        | None -> return MissNotFound
                        | Some page when AudienceGate.evaluate accessContext page.Audience <> AudienceDecision.Allow ->
                            return MissRefused page.Audience
                        | Some page ->
                            match PublicLayouts.resolvePage layouts page with
                            | Error refusal -> return MissLayoutRefused refusal
                            | Ok layout ->
                                let! rendered, policy = storeRender (renderDocument layout page) page
                                return MissRendered(rendered, policy)
                    }

                    let! produced =
                        coalescer.Coalesce notedKey.Value (produce >> RenderLanguage.carrying acceptLanguage)

                    match produced with
                    | MissRendered(rendered, policy) ->
                        // Each caller is gated against the produced page's
                        // stored audience.
                        match! decide events accessContext slug rendered.Audience with
                        | AudienceDecision.RequireAuthentication -> return! writeDenied ctx 401 "Unauthorized"
                        | AudienceDecision.Forbidden -> return! writeDenied ctx 403 "Forbidden"
                        | AudienceDecision.Allow ->
                            return!
                                serveValidated
                                    ctx
                                    rendered.Audience
                                    rendered.Html
                                    rendered.ContentHash
                                    (entryLastModified rendered)
                                    (cacheControlValue policy)
                    | MissRefused audience ->
                        // The flight's winner was refused and nothing was
                        // rendered. This caller is judged on its own; if
                        // admitted, it renders for itself, its decision
                        // already audited here.
                        match! decide events accessContext slug audience with
                        | AudienceDecision.RequireAuthentication -> return! writeDenied ctx 401 "Unauthorized"
                        | AudienceDecision.Forbidden -> return! writeDenied ctx 403 "Forbidden"
                        | AudienceDecision.Allow -> return! renderForCaller None
                    | MissLayoutRefused refusal -> return! writeLayoutRefused ctx refusal
                    | MissNotFound -> return None
        }


    /// Handler variant whose render-cache entries are namespaced by
    /// `cacheKeyPrefix` (the multi-site compose passes the site name).
    /// `None` keys an entry by its slug alone, as a single-site deployment
    /// does (GP 11).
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

            // Resolve the per-request `AccessContext` from DI (registered
            // scoped by the SDK middleware). A public content site running
            // without auth resolves every request as anonymous.
            //
            // The fallback is ANONYMOUS, so it fails closed: the audience
            // gate refuses it every non-`Public` page. When the SDK
            // pipeline is composed, `ScopeResolutionMiddleware` has already
            // resolved this request's principal (page routes included) and
            // the registered factory builds the context from it.
            let accessContext =
                AccessContext.tryResolve ctx.RequestServices
                |> Option.defaultWith (fun () -> AccessContext.unresolved "PublicPageHandler")

            // Render observability. Resolve the sink once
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
                // The render cache is active only when registered (the
                // deployment called `withRenderCache`). Absent → no lookup
                // and no store (GP 11 / GP 13).
                let! result =
                    match ctx.RequestServices.GetService(typeof<IRenderCache>) with
                    | :? IRenderCache as cache ->
                        let settings =
                            match ctx.RequestServices.GetService(typeof<RenderCacheSettings>) with
                            | :? RenderCacheSettings as s -> s
                            | _ -> RenderCacheSettings.defaults

                        // The render coalescer is registered as a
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
                        // No render cache, but the deployment may have opted
                        // into cache-independent conditional-GET
                        // (`withConditionalGet`). When a `ConditionalGetSettings`
                        // is in DI, emit validators + honour 304 on the uncached
                        // path; otherwise serve with no validators (GP 11).
                        let conditionalGet =
                            match ctx.RequestServices.GetService(typeof<ConditionalGetSettings>) with
                            | :? ConditionalGetSettings as cgSettings -> Some cgSettings
                            | _ -> None

                        serveUncached api layouts conditionalGet slugOrIndex accessContext ctx

                sw.Stop()
                let outcomeTag = RenderMetrics.classifyOutcome ctx result
                RenderMetrics.emitRender metrics outcomeTag sw.Elapsed.TotalMilliseconds

                // Crawler / SEO observability. Gate the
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