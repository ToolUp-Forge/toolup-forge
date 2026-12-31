// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.PublicRendering

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Threading.Tasks
open System.Text.Json
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra

// ─── Render-cache implementations ────────────────────────────────────
//
// Two shipped impls of `IRenderCache` (+ `IRenderCacheInvalidation`):
//
//   - `InMemoryRenderCache` — a bounded, least-recently-used cache for
//     single-instance deployments. The default when a deployment calls
//     `withRenderCache` without supplying its own impl.
//   - `BlobRenderCache` — an `IBlobStorage`-backed cache for multi-
//     instance deployments where every replica must see the same cached
//     render (and a publish on one replica must invalidate the others).
//
// Both are stateless between calls beyond the shared store (rule 4):
// every operation carries its full `RenderKey`. `InMemoryRenderCache`'s
// store is process-local (acceptable for the single-instance contract it
// declares); `BlobRenderCache` holds no in-memory continuity at all.

/// Freshness helper shared by both impls: decide whether a stored entry
/// is returnable for `now`. A fresh entry (`now < ExpiresAt`) is always
/// returnable; an expired entry is returnable only when it permits
/// stale-while-revalidate. An expired, non-SWR entry is *not* returnable
/// and the caller drops it.
module internal RenderCacheEntry =
    /// How many entries an `InMemoryRenderCache` holds when no capacity is
    /// given.
    [<Literal>]
    let DefaultInMemoryCapacity = 1_000

    let isReturnable (now: DateTimeOffset) (entry: RenderedPage) : bool =
        now < entry.ExpiresAt || entry.StaleWhileRevalidate

    /// Apply a `Cache` policy to a to-be-stored page, deriving the
    /// authoritative `ExpiresAt` / `StaleWhileRevalidate`. `NoCache`
    /// yields `None` (nothing to store).
    let forPolicy (policy: CachePolicy) (page: RenderedPage) : RenderedPage option =
        match policy with
        | NoCache -> None
        | Cache(ttlSeconds, swr) ->
            Some {
                page with
                    ExpiresAt = page.RenderedAt.AddSeconds(float ttlSeconds)
                    StaleWhileRevalidate = swr
            }

/// Process-local render cache with a bounded capacity: it holds at most
/// `capacity` entries and, to store one more, evicts the entry read or
/// written least recently. Single-instance only — the store is
/// process-local, so a multi-replica deployment would cache (and
/// invalidate) per-replica; use `BlobRenderCache` when replicas must share
/// a cache. A read reorders the recency list, so reads and writes take the
/// same lock.
type InMemoryRenderCache(capacity: int) =
    do
        if capacity < 1 then
            raise (
                ArgumentOutOfRangeException(
                    nameof capacity,
                    capacity,
                    "An in-memory render cache must be able to hold at least one entry."
                )
            )

    let gate = obj ()

    // Most recently used at the front; `index` finds a key's node in O(1).
    let recency = LinkedList<KeyValuePair<RenderKey, RenderedPage>>()

    let index =
        Dictionary<RenderKey, LinkedListNode<KeyValuePair<RenderKey, RenderedPage>>>()

    let remove (node: LinkedListNode<KeyValuePair<RenderKey, RenderedPage>>) =
        recency.Remove node
        index.Remove node.Value.Key |> ignore

    let store (key: RenderKey) (page: RenderedPage) =
        match index.TryGetValue key with
        | true, existing -> remove existing
        | _ -> ()

        index[key] <- recency.AddFirst(KeyValuePair(key, page))

        while index.Count > capacity do
            remove recency.Last

    /// A cache holding at most `InMemoryRenderCache.DefaultCapacity` entries.
    new() = InMemoryRenderCache(RenderCacheEntry.DefaultInMemoryCapacity)

    /// The most entries this cache holds at once.
    member _.Capacity = capacity

    interface IRenderCache with
        member _.TryGet(key: RenderKey) : Async<RenderedPage option> = async {
            return
                lock gate (fun () ->
                    match index.TryGetValue key with
                    | true, node when RenderCacheEntry.isReturnable DateTimeOffset.UtcNow node.Value.Value ->
                        recency.Remove node
                        recency.AddFirst node
                        Some node.Value.Value
                    | true, node ->
                        // Hard-expired with no stale-while-revalidate — drop it
                        // and report a miss so the caller re-renders.
                        remove node
                        None
                    | _ -> None)
        }

        member _.Set (key: RenderKey) (page: RenderedPage) (policy: CachePolicy) : Async<unit> = async {
            match RenderCacheEntry.forPolicy policy page with
            | Some stored -> lock gate (fun () -> store key stored)
            | None -> () // NoCache — never store
        }

        member _.Invalidate(key: RenderKey) : Async<unit> = async {
            lock gate (fun () ->
                match index.TryGetValue key with
                | true, node -> remove node
                | _ -> ())
        }

    interface IRenderCacheInvalidation with
        member _.PurgeSlug(slug: string) : Async<unit> = async {
            lock gate (fun () ->
                index.Values
                |> Seq.filter (fun node -> node.Value.Key.Slug = slug)
                |> Seq.toList
                |> List.iter remove)
        }

