module ToolUp.RAG.Chunking

open System
open System.Text.RegularExpressions
open ToolUp.Platform.VectorKnowledgeTypes

// ─── Token counting ───────────────────────────────────────────────
//
// Chunkers need a budget to enforce — `MaxTokens`. We don't ship a real
// tokeniser by default to avoid adding `Microsoft.ML.Tokenizers` (or any
// other tokeniser package) as a hard dependency on every RAG deployment.
// The default `HeuristicTokenCounter` uses ≈4 characters per cl100k_base
// token, which is the well-known rule of thumb for English prose. It is
// conservative within ±25% for most input.
//
// Deployments wanting tight context-window utilisation (e.g. packing the
// last few hundred tokens of a 2k-token chunk into a constrained embedder)
// supply their own `ITokenCounter` — typically a thin wrapper over the
// embedder's actual tokeniser — via `ChunkingConfig.Counter`. The interface
// is deliberately minimal so a wrapper is one line.

/// Counts tokens in a string. Implementations are expected to be cheap
/// (called many times per chunk during sentence packing).
type ITokenCounter =
    abstract CountTokens: text: string -> int

/// Default heuristic counter: ≈4 characters per token. Suitable for
/// chunk-budget enforcement on English prose; less accurate on heavily
/// numeric content (each digit is typically its own token in BPE) and
/// CJK text (where the character count is closer to the token count).
/// For workloads dominated by either, supply a real tokeniser via
/// `ChunkingConfig.Counter`.
type HeuristicTokenCounter() =
    interface ITokenCounter with
        member _.CountTokens text =
            if String.IsNullOrEmpty text then
                0
            else
                (text.Length + 3) / 4

let defaultTokenCounter: ITokenCounter = HeuristicTokenCounter() :> ITokenCounter

// ─── Chunking config ──────────────────────────────────────────────

/// Chunker tuning. `MaxTokens` is the hard upper bound on a single chunk's
/// token count — the chunker never emits a chunk larger than this. `MinTokens`
/// is the floor for emitting a chunk at all (smaller fragments are dropped
/// or merged). `OverlapTokens` is the size of the context window carried
/// from the end of one chunk into the start of the next, preserving recall
/// across chunk boundaries — useful for prose where a sentence answering
/// the query may straddle a chunk break.
type ChunkingConfig = {
    /// Hard cap on tokens per chunk. Default 512 — sized to fit comfortably
    /// inside small-context embedders (e.g. `text-embedding-3-small` at
    /// 8k tokens) while leaving room for query / system overhead.
    MaxTokens: int
    /// Tokens of overlap carried between adjacent prose chunks. Default 64
    /// (≈2 sentences). Set to 0 for tabular data where row identity is
    /// what matters and overlap is meaningless.
    OverlapTokens: int
    /// Drop chunks smaller than this. Default 16 — below this, a chunk
    /// rarely carries a complete idea worth retrieving on its own.
    MinTokens: int
    /// Token counter implementation. Defaults to `HeuristicTokenCounter`.
    Counter: ITokenCounter
}

module ChunkingConfig =
    let defaults: ChunkingConfig = {
        MaxTokens = 512
        OverlapTokens = 64
        MinTokens = 16
        Counter = defaultTokenCounter
    }

    /// Tabular variant: zero overlap, smaller floor. Use for spreadsheet
    /// row-group chunking where each chunk's identity is the row range,
    /// not a sliding prose window.
    let tabular: ChunkingConfig = {
        defaults with
            OverlapTokens = 0
            MinTokens = 1
    }

    /// Cross-field validation for a `ChunkingConfig`. Returns the original
    /// config on success or a list of human-readable rule violations.
    /// Caught early, a misconfigured chunker silently produces empty or
    /// pathological chunks (e.g. `MaxTokens = 50, OverlapTokens = 100`
    /// leaves no forward progress per pass). `VectorisationHandler`
    /// authors should call this at handler-construction time and surface
    /// `Error`s as startup faults rather than letting them reach
    /// `splitByTokens`.
    let validate (config: ChunkingConfig) : Result<ChunkingConfig, string list> =
        let errors = ResizeArray<string>()

        if config.MaxTokens < 1 then
            errors.Add(sprintf "MaxTokens must be >= 1 (got %d)." config.MaxTokens)

        if config.MinTokens < 1 then
            errors.Add(sprintf "MinTokens must be >= 1 (got %d)." config.MinTokens)

        if config.OverlapTokens < 0 then
            errors.Add(sprintf "OverlapTokens must be >= 0 (got %d)." config.OverlapTokens)

        if config.MinTokens > config.MaxTokens then
            errors.Add(
                sprintf
                    "MinTokens (%d) must be <= MaxTokens (%d) — otherwise every chunk is rejected by the size floor."
                    config.MinTokens
                    config.MaxTokens
            )

        if config.OverlapTokens >= config.MaxTokens then
            errors.Add(
                sprintf
                    "OverlapTokens (%d) must be < MaxTokens (%d) — otherwise each chunk's overlap consumes the entire next chunk and no forward progress is made."
                    config.OverlapTokens
                    config.MaxTokens
            )

        if errors.Count = 0 then
            Ok config
        else
            Error(List.ofSeq errors)

// ─── Character-offset spans ───────────────────────────
//
// A citation used to be chunk-granular: "this answer came from somewhere
// inside chunk 7 of report.pdf". That is enough to *name* a source and not
// enough to *open it at the spot* — the chunk is hundreds of characters and
// the reader has to re-find the sentence the model actually used.
//
// The chunkers below therefore emit, alongside each chunk's text, the
// `[start, end)` character range of the SOURCE TEXT that chunk was derived
// from. The span is the primitive; carrying it through chunk metadata into
// the citation contract is what lets a preview surface scroll to and
// highlight the exact region.
//
// Two properties are deliberate:
//
//   * **The span slices the source, not the chunk.** A chunk's text is
//     whitespace-normalised (sentences are re-joined with single spaces),
//     so it is not necessarily byte-identical to the source region it came
//     from. The span's `Text` is always the true source slice — that is
//     what a highlight has to line up with.
//   * **A span is optional, and its absence preserves chunk-granular
//     citations exactly.** A producer that does not know its offsets emits
//     `Span = None`, the metadata key is never stamped, and the citation
//     stays chunk-granular. Nothing is guessed to fill the gap.
//
// The `*WithSpans` functions are the implementations; the original
// `splitByTokens` / `chunkSpreadsheet` remain as text-only projections of
// them, so every existing caller is untouched and cannot drift from the
// span-aware path.

