module ToolUp.RAG.CachingEmbeddingProvider

open System.Security.Cryptography
open System.Text
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IEmbeddingCache
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra

/// SHA256 the input text and return a lowercase hex digest. Used as the
/// `TextHash` portion of `EmbeddingCacheKey` so the cache never retains
/// raw user-supplied text.
let private sha256Hex (text: string) =
    use sha = SHA256.Create()
    let bytes = sha.ComputeHash(Encoding.UTF8.GetBytes text)
    let sb = StringBuilder(bytes.Length * 2)

    for b in bytes do
        sb.AppendFormat("{0:x2}", b) |> ignore

    sb.ToString()

/// Optional batch capability for an `IEmbeddingCache` (for example a
/// network-backed cache such as `PostgresEmbeddingCache`) so
/// `CachingEmbeddingProvider.GenerateEmbeddings` resolves all chunk hashes
/// in one round-trip and persists all misses in one batch.
type IEmbeddingCacheBatch =
    /// Look up `keys` in one round-trip and return a map of cache hits.
    abstract TryGetBatch: keys: EmbeddingCacheKey array -> Async<Map<EmbeddingCacheKey, float32 array>>
    /// Persist `entries` in one batch.
    abstract SetBatch: entries: (EmbeddingCacheKey * float32 array) array -> Async<unit>