module InMemoryRenderCache =
    /// The capacity `create ()` gives: enough for a single-instance site's
    /// working set of pages across its scopes, small enough that a crawl of
    /// distinct slugs or scopes cannot grow the process without bound.
    [<Literal>]
    let DefaultCapacity = RenderCacheEntry.DefaultInMemoryCapacity

    /// Construct the default single-instance render cache, holding at most
    /// `DefaultCapacity` entries.
    let create () : IRenderCache = InMemoryRenderCache() :> IRenderCache

    /// Construct a single-instance render cache holding at most `capacity`
    /// entries (at least one), evicting the least recently used.
    let createBounded (capacity: int) : IRenderCache =
        InMemoryRenderCache(capacity) :> IRenderCache

/// `IBlobStorage`-backed render cache for multi-instance deployments.
/// Every replica reads/writes the same blob container, so a render
/// stored by one replica is served by all, and a `PurgeSlug` on one
/// replica is visible to the rest.
///
/// **Blob layout.** One blob per cache entry, named
/// `{escapedSlug}/{escapedScope}/{escapedVersion}.json` inside `container`
/// (default `"rendercache"`). Slug-first naming makes `PurgeSlug` a
/// single prefix `List` over `{escapedSlug}/`, sweeping every scope and
/// version of one slug. Each segment is `Uri.EscapeDataString`-encoded so
/// a slug's own `/` separators don't collide with the layout separators.
///
/// **Scope isolation (GP 4).** Isolation is by key, not by container: a
/// request derives its `ScopeId` from its resolved `AccessContext`, so
/// the blob name it reads/writes is structurally bound to its own scope.
/// Team A's request computes `ScopeId = "team-A"` and can only ever
/// address `…/team-A/…` blobs — it cannot name team B's blob.
type BlobRenderCache(blobStorage: IBlobStorage, container: string) =

    static let jsonOptions = PlatformJson.options

    let escape (s: string) = Uri.EscapeDataString s

    let blobName (key: RenderKey) : string =
        let version =
            if String.IsNullOrEmpty key.ContentVersion then
                "_"
            else
                key.ContentVersion

        $"{escape key.Slug}/{escape key.ScopeId}/{escape version}.json"

    let slugPrefix (slug: string) : string = $"{escape slug}/"

    interface IRenderCache with
        member _.TryGet(key: RenderKey) : Async<RenderedPage option> = async {
            let! result = blobStorage.Download(container, blobName key)

            match result with
            | Error _ -> return None // miss (not-found or backend error → treat as miss)
            | Ok bytes ->
                let entry =
                    JsonSerializer.Deserialize<RenderedPage>(ReadOnlySpan(bytes), jsonOptions)

                if RenderCacheEntry.isReturnable DateTimeOffset.UtcNow entry then
                    return Some entry
                else
                    // Hard-expired, no stale-while-revalidate — delete and
                    // report a miss.
                    let! _ = blobStorage.Delete(container, blobName key) // best-effort-write: hard-expired entry reads as a miss either way; the next TryGet re-evaluates expiry and re-deletes it
                    return None
        }

        member _.Set (key: RenderKey) (page: RenderedPage) (policy: CachePolicy) : Async<unit> = async {
            match RenderCacheEntry.forPolicy policy page with
            | None -> () // NoCache — never store
            | Some stored ->
                let bytes = JsonSerializer.SerializeToUtf8Bytes(stored, jsonOptions)
                let! _ = blobStorage.Upload(container, blobName key, bytes) // best-effort-write: a cache fill; a miss re-renders the page
                return ()
        }

        // An explicit invalidation the caller is told happened.
        // `Delete` answers Ok on a missing blob, so an Error is a REFUSAL:
        // the entry is still there and is served until its TTL. No failure
        // channel, so it raises.
        member _.Invalidate(key: RenderKey) : Async<unit> = async {
            match! blobStorage.Delete(container, blobName key) with
            | Ok() -> return ()
            | Error storageError ->
                return
                    failwithf
                        "render cache entry %s/%s could not be invalidated: %s"
                        container
                        (blobName key)
                        storageError
        }

    interface IRenderCacheInvalidation with
        // Every entry is attempted, so one refusal does not keep
        // the rest of the slug cached; the refusals are then raised together,
        // naming each kept entry. A re-run purges what is left.
        member _.PurgeSlug(slug: string) : Async<unit> = async {
            let! names = blobStorage.List(container, slugPrefix slug)
            let refusals = ResizeArray<string>()

            for name in names do
                match! blobStorage.Delete(container, name) with
                | Ok() -> ()
                | Error storageError -> refusals.Add(sprintf "%s (%s)" name storageError)

            if refusals.Count > 0 then
                return
                    failwithf
                        "render cache purge of slug '%s' in %s left %d entr%s cached: %s"
                        slug
                        container
                        refusals.Count
                        (if refusals.Count = 1 then "y" else "ies")
                        (String.Join("; ", refusals))
        }

