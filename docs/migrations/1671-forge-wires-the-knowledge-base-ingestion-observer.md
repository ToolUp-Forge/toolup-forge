# Migration — Phase 1671: the knowledge base brings its ingestion observer

> **Valid as of SDK 0.57.0 (next release).** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** no public member is added, removed or changed. A deployment that composes the knowledge base with RAG
now has its ingestion observed without passing an observer.

## What changes

`ToolUp.KnowledgeBase.Server.AICompose.register` registers the knowledge base's `IIngestionStatusObserver` in the
container, and `RAGCompose.withRAG` calls every `IIngestionStatusObserver` the container holds, beside the ones in
`RagOptions.IngestionObservers`. The observer runs over the services the deployment composed:

- the blob storage the container resolves, which is the encrypted one under `ServerApp.withEncryptedBlobStorage`;
- the registered `IKnowledgeCatalogStore`, or the blob-backed catalog over that storage;
- the notification channel, so a finished ingestion is announced to the user who uploaded the document.

## What you do

Nothing is required. A root that builds the observer by hand may drop the call:

```fsharp skip=fragment
// Before
let observer = KnowledgeBase.Server.makeIngestionStatusObserver storage None logger

app
|> ToolUp.KnowledgeBase.Server.AICompose.register
|> RAGCompose.withRAG (ragOptions |> RagOptions.withIngestionObserver observer)

// After
app
|> ToolUp.KnowledgeBase.Server.AICompose.register
|> RAGCompose.withRAG ragOptions
```

## What you may notice

- **A root that calls `register` and passes the observer by hand gets one observer: the registered one.** The
  passed one is not called, and an information log line says so. If you built yours over another channel,
  announcements now go to the deployment's channel. If you built it over another store, that store is no longer
  updated; wrap the observer in an `IIngestionStatusObserver` of your own to have it called as well.
- **A root that passes an observer of its own which calls the knowledge base's** keeps it. The registered observer is
  called first and makes the announcement, so the inner one may be dropped.
- **A root that calls `register` and passed no observer** now sees its documents reach `Complete` or `Failed`, and
  their uploaders are notified. Before, they stayed at `Embedding`. A declared collection file whose chunks fail to
  embed is now recorded as `Failed`, so the next start ingests it again.
- **An observer of your own that was already registered in the container** was never called, and now is.
- **A root that does not call `register`**, and one whose knowledge base is external, is unchanged: pass the
  observer to `RagOptions.withIngestionObserver` as before, or register it in the container.