/// Decorator that wraps an existing `IEmbeddingProvider` with an
/// `IEmbeddingCache` lookup. On `GenerateEmbedding`:
///
/// 1. Compute the cache key from the wrapped provider's identity
///    (`ProviderId` / `ModelId` / `Dimensions`) and a SHA256 of the text.
/// 2. Probe the cache. On hit, return the cached vector immediately.
/// 3. On miss, delegate to the underlying provider, store the result, and
///    return it.
///
/// The decorator preserves the wrapped provider's identity surface
/// (`ProviderId` / `ModelId` / `Dimensions`) verbatim — downstream code
/// (`RetrievalPipeline`, `ReembeddingService`) should be unable to tell the
/// difference between a cached and an uncached call site.
type CachingEmbeddingProvider(inner: IEmbeddingProvider, cache: IEmbeddingCache) =

    let version = {
        ProviderId = inner.ProviderId
        ModelId = inner.ModelId
        Dimensions = inner.Dimensions
    }

    // Single-key provider calls in flight, for coalescing.
    // An entry lives exactly as long as its call: the call removes it on
    // completion, success or failure, so the map never outgrows the
    // concurrency of the moment.
    //
    // Keyed by the call's override too, so a query embed under
    // its single-attempt override coalesces with other query embeds and
    // never waits on an ingestion call that is working through the
    // provider's own retries.
    let inFlight =
        System.Collections.Concurrent.ConcurrentDictionary<
            struct (EmbeddingCacheKey * EmbedCallOverride option),
            Lazy<System.Threading.Tasks.Task<Choice<float32 array, exn>>>
         >()

    /// One cached, coalesced single-text embed. `callOverride` is passed
    /// to the inner provider when it accepts one.
    let embedOne (callOverride: EmbedCallOverride option) (text: string) = async {
        let key = {
            Version = version
            TextHash = sha256Hex text
        }

        match! cache.TryGet key with
        | Some hit -> return hit
        | None ->
            // Coalesce concurrent misses for one key onto a
            // single provider call. The first miss registers the call;
            // every miss that arrives while it is in flight awaits the
            // same task. The call re-probes the cache before reaching the
            // provider, so a miss that raced the previous call's
            // completion (it probed before `Set`, registered after the
            // entry was removed) is served from the cache rather than
            // paying for a second call.
            let flightKey = struct (key, callOverride)

            let call =
                inFlight.GetOrAdd(
                    flightKey,
                    fun _ ->
                        lazy
                            (Async.StartAsTask(
                                async {
                                    try
                                        try
                                            match! cache.TryGet key with
                                            | Some hit -> return Choice1Of2 hit
                                            | None ->
                                                let! embedding =
                                                    match callOverride with
                                                    | Some o -> EmbedCallOverride.generate inner o text
                                                    | None -> inner.GenerateEmbedding text

                                                do! cache.Set key embedding
                                                return Choice1Of2 embedding
                                        with ex ->
                                            return Choice2Of2 ex
                                    finally
                                        inFlight.TryRemove flightKey |> ignore
                                }
                            ))
                )

            match! Async.AwaitTask call.Value with
            | Choice1Of2 embedding -> return embedding
            | Choice2Of2 ex ->
                // Re-raise the provider's own exception, unwrapped and with
                // its original stack — the ingestion path classifies
                // failures by exception type.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw()
                return Unchecked.defaultof<_>
    }

    interface IEmbeddingProvider with
        member _.Dimensions = inner.Dimensions
        member _.ProviderId = inner.ProviderId
        member _.ModelId = inner.ModelId

        member _.GenerateEmbedding(text: string) = embedOne None text

        // Cache-aware batch path: probe every key, then issue one batched
        // call to the inner provider for the misses only — preserving the
        // round-trip-amortisation savings the inner provider's batch path
        // exists to deliver. Stitching back into input order ensures the
        // caller never has to know which entries were cache hits.
        member _.GenerateEmbeddings(texts: string seq) = async {
            let arr = texts |> Seq.toArray

            if arr.Length = 0 then
                return Array.empty
            else
                let keys =
                    arr
                    |> Array.map (fun text -> {
                        Version = version
                        TextHash = sha256Hex text
                    })

                let results = Array.zeroCreate<float32 array> arr.Length
                let misses = ResizeArray<int>()

                match cache with
                | :? IEmbeddingCacheBatch as batchCache ->
                    let! hits = batchCache.TryGetBatch keys

                    for i in 0 .. arr.Length - 1 do
                        match Map.tryFind keys[i] hits with
                        | Some hit -> results[i] <- hit
                        | None -> misses.Add i
                | _ ->
                    // Sequential probes — in-process caches avoid Async.Parallel overhead.
                    for i in 0 .. arr.Length - 1 do
                        match! cache.TryGet keys[i] with
                        | Some hit -> results[i] <- hit
                        | None -> misses.Add i

                if misses.Count > 0 then
                    let missTexts = misses |> Seq.map (fun i -> arr[i]) |> Seq.toArray
                    let! freshResults = inner.GenerateEmbeddings missTexts

                    // The stitch below trusts the IEmbeddingProvider batch
                    // contract (output[i] embeds input[i], same length).
                    // Verify the length half explicitly: a short response
                    // would otherwise surface as an IndexOutOfRange in the
                    // loop below — far from the misbehaving provider — and
                    // a long one would silently mis-stitch nothing today
                    // but is equally a contract breach worth naming.
                    if freshResults.Length <> misses.Count then
                        failwith (
                            sprintf
                                "Embedding provider '%s/%s' returned %d embeddings for %d inputs from GenerateEmbeddings — refusing to stitch the batch into the cache. The provider has broken the positional batch contract (output[i] embeds input[i]); accepting it would cache wrong embeddings under the inputs' hashes."
                                inner.ProviderId
                                inner.ModelId
                                freshResults.Length
                                misses.Count
                        )

                    match cache with
                    | :? IEmbeddingCacheBatch as batchCache ->
                        let toStore = Array.zeroCreate<EmbeddingCacheKey * float32 array> misses.Count

                        for j in 0 .. misses.Count - 1 do
                            let idx = misses[j]
                            let embedding = freshResults[j]
                            results[idx] <- embedding
                            toStore[j] <- (keys[idx], embedding)

                        do! batchCache.SetBatch toStore
                    | _ ->
                        for j in 0 .. misses.Count - 1 do
                            let idx = misses[j]
                            let embedding = freshResults[j]
                            results[idx] <- embedding
                            do! cache.Set keys[idx] embedding

                return results
        }

    // Forwards the per-call override, so the query path's
    // single-attempt request reaches the provider through the cache. F#
    // implements interfaces statically, so this answers the probe even
    // over a provider without the capability; `EmbedCallOverride.generate`
    // then takes the inner provider's plain call, which is harmless — a
    // provider with no override has no internal retry to suppress.
    interface IEmbeddingProviderCallOverride with
        member _.GenerateEmbeddingWith(callOverride: EmbedCallOverride, text: string) =
            embedOne (Some callOverride) text