/// One emitted chunk plus the source range it was derived from. `Span` is
/// `None` when the producer had no source text to anchor into.
type ChunkPiece = {
    Text: string
    Span: SourceSpan option
}

module ChunkPiece =
    /// Project back to the text-only chunk shape.
    let text (piece: ChunkPiece) : string = piece.Text

/// Tighten a `[s, e)` slice of `text` past leading / trailing whitespace,
/// returning the narrowed bounds — the offset-preserving equivalent of
/// `String.Trim()`. `None` when the slice is out of bounds or entirely whitespace.
let private tightenBounds (text: string) (s: int) (e: int) : (int * int) option =
    if isNull text || s < 0 || e <= s || e > text.Length then
        None
    else
        let mutable a = s
        let mutable b = e

        while a < b && Char.IsWhiteSpace text[a] do
            a <- a + 1

        while b > a && Char.IsWhiteSpace text[b - 1] do
            b <- b - 1

        if a < b then Some(a, b) else None

/// Offset-preserving equivalent of
/// `slice.Split(separators, StringSplitOptions.RemoveEmptyEntries)` over
/// `text[fromIdx .. untilIdx)`. Returns `(token, start, end)` triples whose
/// offsets are absolute in `text`.
let private wordsWithOffsets
    (separators: char array)
    (text: string)
    (fromIdx: int)
    (untilIdx: int)
    : (string * int * int) list =
    if isNull text || fromIdx < 0 || untilIdx <= fromIdx || untilIdx > text.Length then
        []
    else
        let out = ResizeArray<string * int * int>()
        let mutable i = fromIdx

        while i < untilIdx do
            if Array.contains text[i] separators then
                i <- i + 1
            else
                let start = i

                while i < untilIdx && not (Array.contains text[i] separators) do
                    i <- i + 1

                out.Add(text.Substring(start, i - start), start, i)

        List.ofSeq out

// ─── Pure span-slicing and windowing kernel ───────────────────────

