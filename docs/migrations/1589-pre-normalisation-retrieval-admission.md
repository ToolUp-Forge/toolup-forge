# Retrieval admission runs before the pool is ranked

**Stability:** additive. No member was removed or changed in shape. One
behaviour changes for deployments that register an `IRetrievalAdmission`
(declared knowledge collections register one): what a caller is not
admitted to no longer takes its result slots or moves its scores.

## What changed

### Admission inside `RetrievalPipeline`

`RetrievalPipeline` gains a constructor overload whose third argument is
`admission: RetrievalAdmission.IRetrievalAdmission option`. The existing
constructor is unchanged and means `None`. The RAG composition passes the
registered admission to forge's own pipeline and no longer wraps that
pipeline with `RetrievalAdmission.admitting`.

Inside the pipeline, each candidate leg (dense, and keyword when one is
composed) keeps only eligible candidates before fusion, normalisation, the
reranker, the boosts, MMR, Adaptive-K and `TopK`. A candidate is eligible
when:

- it is inside the request's slice: an authorised scope, the metadata
  filter (strict equality) and the origin filter;
- every citation in its `_factRefs` has an affirmative disclosure verdict;
- the admission admits it.

Each leg is asked for the pool size. A leg that returns a full page with
fewer eligible candidates is asked again for twice as many, until it holds
enough or the scope runs out. Two things follow:

- **No starvation.** A caller excluded from higher-ranked chunks still
  receives up to `TopK` matches it may read. Before this change the pool was
  ranked and truncated to `TopK`, and the admission then removed matches. Ten
  restricted chunks above five readable ones returned nothing.
- **Noninterference.** Adding, removing or rescoring a chunk the caller
  may not read leaves the ids, the order and the scores of what it does read
  unchanged. Before, the fused pool was min-max normalised with restricted
  chunks still in it, so one restricted chunk moved every admitted score and
  could push an admitted match below `MinScore`.

Resolved facts pass through the same admission before any stage reads them,
as they did through the old wrapper.

### `IFilteredRetrievalStore` and `RetrievalFilter` (`ToolUp.Platform.Server.Infra`)

`ToolUp.Platform.Infra.IVectorStore` adds three things:

- `RetrievalFilter`, with members `SearchScopes`, `RequiredMetadata` and
  `AllowedOrigins`.
- `RetrievalFilter.ofScopes` and `RetrievalFilter.admits`. `admits` is the
  reference semantics.
- `FilteredQuery` (`Dense` | `Keyword`) and the optional
  `IFilteredRetrievalStore.SearchFiltered`.

A vector store or keyword index that can evaluate the filter where it ranks
can implement the interface beside `IVectorStore` or `ISparseIndex`. A
relational store would do this in its `WHERE` clause, ahead of the
nearest-neighbour or full-text top-k. The pipeline probes the store with
`Dense` queries and the keyword index with `Keyword` queries. An
implementation returns the top `topK` of the slice, or `None` for a query
kind it does not serve, in which case the pipeline searches unfiltered.
Whatever comes back is judged again, so a store that under-filters cannot
widen what a caller reads.

### `RetrievalAdmission`

- `IRetrievalAdmission.Admit` must judge each match on its own. The pipeline
  asks in batches, as its rounds reach candidates, so a verdict must not
  depend on which other matches share the batch. The shipped
  knowledge-collection admission already judges per match.
- `RetrievalAdmission.admitting` is unchanged. The composition still uses
  it, at the container boundary, for a pipeline supplied via
  `RagOptions.withRetrievalPipeline`. Disposal ownership of such a pipeline
  is unchanged.

## What to do

- **Nothing**, if you compose forge's default pipeline. Your admission now
  runs inside it.
- **Constructing `RetrievalPipeline` yourself and wrapping it with
  `admitting`:** pass the admission as the third constructor argument
  (`RetrievalPipeline(store, embedder, Some admission, ...)`) instead.
  Wrapping
  still filters correctly, but it keeps the starvation and score effects
  described above.
- **A substituted `IRetrievalPipeline`:** it stays wrapped at the boundary.
  What it ranked before the admission removed anything is its own. To give
  its callers the same guarantees, apply the admission before ranking inside
  it.
- **A custom store over a large shared scope:** implement
  `IFilteredRetrievalStore`. Without it, a caller admitted to little of a
  large scope makes the pipeline read further down the ranking before it
  holds a full pool.

## Not covered

- `RetrievalFilter` does not carry admitted-collection predicates or
  transaction-time and valid-time bounds. No admission in the tree can
  describe itself as a predicate a store could evaluate, and no chunk or
  request carries a temporal bound to push. Until then, admission is applied
  by the pipeline on every backend.
- A keyword index's corpus statistics (IDF, average length) still count
  every chunk in the scope. The pipeline reads only ranks from the keyword
  leg, so no keyword score reaches a caller. But two readable chunks of
  different lengths can swap order when unreadable chunks change the average
  length. A store that ranks inside the filtered slice through
  `IFilteredRetrievalStore` removes this.
