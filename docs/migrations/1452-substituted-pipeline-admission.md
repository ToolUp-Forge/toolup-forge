# Migration: Every retrieval reader goes through collection admission

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

## What changed

When a deployment substitutes its own `IRetrievalPipeline` through `RagOptions.withRetrievalPipeline` and also declares knowledge collections (or registers any `IRetrievalAdmission` in DI), the container's `IRetrievalPipeline` registration now resolves the admitted pipeline built by the RAG runtime rather than the raw supplied instance.

Previously, `RAGCompose` wrapped the substituted pipeline with `RetrievalAdmission.admitting` inside the internal RAG runtime (so the AI prompt builder and ingestion services read the admitted pipeline), while registering the raw substituted instance directly as the DI container's `IRetrievalPipeline`. Any reader resolving `IRetrievalPipeline` from DI — including the public semantic-search handler (`/search`) and grounded narrative knowledge reads (`IGroundedNarrativeToolSource`) — therefore received the unwrapped pipeline and bypassed collection audiences.

## Disposal ownership

The caller that constructs and passes an `IRetrievalPipeline` to `RagOptions.withRetrievalPipeline` **keeps owning its disposal**, whether or not an `IRetrievalAdmission` is registered:

- When an `IRetrievalAdmission` is registered, the DI container holds the non-disposable `RetrievalAdmission.admitting` wrapper.
- When no `IRetrievalAdmission` is registered, the DI container holds a non-disposable forwarding view over the supplied pipeline (`IScoredRetrievalPipeline` is preserved in both cases).
- The DI container never calls `Dispose()` on the caller-supplied pipeline at shutdown; the caller disposes it once on its own lifetime, matching `withVectorStore` and `withSparseIndex`.

## Who is affected

- **Deployments that do not use `RagOptions.withRetrievalPipeline`, or that declare no knowledge collections / `IRetrievalAdmission`:** no behavioural change.
- **Deployments that combine `RagOptions.withRetrievalPipeline` with declared knowledge collections (or a custom `IRetrievalAdmission`):**
  - Public semantic search (`/search`) and grounded narrative knowledge reads now filter results from the substituted pipeline through `IRetrievalAdmission`, so a caller outside a collection's audience no longer receives matches from that collection.
  - Code that relied on `Object.ReferenceEquals` between the instance passed to `withRetrievalPipeline` and `IServiceProvider.GetService<IRetrievalPipeline>()`, or that downcast the resolved `IRetrievalPipeline` to a concrete custom type, now receives the forwarding or admitting wrapper instead. Hold a reference to the concrete instance directly if you need concrete-type access.
- **Public API surface:** unchanged (`none`).