module internal ChunkingKernel =
    type PureChunkingConfig = {
        MaxTokens: int
        OverlapTokens: int
        MinTokens: int
    }

    type TextUnit = { Text: string; Start: int; End: int }

    type OverlapSeed = { Units: TextUnit list; Tokens: int }

    let validConfig (cfg: PureChunkingConfig) : bool =
        1 <= cfg.MinTokens
        && cfg.MinTokens <= cfg.MaxTokens
        && 0 <= cfg.OverlapTokens
        && cfg.OverlapTokens < cfg.MaxTokens

    /// Exact `.NET` `System.Char.IsWhiteSpace` predicate across all 65,536
    /// UTF-16 code units (the 25 Unicode whitespace code points in BMP).
    let isWs (c: char) : bool =
        let n = int c

        (n >= 9 && n <= 13)
        || n = 32
        || n = 133
        || n = 160
        || n = 5760
        || (n >= 8192 && n <= 8202)
        || n = 8232
        || n = 8233
        || n = 8239
        || n = 8287
        || n = 12288

    let isNullOrWhiteSpace (text: string) : bool =
        if isNull text then
            true
        else
            let mutable i = 0
            let mutable allWs = true

            while i < text.Length && allWs do
                if not (isWs text[i]) then
                    allWs <- false

                i <- i + 1

            allWs

    let tightenBounds (text: string) (s: int) (e: int) : (int * int) option =
        if isNull text || s < 0 || e <= s || e > text.Length then
            None
        else
            let mutable a = s
            let mutable b = e

            while a < b && isWs text[a] do
                a <- a + 1

            while b > a && isWs text[b - 1] do
                b <- b - 1

            if a < b then Some(a, b) else None

    let trimWs (text: string) : string =
        if isNull text then
            ""
        else
            match tightenBounds text 0 text.Length with
            | None -> ""
            | Some(s, e) -> text.Substring(s, e - s)

    let private isWordSep (c: char) : bool =
        c = ' ' || c = '\t' || c = '\r' || c = '\n'

    let wordsWithOffsets (text: string) (fromIdx: int) (untilIdx: int) : TextUnit list =
        if isNull text || fromIdx < 0 || untilIdx <= fromIdx || untilIdx > text.Length then
            []
        else
            let out = ResizeArray<TextUnit>()
            let mutable i = fromIdx

            while i < untilIdx do
                if isWordSep text[i] then
                    i <- i + 1
                else
                    let start = i

                    while i < untilIdx && not (isWordSep text[i]) do
                        i <- i + 1

                    out.Add {
                        Text = text.Substring(start, i - start)
                        Start = start
                        End = i
                    }

            List.ofSeq out

    let private isSentTerm (c: char) : bool = c = '.' || c = '!' || c = '?'

    let private isSentStarter (c: char) : bool =
        let n = int c
        (n >= 65 && n <= 90) || c = '"' || c = '\'' || c = '(' || c = '['

    /// Character-level equivalent of `(?<=[.!?])\s+(?=[A-Z"'\(\[])`, returning
    /// trimmed `[Start, End)` sentence units in source order.
    let splitSentencesWithOffsets (text: string) : TextUnit list =
        if isNullOrWhiteSpace text then
            []
        else
            let len = text.Length
            let gaps = ResizeArray<int * int>()
            let mutable idx = 0
            let mutable prevTerm = false
            let mutable cursor = 0

            while idx < len do
                let c = text[idx]

                if prevTerm && isWs c then
                    let gapEnd = idx
                    idx <- idx + 1

                    while idx < len && isWs text[idx] do
                        idx <- idx + 1

                    if idx < len && isSentStarter text[idx] then
                        gaps.Add(cursor, gapEnd)
                        cursor <- idx

                    prevTerm <- false
                else
                    prevTerm <- isSentTerm c
                    idx <- idx + 1

            gaps.Add(cursor, len)

            gaps
            |> Seq.choose (fun (s, e) -> if e <= s || e > len then None else tightenBounds text s e)
            |> Seq.map (fun (s, e) -> {
                Text = text.Substring(s, e - s)
                Start = s
                End = e
            })
            |> List.ofSeq

    /// Pre-expand any unit exceeding `maxTokens` into whitespace-delimited words
    /// so overlap windowing always operates over contiguous source-ordered units.
    let rec expandOversizedUnits
        (maxTokens: int)
        (countTokens: string -> int)
        (text: string)
        (units: TextUnit list)
        : TextUnit list =
        match units with
        | [] -> []
        | u :: rest ->
            if countTokens u.Text > maxTokens then
                let ws = wordsWithOffsets text u.Start u.End
                let pieces = if ws.IsEmpty then [ u ] else ws
                pieces @ expandOversizedUnits maxTokens countTokens text rest
            else
                u :: expandOversizedUnits maxTokens countTokens text rest

    let pieceOfNonemptyUnits (text: string) (u0: TextUnit) (rest: TextUnit list) : ChunkPiece =
        let all = u0 :: rest

        let s =
            (u0.Start, rest)
            ||> List.fold (fun cur u -> if u.Start < cur then u.Start else cur)

        let e =
            (u0.End, rest) ||> List.fold (fun cur u -> if u.End > cur then u.End else cur)

        let body = all |> List.map _.Text |> String.concat " " |> trimWs

        {
            Text = body
            Span = SourceSpan.create text s e
        }

    let rec collectSeedRev
        (overlapBudget: int)
        (countTokens: string -> int)
        (revCur: TextUnit list)
        (acc: TextUnit list)
        (accTokens: int)
        : OverlapSeed =
        if accTokens >= overlapBudget then
            { Units = acc; Tokens = accTokens }
        else
            match revCur with
            | [] -> { Units = acc; Tokens = accTokens }
            | u :: rest -> collectSeedRev overlapBudget countTokens rest (u :: acc) (accTokens + countTokens u.Text)

    let rec packUnitsLoop
        (cfg: PureChunkingConfig)
        (countTokens: string -> int)
        (text: string)
        (cur: TextUnit list)
        (curTokens: int)
        (rem: TextUnit list)
        : ChunkPiece list =
        match rem with
        | [] ->
            match cur with
            | [] -> []
            | u0 :: crest -> [ pieceOfNonemptyUnits text u0 crest ]
        | u :: rest ->
            let ut = countTokens u.Text

            match cur with
            | [] -> packUnitsLoop cfg countTokens text [ u ] ut rest
            | u0 :: crest ->
                if curTokens + ut > cfg.MaxTokens then
                    let emitted = pieceOfNonemptyUnits text u0 crest

                    let seed =
                        if cfg.OverlapTokens > 0 then
                            collectSeedRev cfg.OverlapTokens countTokens (List.rev cur) [] 0
                        else
                            { Units = []; Tokens = 0 }

                    emitted
                    :: packUnitsLoop cfg countTokens text (seed.Units @ [ u ]) (seed.Tokens + ut) rest
                else
                    packUnitsLoop cfg countTokens text (cur @ [ u ]) (curTokens + ut) rest

    let splitByTokensWithSpans (cfg: PureChunkingConfig) (countTokens: string -> int) (text: string) : ChunkPiece list =
        if isNullOrWhiteSpace text then
            []
        else
            let totalTokens = countTokens text

            if totalTokens < cfg.MinTokens then
                []
            elif totalTokens <= cfg.MaxTokens then
                match tightenBounds text 0 text.Length with
                | None -> []
                | Some(s, e) -> [
                    {
                        Text = text.Substring(s, e - s)
                        Span = SourceSpan.create text s e
                    }
                  ]
            else
                let sentences = splitSentencesWithOffsets text

                let baseUnits =
                    if sentences.IsEmpty then
                        wordsWithOffsets text 0 text.Length
                    else
                        sentences

                let expanded = expandOversizedUnits cfg.MaxTokens countTokens text baseUnits
                let rawChunks = packUnitsLoop cfg countTokens text [] 0 expanded
                let nRaw = rawChunks.Length

                rawChunks
                |> List.filter (fun c -> countTokens c.Text >= cfg.MinTokens || nRaw = 1)

// ─── Sentence segmentation ────────────────────────────────────────
//
// Terminator-based heuristic without an NLP dependency. Splits on `.`, `!`, `?`
// followed by whitespace and a sentence starter (`A-Z`, `"`, `'`, `(`, `[`),
// preserving the terminator with the preceding sentence.

/// Sentence segmentation that keeps each sentence's absolute `[start, end)`
/// offsets in `text`. Offsets are what the chunk spans are
/// ultimately built from, so the split is done positionally so
/// `text.Substring(start, end - start)` is exactly the returned sentence.
let splitBySentenceWithOffsets (text: string) : (string * int * int) list =
    ChunkingKernel.splitSentencesWithOffsets text
    |> List.map (fun u -> u.Text, u.Start, u.End)

/// Split text into sentences using a simple terminator-based heuristic.
/// Each returned sentence retains its trailing punctuation. Empty inputs
/// return an empty list. Multi-line input is treated as one paragraph;
/// callers wanting paragraph-aware splitting should split on `\n\n` first.
let splitBySentence (text: string) : string list =
    splitBySentenceWithOffsets text |> List.map (fun (s, _, _) -> s)

