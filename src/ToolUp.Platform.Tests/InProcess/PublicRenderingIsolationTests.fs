// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Public rendering keeps one principal's page to that principal: a
/// non-public response is never cacheable by a shared cache, a refused cold
/// miss renders and stores nothing, a render never lands in another
/// principal's cache partition, a cached page's notes read in the locale of
/// the request it is served to, the in-memory render cache is bounded, a
/// JSON-LD payload cannot close its script element, and a preview link
/// reads in its own scope under the page's audience.
module ToolUp.Platform.Tests.InProcess.PublicRenderingIsolationTests

open System
open System.Collections.Concurrent
open System.IO
open System.Text.Json
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Primitives
open Giraffe
open Giraffe.ViewEngine
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Scope.ShareTokenStore
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing
open ToolUp.PublicRendering

// ─── Fixtures ────────────────────────────────────────────────────────

/// Counts layout invocations, so a test can see whether a request rendered.
type private RenderCounter() =
    let mutable count = 0
    member _.Count = count

    member _.Increment() =
        Threading.Interlocked.Increment(&count) |> ignore

let private layoutsCounting (counter: RenderCounter) : Map<LayoutName, PublicPage -> XmlNode> =
    Map[(LayoutName "page",
         (fun (p: PublicPage) ->
             counter.Increment()
             html [] [ head [] []; body [] [ str p.Title ] ]))]

let private mkPage (slug: string) (audience: PageAudience) (frontmatter: (string * string) list) : PublicPage = {
    Slug = Slug slug
    Title = $"Title-{slug}"
    Description = ""
    Body = Html $"body-{slug}"
    Layout = LayoutName "page"
    Frontmatter = Map.ofList frontmatter
    PublishedAt = None
    Collection = None
    Status = Published
    Audience = audience
}

let private mkApi (pages: PublicPage list) : IPublicContentApi =
    let bySlug = pages |> List.map (fun p -> Slug.value p.Slug, p) |> Map.ofList

    { new IPublicContentApi with
        member _.GetPage slug = async { return Map.tryFind slug bySlug }
        member _.ListPages _ = async { return pages }

        member this.ListPagesPublic(now, prefix) =
            PublicContentApi.defaultListPagesPublic this now prefix

        member _.GetCollection _ = async { return [] }
        member _.GetPageInContext(slug, _ctx) = async { return Map.tryFind slug bySlug }
    }

let private anon = AccessContexts.forSubject (AnonymousSession "s1")

let private signedIn =
    AccessContexts.forSubject (AuthenticatedUser "u1")
    |> AccessContexts.restrictedTo [ "viewer", [ ModulePermission.Read ] ]

let private editor =
    AccessContexts.forSubject (AuthenticatedUser "u1")
    |> AccessContexts.restrictedTo [ "editor", [ ModulePermission.Write ] ]

let private publicationReader = {
    AccessContexts.forSubject (PublicationReader "alice") with
        Admission = PrincipalAdmission.PublicationReader
        TokenRoles = [ "reader" ]
}

let private publicationAudience =
    PageAudience.Publication {
        Readers = [ "reader" ]
        PublishingScope = "pub-scope"
    }

/// What a served request left behind.
type private Served = {
    Status: int
    CacheControl: string
    Vary: string
    Body: string
}

/// One composed deployment: its content, its layouts, and the cache-side
/// services a test chooses to register.
type private Deployment = {
    Api: IPublicContentApi
    Layouts: Map<LayoutName, PublicPage -> XmlNode>
    Cache: IRenderCache option
    Settings: RenderCacheSettings option
    Coalescer: IRenderCoalescer option
    Conditional: ConditionalGetSettings option
}

let private deployment (counter: RenderCounter) (pages: PublicPage list) : Deployment = {
    Api = mkApi pages
    Layouts = layoutsCounting counter
    Cache = None
    Settings = None
    Coalescer = None
    Conditional = None
}

