# Phase 1377 — a composition declares its knowledge collections

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A deployment can declare what its knowledge base answers from. A knowledge collection is a named
body of documents, either files shipped beside the application and pinned by content hash or the users' own uploads,
and the audience that may retrieve from it. `ToolUp.KnowledgeBase.Server.AICompose.withCollections` composes them, and
forge's composition profile moves to `server-app-host` 7.9 with the `knowledgeCollection` node kind (§P3.21) and three
rules (§P4.93–§P4.95).

**What breaks.** Nothing. Every addition is new surface:

- `ToolUp.KnowledgeBase.Server`: `KnowledgeCollections` (`KnowledgeCollection`, `KnowledgeCollectionSource`,
  `KnowledgeCollectionFile`, `KnowledgeCollectionAudience`, `KnowledgeCollectionSet`, `VerifiedCollectionFile`,
  `CollectionIngestOutcome`, `KnowledgeCollectionRefusedException`, and the `KnowledgeCollection` module: `verify`,
  `ingest`, `admission`, `admits`, `admitsUploads`, `problems`, `tagOf`), and `AICompose.withCollections`.
- `ToolUp.RAG.Server`: `RetrievalAdmission` (`IRetrievalAdmission`, `admitting`). When a deployment registers an
  `IRetrievalAdmission`, the RAG composition wraps the pipeline it builds with it; with none registered the pipeline is
  the one it always built.

A deployment that never calls `withCollections`, or calls it with an empty list, registers nothing and retrieves
exactly as before. A composition at profile 7.8 encodes byte for byte as before and keeps its verdict at 7.9.

## Adopting

1. Ship each declared file beside the application (copied to the output directory) and record its hash, the
   `sha256:` form of the SHA-256 of its raw bytes:

   ```powershell
   "sha256:" + (Get-FileHash knowledge/trading.md -Algorithm SHA256).Hash.ToLower()
   ```

2. Declare the collections on the composition root, alongside `AICompose.register` and the RAG composition:

   ```fsharp skip=fragment
   ServerApp.empty
   |> ToolUp.KnowledgeBase.Server.AICompose.register
   |> ToolUp.KnowledgeBase.Server.AICompose.withCollections [ policies; teamDocuments ]
   |> RAGCompose.withRAG ragOptions
   ```

   `withCollections` sets the collections; a later call replaces them.

3. **Decide the uploads.** Once any collection is declared, the users' own documents are retrieved only by a caller an
   upload collection admits. A deployment whose users upload to the knowledge base and should keep reading their uploads
   declares one upload collection (`KnowledgeCollectionSource.Uploads`), typically with the `Authenticated` audience.
   At most one is declared: the upload path writes each caller's documents to one place.

4. **Expect a refusal to stop the start.** A file that is absent, a hash that does not match, a file the deployment's
   upload policy refuses, or a declaration no host could honour (a malformed id, a second upload container, a scope
   audience naming no role) raises `KnowledgeCollectionRefusedException`, naming the collection, the path and, for a
   mismatch, both hashes. Replacing a file is a new file and a new hash in the declaration, never a code change.

## What retrieval reads

A declared file's chunks reach a caller its collection's audience admits; the users' own documents reach a caller an
upload collection admits; other content in the deployment-wide container reaches nobody. Facts keep their disclosure
policies, and the platform knowledge base stays governed by its own runtime switch. A deployment that substitutes its
own pipeline (`RagOptions.withRetrievalPipeline`) is admitted the same way through the RAG runtime; the container's
`IRetrievalPipeline` registration of a substituted pipeline stays the instance the deployment supplied.

Further reading: [`docs/platform/knowledge-portal.md`](../platform/knowledge-portal.md#declared-knowledge-collections) and
[`docs/platform/composition-profile.md`](../platform/composition-profile.md).