// ─── Token-aware splitting ────────────────────────────────────────

/// Split a single block of text into chunks each within `config.MaxTokens`,
/// breaking at sentence boundaries when possible. Sentences longer than
/// `MaxTokens` are pre-expanded at whitespace boundaries before windowing so
/// adjacent chunks sharing `config.OverlapTokens` of trailing context always
/// cover a contiguous `[StartOffset, EndOffset)` slice of `text`.
///
/// Returns an empty list when the input is shorter than `MinTokens` (the
/// caller can decide whether to merge it with a sibling chunk or drop).
///
/// This is the span-aware implementation. Each emitted piece
/// carries the `[start, end)` range of `text` its units were drawn from —
/// the first unit's start to the last unit's end, so the span covers the
/// contiguous source region including any inter-sentence whitespace the
/// joined chunk text normalised away. `splitByTokens` is the text-only
/// projection of this function, so the two can never disagree.
let splitByTokensWithSpans (config: ChunkingConfig) (text: string) : ChunkPiece list =
    let pureCfg: ChunkingKernel.PureChunkingConfig = {
        MaxTokens = config.MaxTokens
        OverlapTokens = config.OverlapTokens
        MinTokens = config.MinTokens
    }

    let countTokens (s: string) = max 0 (config.Counter.CountTokens s)
    ChunkingKernel.splitByTokensWithSpans pureCfg countTokens text

/// Text-only projection of `splitByTokensWithSpans`,
/// preserved verbatim for every existing caller.
let splitByTokens (config: ChunkingConfig) (text: string) : string list =
    splitByTokensWithSpans config text |> List.map ChunkPiece.text

// ─── Spreadsheet chunking ─────────────────────────────────────────

/// One chunkable sheet's worth of tabular data. Row indices are 1-based as
/// they appear in the source spreadsheet (the header row is index 1, the
/// first data row is 2 — matching how analysts cite cells).
type SheetData = {
    SheetName: string
    /// Column headers, in source column order. Repeated in every emitted
    /// chunk so the embedder has the schema context for any row range.
    Headers: string array
    /// (1-based source row index, cell values) pairs. The chunker preserves
    /// these indices in the chunk header so retrieved chunks are citable
    /// back to a specific row range.
    Rows: (int * string array) list
}

/// Format one row as `Col1: val | Col2: val | ...`. Repeats the header
/// labels with the values so a single chunk's text is self-describing —
/// without this, BM25 / dense retrieval over a chunk that lost its column
/// header context can't tell `"42"` is in the `Quantity` column.
let formatRow (headers: string array) (values: string array) =
    headers
    |> Array.mapi (fun i h ->
        let v = if i < values.Length then values[i] else ""
        sprintf "%s: %s" h v)
    |> String.concat " | "

/// Optional source-text context for spreadsheet span capture.
///
/// A row-group chunk's *text* is synthesised — `Sheet "…", rows N–M` plus a
/// re-rendered `Col: val | …` body — so it has no offsets of its own. The
/// offsets have to come from the producer that parsed the source, and only
/// some producers have them: a CSV extractor holds the raw text it parsed
/// and can say where each row started, whereas an XLSX extractor is handed
/// a decoded cell grid with no character stream behind it at all.
///
/// So this is a capability the producer either has or does not, and the
/// answer is honest either way: supply a context and the row-group chunks
/// carry real spans into the real source; supply `None` and they carry no
/// span, preserving chunk-granular citations exactly. No
/// third option where the chunker invents offsets into its own rendering.
type SpanContext = {
    /// The raw source text the offsets index into.
    SourceText: string
    /// 1-based source row index → `[start, end)` offsets of that row in
    /// `SourceText`. Rows absent from the map contribute no offsets; a
    /// chunk whose rows are all absent gets no span.
    RowOffsets: Map<int, int * int>
}

/// Span covering the rows in `indices`, from the earliest row start to the
/// latest row end. `None` when no row in the group has a recorded offset —
/// a partially-known group still anchors to the rows that are known, which
/// is strictly better than nothing and never wider than the group itself.
let private spanForRows (ctx: SpanContext option) (indices: int seq) : SourceSpan option =
    match ctx with
    | None -> None
    | Some c ->
        let known = indices |> Seq.choose c.RowOffsets.TryFind |> Array.ofSeq

        if known.Length = 0 then
            None
        else
            let s = known |> Array.map fst |> Array.min
            let e = known |> Array.map snd |> Array.max
            SourceSpan.create c.SourceText s e