/// Serve `slug` to `accessContext` carrying `acceptLanguage`, with the
/// request held by `accessor` for exactly as long as the request runs, as the
/// host holds it.
let private serveWith
    (accessor: IHttpContextAccessor option)
    (acceptLanguage: string option)
    (d: Deployment)
    (accessContext: AccessContext)
    (slug: string)
    : Served =
    let services = ServiceCollection()
    services.AddSingleton<AccessContext>(accessContext) |> ignore

    d.Cache
    |> Option.iter (fun c -> services.AddSingleton<IRenderCache>(c) |> ignore)

    d.Settings
    |> Option.iter (fun s -> services.AddSingleton<RenderCacheSettings>(s) |> ignore)

    d.Coalescer
    |> Option.iter (fun c -> services.AddSingleton<IRenderCoalescer>(c) |> ignore)

    d.Conditional
    |> Option.iter (fun s -> services.AddSingleton<ConditionalGetSettings>(s) |> ignore)

    let ctx = DefaultHttpContext()
    ctx.RequestServices <- services.BuildServiceProvider()
    ctx.Request.Path <- PathString("/" + slug)

    acceptLanguage
    |> Option.iter (fun header -> ctx.Request.Headers["Accept-Language"] <- StringValues header)

    ctx.Response.Body <- new MemoryStream()
    let finalFunc: HttpFunc = fun c -> Task.FromResult(Some c)
    accessor |> Option.iter (fun a -> a.HttpContext <- ctx)

    try
        (PublicPageHandler.handler d.Api d.Layouts finalFunc ctx).GetAwaiter().GetResult()
        |> ignore
    finally
        accessor |> Option.iter (fun a -> a.HttpContext <- null)

    ctx.Response.Body.Seek(0L, SeekOrigin.Begin) |> ignore

    {
        Status = ctx.Response.StatusCode
        CacheControl = ctx.Response.Headers["Cache-Control"].ToString()
        Vary = ctx.Response.Headers["Vary"].ToString()
        Body = (new StreamReader(ctx.Response.Body)).ReadToEnd()
    }

let private serve (d: Deployment) (accessContext: AccessContext) (slug: string) : Served =
    serveWith None None d accessContext slug

let private expectPrincipalBound (served: Served) (label: string) =
    Expect.equal served.CacheControl "private, no-store" $"{label}: no cache may keep it"
    Expect.stringContains served.Vary "Cookie" $"{label}: varies on the session cookie"
    Expect.stringContains served.Vary "Authorization" $"{label}: varies on the bearer credential"

let private cacheable = RenderCacheSettings.defaults

let private cacheableByDefault: RenderCacheSettings = {
    DefaultPolicy = CachePolicy.Cache(60, false)
}