module BlobRenderCache =
    [<Literal>]
    let DefaultContainer = "rendercache"

    /// Construct a blob-backed render cache over the supplied
    /// `IBlobStorage`, using the default `"rendercache"` container.
    let create (blobStorage: IBlobStorage) : IRenderCache =
        BlobRenderCache(blobStorage, DefaultContainer) :> IRenderCache

    /// Construct a blob-backed render cache with an explicit container
    /// name (for deployments that partition blob containers per concern).
    let createIn (container: string) (blobStorage: IBlobStorage) : IRenderCache =
        BlobRenderCache(blobStorage, container) :> IRenderCache

// ─── Edge fan-out on render-cache invalidation ───────────────────────
//
// A publish purges the origin's own render cache. With
// a CDN in front, that is now the *inner* half of the job — the edge is
// still handing out the previous render until its TTL expires, and the
// publish that was supposed to make the change live has not.
//
// `EdgeAwareRenderCacheInvalidation` decorates the composed
// `IRenderCacheInvalidation` so a publish purges both. The ORDER is
// load-bearing and is the reason this is a decorator rather than a
// second call at the publish site: the origin cache is purged first,
// then the edge. Purging the edge first would let an edge node re-fetch
// while the origin cache still held the stale render, re-populating the
// edge with exactly the bytes the purge was meant to remove.
//
// The edge half never blocks (GP 7) — see `EdgeCache.purgeDetached`. A
// publish succeeds whether or not the CDN's API is reachable; a failed
// purge is audited and the edge object expires on its own TTL.

/// Default origin-relative paths to purge for a published slug.
module RenderCacheEdgePaths =
    /// `"hello"` → `[ "/hello"; "/hello/" ]`.
    ///
    /// Both variants, because a CDN keys its cache on the request URI as
    /// received: `/hello` and `/hello/` are two objects at the edge even
    /// where the origin routes them to one page. Purging only the form
    /// the SDK happens to spell would leave the other serving stale
    /// bytes, which is the failure this seam exists to prevent — and it
    /// is invisible, because the person checking types one of the two.
    let forSlug (slug: string) : string list =
        let trimmed = slug.Trim().TrimStart('/')

        if String.IsNullOrEmpty trimmed then
            [ "/" ]
        else
            let path = "/" + trimmed.TrimEnd('/')
            [ path; path + "/" ]

/// The origin half of the purge when a deployment composes an edge
/// cache but no render cache — which is an ordinary CDN-fronted shape,
/// not a misconfiguration: the edge IS that deployment's cache. Purging
/// nothing is then the correct origin-side behaviour, and it lets the
/// edge fan-out ride the one publish hook rather than needing a second.
type NoopRenderCacheInvalidation() =

    static let done': Async<unit> = async.Return()

    interface IRenderCacheInvalidation with
        member _.PurgeSlug(_: string) : Async<unit> = done'

/// Purge the origin render cache, then fan the affected edge paths out
/// to the composed `IEdgeCache`. Composed by
/// `PublicRenderingOptions.withEdgeCache`; absent it, the origin
/// invalidator is registered unwrapped and nothing about publishing
/// changes (GP 11).
type EdgeAwareRenderCacheInvalidation
    (
        inner: IRenderCacheInvalidation,
        edgeCache: IEdgeCache,
        /// Origin-relative paths a purged slug maps to. Supplied rather
        /// than hard-coded because a deployment's public URL for a slug
        /// is its own routing decision — a multi-site or prefixed
        /// deployment does not serve `"/" + slug`.
        pathsForSlug: string -> string list,
        logger: ILogger option
    ) =

    /// The decorated origin-cache invalidator, so a caller holding the
    /// decorator can still reach the inner surface.
    member _.Inner = inner

    /// The composed edge cache this decorator fans out to.
    member _.EdgeCache = edgeCache

    interface IRenderCacheInvalidation with
        member _.PurgeSlug(slug: string) : Async<unit> = async {
            // Origin first — see the header note on ordering.
            do! inner.PurgeSlug slug
            EdgeCache.purgePathsDetached logger (Some edgeCache) (pathsForSlug slug)
        }