/// Chunk a `SheetData` into prose-form chunks of `<= MaxTokens` each.
/// Each chunk has the shape:
///
///     Sheet "Name", rows N–M of T
///     Columns: A, B, C
///     A: 1 | B: 2 | C: 3
///     A: 4 | B: 5 | C: 6
///     ...
///
/// The header line (`Sheet "..."`, `rows N–M of T`) is emitted verbatim and
/// counts toward the chunk's token budget. Rows are packed greedily; a row
/// that would overflow the budget on its own (a very wide sheet) is still
/// emitted — the embedder will truncate at its own max input, but the row
/// is preserved as a citable unit.
///
/// Each piece additionally carries the source span of its row
/// range when `ctx` supplies row offsets; `ctx = None` (every shipped
/// caller today) yields `Span = None` and byte-identical chunk text.
let chunkSpreadsheetWithSpans (config: ChunkingConfig) (ctx: SpanContext option) (data: SheetData) : ChunkPiece list =
    if data.Rows.IsEmpty || data.Headers.Length = 0 then
        []
    else
        let counter = config.Counter
        let totalRows = data.Rows.Length
        let columnsLine = sprintf "Columns: %s" (String.concat ", " data.Headers)

        let chunks = ResizeArray<ChunkPiece>()
        let buffer = ResizeArray<string * int>() // (formatted row text, source row index)
        let mutable bufferTokens = 0

        // Header line varies with the row range — recompute on each flush.
        let buildHeaderLine (startRow: int) (endRow: int) =
            sprintf "Sheet \"%s\", rows %d\u2013%d of %d" data.SheetName startRow endRow totalRows

        let flush () =
            if buffer.Count > 0 then
                let startRow = snd buffer[0]
                let endRow = snd buffer[buffer.Count - 1]
                let headerLine = buildHeaderLine startRow endRow
                let body = buffer |> Seq.map fst |> String.concat "\n"
                let text = String.concat "\n" [ headerLine; columnsLine; body ]

                chunks.Add {
                    Text = text
                    Span = spanForRows ctx (buffer |> Seq.map snd)
                }

                buffer.Clear()
                bufferTokens <- 0

        // Pre-compute the fixed overhead — Sheet header (worst-case width)
        // + Columns line — so per-row packing knows the available budget.
        // Use a pessimistic rendering of the sheet header (using the last
        // row index as the worst case) so the budget is never undercounted.
        let pessimisticHeaderTokens =
            let line = buildHeaderLine totalRows totalRows
            counter.CountTokens line + counter.CountTokens columnsLine + 2

        let rowBudget = config.MaxTokens - pessimisticHeaderTokens

        if rowBudget <= 0 then
            // Pathological case: header alone exceeds the budget. Emit each
            // row as its own chunk and let the embedder cope.
            for (idx, values) in data.Rows do
                let row = formatRow data.Headers values
                let line = buildHeaderLine idx idx
                let text = String.concat "\n" [ line; columnsLine; row ]

                chunks.Add {
                    Text = text
                    Span = spanForRows ctx [ idx ]
                }
        else
            for (idx, values) in data.Rows do
                let row = formatRow data.Headers values
                let rowTokens = counter.CountTokens row + 1 // +1 for the joining newline

                if bufferTokens + rowTokens > rowBudget && buffer.Count > 0 then
                    flush ()

                buffer.Add((row, idx))
                bufferTokens <- bufferTokens + rowTokens

            flush ()

        chunks |> Seq.toList

/// Text-only projection of `chunkSpreadsheetWithSpans`,
/// preserved verbatim for every existing caller.
let chunkSpreadsheet (config: ChunkingConfig) (data: SheetData) : string list =
    chunkSpreadsheetWithSpans config None data |> List.map ChunkPiece.text

// ─── Structure-aware AST parent-child chunking ────────────────────

/// Structural kind of an AST leaf block inside a document section.
[<RequireQualifiedAccess>]
type AstBlockKind =
    /// Prose paragraph, list item block, blockquote, or callout.
    | Paragraph
    /// Structured table kept intact up to `MaxTokens` before row-boundary splitting.
    | Table
    /// Fenced code block kept intact up to `MaxTokens` before line-boundary splitting.
    | CodeBlock
    /// Subheading nested inside an enclosing section.
    | Subheading of level: int

/// One structural block inside a section, optionally anchored to exact
/// `[StartOffset, EndOffset)` UTF-16 character offsets in the source text.
type AstBlock = {
    /// Structural category governing how oversized blocks split.
    Kind: AstBlockKind
    /// Block text content.
    Text: string
    /// Exact slice in the source document when backed by a character stream.
    Span: SourceSpan option
    /// Optional `(headerText, (rowText * rowSpan) list)` enabling row-boundary
    /// splitting with repeated column headers when a table exceeds `MaxTokens`.
    TableRows: (string * (string * SourceSpan option) list) option
}

/// One hierarchical section parsed from Markdown, `OpenXml`, or `NarrativeDocument`.
type AstSection = {
    /// Clean ancestor heading chain, outermost first (e.g. `["Manual"; "Targets"]`).
    HeadingPath: string list
    /// Raw source heading lines, outermost first (e.g. `["# Manual"; "## Targets"]`).
    RawHeadingPath: string list
    /// Full enclosing section text used for parent context expansion.
    SectionText: string
    /// Exact span of the section body in the source document when available.
    SectionSpan: SourceSpan option
    /// Ordered structural blocks contained in this section.
    Blocks: AstBlock list
}

/// Role of an emitted chunk in a parent-child hierarchical document sequence.
[<RequireQualifiedAccess>]
type ChunkRole =
    /// Non-searchable parent section container (`parent_ordinal = None`, `is_searchable = false`).
    | ParentSection
    /// Searchable child leaf chunk (`parent_ordinal = Some p`, `is_searchable = true`).
    | ChildLeaf of parentOrdinal: int option

/// One hierarchical piece emitted by the structure-aware AST chunker.
type StructuredChunkPiece = {
    /// Zero-based document ordinal across interleaved parent containers and child leaves.
    Ordinal: int
    /// Whether this piece is a non-searchable parent container or a searchable child leaf.
    Role: ChunkRole
    /// Structural block category of a child leaf (`None` on parent section containers).
    BlockKind: AstBlockKind option
    /// Ancestor heading breadcrumb chain, outermost first.
    HeadingPath: string list
    /// Piece text content.
    Text: string
    /// Exact character-offset span in the source text (`None` for parent containers or spanless inputs).
    Span: SourceSpan option
}

let private atxHeadingPattern =
    Regex(@"^ {0,3}(#{1,6})(?:[ \t]+(.*?))?(?:[ \t]+#+)?[ \t]*$", RegexOptions.Compiled)

let private codeFenceOpenPattern =
    Regex(@"^ {0,3}(`{3,}|~{3,})(.*)$", RegexOptions.Compiled)

let private pipeTableDelimiterPattern =
    Regex(
        @"^[ \t]*\|?(?:[ \t]*:?-+:?[ \t]*\|)+[ \t]*:?-+:?[ \t]*\|?[ \t]*$|^[ \t]*\|[ \t]*:?-+:?[ \t]*\|[ \t]*$",
        RegexOptions.Compiled
    )