/// A single-flight that never releases a key, so every later caller for the
/// key observes the FIRST caller's produce — the shape a concurrent cold
/// miss takes when the first caller to arrive is one the page refuses.
type private StickyCoalescer() =
    let results = ConcurrentDictionary<RenderKey, obj>()

    interface IRenderCoalescer with
        member _.Coalesce (key: RenderKey) (produce: unit -> Async<'T>) : Async<'T> = async {
            match results.TryGetValue key with
            | true, existing -> return unbox<'T> existing
            | _ ->
                let! produced = produce ()
                results[key] <- box produced
                return produced
        }

// ─── Response cache headers ──────────────────────────────────────────

let private headerTests =
    testList "a non-public page response is private to its principal" [
        test "served with no render cache, a gated page is private, no-store and varies on the credentials" {
            let counter = RenderCounter()
            let d = deployment counter [ mkPage "members" PageAudience.Authenticated [] ]
            let served = serve d signedIn "members"
            Expect.equal served.Status 200 "the member is served"
            expectPrincipalBound served "uncached"
        }

        test "served on the conditional-GET path, a gated page is not shared-cacheable" {
            let counter = RenderCounter()

            let d = {
                deployment counter [ mkPage "members" PageAudience.Authenticated [] ] with
                    Conditional = Some ConditionalGetSettings.defaults
            }

            let served = serve d signedIn "members"
            Expect.equal served.Status 200 "the member is served"
            expectPrincipalBound served "conditional"
        }

        test "a gated page with a cache policy is private on the miss and on the hit" {
            let counter = RenderCounter()

            let d = {
                deployment counter [ mkPage "members" PageAudience.Authenticated [ "cache", "60" ] ] with
                    Cache = Some(InMemoryRenderCache.create ())
                    Settings = Some cacheable
            }

            let miss = serve d signedIn "members"
            Expect.equal miss.Status 200 "the miss serves the member"
            expectPrincipalBound miss "cache miss"

            let hit = serve d signedIn "members"
            Expect.equal hit.Status 200 "the hit serves the member"
            Expect.equal counter.Count 1 "the second request is a cache hit"
            expectPrincipalBound hit "cache hit"
        }

        test "a gated page under a cacheable default is private on the coalesced miss" {
            let counter = RenderCounter()

            let d = {
                deployment counter [ mkPage "members" PageAudience.Authenticated [] ] with
                    Cache = Some(InMemoryRenderCache.create ())
                    Settings = Some cacheableByDefault
            }

            let served = serve d signedIn "members"
            Expect.equal served.Status 200 "the member is served"
            expectPrincipalBound served "coalesced miss"
        }

        test "a refusal is private and varies on the credentials too" {
            let counter = RenderCounter()
            let d = deployment counter [ mkPage "members" PageAudience.Authenticated [] ]
            let served = serve d anon "members"
            Expect.equal served.Status 401 "anonymous is refused"
            expectPrincipalBound served "refusal"
        }

        test "a public page keeps its shared-cache policy and gains no Vary" {
            let counter = RenderCounter()

            let d = {
                deployment counter [ mkPage "home" PageAudience.Public [ "cache", "60" ] ] with
                    Cache = Some(InMemoryRenderCache.create ())
                    Settings = Some cacheable
            }

            let served = serve d anon "home"
            Expect.equal served.Status 200 "served"
            Expect.stringStarts served.CacheControl "public, max-age=60" "a public page stays CDN-cacheable"
            Expect.equal served.Vary "" "a public page does not vary on credentials"
        }
    ]

// ─── Cold miss: the gate runs before the render and the store ────────

let private coldMissTests =
    testList "a refused cold miss renders nothing and stores nothing" [
        test "a refused caller under a cacheable default leaves the cache empty and the layout unrun" {
            let counter = RenderCounter()
            let cache = InMemoryRenderCache.create ()

            let d = {
                deployment counter [ mkPage "editors" (PageAudience.ScopeGated [ "editor" ]) [] ] with
                    Cache = Some cache
                    Settings = Some cacheableByDefault
            }

            let served = serve d signedIn "editors"
            Expect.equal served.Status 403 "the non-editor is refused"
            Expect.equal counter.Count 0 "nothing was rendered for a refused caller"

            let stored =
                cache.TryGet(RenderKey.forKey "editors" "user-u1" "") |> Async.RunSynchronously

            Expect.isNone stored "a refused cold miss does not warm the scope's entry"
        }

        test "an admitted caller who shares a refused caller's single flight is still served" {
            let counter = RenderCounter()

            let d = {
                deployment counter [ mkPage "editors" (PageAudience.ScopeGated [ "editor" ]) [] ] with
                    Cache = Some(InMemoryRenderCache.create ())
                    Settings = Some cacheableByDefault
                    Coalescer = Some(StickyCoalescer() :> IRenderCoalescer)
            }

            let refused = serve d signedIn "editors"
            Expect.equal refused.Status 403 "the first caller is refused"

            let admitted = serve d editor "editors"
            Expect.equal admitted.Status 200 "the editor renders for itself"
            Expect.stringContains admitted.Body "Title-editors" "the editor sees the page"
            expectPrincipalBound admitted "admitted after a refused flight"
        }

        test "under the no-cache default a refused caller stores nothing either" {
            let counter = RenderCounter()
            let cache = InMemoryRenderCache.create ()

            let d = {
                deployment counter [ mkPage "editors" (PageAudience.ScopeGated [ "editor" ]) [ "cache", "60" ] ] with
                    Cache = Some cache
                    Settings = Some cacheable
            }

            let served = serve d signedIn "editors"
            Expect.equal served.Status 403 "refused"
            Expect.equal counter.Count 0 "not rendered"

            let stored =
                cache.TryGet(RenderKey.forKey "editors" "user-u1" "") |> Async.RunSynchronously

            Expect.isNone stored "nothing stored"
        }
    ]

// ─── Cache partitions ────────────────────────────────────────────────

let private partitionTests =
    testList "a render is cached only in its own principal's partition" [
        test "a publication reader's render never lands in the shared public partition" {
            let counter = RenderCounter()
            let cache = InMemoryRenderCache.create ()

            let d = {
                deployment counter [ mkPage "report" publicationAudience [] ] with
                    Cache = Some cache
                    Settings = Some cacheableByDefault
            }

            let served = serve d publicationReader "report"
            Expect.equal served.Status 200 "the reader is served its publication"

            let shared =
                cache.TryGet(RenderKey.forKey "report" "public" "") |> Async.RunSynchronously

            Expect.isNone shared "the reader's render is not in the anonymous partition"
        }

        test "an anonymous visitor never receives a publication reader's render" {
            let counter = RenderCounter()

            let d = {
                deployment counter [ mkPage "report" publicationAudience [] ] with
                    Cache = Some(InMemoryRenderCache.create ())
                    Settings = Some cacheableByDefault
            }

            Expect.equal (serve d publicationReader "report").Status 200 "the reader is served"
            let anonymous = serve d anon "report"
            Expect.equal anonymous.Status 401 "anonymous is refused"
            Expect.isFalse (anonymous.Body.Contains "Title-report") "no reader render reaches the anonymous visitor"
        }
    ]

// ─── A cached page's notes read in the request's locale ──────────────

/// The request-scoped services a page's own content read is composed over,
/// and the renders it has made.
type private NotedSite = {
    Accessor: IHttpContextAccessor
    Root: IServiceProvider
    Renders: int ref
}

let private notedSite () : NotedSite =
    let accessor = HttpContextAccessor() :> IHttpContextAccessor
    let services = ServiceCollection()
    services.AddSingleton<IHttpContextAccessor>(accessor) |> ignore

    {
        Accessor = accessor
        Root = services.BuildServiceProvider()
        Renders = ref 0
    }

/// A page that words its note as a published narrative does, in the
/// language of the render (`RenderLanguage.acceptLanguageIn`) over the
/// deployment's wording, numbered by render. `hold` runs before the wording
/// is read, so a test can keep a render waiting until its request has ended.
let private notedApi (site: NotedSite) (audience: PageAudience) (hold: int -> Async<unit>) : IPublicContentApi =
    { new IPublicContentApi with
        member _.GetPage _ = async { return None }
        member _.ListPages _ = async { return [] }

        member this.ListPagesPublic(now, prefix) =
            PublicContentApi.defaultListPagesPublic this now prefix

        member _.GetCollection _ = async { return [] }

        member _.GetPageInContext(slug, reader) = async {
            let render = Threading.Interlocked.Increment(&site.Renders.contents)
            do! hold render

            let wording =
                NarrativeNoteWording.forReader site.Root reader (RenderLanguage.acceptLanguageIn site.Root)

            let note = NarrativeNoteWording.text wording "sdk.narrative.withheld.heading" []

            return
                Some {
                    mkPage slug audience [ "cache", "60" ] with
                        Title = $"{note} #{render}"
                }
        }
    }

let private noHold (_: int) = async.Return()

/// A render cache observed from outside: every key and document stored, and
/// optionally every entry read as expired, or nothing ever read.
type private ObservedCache(inner: IRenderCache, expired: bool, forgetful: bool) =
    let stored = ConcurrentQueue<RenderKey * string>()

    /// Each distinct key stored, in the order first stored.
    member _.Keys = stored |> Seq.map fst |> Seq.distinct |> List.ofSeq

    /// Every document stored, in order.
    member _.Documents = stored |> Seq.map snd |> List.ofSeq

    interface IRenderCache with
        member _.TryGet key = async {
            if forgetful then
                return None
            else
                let! entry = inner.TryGet key

                return
                    entry
                    |> Option.map (fun e ->
                        if expired then
                            {
                                e with
                                    ExpiresAt = DateTimeOffset.MinValue
                            }
                        else
                            e)
        }

        member _.Set key page policy =
            stored.Enqueue(key, page.Html)
            inner.Set key page policy

        member _.Invalidate key = inner.Invalidate key

    interface IRenderCacheInvalidation with
        member _.PurgeSlug slug =
            (inner :?> IRenderCacheInvalidation).PurgeSlug slug

let private observed () =
    ObservedCache(InMemoryRenderCache.create (), false, false)

let private teamReader (userId: string) = {
    AccessContexts.teamMember userId "t1" with
        TokenRoles = [ "reader" ]
}

let private amira = teamReader "amira"
let private bruno = teamReader "bruno"

/// The partition both team readers cache under.
let private teamPartition =
    (AccessContext.configScope amira |> Option.get).Container

let private English = "Withheld values"
let private French = "Valeurs retenues"

let private notedDeployment (site: NotedSite) (hold: int -> Async<unit>) (cache: ObservedCache) = {
    deployment (RenderCounter()) [] with
        Api = notedApi site publicationAudience hold
        Cache = Some(cache :> IRenderCache)
        Settings = Some cacheable
}

let private noteLocaleTests =
    testList "a cached page's notes read in the locale of the request served" [
        test "two readers of one partition in two locales each read the notes in their own" {
            let site = notedSite ()
            let cache = observed ()
            let d = notedDeployment site noHold cache

            let serveIn header reader =
                serveWith (Some site.Accessor) (Some header) d reader "report"

            let english = serveIn "en-GB" amira
            let french = serveIn "fr-FR,fr;q=0.9" bruno
            let englishAgain = serveIn "en" bruno
            let frenchAgain = serveIn "fr" amira

            Expect.equal [ english.Status; french.Status ] [ 200; 200 ] "both readers are served"
            Expect.stringContains english.Body $"{English} #1" "the first reader renders in English"
            Expect.stringContains french.Body $"{French} #2" "the second renders for itself, in French"
            Expect.stringContains englishAgain.Body $"{English} #1" "an English reader is served the English render"
            Expect.stringContains frenchAgain.Body $"{French} #2" "a French reader is served the French render"
            Expect.equal site.Renders.Value 2 "one render per locale, each then served from the cache"
        }

        test "two misses in two locales do not share a flight" {
            let site = notedSite ()

            let d = {
                notedDeployment site noHold (ObservedCache(InMemoryRenderCache.create (), false, true)) with
                    Settings = Some cacheableByDefault
                    Coalescer = Some(StickyCoalescer() :> IRenderCoalescer)
            }

            let serveIn header =
                serveWith (Some site.Accessor) (Some header) d amira "report"

            let english = serveIn "en"
            let french = serveIn "fr"
            let englishAgain = serveIn "en-US"

            Expect.stringContains english.Body $"{English} #1" "the English miss renders"
            Expect.stringContains french.Body $"{French} #2" "the French miss is a flight of its own"
            Expect.stringContains englishAgain.Body $"{English} #1" "an English miss shares the English flight"
        }

        test "a stale refresh renders in the locale of the entry it refreshes" {
            let site = notedSite ()
            let release = TaskCompletionSource<unit>()

            let hold render =
                if render = 2 then
                    Async.AwaitTask release.Task
                else
                    async.Return()

            let cache = ObservedCache(InMemoryRenderCache.create (), true, false)
            let d = notedDeployment site hold cache

            let serveIn header =
                serveWith (Some site.Accessor) (Some header) d bruno "report"

            Expect.stringContains (serveIn "fr").Body $"{French} #1" "the cold miss renders in French"
            Expect.stringContains (serveIn "fr").Body $"{French} #1" "the stale render is served"

            // The request has ended and its context is gone; only now may the
            // refresh it started read its language.
            release.SetResult()

            let refreshed =
                Seq.initInfinite (fun _ ->
                    Threading.Thread.Sleep 20
                    cache.Documents |> List.tryFind (fun html -> html.Contains "#2"))
                |> Seq.take 500
                |> Seq.tryPick id

            match refreshed with
            | Some html -> Expect.stringContains html $"{French} #2" "the refresh renders in the entry's locale"
            | None -> failtest "the refresh never stored its render"
        }

        test "a locale the deployment does not word adds no entry" {
            let site = notedSite ()
            let cache = observed ()
            let d = notedDeployment site noHold cache

            let serveIn header =
                serveWith (Some site.Accessor) (Some header) d amira "report"

            let madeUp = serveIn "xx-YY"
            let english = serveIn "en"

            Expect.stringContains madeUp.Body $"{English} #1" "an unworded locale reads the default locale's notes"
            Expect.stringContains english.Body $"{English} #1" "and shares its entry"
            Expect.equal cache.Keys [ RenderKey.forKey "report" teamPartition "" ] "one entry, the default's"
        }

        test "a request in the default locale keeps today's key" {
            let site = notedSite ()
            let cache = observed ()
            let d = notedDeployment site noHold cache

            for header in [ None; Some "en-GB"; Some "en" ] do
                serveWith (Some site.Accessor) header d amira "report" |> ignore

            Expect.equal cache.Keys [ RenderKey.forKey "report" teamPartition "" ] "the partition's key, byte for byte"
            Expect.equal site.Renders.Value 1 "every default-locale request reads the one entry"
        }

        test "a purge of the slug purges every locale" {
            let site = notedSite ()
            let cache = observed ()
            let d = notedDeployment site noHold cache

            let serveIn header =
                serveWith (Some site.Accessor) (Some header) d amira "report"

            serveIn "en" |> ignore
            serveIn "fr" |> ignore
            Expect.equal (List.length cache.Keys) 2 "each locale holds its own entry"

            (cache :> IRenderCacheInvalidation).PurgeSlug "report" |> Async.RunSynchronously

            for key in cache.Keys do
                let held = (cache :> IRenderCache).TryGet key |> Async.RunSynchronously
                Expect.isNone held $"{key.ContentVersion} purged"

            Expect.stringContains (serveIn "en").Body $"{English} #3" "English renders again"
            Expect.stringContains (serveIn "fr").Body $"{French} #4" "French renders again"
        }

        test "a page that words no notes is one entry for every locale" {
            let counter = RenderCounter()
            let site = notedSite ()
            let cache = observed ()

            let d = {
                deployment counter [ mkPage "about" PageAudience.Public [ "cache", "60" ] ] with
                    Cache = Some(cache :> IRenderCache)
                    Settings = Some cacheable
            }

            for header in [ "en"; "fr"; "de" ] do
                for reader in [ anon; amira ] do
                    Expect.equal (serveWith (Some site.Accessor) (Some header) d reader "about").Status 200 "served"

            Expect.equal counter.Count 2 "one render per partition, whatever the locale"

            Expect.equal
                cache.Keys
                [
                    RenderKey.forKey "about" "public" ""
                    RenderKey.forKey "about" teamPartition ""
                ]
                "the shared partition and the team's, unvaried"
        }
    ]

// ─── The in-memory render cache is bounded ───────────────────────────

let private storeEntry (cache: IRenderCache) (slug: string) =
    let page = RenderedPage.forStore $"<html>{slug}</html>" DateTimeOffset.UtcNow
    cache.Set (RenderKey.forKey slug "public" "") page (CachePolicy.Cache(600, false))

let private isCached (cache: IRenderCache) (slug: string) =
    cache.TryGet(RenderKey.forKey slug "public" "")
    |> Async.RunSynchronously
    |> Option.isSome

let private boundTests =
    testList "the in-memory render cache is bounded" [
        test "the default cache does not grow past its capacity" {
            let cache = InMemoryRenderCache.create ()

            for i in 0 .. InMemoryRenderCache.DefaultCapacity do
                storeEntry cache $"page-{i}" |> Async.RunSynchronously

            Expect.isFalse (isCached cache "page-0") "the least recently used entry was evicted"
            Expect.isTrue (isCached cache $"page-{InMemoryRenderCache.DefaultCapacity}") "the newest entry is held"
        }

        test "a read refreshes an entry, so the least recently USED entry goes first" {
            let cache = InMemoryRenderCache.createBounded 2
            storeEntry cache "a" |> Async.RunSynchronously
            storeEntry cache "b" |> Async.RunSynchronously
            Expect.isTrue (isCached cache "a") "a read touches a"
            storeEntry cache "c" |> Async.RunSynchronously
            Expect.isTrue (isCached cache "a") "a was read since b was stored, so it stays"
            Expect.isFalse (isCached cache "b") "b is the least recently used, so it goes"
            Expect.isTrue (isCached cache "c") "c was just stored"
        }

        test "a capacity below one is refused" {
            Expect.throwsT<ArgumentOutOfRangeException>
                (fun () -> InMemoryRenderCache.createBounded 0 |> ignore)
                "a cache that can hold nothing is a misconfiguration"
        }

        test "concurrent writers and readers never hold more than the capacity" {
            for _round in 1..10 do
                let capacity = 64
                let cache = InMemoryRenderCache.createBounded capacity

                Parallel.For(
                    0,
                    2000,
                    fun i ->
                        storeEntry cache $"k-{i % 300}" |> Async.RunSynchronously
                        isCached cache $"k-{(i * 7) % 300}" |> ignore
                )
                |> ignore

                let held =
                    [ 0..299 ] |> List.filter (fun i -> isCached cache $"k-{i}") |> List.length

                Expect.isLessThanOrEqual held capacity "never more entries than the capacity"
                Expect.isGreaterThan held 0 "the cache still holds entries"
        }

        test "a purged slug is gone and frees its slots" {
            let cache = InMemoryRenderCache.createBounded 2
            storeEntry cache "a" |> Async.RunSynchronously
            storeEntry cache "b" |> Async.RunSynchronously

            (cache :?> IRenderCacheInvalidation).PurgeSlug "a" |> Async.RunSynchronously

            storeEntry cache "c" |> Async.RunSynchronously
            Expect.isFalse (isCached cache "a") "purged"
            Expect.isTrue (isCached cache "b") "b kept: the purge freed the slot c took"
            Expect.isTrue (isCached cache "c") "c held"
        }
    ]

// ─── JSON-LD cannot close its script element ─────────────────────────

let private headWith (payloads: string list) : PageHeadMetadata = {
    Title = None
    Description = None
    Canonical = None
    OgImage = None
    Meta = []
    JsonLd = payloads
}

let private scriptBodies (html: string) : string list =
    let opening = "<script type=\"application/ld+json\">"

    html.Split(opening, StringSplitOptions.None)
    |> Array.skip 1
    |> Array.map (fun chunk -> chunk.Substring(0, chunk.IndexOf("</script>", StringComparison.OrdinalIgnoreCase)))
    |> Array.toList

let private countOf (needle: string) (haystack: string) =
    (haystack.Length - haystack.Replace(needle, "").Length) / needle.Length

let private jsonLdTests =
    testList "a JSON-LD payload cannot break out of its script element" [
        test "a payload carrying </script><script> stays inside the one element" {
            let payload = """{"@type":"Article","name":"</script><script>alert(1)</script>"}"""
            let html = PageHeadInjection.tagsHtml (headWith [ payload ])
            Expect.isFalse (html.Contains "<script>alert") "no second script element opens"
            Expect.equal (countOf "</script>" html) 1 "the only close tag is the element's own"
        }

        test "an escaped payload still parses to the same JSON" {
            let name = "</SCRIPT><!-- <b>x</b>"
            let payload = JsonSerializer.Serialize(dict [ "@type", "Article"; "name", name ])
            let html = PageHeadInjection.tagsHtml (headWith [ payload ])

            match scriptBodies html with
            | [ body ] ->
                Expect.isFalse (body.Contains "<") "no raw '<' survives inside the element"
                use doc = JsonDocument.Parse body
                Expect.equal (doc.RootElement.GetProperty("name").GetString()) name "the value round-trips"
            | other -> failtestf "expected one JSON-LD element, got %A" other
        }

        test "the injected document carries the escaped element" {
            let payload = """{"name":"</script><img src=x onerror=alert(1)>"}"""

            let page =
                mkPage
                    "p"
                    PageAudience.Public
                    (PageHeadMetadata.toFrontmatter (headWith [ payload ]) Map.empty |> Map.toList)

            let html =
                PageHeadInjection.injectFromPage page "<html><head></head><body></body></html>"

            Expect.isFalse (html.Contains "<img") "no element escapes the JSON-LD block"
        }
    ]

// ─── Preview links: who mints, and what a link reads ─────────────────

let private previewScope = "team-x"

let private mkShareTokenStore () : IShareTokenStore =
    let blob = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
    let secrets = Fakes.TestSecretStore() :> ToolUp.Platform.Secrets.ISecretStore
    BlobShareTokenStore(blob, secrets, (NoOpAuditLog()), Logger.silent) :> IShareTokenStore

let private issueFor (store: IShareTokenStore) (scopeId: string) (slug: string) : string =
    match
        ContentPreview.issuePreviewToken store scopeId slug "editor-1" (TimeSpan.FromHours 1.0)
        |> Async.RunSynchronously
    with
    | Ok path -> Uri.UnescapeDataString(path.Substring(path.IndexOf("token=") + "token=".Length))
    | Error e -> failwithf "issue failed: %A" e

/// Drive the `/preview` route once against `api`, returning the status (None
/// when the route declined) and the body.
let private preview (store: IShareTokenStore) (api: IPublicContentApi) (token: string) : int option * string =
    let services = ServiceCollection()
    services.AddSingleton<IShareTokenStore>(store) |> ignore
    let ctx = DefaultHttpContext()
    ctx.RequestServices <- services.BuildServiceProvider()
    ctx.Request.Path <- PathString "/preview"
    ctx.Request.QueryString <- QueryString("?token=" + Uri.EscapeDataString token)
    ctx.Response.Body <- new MemoryStream()
    let finalFunc: HttpFunc = fun c -> Task.FromResult(Some c)

    let outcome =
        (ContentPreview.previewHandler api (layoutsCounting (RenderCounter())) finalFunc ctx).GetAwaiter().GetResult()

    ctx.Response.Body.Seek(0L, SeekOrigin.Begin) |> ignore
    let body = (new StreamReader(ctx.Response.Body)).ReadToEnd()

    match outcome with
    | Some _ -> Some ctx.Response.StatusCode, body
    | None -> None, body

let private draft (slug: string) (audience: PageAudience) = {
    mkPage slug audience [] with
        Status = PublishStatus.Draft
}

/// A content API whose page exists only in `scopeId`'s own overlay, read
/// through the request-time tier — the shape a tenant's scoped draft has.
let private scopedApi (scopeId: string) (page: PublicPage) : IPublicContentApi =
    { new IPublicContentApi with
        member _.GetPage _ = async { return None }
        member _.ListPages _ = async { return [] }

        member this.ListPagesPublic(now, prefix) =
            PublicContentApi.defaultListPagesPublic this now prefix

        member _.GetCollection _ = async { return [] }

        member _.GetPageInContext(slug, ctx) = async {
            match AccessContext.configScope ctx with
            | Some scope when scope.ScopeId = scopeId && slug = Slug.value page.Slug -> return Some page
            | _ -> return None
        }
    }

let private previewTests =
    testList "a preview link is minted by a role holder and reads under its scope and the page's audience" [
        test "an authenticated caller in a deployment with no RBAC configured may not mint" {
            let unconfigured = AccessContexts.forSubject (TeamMember("editor-1", previewScope))

            Expect.isFalse
                (ContentPreview.canMintPreviewLink unconfigured)
                "minting a link that bypasses the visibility filter needs the role, stated"
        }

        test "an identity-provider role of the mint guard's name may mint" {
            let viaDirectory = {
                AccessContexts.forSubject (TeamMember("editor-1", previewScope)) with
                    ModulePermissions = ModulePermissions.none
                    TokenRoles = [ ContentPreview.mintGuard ]
            }

            Expect.isTrue (ContentPreview.canMintPreviewLink viaDirectory) "the asserted role holds the guard"
        }

        test "a platform admin may mint, a publication reader may not" {
            let admin = {
                AccessContexts.forSubject (AuthenticatedUser "admin-1") with
                    ModulePermissions = ModulePermissions.none
                    PlatformRole = Some PlatformRole.PlatformAdmin
            }

            Expect.isTrue (ContentPreview.canMintPreviewLink admin) "platform admin"

            Expect.isFalse
                (ContentPreview.canMintPreviewLink {
                    publicationReader with
                        TokenRoles = [ ContentPreview.mintGuard ]
                })
                "a publication reader is never an author"
        }

        test "a link to a role-restricted draft does not render it" {
            let store = mkShareTokenStore ()
            let page = draft "plans" (PageAudience.ScopeGated [ "editor" ])
            let token = issueFor store previewScope "plans"
            let status, body = preview store (mkApi [ page ]) token
            Expect.equal status (Some 403) "the link conveys its scope, not a role"
            Expect.isFalse (body.Contains "Title-plans") "the draft is not rendered"
        }

        test "a link to another client's draft does not render it" {
            let store = mkShareTokenStore ()
            let page = draft "client" (PageAudience.ClientGated "rival")
            let token = issueFor store previewScope "client"
            let status, body = preview store (mkApi [ page ]) token
            Expect.equal status (Some 403) "a team-x link cannot read a rival's client page"
            Expect.isFalse (body.Contains "Title-client") "not rendered"
        }

        test "a link attributed to another client's name does not read that client's draft" {
            let store = mkShareTokenStore ()
            let page = draft "client" (PageAudience.ClientGated "rival")

            let issued =
                store.Issue {
                    ScopeId = previewScope
                    ResourceKind = ContentPreview.resourceKind
                    ResourceId = "client"
                    AttributedHandle = Some "rival"
                    IssuedBy = "editor-1"
                    ExpiresAt = Some(DateTimeOffset.UtcNow.AddHours 1.0)
                    UseLimit = Some None
                    RateLimit = None
                }
                |> Async.RunSynchronously

            match issued with
            | Error e -> failtestf "issue failed: %A" e
            | Ok token ->
                let status, body = preview store (mkApi [ page ]) token.Token
                Expect.equal status (Some 403) "the handle a minter chose is not a client relationship"
                Expect.isFalse (body.Contains "Title-client") "not rendered"
        }

        test "a link to its own scope's client draft renders it" {
            let store = mkShareTokenStore ()
            let page = draft "client" (PageAudience.ClientGated previewScope)
            let token = issueFor store previewScope "client"
            let status, body = preview store (mkApi [ page ]) token
            Expect.equal status (Some 200) "the scope's own client page previews"
            Expect.stringContains body "Title-client" "rendered"
        }

        test "a link reads the page in the claim's scope" {
            let store = mkShareTokenStore ()
            let page = draft "scoped" PageAudience.Public
            let api = scopedApi previewScope page

            let status, body = preview store api (issueFor store previewScope "scoped")
            Expect.equal status (Some 200) "the claim's own scope holds the page"
            Expect.stringContains body "Title-scoped" "rendered from the claim's scope"

            let otherStatus, otherBody = preview store api (issueFor store "team-y" "scoped")
            Expect.equal otherStatus None "a link minted in another scope finds no page there"
            Expect.isFalse (otherBody.Contains "Title-scoped") "nothing rendered across scopes"
        }

        test "a public draft still previews, uncached and unindexed" {
            let store = mkShareTokenStore ()
            let page = draft "launch-plan" PageAudience.Public

            let status, body =
                preview store (mkApi [ page ]) (issueFor store previewScope "launch-plan")

            Expect.equal status (Some 200) "served"
            Expect.stringContains body "Title-launch-plan" "the draft renders"
        }
    ]

[<Tests>]
let tests =
    testList "PublicRendering isolation" [
        headerTests
        coldMissTests
        partitionTests
        noteLocaleTests
        boundTests
        jsonLdTests
        previewTests
    ]