/// The caching decorator over a SCOPE-KEYED provider.
///
/// `CachingEmbeddingProvider` above is opaque: wrapping a scope-keyed
/// family in it would hide the `IScopedEmbeddingProviderFactory`
/// capability from every downstream probe, and the pipeline would fall
/// back to one global query vector against per-scope vocabularies —
/// silently the worst of both designs. This subtype forwards the
/// capability, handing back a caching decorator over the *scope's*
/// embedder so a per-scope embed is cached exactly like an unscoped one.
///
/// **Why a separate type rather than a second interface on the one
/// above.** F# implements interfaces statically, so a single type
/// carrying `IScopedEmbeddingProviderFactory` would answer the probe
/// `true` even when wrapping `text-embedding-3-small` — and the pipeline
/// would then spend one embed per authorised scope against a metered API
/// for N identical vectors. `create` picks the shape from the inner
/// provider, so a stateless embedder's wrapper cannot answer the probe at
/// all.
///
/// The per-scope wrappers are memoised so a repeated `For` returns the
/// same instance (the capability contract), and each keys the shared
/// cache under its own scope-distinct `ModelId`.
type ScopedCachingEmbeddingProvider(inner: IEmbeddingProvider, cache: IEmbeddingCache) =

    let unscoped = CachingEmbeddingProvider(inner, cache) :> IEmbeddingProvider

    let scoped =
        System.Collections.Concurrent.ConcurrentDictionary<VectorScope, IEmbeddingProvider>()

    interface IEmbeddingProvider with
        member _.Dimensions = unscoped.Dimensions
        member _.ProviderId = unscoped.ProviderId
        member _.ModelId = unscoped.ModelId
        member _.GenerateEmbedding text = unscoped.GenerateEmbedding text
        member _.GenerateEmbeddings texts = unscoped.GenerateEmbeddings texts

    // Forwarded like the unscoped decorator's.
    interface IEmbeddingProviderCallOverride with
        member _.GenerateEmbeddingWith(callOverride, text) =
            EmbedCallOverride.generate unscoped callOverride text

    interface IScopedEmbeddingProviderFactory with
        member _.For(scope: VectorScope) =
            scoped.GetOrAdd(
                scope,
                fun s -> CachingEmbeddingProvider(ScopedEmbedding.forScope inner s, cache) :> IEmbeddingProvider
            )

        member _.ResetScope(scope: VectorScope) = async {
            // Drop the memoised wrapper first so a subsequent `For` cannot
            // hand back a decorator over the state that is about to be
            // discarded, then reset the underlying scope. The cache itself
            // is not swept: entries are keyed by the scope's `ModelId` and
            // the scope's post-reset vocabulary is a different embedding
            // function, so stale entries are unreachable rather than wrong.
            scoped.TryRemove scope |> ignore
            do! ScopedEmbedding.resetScope inner scope
        }

/// Wrap `inner` with `cache`. If you want a no-cache deployment, pass the
/// inner provider directly to `composeWithRAG` without going through this
/// decorator — there is no "no-op cache" type, missing the cache means
/// missing the wrapper.
///
/// A scope-keyed `inner` gets the capability-forwarding
/// wrapper; everything else gets the standard wrapper, which
/// cannot answer the scope probe (GP 11).
let create (inner: IEmbeddingProvider) (cache: IEmbeddingCache) : IEmbeddingProvider =
    if ScopedEmbedding.isScopeKeyed inner then
        ScopedCachingEmbeddingProvider(inner, cache) :> IEmbeddingProvider
    else
        CachingEmbeddingProvider(inner, cache) :> IEmbeddingProvider