module EdgeAwareRenderCacheInvalidation =
    /// Wrap an invalidator with edge fan-out over the default slug→path
    /// mapping (`RenderCacheEdgePaths.forSlug`).
    let create
        (logger: ILogger option)
        (edgeCache: IEdgeCache)
        (inner: IRenderCacheInvalidation)
        : IRenderCacheInvalidation =
        EdgeAwareRenderCacheInvalidation(inner, edgeCache, RenderCacheEdgePaths.forSlug, logger)
        :> IRenderCacheInvalidation

    /// Wrap an invalidator with edge fan-out over an explicit slug→path
    /// mapping, for a deployment whose public URLs are not `"/" + slug`.
    let createWith
        (pathsForSlug: string -> string list)
        (logger: ILogger option)
        (edgeCache: IEdgeCache)
        (inner: IRenderCacheInvalidation)
        : IRenderCacheInvalidation =
        EdgeAwareRenderCacheInvalidation(inner, edgeCache, pathsForSlug, logger) :> IRenderCacheInvalidation

// ─── Default request-coalescer (stampede protection) ─────────────────
//
// `InProcessRenderCoalescer` is the default `IRenderCoalescer`: a
// process-local single-flight keyed by `RenderKey` and result type. It collapses a
// cold-key traffic spike within one replica so the expensive
// produce-and-store step runs once per in-flight key instead of once per
// concurrent request. Like `InMemoryRenderCache`, it is single-instance —
// each replica coalesces its own stampede; a multi-replica deployment MAY
// supply a distributed coalescer for cross-replica single-flight (the seam
// allows it, the SDK does not mandate it — GP 12).

/// Process-local single-flight per `RenderKey` and result type. While a
/// render for a key is in flight, all concurrent callers for that key at
/// the same result type share the one computation; once it completes the
/// key is released so a later miss starts a fresh round. A caller at
/// another type has a round of its own.
type InProcessRenderCoalescer() =

    // One in-flight entry per key and result type. The value is a `Lazy` wrapping the
    // shared task so the produce thunk starts *exactly once* even under a
    // `GetOrAdd` factory race: `ConcurrentDictionary` may invoke the
    // factory more than once under contention, but it publishes and returns
    // a single `Lazy`, and only that published `Lazy` is ever forced —
    // the discarded ones never run their thunk. The result is boxed to
    // `obj` so one non-generic map serves every `Coalesce<'T>` call site;
    // `'T` is part of what the entry is filed under, so the `unbox` below
    // only ever meets a value the same `'T` boxed.
    let inFlight = ConcurrentDictionary<struct (RenderKey * Type), Lazy<Task<obj>>>()

    interface IRenderCoalescer with
        member _.Coalesce (key: RenderKey) (produce: unit -> Async<'T>) : Async<'T> =
            let slot = struct (key, typeof<'T>)

            let entry =
                inFlight.GetOrAdd(
                    slot,
                    fun _ ->
                        lazy
                            (Async.StartAsTask(
                                async {
                                    let! result = produce ()
                                    return box result
                                }
                            ))
                )

            async {
                try
                    // Forcing `.Value` starts the shared task once; every
                    // concurrent awaiter of the same `entry` awaits it.
                    let! boxed = Async.AwaitTask entry.Value
                    return unbox<'T> boxed
                finally
                    // Release the key once the shared render is done (the
                    // single-flight is per cold-key *round*, not permanent —
                    // permanent memoisation is the render cache's job, not
                    // the coalescer's). Remove by (key, value) identity so a
                    // newer round's entry, if one already replaced ours, is
                    // left untouched.
                    inFlight.TryRemove(KeyValuePair(slot, entry)) |> ignore
            }

module InProcessRenderCoalescer =
    /// Construct the default process-local render coalescer. One instance
    /// per composed render cache (registered as a DI singleton alongside
    /// it) so its in-flight map is shared across every request on the
    /// replica.
    let create () : IRenderCoalescer =
        InProcessRenderCoalescer() :> IRenderCoalescer