/// Scan `text` into `(lineStart, contentEnd, nextLineStart)` UTF-16 offset triples
/// without rewriting `\r\n`, so every offset indexes the original string directly.
let private scanLinesWithOffsets (text: string) : (int * int * int) array =
    if String.IsNullOrEmpty text then
        [||]
    else
        let lines = ResizeArray<int * int * int>()
        let len = text.Length
        let mutable i = 0

        while i < len do
            let lineStart = i

            while i < len && text[i] <> '\n' && text[i] <> '\r' do
                i <- i + 1

            let contentEnd = i

            if i < len && text[i] = '\r' then
                if i + 1 < len && text[i + 1] = '\n' then
                    i <- i + 2
                else
                    i <- i + 1
            elif i < len && text[i] = '\n' then
                i <- i + 1

            lines.Add(lineStart, contentEnd, i)

        lines.ToArray()

/// Split `sourceText[startOffset .. endOffset)` into token-bounded `(text, span)` pairs
/// whose spans are translated into absolute offsets in `sourceText`. Short slices below
/// `config.MinTokens` are kept as a single piece rather than dropped so structural
/// blocks inside a section never vanish.
let splitSliceWithExactSpans
    (config: ChunkingConfig)
    (sourceText: string)
    (startOffset: int)
    (endOffset: int)
    : (string * SourceSpan option) list =
    if
        isNull sourceText
        || startOffset < 0
        || endOffset <= startOffset
        || endOffset > sourceText.Length
    then
        []
    else
        match tightenBounds sourceText startOffset endOffset with
        | None -> []
        | Some(s, e) ->
            let slice = sourceText.Substring(s, e - s)
            let floorless = { config with MinTokens = 1 }
            let pieces = splitByTokensWithSpans floorless slice

            if pieces.IsEmpty then
                [ slice, SourceSpan.create sourceText s e ]
            else
                pieces
                |> List.map (fun p ->
                    let translated =
                        p.Span
                        |> Option.bind (fun rel ->
                            SourceSpan.create sourceText (s + rel.StartOffset) (s + rel.EndOffset))

                    p.Text, translated)

/// Parse a Markdown document into hierarchical `AstSection`s, breaking sections on
/// ATX headings of `level <= maxHeadingLevel` while keeping fenced code blocks and
/// pipe tables as typed structural blocks with exact UTF-16 `SourceSpan`s in `markdown`.
let parseMarkdownAst (maxHeadingLevel: int) (markdown: string) : AstSection list =
    if String.IsNullOrWhiteSpace markdown then
        []
    else
        let lines = scanLinesWithOffsets markdown
        let n = lines.Length
        let sections = ResizeArray<AstSection>()
        let currentBlocks = ResizeArray<AstBlock>()
        let mutable headingStack: (int * string * string) list = []

        let lineSlice (idx: int) =
            let s, e, _ = lines[idx]
            markdown.Substring(s, e - s)

        let isBlank (s: string) = String.IsNullOrWhiteSpace s

        let isFenceOpen (s: string) : (char * int) option =
            let m = codeFenceOpenPattern.Match s

            if m.Success then
                let marker = m.Groups[1].Value
                let info = m.Groups[2].Value
                // CommonMark rule: backtick fence info strings cannot contain backticks.
                if marker[0] = '`' && info.Contains("`") then
                    None
                else
                    Some(marker[0], marker.Length)
            else
                None

        let isFenceClose (fenceChar: char) (fenceLen: int) (s: string) : bool =
            let trimmedLeft = s.TrimStart(' ')
            let leadingSpaces = s.Length - trimmedLeft.Length

            if leadingSpaces > 3 || trimmedLeft.Length < fenceLen then
                false
            else
                let mutable k = 0

                while k < trimmedLeft.Length && trimmedLeft[k] = fenceChar do
                    k <- k + 1

                k >= fenceLen && String.IsNullOrWhiteSpace(trimmedLeft.Substring k)

        let tryHeading (s: string) : (int * string * string) option =
            let m = atxHeadingPattern.Match s

            if m.Success then
                let level = m.Groups[1].Value.Length
                let clean = m.Groups[2].Value.Trim()

                if clean.Length > 0 then
                    Some(level, clean, s.TrimEnd())
                else
                    None
            else
                None

        let isTableStart (idx: int) : bool =
            if idx + 1 >= n then
                false
            else
                let headerLine = lineSlice idx
                let delimLine = lineSlice (idx + 1)

                not (isBlank headerLine)
                && headerLine.Contains("|")
                && (isFenceOpen headerLine).IsNone
                && (tryHeading headerLine).IsNone
                && pipeTableDelimiterPattern.IsMatch delimLine

        let flushSection () =
            if currentBlocks.Count > 0 then
                let blocks = List.ofSeq currentBlocks

                let sectionSpan =
                    let spans = blocks |> List.choose _.Span

                    match spans with
                    | [] -> None
                    | first :: _ ->
                        let last = List.last spans
                        SourceSpan.create markdown first.StartOffset last.EndOffset

                sections.Add {
                    HeadingPath = headingStack |> List.map (fun (_, clean, _) -> clean)
                    RawHeadingPath = headingStack |> List.map (fun (_, _, raw) -> raw)
                    SectionText = blocks |> List.map _.Text |> String.concat "\n\n"
                    SectionSpan = sectionSpan
                    Blocks = blocks
                }

                currentBlocks.Clear()

        let mutable idx = 0

        while idx < n do
            let rawLine = lineSlice idx

            if isBlank rawLine then
                idx <- idx + 1
            else
                match isFenceOpen rawLine with
                | Some(fenceChar, fenceLen) ->
                    let startIdx = idx
                    idx <- idx + 1

                    while idx < n && not (isFenceClose fenceChar fenceLen (lineSlice idx)) do
                        idx <- idx + 1

                    let endIdx =
                        if idx < n then
                            let closed = idx
                            idx <- idx + 1
                            closed
                        else
                            n - 1

                    let s, _, _ = lines[startIdx]
                    let _, e, _ = lines[endIdx]

                    match tightenBounds markdown s e with
                    | Some(ts, te) ->
                        currentBlocks.Add {
                            Kind = AstBlockKind.CodeBlock
                            Text = markdown.Substring(ts, te - ts)
                            Span = SourceSpan.create markdown ts te
                            TableRows = None
                        }
                    | None -> ()
                | None ->
                    match tryHeading rawLine with
                    | Some(level, clean, rawHeading) ->
                        if level <= maxHeadingLevel then
                            flushSection ()

                            headingStack <-
                                (headingStack |> List.filter (fun (l, _, _) -> l < level))
                                @ [ level, clean, rawHeading ]
                        else
                            let s, e, _ = lines[idx]

                            match tightenBounds markdown s e with
                            | Some(ts, te) ->
                                currentBlocks.Add {
                                    Kind = AstBlockKind.Subheading level
                                    Text = markdown.Substring(ts, te - ts)
                                    Span = SourceSpan.create markdown ts te
                                    TableRows = None
                                }
                            | None -> ()

                        idx <- idx + 1
                    | None when isTableStart idx ->
                        let headerIdx = idx
                        let delimIdx = idx + 1
                        let hs, _, _ = lines[headerIdx]
                        let _, de, _ = lines[delimIdx]
                        let headerText = markdown.Substring(hs, de - hs).TrimEnd()
                        idx <- idx + 2
                        let dataRows = ResizeArray<string * SourceSpan option>()
                        let mutable lastTableIdx = delimIdx

                        let isTableRowIdx i =
                            if i >= n then
                                false
                            else
                                let l = lineSlice i

                                not (isBlank l)
                                && l.Contains("|")
                                && (isFenceOpen l).IsNone
                                && (tryHeading l).IsNone

                        while isTableRowIdx idx do
                            let rs, re, _ = lines[idx]

                            match tightenBounds markdown rs re with
                            | Some(trs, tre) ->
                                dataRows.Add(markdown.Substring(trs, tre - trs), SourceSpan.create markdown trs tre)
                            | None -> ()

                            lastTableIdx <- idx
                            idx <- idx + 1

                        let _, tableEnd, _ = lines[lastTableIdx]

                        match tightenBounds markdown hs tableEnd with
                        | Some(ts, te) ->
                            currentBlocks.Add {
                                Kind = AstBlockKind.Table
                                Text = markdown.Substring(ts, te - ts)
                                Span = SourceSpan.create markdown ts te
                                TableRows = Some(headerText, List.ofSeq dataRows)
                            }
                        | None -> ()
                    | None ->
                        let paraStartIdx = idx
                        let mutable paraEndIdx = idx
                        idx <- idx + 1

                        let isParagraphContIdx i =
                            if i >= n then
                                false
                            else
                                let l = lineSlice i

                                not (isBlank l)
                                && (isFenceOpen l).IsNone
                                && (tryHeading l).IsNone
                                && not (isTableStart i)

                        while isParagraphContIdx idx do
                            paraEndIdx <- idx
                            idx <- idx + 1

                        let ps, _, _ = lines[paraStartIdx]
                        let _, pe, _ = lines[paraEndIdx]

                        match tightenBounds markdown ps pe with
                        | Some(ts, te) ->
                            currentBlocks.Add {
                                Kind = AstBlockKind.Paragraph
                                Text = markdown.Substring(ts, te - ts)
                                Span = SourceSpan.create markdown ts te
                                TableRows = None
                            }
                        | None -> ()

        flushSection ()
        List.ofSeq sections

