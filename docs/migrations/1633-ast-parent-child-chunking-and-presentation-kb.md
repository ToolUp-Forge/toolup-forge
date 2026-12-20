# Structure-aware AST parent-child chunking and `PresentationKnowledge` visual block indexing

Markdown, `NarrativeDocument`, and structured `OpenXml` (`.docx`) extraction now share a unified structure-aware AST chunker that emits non-searchable parent section containers alongside searchable child leaf spans, paired with Small-to-Big parent-section retrieval expansion across both PostgreSQL and in-memory retrieval backends, and a Fable-clean `PresentationKnowledge` projection for indexing rendered visual fact blocks.

## What is new (additive)

- **`ChunkStructure` (`ToolUp.RAG.Core`)**
  - Canonical chunk metadata keys and codecs (`_parentOrdinal`, `_isSearchable`, `_headingPath`, `_childSpans`, `_parentChunkId`, `_matchedChildIds`, `_presentationRequest`, `_presentationKind`) plus `stampParentContainer` and `stampChildLeaf`.
- **Unified AST parent-child chunker (`ToolUp.RAG.Server`, `ToolUp.RAG.StaticCorpus.Build`, `ToolUp.KnowledgeBase.Server`)**
  - `Chunking` adds `AstBlockKind`, `AstBlock`, `AstSection`, `ChunkRole`, `StructuredChunkPiece`, `parseMarkdownAst`, `splitAstBlock`, `chunkAstSections`, and `chunkMarkdownAst`. Every child `SourceSpan` preserves `0 <= StartOffset < EndOffset <= source.Length` and `source.Substring(StartOffset, EndOffset - StartOffset) = Span.Text`. Existing `Chunking.splitByTokensWithSpans` callers remain source-compatible.
  - Markdown tables and fenced code blocks stay intact up to `MaxTokens`; oversized tables split only on row boundaries with the Markdown header and alignment row repeated on each split child.
  - `ToolUp.RAG.StaticCorpus.Build.Chunker` delegates to the shared AST parser and row-boundary table splitter while keeping `RawChunk` unchanged.
  - `KnowledgeBase.ServerExtractors` emits hierarchical parent containers and child leaf spans for `.md`/`.markdown` and `DocxExtractionMode.Structured` (`DocxExtractionMode.Flat` and all other format extractors remain unchanged). `KnowledgeBase.ServerApiNarrative.buildNarrativeChunks` walks `NarrativeDocument` sections, subheadings, cards, accordions, tabs, tables, and code blocks with exact `SourceSpan` slices into the stored `.narrative.md` document and seven-kind `CitationRef` metadata.
- **Small-to-Big parent-section expansion (`ToolUp.KnowledgeStores.Postgres`, `ToolUp.RAG.Server`)**
  - Non-searchable parent containers (`_isSearchable = "false"`) are stored with `is_searchable = FALSE` and `embedding = NULL` without consuming embedding provider calls or embedding token quota.
  - `PostgresKnowledgeChunkStore` joins the parent row (`parent_ordinal`) after `LIMIT @top_k` and deduplicates sibling child hits sharing a parent section while returning the expanded parent text, `heading_path` breadcrumbs, and all matched child `SourceSpan` coordinates (`_childSpans`).
  - `RetrievalPipeline` performs the same Small-to-Big parent expansion and sibling deduplication for in-memory backends by default, configurable via `pipeline.WithParentSectionExpansion(false)` (`ExpandParentSections`).
- **`PresentationKnowledge` (`ToolUp.Facts.Presentation`)**
  - Fable-compatible `PresentationKnowledge.toKnowledgeSection` (and `block.ToKnowledgeSection(...)`) projects any `PresentationBlock<'Msg>` (`Chart`, `Table`, `StatCard`, `Callout`) into a `PresentationKnowledgeSection` carrying its seven-kind `CitationRef` provenance (`Fact`, `Calc`, `Forecast`, `ModelledFact`, `View`, `Knowledge`, `Session`), gap/withheld notes, and lossless JSON `PresentationRequest` metadata recoverable via `PresentationKnowledge.tryReplayRequest`.

## Indexing a visual presentation block and configuring expansion

```fsharp
open ToolUp.Facts.Presentation
open ToolUp.KnowledgeBase

// Project a rendered visual block into a NarrativeSection + replay metadata
let kbSection =
    PresentationKnowledge.toKnowledgeSection "Quarterly Revenue Overview" revenueChartBlock

let doc =
    PresentationKnowledge.toNarrativeDocument
        "Q4 Performance Dashboard"
        (Some "Visual block knowledge snapshot")
        [ kbSection ]

// Small-to-Big parent-section expansion is enabled by default on RetrievalPipeline;
// opt out when exact leaf-only chunks are desired:
let leafOnlyPipeline = retrievalPipeline.WithParentSectionExpansion(false)
```

Existing flat `TextChunk` callers (`_parentOrdinal` unset, `_isSearchable` unset) index and retrieve identically without migration.
