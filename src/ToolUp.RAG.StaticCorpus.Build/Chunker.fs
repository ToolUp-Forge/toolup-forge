// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.RAG.StaticCorpus

open System
open System.Text
open System.Text.RegularExpressions
open ToolUp.RAG.Chunking

// ─── Markdown-aware chunker (build-time) ─────────────────────────
//
// Delegates Markdown structure parsing (H1–H3 heading hierarchy, fenced code
// blocks, and pipe tables) to the shared AST parser in `ToolUp.RAG.Chunking`.
// Each emitted chunk carries its full ancestor heading chain (`HeadingPath`,
// e.g. `["# Title"; "## Section"; "### Sub"]`). Sections exceeding
// `MaxChunkChars` split on structural block boundaries, keeping code fences
// intact and splitting oversized pipe tables on row boundaries with repeated
// column headers.

/// A chunk of source text with its heading context, produced by the
/// chunker. The embedding is added later by the packer (which calls the
/// configured `IEmbeddingProvider`), so this carries no vector — it is the
/// text-only precursor to a `DocChunk`.
type RawChunk = {
    Id: string
    Source: string
    HeadingPath: string list
    Body: string
    /// Producer-stamped extras. Always carries `"anchor"` (the deepest
    /// heading's slug, for a `source#anchor` jump-link) and `"ordinal"`.
    Metadata: Map<string, string>
}

module Chunker =

    /// Default per-chunk character budget. A section body longer than this
    /// is split on structural block / table-row boundaries (never mid-code-fence).
    [<Literal>]
    let DefaultMaxChunkChars = 1500

    /// GitHub-style heading slug: lowercase, alphanumerics kept, spaces /
    /// underscores / hyphens collapsed to a single `-`, other punctuation
    /// dropped. Used both for the `#anchor` jump-link and the chunk id.
    let slug (text: string) : string =
        let sb = StringBuilder()

        for ch in text.ToLowerInvariant() do
            if Char.IsLetterOrDigit ch then
                sb.Append ch |> ignore
            elif ch = ' ' || ch = '-' || ch = '_' then
                sb.Append '-' |> ignore

        Regex.Replace(sb.ToString(), "-+", "-").Trim('-')

    let private expandOversizeTables (maxChunkChars: int) (markdown: string) (blocks: AstBlock list) : string list =
        let budget = max 4 maxChunkChars

        let tableConfig: ChunkingConfig = {
            MaxTokens = max 1 (budget / 4)
            OverlapTokens = 0
            MinTokens = 1
            Counter = defaultTokenCounter
        }

        blocks
        |> List.collect (fun b ->
            match b.Kind with
            | AstBlockKind.Table when b.Text.Length > maxChunkChars ->
                splitAstBlock tableConfig (Some markdown) b |> List.map fst
            | _ -> [ b.Text ])

    let private groupBlocks (maxChunkChars: int) (blocks: string list) : string list =
        let results = ResizeArray<string>()
        let current = ResizeArray<string>()
        let mutable currentLen = 0

        let flush () =
            if current.Count > 0 then
                results.Add(String.Join("\n\n", current))
                current.Clear()
                currentLen <- 0

        for b in blocks do
            let addedLen = b.Length + (if current.Count > 0 then 2 else 0)

            if current.Count > 0 && currentLen + addedLen > maxChunkChars then
                flush ()

            current.Add b
            currentLen <- currentLen + b.Length + (if current.Count > 1 then 2 else 0)

        flush ()
        List.ofSeq results

    /// Chunk a Markdown document over the shared `ToolUp.RAG.Chunking` AST parser.
    /// `source` is the logical source name; `maxChunkChars` is the per-chunk
    /// character budget; `markdown` is the raw document text.
    let chunk (source: string) (maxChunkChars: int) (markdown: string) : RawChunk list =
        let sections = parseMarkdownAst 3 markdown
        let results = ResizeArray<RawChunk>()
        let mutable ordinal = 0

        for section in sections do
            let anchor =
                match List.tryLast section.HeadingPath with
                | Some cleanTitle -> slug cleanTitle
                | None -> "_preamble"

            let expandedBlocks = expandOversizeTables maxChunkChars markdown section.Blocks
            let subBodies = groupBlocks maxChunkChars expandedBlocks

            for body in subBodies do
                let id = sprintf "%s:%s:%d" source anchor ordinal

                results.Add {
                    Id = id
                    Source = source
                    HeadingPath = section.RawHeadingPath
                    Body = body
                    Metadata = Map.ofList [ "anchor", anchor; "ordinal", string ordinal ]
                }

                ordinal <- ordinal + 1

        List.ofSeq results