/// Split an `AstBlock` into one or more `(text, span)` child pieces each within
/// `config.MaxTokens`. Tables and code blocks stay intact up to `MaxTokens`;
/// oversized tables split strictly on row boundaries repeating their header block,
/// and oversized code blocks split on line boundaries.
let splitAstBlock
    (config: ChunkingConfig)
    (sourceText: string option)
    (block: AstBlock)
    : (string * SourceSpan option) list =
    if String.IsNullOrWhiteSpace block.Text then
        []
    else
        let counter = config.Counter
        let totalTokens = counter.CountTokens block.Text

        if totalTokens <= config.MaxTokens then
            [ block.Text, block.Span ]
        else
            match block.Kind, block.TableRows with
            | AstBlockKind.Table, Some(headerBlock, rows) when not rows.IsEmpty ->
                let headerTokens = counter.CountTokens headerBlock + 1
                let rowBudget = max 1 (config.MaxTokens - headerTokens)
                let results = ResizeArray<string * SourceSpan option>()
                let buffer = ResizeArray<string * SourceSpan option>()
                let mutable bufferTokens = 0

                let flushRows () =
                    if buffer.Count > 0 then
                        let joinedRows = buffer |> Seq.map fst |> String.concat "\n"
                        let body = headerBlock + "\n" + joinedRows

                        let rowSpan =
                            let spans = buffer |> Seq.choose snd |> Seq.toArray

                            if spans.Length = 0 then
                                None
                            else
                                let s = spans |> Array.map _.StartOffset |> Array.min
                                let e = spans |> Array.map _.EndOffset |> Array.max

                                match sourceText with
                                | Some src -> SourceSpan.create src s e
                                | None -> None

                        results.Add(body, rowSpan)
                        buffer.Clear()
                        bufferTokens <- 0

                for (rowText, rowSpan) in rows do
                    let rt = counter.CountTokens rowText + 1

                    if bufferTokens + rt > rowBudget && buffer.Count > 0 then
                        flushRows ()

                    buffer.Add(rowText, rowSpan)
                    bufferTokens <- bufferTokens + rt

                flushRows ()
                List.ofSeq results
            | AstBlockKind.CodeBlock, _ ->
                match sourceText, block.Span with
                | Some src, Some span ->
                    let lines = scanLinesWithOffsets block.Text
                    let baseOffset = span.StartOffset

                    if lines.Length <= 2 then
                        splitSliceWithExactSpans config src span.StartOffset span.EndOffset
                    else
                        let results = ResizeArray<string * SourceSpan option>()
                        let buffer = ResizeArray<int * int>()
                        let mutable bufferTokens = 0

                        let flushLines () =
                            if buffer.Count > 0 then
                                let firstS = fst buffer[0]
                                let lastE = snd buffer[buffer.Count - 1]

                                match tightenBounds src firstS lastE with
                                | Some(ts, te) -> results.Add(src.Substring(ts, te - ts), SourceSpan.create src ts te)
                                | None -> ()

                                buffer.Clear()
                                bufferTokens <- 0

                        for (ls, le, _) in lines do
                            let absS = baseOffset + ls
                            let absE = baseOffset + le
                            let lineText = src.Substring(absS, absE - absS)
                            let lt = counter.CountTokens lineText + 1

                            if bufferTokens + lt > config.MaxTokens && buffer.Count > 0 then
                                flushLines ()

                            buffer.Add(absS, absE)
                            bufferTokens <- bufferTokens + lt

                        flushLines ()
                        List.ofSeq results
                | _ ->
                    splitByTokens { config with MinTokens = 1 } block.Text
                    |> List.map (fun t -> t, None)
            | _ ->
                match sourceText, block.Span with
                | Some src, Some span -> splitSliceWithExactSpans config src span.StartOffset span.EndOffset
                | _ ->
                    let floorless = { config with MinTokens = 1 }

                    match splitByTokens floorless block.Text with
                    | [] -> [ block.Text.Trim(), None ]
                    | pieces -> pieces |> List.map (fun t -> t, None)

