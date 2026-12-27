# Bitemporal KB narrative versioning, `AsOf` historical retrieval, and superseded-citation restatement notices

Knowledge Base narrative ingestion now appends immutable bitemporal versions (`Version = prev + 1`) instead of overwriting `Version = 1`, supports historical transaction-time (`AsOf`) and valid-time (`ValidFrom` / `ValidTo`) retrieval across both JSON-blob and PostgreSQL backends, and retains narrative passages whose cited `Fact`, `Calc`, `Forecast`, `View`, table-run watermark, or `Knowledge` references were superseded — annotating them with disclosure-gated `RestatementNotice` banners on `ModelInput.Chunk` without mutating the original narrative prose.

## What is new (additive)

- **Bitemporal narrative windows & transitive staleness (`ToolUp.Platform.Core`)**
  - `NarrativeFacts` adds `BitemporalVersionWindow`, `NarrativeTemporal` (`withValidPeriod`, `tryValidPeriod`, `stampVersionMetadata`, `tryReadChunkVersion`, `metadataAdmits`), `RestatementNotice` (`FactSuperseded`, `FactRestatementWithheld`, `ViewMoved`, `KnowledgeSuperseded` with lossless metadata codec and `[Restatement notice: ...]` prompt formatting), `BitemporalFactNode`, `BitemporalMovedSource`, `CitationStalenessSnapshot`, and pure cycle-guarded `CitationStaleness` evaluation over all seven `CitationRef` kinds (`Fact`, `Calc`, `Forecast`, `ModelledFact`, `View`, `Knowledge`, `Session`) plus chart `Component` `factRefs`.
- **Append-only narrative versions (`ToolUp.KnowledgeBase.Server`, `ToolUp.KnowledgeStores.Postgres`)**
  - Re-ingesting a narrative with `Overwrite = true` increments `Version = prev + 1`, stamps `AsOf = GeneratedAt` and optional `ValidFrom` / `ValidTo`, marks the prior version `SupersededAt = Some effectiveAsOf`, archives per-version Markdown under `knowledge/{docId}/versions/{version}/{fileName}`, and indexes version-isolated chunks (`{docId}:v:{version}:chunk:{i}`).
  - `KnowledgeCatalogTemporal` (`TemporalDocumentVersion`, `listTemporalVersions`, `tryResolveVersion`) exposes bitemporal version history over both `BlobKnowledgeCatalogStore` (`knowledge/{docId}/versions-temporal.json`) and `PostgresKnowledgeCatalogStore` (`toolup_kb_document_version`) without adding abstract members to `IKnowledgeCatalogStore`.
- **`AsOf` / valid-time retrieval & SQL pushdown (`ToolUp.Platform.Server.Infra`, `ToolUp.RAG.Server`, `ToolUp.KnowledgeStores.Postgres`)**
  - `RetrievalTemporalBounds` and `RetrievalTemporal` (`withAsOf`, `withValidPeriod`, `withBounds`, `ofRequest`, `withFilterBounds`, `ofFilter`) attach optional `AsOf` and valid-time bounds without widening `RetrievalRequest` or `RetrievalFilter`; `RAGPromptBuilder.PromptTemporal.bind` attaches bounds to a chat turn's `PromptContext`.
  - Default queries (`AsOf = None`) serve only active unsuperseded head chunks; historical queries (`AsOf = Some t`) serve the version active at `t` (`as_of_ticks <= @as_of AND (superseded_at_ticks IS NULL OR superseded_at_ticks > @as_of)`), pushed down into SQL via `IBitemporalFilteredRetrievalStore` / `PostgresKnowledgeChunkStore.AttachVersionTable` (`HybridSearchTemporal`) and enforced pre-normalisation in `RetrievalPipeline`.
- **Disclosure-gated restatement notices (`ToolUp.Platform.Server`, `ToolUp.Facts.Server`, `ToolUp.AI.Core`, `ToolUp.RAG.Server`)**
  - `NarrativeSupersession.IBitemporalCitationInspector` (implemented by `FactNarrativeGroundingGate`) and `PostgresKnowledgeChunkStore.CitationAdmission.admitWithRestatements` (`ResolveFactLineageSnapshot`) keep passages whose cited Facts were disclosable when cited and later superseded: a Fact superseded *after* query `AsOf` is not flagged stale at `AsOf`; a superseding head Fact admitted by the caller's `IFactDisclosureGate` emits `FactSuperseded(oldId, headId, Some currentRendering)`; a withheld superseding head emits count-only `FactRestatementWithheld` without leaking the restricted figure or head `FactId`.
  - `RetrievalRestatements.ofMatch` and `ModelInput.chunkRestatements` (`disclosePassageWithRestatements`) surface structured notices while leaving `VectorMatch`, `AdmittedPassage`, `ModelInput.Chunk.Text`, and `ModelInput` record shapes unchanged.

## Querying historical `AsOf` state and reading restatements

```fsharp
open System
open ToolUp.AI
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Narrative

let historicalRequest =
    baseRetrievalRequest
    |> RetrievalTemporal.withAsOf (DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero))

// Inspect structured restatement notices on retrieved matches or admitted ModelInput chunks:
let matchNotices: NarrativeFacts.RestatementNotice list =
    RetrievalRestatements.ofMatch retrievedMatch

let chunkNotices: NarrativeFacts.RestatementNotice list =
    ModelInput.chunkRestatements admittedChunk
```

Existing callers omitting `RetrievalTemporal` / `PromptTemporal` continue serving current-head narrative chunks with no source changes.