/// Coalesce standalone `Subheading` blocks onto their immediately following block
/// so subheadings stay paired with the content they introduce while preserving exact spans.
let private coalesceSubheadings (sourceText: string option) (blocks: AstBlock list) : AstBlock list =
    let out = ResizeArray<AstBlock>()
    let mutable pendingHeading: AstBlock option = None

    let mergeSpan (a: SourceSpan option) (b: SourceSpan option) =
        match sourceText, a, b with
        | Some src, Some sa, Some sb ->
            SourceSpan.create src (min sa.StartOffset sb.StartOffset) (max sa.EndOffset sb.EndOffset)
        | _, Some sa, None -> Some sa
        | _, None, Some sb -> Some sb
        | _ -> None

    for b in blocks do
        match b.Kind with
        | AstBlockKind.Subheading _ ->
            match pendingHeading with
            | None -> pendingHeading <- Some b
            | Some prev ->
                pendingHeading <-
                    Some {
                        Kind = prev.Kind
                        Text = prev.Text + "\n\n" + b.Text
                        Span = mergeSpan prev.Span b.Span
                        TableRows = None
                    }
        | _ ->
            match pendingHeading with
            | None -> out.Add b
            | Some h ->
                pendingHeading <- None

                match b.Kind with
                | AstBlockKind.Table
                | AstBlockKind.CodeBlock ->
                    // Keep tables and code blocks pure so row/line splitters operate cleanly.
                    out.Add { h with Kind = AstBlockKind.Paragraph }
                    out.Add b
                | _ ->
                    let mergedSpan = mergeSpan h.Span b.Span

                    let mergedText =
                        match mergedSpan with
                        | Some s -> s.Text
                        | None -> h.Text + "\n\n" + b.Text

                    out.Add {
                        Kind = AstBlockKind.Paragraph
                        Text = mergedText
                        Span = mergedSpan
                        TableRows = None
                    }

    match pendingHeading with
    | Some h -> out.Add { h with Kind = AstBlockKind.Paragraph }
    | None -> ()

    List.ofSeq out

/// Emit hierarchical parent section containers (`ParentSection`) and fine-grained
/// searchable child leaf pieces (`ChildLeaf (Some parentOrd)`) across `sections`.
let chunkAstSections
    (config: ChunkingConfig)
    (sourceText: string option)
    (sections: AstSection list)
    : StructuredChunkPiece list =
    let results = ResizeArray<StructuredChunkPiece>()
    let mutable nextOrdinal = 0

    for section in sections do
        let blocks = coalesceSubheadings sourceText section.Blocks

        let childLeaves =
            blocks
            |> List.collect (fun b -> splitAstBlock config sourceText b |> List.map (fun (txt, sp) -> b.Kind, txt, sp))

        if not childLeaves.IsEmpty then
            let parentOrd = nextOrdinal
            nextOrdinal <- nextOrdinal + 1

            let parentText =
                if String.IsNullOrWhiteSpace section.SectionText then
                    childLeaves |> List.map (fun (_, t, _) -> t) |> String.concat "\n\n"
                else
                    section.SectionText

            results.Add {
                Ordinal = parentOrd
                Role = ChunkRole.ParentSection
                BlockKind = None
                HeadingPath = section.HeadingPath
                Text = parentText
                Span = section.SectionSpan
            }

            for (kind, childText, childSpan) in childLeaves do
                let childOrd = nextOrdinal
                nextOrdinal <- nextOrdinal + 1

                results.Add {
                    Ordinal = childOrd
                    Role = ChunkRole.ChildLeaf(Some parentOrd)
                    BlockKind = Some kind
                    HeadingPath = section.HeadingPath
                    Text = childText
                    Span = childSpan
                }

    List.ofSeq results

/// Parse and chunk a Markdown document into hierarchical parent section containers
/// and searchable child leaf pieces with `heading_path` breadcrumbs and exact `SourceSpan`s.
let chunkMarkdownAst (config: ChunkingConfig) (markdown: string) : StructuredChunkPiece list =
    if String.IsNullOrWhiteSpace markdown then
        []
    else
        let sections = parseMarkdownAst 6 markdown
        chunkAstSections config (Some markdown) sections