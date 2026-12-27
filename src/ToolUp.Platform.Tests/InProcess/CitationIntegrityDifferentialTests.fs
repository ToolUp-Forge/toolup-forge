// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.CitationIntegrityDifferentialTests

open System
open System.Text.RegularExpressions
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.AI

// Bind the Custard-extracted F* oracle before opening production RAG and
// KnowledgeBase namespaces so every `Proved.*` call resolves unambiguously to
// `proofs/oracle/custard/CitationIntegrity.fs`.
module Proved = CitationIntegrity

open ToolUp.RAG
open ToolUp.RAG.Chunking
open ToolUp.RAG.CitationNormaliser
open ToolUp.KnowledgeBase.Server.KnowledgeCollections
open ToolUp.KnowledgeBase.Server.KnowledgeCitableReference
open SharedTypes

// ─── Bridges between production types and the Custard oracle ─────────

let private ofModelOpt (o: Proved.opt<'a>) : 'a option =
    match o with
    | Proved.ONone -> None
    | Proved.OSome x -> Some x

let private toModelOpt (o: 'a option) : Proved.opt<'a> =
    match o with
    | None -> Proved.ONone
    | Some x -> Proved.OSome x

let private ofModelSpan (sp: Proved.source_span) : SourceSpan = {
    StartOffset = int sp.span_start
    EndOffset = int sp.span_end
    Text = sp.span_text
}

let private toModelSpan (sp: SourceSpan) : Proved.source_span = {
    Proved.span_start = bigint sp.StartOffset
    span_end = bigint sp.EndOffset
    span_text = sp.Text
}

let private ofModelPiece (p: Proved.chunk_piece) : ChunkPiece = {
    Text = p.piece_text
    Span = p.piece_span |> ofModelOpt |> Option.map ofModelSpan
}

let private toModelConfig (cfg: ChunkingConfig) : Proved.chunking_config = {
    Proved.cfg_max_tokens = bigint cfg.MaxTokens
    cfg_overlap_tokens = bigint cfg.OverlapTokens
    cfg_min_tokens = bigint cfg.MinTokens
}

let private toModelPolicy (p: RagCitationPolicy) : Proved.citation_policy =
    match p with
    | Strict -> Proved.PolStrict
    | LenientNormalise -> Proved.PolLenientNormalise
    | Off -> Proved.PolOff

let private ofModelAction (a: Proved.citation_action) : CitationNormaliser.CitationAction =
    match a with
    | Proved.ActNormalisedToCanonical idx -> CitationNormaliser.NormalisedToCanonical(int idx)
    | Proved.ActStrippedPhantom -> CitationNormaliser.StrippedPhantom
    | Proved.ActUnverifiedTagged -> CitationNormaliser.UnverifiedTagged

let private ofModelKernelResult (r: Proved.normalise_result) : CitationNormaliserKernel.KernelResult = {
    Text = r.norm_text
    Events =
        r.norm_events
        |> List.map (fun e -> {
            CitationNormaliserKernel.Variant = e.evt_variant
            Digit = e.evt_digit
            Action = ofModelAction e.evt_action
        })
    Normalisations = int r.norm_normalisations
    Strips = int r.norm_strips
    UnverifiedTags = int r.norm_unverified_tags
}

let private toModelRef (r: KnowledgeReference) : Proved.knowledge_ref = {
    Proved.kref_collection_id = r.CollectionId
    kref_document_id = r.DocumentId
    kref_version = bigint r.Version
    kref_locator = bigint r.Locator
}

let private toModelPinnedRef (p: PinnedKnowledgeReference) : Proved.pinned_knowledge_ref = {
    Proved.pref_ref = toModelRef p.Reference
    pref_sha256 = p.ContentHash
}

let private toModelCollection (c: KnowledgeCitationKernel.ClosedCollectionDecl) : Proved.collection_decl = {
    Proved.col_id = c.Id
    col_has_files = c.HasFiles
    col_has_uploads = c.HasUploads
    col_declared_hashes = c.DeclaredHashes
}

let private toModelDoc (d: KnowledgeCitationKernel.ClosedKnowledgeDoc) : Proved.knowledge_doc = {
    Proved.kdoc_id = d.Id
    kdoc_file_name = d.FileName
    kdoc_version = bigint d.Version
    kdoc_chunk_count = bigint d.ChunkCount
    kdoc_content_hash = toModelOpt d.ContentHash
    kdoc_is_live = d.IsLive
    kdoc_is_uploaded_file = d.IsUploadedFile
    kdoc_has_collection_tag = d.HasCollectionTag
}

let private ofModelResolution (r: Proved.citable_resolution) : CitableReferenceResolution =
    match r with
    | Proved.ResCurrent names -> CitableReferenceCurrent(names, None)
    | Proved.ResSuperseded succ -> CitableReferenceSuperseded(ofModelOpt succ)
    | Proved.ResWithheld pol -> CitableReferenceWithheld pol
    | Proved.ResUnresolved -> CitableReferenceUnresolved

// Independent test-side check for phantom or unnormalised citation markers in
// output text when `policy <> Off`.
let private hasSurvivingPhantomOrDrift (sourceCount: int) (text: string) : bool =
    let supers =
        [ '¹', 1; '²', 2; '³', 3; '⁴', 4; '⁵', 5; '⁶', 6; '⁷', 7; '⁸', 8; '⁹', 9 ]
        |> Map.ofList

    let len = text.Length
    let mutable found = false
    let mutable i = 0

    while i < len && not found do
        let c = text[i]

        if supers.ContainsKey c then
            let validBracketed =
                i >= 1
                && i + 1 < len
                && text[i - 1] = '['
                && text[i + 1] = ']'
                && supers[c] <= sourceCount

            if not validBracketed then
                found <- true

        elif c = '[' && i + 2 < len && Char.IsAsciiDigit text[i + 1] then
            let mutable j = i + 1

            while j < len && Char.IsAsciiDigit text[j] do
                j <- j + 1

            if j < len && text[j] = ']' then
                let rawDigits = text.Substring(i + 1, j - (i + 1))
                let parsed = bigint.Parse rawDigits

                let validLargeCanonical =
                    rawDigits[0] <> '0' && parsed >= 10I && parsed <= bigint sourceCount

                if not validLargeCanonical then
                    found <- true

        i <- i + 1

    found

let private makeSources (count: int) : RetrievedSource list = [
    for i in 1..count ->
        {
            DocumentId = sprintf "doc-%d" i
            DocumentName = sprintf "doc-%d.md" i
            Snippet = sprintf "Passage %d." i
            Score = 0.9
            Origin = ChunkOrigin.Document
            LocationHint = None
            OriginalRef = None
            Scope = None
            ChunkId = Some(sprintf "chunk-%d" i)
            FactId = None
            FactRendering = None
            FactMetric = None
            FactFreshness = None
            FactSupersededBy = None
            Span = None
        }
]

let private shaHex (ch: char) : string = String(ch, 64)

let private makeKnowledgeDoc
    (id: string)
    (fileName: string)
    (hashOpt: string option)
    (version: int)
    (chunkCount: int)
    (status: IngestionStatus)
    (source: KnowledgeSource)
    (tags: string list)
    : KnowledgeDocument =
    {
        Id = id
        FileName = fileName
        FileType = "md"
        UploadedAt = DateTimeOffset.UnixEpoch
        UploadedBy = "author-1"
        Status = status
        SizeBytes = 256L
        ChunkCount = chunkCount
        Source = source
        ContentHash = hashOpt
        Version = version
        Tags = tags
    }

// ─── Differential test suite ─────────────────────────────────────────

[<Tests>]
let tests =
    testList "CitationIntegrity - the proved citation integrity model as oracle" [

        testCase
            "utf-16 whitespace predicate and SourceSpan helpers agree with the Custard oracle across all 65536 BMP code units"
        <| fun () ->
            for code in 0..65535 do
                let ch = char code
                let netWs = Char.IsWhiteSpace ch
                let chunkWs = ChunkingKernel.isWs ch
                let normWs = CitationNormaliserKernel.isWs ch
                let modelWs = Proved.is_ws ch

                if netWs <> modelWs || chunkWs <> modelWs || normWs <> modelWs then
                    failtestf
                        "UTF-16 whitespace mismatch at U+%04X: .NET=%b chunkKernel=%b normKernel=%b model=%b"
                        code
                        netWs
                        chunkWs
                        normWs
                        modelWs

            let spanSources = [
                ""
                "alpha"
                "Line one\r\nLine two\r\nLine three."
                "Emoji 🔬🧪 surrogate pair and CJK 日本語の文書!"
                "  \u00A0\u2003Surrounding Unicode whitespace\u3000\t\n"
            ]

            for src in spanSources do
                let bounds = [
                    -2, 0
                    -1, 3
                    0, 0
                    0, 1
                    0, src.Length
                    0, src.Length + 1
                    2, 2
                    3, 1
                    1, max 1 (src.Length - 1)
                    src.Length, src.Length + 2
                ]

                for (s, e) in bounds do
                    let prod = SourceSpan.create src s e

                    let model =
                        Proved.create_source_span src (bigint s) (bigint e)
                        |> ofModelOpt
                        |> Option.map ofModelSpan

                    Expect.equal prod model (sprintf "SourceSpan.create (%d, %d) on %A" s e src)

                    match prod with
                    | None -> ()
                    | Some sp ->
                        Expect.equal
                            (SourceSpan.isWellFormed sp)
                            (Proved.span_is_well_formed (toModelSpan sp))
                            "isWellFormed parity"

                        Expect.equal
                            (SourceSpan.resolvesIn src sp)
                            (Proved.span_resolves_in src (toModelSpan sp))
                            "resolvesIn parity"

                        Expect.isTrue (SourceSpan.resolvesIn src sp) "created SourceSpan resolves in source"

                let forgedSpans = [
                    {
                        StartOffset = 0
                        EndOffset = src.Length + 1
                        Text = src
                    }
                    {
                        StartOffset = 2
                        EndOffset = 1
                        Text = "x"
                    }
                    {
                        StartOffset = 0
                        EndOffset = 2
                        Text = "wrong-length"
                    }
                    {
                        StartOffset = -1
                        EndOffset = 1
                        Text = "ab"
                    }
                ]

                for bad in forgedSpans do
                    let prodSan = SourceSpan.sanitise (Some bad)

                    let modelSan =
                        Proved.sanitise_source_span (Proved.OSome(toModelSpan bad))
                        |> ofModelOpt
                        |> Option.map ofModelSpan

                    Expect.equal prodSan modelSan "SourceSpan.sanitise parity on malformed span"

                    Expect.equal
                        (SourceSpan.resolvesIn src bad)
                        (Proved.span_resolves_in src (toModelSpan bad))
                        "resolvesIn false parity"

        testCase
            "chunking config validation, sentence splitting, and oversized-overlap SourceSpan slicing agree with the Custard oracle over 120+ adversarial documents"
        <| fun () ->
            let candidateConfigs = [
                {
                    MaxTokens = 0
                    OverlapTokens = 0
                    MinTokens = 1
                    Counter = defaultTokenCounter
                }
                {
                    MaxTokens = 10
                    OverlapTokens = -1
                    MinTokens = 1
                    Counter = defaultTokenCounter
                }
                {
                    MaxTokens = 10
                    OverlapTokens = 10
                    MinTokens = 1
                    Counter = defaultTokenCounter
                }
                {
                    MaxTokens = 10
                    OverlapTokens = 12
                    MinTokens = 1
                    Counter = defaultTokenCounter
                }
                {
                    MaxTokens = 10
                    OverlapTokens = 2
                    MinTokens = 0
                    Counter = defaultTokenCounter
                }
                {
                    MaxTokens = 10
                    OverlapTokens = 2
                    MinTokens = 11
                    Counter = defaultTokenCounter
                }
                {
                    MaxTokens = 6
                    OverlapTokens = 0
                    MinTokens = 1
                    Counter = defaultTokenCounter
                }
                {
                    MaxTokens = 6
                    OverlapTokens = 2
                    MinTokens = 1
                    Counter = defaultTokenCounter
                }
                {
                    MaxTokens = 8
                    OverlapTokens = 3
                    MinTokens = 2
                    Counter = defaultTokenCounter
                }
                {
                    MaxTokens = 12
                    OverlapTokens = 4
                    MinTokens = 3
                    Counter = defaultTokenCounter
                }
                {
                    MaxTokens = 20
                    OverlapTokens = 5
                    MinTokens = 4
                    Counter = defaultTokenCounter
                }
            ]

            for cfg in candidateConfigs do
                let prodValid = Result.isOk (ChunkingConfig.validate cfg)
                let modelValid = Proved.valid_chunking_config (toModelConfig cfg)
                Expect.equal prodValid modelValid (sprintf "ChunkingConfig.validate parity on %A" cfg)

            let validConfigs =
                candidateConfigs
                |> List.filter (fun c -> Result.isOk (ChunkingConfig.validate c))

            let baseCorpus = [
                ""
                "   \t\r\n\u00A0\u2003\u3000  "
                "tiny"
                "Exact single sentence within budget."
                "First sentence. Second sentence! Third question? Fourth [bracketed] starter."
                "CRLF line one.\r\nSecond sentence after CRLF!\r\n\"Quoted third sentence?\" (Parenthesised fourth.)"
                "Oversized opening sentence with many distinct words alpha beta gamma delta epsilon zeta eta theta iota kappa lambda mu nu xi omicron. Short closing sentence."
                "Short lead sentence. Oversized middle sentence alpha beta gamma delta epsilon zeta eta theta iota kappa lambda mu nu xi omicron pi rho sigma tau. Short tail sentence!"
                "No punctuation anywhere just words alpha beta gamma delta epsilon zeta eta theta iota kappa lambda mu nu xi omicron pi rho"
                "SingleSuperLongUnbrokenTokenWithoutAnyWhitespaceAtAll0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"
                "Emoji 🔬🧪 sentence one! Emoji 🚀🛰️ sentence two with surrogate pairs αβγδεζηθικλμνξοπρστ? Final emoji 🌐 check."
                "日本語の文書も正確にスライスされます。Second sentence after CJK full stop? Another ASCII sentence! 日本語とEnglishの混在テキスト alpha beta gamma delta."
                "Unicode\u00A0nbsp and\u2003em-space.\u2002Next sentence after en-space!\u3000Ideographic space starter?"
                "| Metric | Q1 | Q2 | Q3 |\n| --- | --- | --- | --- |\n| Orders | 120 | 145 | 168 |\n| Margin | 18% | 19% | 21% |\nSummary sentence after Markdown table. Follow-up sentence!"
                "```fsharp\nlet f x = x + 1\n```\nSentence after code fence. ```json\n{\"nested\": \"fence\"}\n``` Another sentence after second fence!"
                "Abbreviations like e.g. lowercase do not split. Uppercase Next does split! Decimal 3.14159 stays inside one unit. Capital After period splits."
            ]

            let rng = Random 163901

            let generatedDocs = [
                let atoms = [
                    "Alpha beta gamma."
                    "Delta\r\nepsilon zeta!"
                    "\"Quoted eta theta?\""
                    "[Bracketed iota kappa.]"
                    "Emoji 🧪🔬 lambda mu."
                    "CJK 日本語データ nu xi!"
                    "Oversized run one two three four five six seven eight nine ten eleven twelve thirteen fourteen."
                    "| A | B |\n| 1 | 2 |"
                ]

                for i in 1..12 do
                    let count = 2 + (i % 6)

                    [ for _ in 1..count -> atoms[rng.Next atoms.Length] ]
                    |> String.concat (if i % 2 = 0 then "  " else "\r\n")
            ]

            let allDocs = baseCorpus @ generatedDocs
            let mutable totalRuns = 0

            for doc in allDocs do
                let prodSents = splitBySentenceWithOffsets doc

                let modelSents =
                    Proved.split_sentences_with_offsets doc
                    |> List.map (fun u -> u.unit_text, int u.unit_start, int u.unit_end)

                Expect.equal prodSents modelSents (sprintf "splitBySentenceWithOffsets parity on %A" doc)

                for cfg in validConfigs do
                    totalRuns <- totalRuns + 1

                    let prodPieces = splitByTokensWithSpans cfg doc

                    let modelCount (s: string) : bigint = Proved.heuristic_count_tokens s

                    let modelPieces =
                        Proved.split_by_tokens_with_spans (toModelConfig cfg) modelCount doc
                        |> List.map ofModelPiece

                    Expect.equal
                        prodPieces
                        modelPieces
                        (sprintf
                            "splitByTokensWithSpans parity (Max=%d, Overlap=%d, Min=%d) on %A"
                            cfg.MaxTokens
                            cfg.OverlapTokens
                            cfg.MinTokens
                            doc)

                    let mutable prevStart = 0

                    for piece in prodPieces do
                        match piece.Span with
                        | None -> failtestf "valid config emitted Span = None on %A" doc
                        | Some sp ->
                            Expect.isTrue
                                (SourceSpan.resolvesIn doc sp)
                                (sprintf
                                    "emitted span [%d, %d) must resolve exactly in source"
                                    sp.StartOffset
                                    sp.EndOffset)

                            Expect.equal
                                (doc.Substring(sp.StartOffset, sp.EndOffset - sp.StartOffset))
                                sp.Text
                                "exact Substring slice equality"

                            Expect.isGreaterThanOrEqual
                                sp.StartOffset
                                prevStart
                                "monotone non-decreasing StartOffset across emitted chunks"

                            prevStart <- sp.StartOffset

            Expect.isGreaterThanOrEqual
                totalRuns
                120
                "at least 120 adversarial document x config chunking runs executed"

        testCase
            "citation normaliser agrees with the Custard oracle and ICitationNormaliser bridge over 140+ adversarial inputs, policies, and second-pass idempotence"
        <| fun () ->
            let policies = [ Strict; LenientNormalise; Off ]

            let fixedInputs = [
                0, ""
                3, ""
                0, "Plain text with no citations at all."
                3, "Already canonical [¹], [²], and [³]."
                12, "Double-digit canonical [10], [11], [12] and phantom [13]."
                3, "Leading-zero non-canonical [01], [002], [010] and zero [0], (0), ^0, Source 0."
                3,
                "Out-of-range bracketed and parenthesised superscripts [⁴], [⁹], (⁴), (⁹) alongside valid (¹) and [²]."
                3,
                "Overflow-width digits [999999999999999999999999999], (999999999999999999999), ^999999999999999999999, Source 999999999999999999999."
                3, "Int32 boundary [2147483647] and [2147483648]."
                3, "Deletion-coalescing nested phantoms: [4(5)], [9(8(7))], ([4]), [(4)], [4^5], ^4(5), [Source 4]."
                3, "Deletion-coalescing producing valid index after strip: [1(5)] and (2[6]) and [⁴1]."
                3, "Word-boundary sensitivity: MySource 1, Source_2, resource 4, ^1abc, ^²x, Source 1a, Source 2."
                3,
                "Case-insensitive and Unicode-whitespace Source labels: source\t1, SOURCE\r\n2, SoUrCe\u00A03, source\u30004, Source   ²."
                3,
                "Bare superscripts ¹²³⁴⁵⁶⁷⁸⁹ adjacent, at start ⁴text, at end text⁹, and inside emoji 🔬⁴🧪 / CJK 日本語⁴."
                3, "Unclosed or malformed brackets: [1, (2, [¹, (⁴, [], (), ^, Source , Source abc, [1a], (2b)."
                1,
                "Single-source boundary: [1], [¹], (1), (¹), ^1, ^¹, Source 1, ¹ vs [2], [²], (2), (²), ^2, Source 2, ²."
                9, "Nine-source superscript ceiling: (9) -> [⁹], [9] -> [⁹], [10] -> phantom, (10) -> phantom."
                10,
                "Ten-source transition: [9] -> [⁹], [10] -> [10] (already canonical), (10) -> [10] (1 event), [11] -> phantom."
            ]

            let rng = Random 163902

            let tokens = [
                "[0]"
                "[1]"
                "[3]"
                "[4]"
                "[04]"
                "[10]"
                "[12]"
                "[9999999999999999]"
                "[¹]"
                "[³]"
                "[⁴]"
                "[⁹]"
                "(0)"
                "(1)"
                "(3)"
                "(4)"
                "(12)"
                "(¹)"
                "(⁴)"
                "^0"
                "^1"
                "^4"
                "^12"
                "^¹"
                "^⁴"
                "^4x"
                "Source 0"
                "Source 1"
                "source\t3"
                "SOURCE 4"
                "Source ⁴"
                "MySource 4"
                "¹"
                "³"
                "⁴"
                "⁹"
                "["
                "]"
                "("
                ")"
                "^"
                "4"
                "5"
                " prose "
                "\r\n"
                "🔬"
                "日本語"
            ]

            let generatedInputs = [
                for i in 1..130 do
                    let srcCount = [| 0; 1; 3; 9; 12 |][i % 5]
                    let len = 3 + (i % 8)

                    let text = [ for _ in 1..len -> tokens[rng.Next tokens.Length] ] |> String.concat ""

                    srcCount, text
            ]

            let allCases = fixedInputs @ generatedInputs
            let mutable evaluated = 0

            for (srcCount, inputText) in allCases do
                let sources = makeSources srcCount

                for policy in policies do
                    evaluated <- evaluated + 1

                    let kernelRes =
                        CitationNormaliserKernel.normaliseCitations srcCount policy inputText

                    let prodRes = normalise sources policy inputText

                    let modelRes =
                        Proved.normalise_citations (bigint srcCount) (toModelPolicy policy) inputText
                        |> ofModelKernelResult

                    Expect.equal
                        kernelRes
                        modelRes
                        (sprintf
                            "Kernel vs Custard oracle mismatch (sources=%d, policy=%A, text=%A)"
                            srcCount
                            policy
                            inputText)

                    Expect.equal
                        prodRes
                        (CitationNormaliserKernel.toPublicResult modelRes)
                        (sprintf
                            "Public normalise vs Custard oracle mismatch (sources=%d, policy=%A, text=%A)"
                            srcCount
                            policy
                            inputText)

                    // Also exercise the ICitationNormaliser DI bridge (`CitationNormaliserImpl`).
                    let counters = CitationNormaliserImpl.RollingCitationCounters() :> ICitationCounters
                    let bridge = CitationNormaliserImpl.create policy counters
                    let bridged = bridge.Normalise(sources, inputText, "test-provider", "test-model")
                    Expect.equal bridged.Text prodRes.Text "ICitationNormaliser bridge text parity"

                    Expect.equal
                        bridged.Normalisations
                        prodRes.Normalisations
                        "ICitationNormaliser bridge normalisations parity"

                    Expect.equal bridged.Strips prodRes.Strips "ICitationNormaliser bridge strips parity"

                    Expect.equal
                        bridged.UnverifiedTags
                        prodRes.UnverifiedTags
                        "ICitationNormaliser bridge unverified parity"

                    match policy with
                    | Off ->
                        Expect.equal prodRes.Text inputText "Off policy is exact identity"
                        Expect.isEmpty prodRes.Events "Off policy emits zero events"
                    | Strict
                    | LenientNormalise ->
                        Expect.isFalse
                            (hasSurvivingPhantomOrDrift srcCount prodRes.Text)
                            (sprintf
                                "No phantom or unnormalised marker may survive under %A (sources=%d, in=%A, out=%A)"
                                policy
                                srcCount
                                inputText
                                prodRes.Text)

                        let secondPass = normalise sources policy prodRes.Text
                        Expect.equal secondPass.Text prodRes.Text "second pass is strictly idempotent on Text"
                        Expect.isEmpty secondPass.Events "second pass emits zero Events"
                        Expect.equal secondPass.Normalisations 0 "second pass Normalisations = 0"
                        Expect.equal secondPass.Strips 0 "second pass Strips = 0"
                        Expect.equal secondPass.UnverifiedTags 0 "second pass UnverifiedTags = 0"

            Expect.isGreaterThanOrEqual
                allCases.Length
                140
                "at least 140 distinct normaliser inputs tested across all 3 policies"

            Expect.isGreaterThanOrEqual evaluated 420 "at least 420 normaliser differential runs executed"

        testCase
            "hash-pinned upload and declared-file knowledge citation resolution agree with the Custard oracle over 100+ adversarial lifecycle, mutation, audience, and scope cases"
        <| fun () ->
            let hA = shaHex 'a'
            let hB = shaHex 'b'
            let hC = shaHex 'c'
            let hD = shaHex 'd'

            let openUploadsCol: KnowledgeCollection = {
                Id = "team-uploads"
                DisplayName = "Team uploads"
                Description = "Scoped uploaded documents."
                Sources = [ KnowledgeCollectionSource.Uploads "team-uploads" ]
                Audience = KnowledgeCollectionAudience.Authenticated
            }

            let restrictedUploadsCol: KnowledgeCollection = {
                Id = "restricted-uploads"
                DisplayName = "Restricted uploads"
                Description = "Role-gated uploaded documents."
                Sources = [ KnowledgeCollectionSource.Uploads "restricted-uploads" ]
                Audience = KnowledgeCollectionAudience.Scope [ "reviewer" ]
            }

            let openFilesCol: KnowledgeCollection = {
                Id = "handbook-files"
                DisplayName = "Handbook files"
                Description = "Declared composition files."
                Sources = [
                    KnowledgeCollectionSource.Files [
                        {
                            Source = "knowledge/handbook.md"
                            ContentHash = "sha256:" + hA
                        }
                        {
                            Source = "knowledge/guide.md"
                            ContentHash = "sha256:" + hC
                        }
                    ]
                ]
                Audience = KnowledgeCollectionAudience.Authenticated
            }

            let restrictedFilesCol: KnowledgeCollection = {
                Id = "restricted-files"
                DisplayName = "Restricted files"
                Description = "Role-gated declared files."
                Sources = [
                    KnowledgeCollectionSource.Files [
                        {
                            Source = "knowledge/board.md"
                            ContentHash = "sha256:" + hD
                        }
                    ]
                ]
                Audience = KnowledgeCollectionAudience.Scope [ "reviewer" ]
            }

            let colSet: KnowledgeCollectionSet = {
                Collections = [ openUploadsCol; restrictedUploadsCol; openFilesCol; restrictedFilesCol ]
                Files = [
                    {
                        CollectionId = "handbook-files"
                        File = {
                            Source = "knowledge/handbook.md"
                            ContentHash = "sha256:" + hA
                        }
                        Path = "knowledge/handbook.md"
                    }
                    {
                        CollectionId = "handbook-files"
                        File = {
                            Source = "knowledge/guide.md"
                            ContentHash = "sha256:" + hC
                        }
                        Path = "knowledge/guide.md"
                    }
                    {
                        CollectionId = "restricted-files"
                        File = {
                            Source = "knowledge/board.md"
                            ContentHash = "sha256:" + hD
                        }
                        Path = "knowledge/board.md"
                    }
                ]
            }

            let closedCols: KnowledgeCitationKernel.ClosedCollectionDecl list = [
                {
                    Id = "team-uploads"
                    HasFiles = false
                    HasUploads = true
                    DeclaredHashes = []
                }
                {
                    Id = "restricted-uploads"
                    HasFiles = false
                    HasUploads = true
                    DeclaredHashes = []
                }
                {
                    Id = "handbook-files"
                    HasFiles = true
                    HasUploads = false
                    DeclaredHashes = [ hA; hC ]
                }
                {
                    Id = "restricted-files"
                    HasFiles = true
                    HasUploads = false
                    DeclaredHashes = [ hD ]
                }
            ]

            let plainReader = KnowledgeCitation.readerOf "analyst-1"

            let reviewerReader = {
                KnowledgeCitation.readerOf "reviewer-1" with
                    TokenRoles = [ "reviewer" ]
            }

            let scopeAUploads = [
                makeKnowledgeDoc "up-live-v1" "report.pdf" (Some hA) 1 4 (Complete 4) UploadedFile []
                makeKnowledgeDoc "up-mutated-v1" "mutated.pdf" (Some hB) 1 4 (Complete 4) UploadedFile []
                makeKnowledgeDoc "up-superseded-v3" "roadmap.pdf" (Some hC) 3 5 (Complete 5) UploadedFile []
                makeKnowledgeDoc "up-failed" "broken.pdf" (Some hA) 1 4 (Failed "parse error") UploadedFile []
                makeKnowledgeDoc "up-rejected" "rejected.pdf" (Some hA) 1 4 (UploadRejected "too large") UploadedFile []
                makeKnowledgeDoc "up-nohash" "unpinned.pdf" None 1 4 (Complete 4) UploadedFile []
                makeKnowledgeDoc
                    "up-note"
                    "note.md"
                    (Some hA)
                    1
                    2
                    (Complete 2)
                    (Note {
                        Title = "Note"
                        Author = "u"
                        CreatedAt = DateTimeOffset.UnixEpoch
                        LastEditedAt = None
                    })
                    []
                makeKnowledgeDoc
                    "up-narrative"
                    "narrative.md"
                    (Some hA)
                    1
                    2
                    (Complete 2)
                    (FromNarrative {
                        ModuleId = "analytics"
                        PageRoute = None
                        SettingsKey = "k1"
                        SettingsDisplay = []
                        GeneratedAt = DateTimeOffset.UnixEpoch
                    })
                    []
            ]

            // Distinct scope B uploads container — cross-scope citation probes against scope B must not see scope A's `up-live-v1`.
            let scopeBUploads = [
                makeKnowledgeDoc "up-other-scope" "other.pdf" (Some hD) 1 3 (Complete 3) UploadedFile []
            ]

            let projectUpload (d: KnowledgeDocument) : KnowledgeCitationKernel.ClosedKnowledgeDoc = {
                Id = d.Id
                FileName = d.FileName
                Version = d.Version
                ChunkCount = d.ChunkCount
                ContentHash = d.ContentHash
                IsLive =
                    match d.Status with
                    | Failed _
                    | UploadRejected _ -> false
                    | _ -> true
                IsUploadedFile =
                    match d.Source with
                    | UploadedFile -> true
                    | _ -> false
                HasCollectionTag = false
            }

            let malformedIds = [
                ""
                "not-a-ref"
                "team-uploads/up-live-v1@1#0" // missing ~sha256 for upload
                "team-uploads/up-live-v1@0~" + hA + "#0" // version 0 rejected by grammar
                "team-uploads/up-live-v1@-1~" + hA + "#0"
                "team-uploads/up-live-v1@1~not64hex#0"
                "team-uploads/up-live-v1@1~" + hA.ToUpperInvariant() + "#0" // uppercase hex rejected
                "team-uploads/up-live-v1@1~" + hA + "#-1"
                "UPPERCASE/up-live-v1@1~" + hA + "#0"
            ]

            let mutable totalChecks = 0

            for badId in malformedIds do
                totalChecks <- totalChecks + 1
                let prod = KnowledgeCitation.resolveUpload colSet scopeAUploads plainReader badId
                Expect.equal prod CitableReferenceUnresolved (sprintf "malformed upload id %A must be Unresolved" badId)

            let pinnedIds = [
                for colId in [ "team-uploads"; "restricted-uploads"; "handbook-files"; "unknown-col" ] do
                    for docId in
                        [
                            "up-live-v1"
                            "up-mutated-v1"
                            "up-superseded-v3"
                            "up-failed"
                            "up-rejected"
                            "up-nohash"
                            "up-note"
                            "up-narrative"
                            "missing-doc"
                        ] do
                        yield sprintf "%s/%s@1~%s#0" colId docId hA

                // Version, locator, and hash boundary probes on live / superseded / mutated documents:
                yield sprintf "team-uploads/up-live-v1@1~%s#3" hA // last valid chunk (ChunkCount = 4)
                yield sprintf "team-uploads/up-live-v1@1~%s#4" hA // locator == ChunkCount -> Unresolved
                yield sprintf "team-uploads/up-live-v1@1~%s#99" hA // locator > ChunkCount -> Unresolved
                yield sprintf "team-uploads/up-live-v1@2~%s#0" hA // future version > doc.Version -> Unresolved
                yield sprintf "team-uploads/up-live-v1@1~%s#0" hB // wrong hash at current version -> Unresolved
                yield sprintf "team-uploads/up-superseded-v3@1~%s#0" hA // v1 < live v3 -> Superseded with v3~hC
                yield sprintf "team-uploads/up-superseded-v3@2~%s#99" hB // v2 < live v3 -> Superseded even if old locator differed
                yield sprintf "team-uploads/up-superseded-v3@3~%s#0" hC // v3 == live v3 with matching hC -> Current
                yield sprintf "team-uploads/up-superseded-v3@3~%s#0" hA // v3 == live v3 with stale hash -> Unresolved
                yield sprintf "team-uploads/up-superseded-v3@4~%s#0" hC // v4 > live v3 -> Unresolved
            ]

            for reader in [ plainReader; reviewerReader ] do
                let admits (colId: string) =
                    match colSet.Collections |> List.tryFind (fun c -> c.Id = colId) with
                    | None -> false
                    | Some c -> KnowledgeCollection.admits reader c.Audience

                for uploads in [ scopeAUploads; scopeBUploads ] do
                    let closedUploads = uploads |> List.map projectUpload
                    let modelCols = closedCols |> List.map toModelCollection
                    let modelUploads = closedUploads |> List.map toModelDoc

                    for id in pinnedIds do
                        totalChecks <- totalChecks + 1
                        let prodRes = KnowledgeCitation.resolveUpload colSet uploads reader id
                        let parsed = PinnedKnowledgeReference.tryParse id

                        let modelRes =
                            Proved.resolve_pinned_upload
                                admits
                                modelCols
                                modelUploads
                                (parsed |> Option.map toModelPinnedRef |> toModelOpt)
                            |> ofModelResolution

                        Expect.equal prodRes modelRes (sprintf "resolveUpload vs Custard oracle mismatch on id=%A" id)

            // Explicit relational withholding noninterference check: an unadmitted reader on
            // `restricted-uploads` receives the exact same `CitableReferenceWithheld` regardless
            // of whether the upload container is empty, holds matching bytes, or holds superseded bytes.
            let restrictedRef = sprintf "restricted-uploads/up-live-v1@1~%s#0" hA

            let withheldEmpty =
                KnowledgeCitation.resolveUpload colSet [] plainReader restrictedRef

            let withheldScopeA =
                KnowledgeCitation.resolveUpload colSet scopeAUploads plainReader restrictedRef

            let withheldScopeB =
                KnowledgeCitation.resolveUpload colSet scopeBUploads plainReader restrictedRef

            Expect.equal
                withheldEmpty
                (CitableReferenceWithheld "knowledge-collection:restricted-uploads")
                "withheld on empty"

            Expect.equal withheldScopeA withheldEmpty "withheld blind to matching upload list"
            Expect.equal withheldScopeB withheldEmpty "withheld blind to other-scope upload list"

            // Cross-scope isolation check: `team-uploads/up-live-v1@1~hA#0` is Current in Scope A and Unresolved in Scope B.
            let scopeARef = sprintf "team-uploads/up-live-v1@1~%s#0" hA

            Expect.equal
                (KnowledgeCitation.resolveUpload colSet scopeAUploads plainReader scopeARef)
                (CitableReferenceCurrent([ "report.pdf" ], None))
                "Current in owning upload scope"

            Expect.equal
                (KnowledgeCitation.resolveUpload colSet scopeBUploads plainReader scopeARef)
                CitableReferenceUnresolved
                "Unresolved in non-owning upload scope"

            // Direct kernel boundary check for invalid struct fields (`Version <= 0`, `Locator < 0`, `ContentHash = ""`).
            for badStruct in
                [
                    {
                        Reference = {
                            CollectionId = "team-uploads"
                            DocumentId = "up-live-v1"
                            Version = 0
                            Locator = 0
                        }
                        ContentHash = hA
                    }
                    {
                        Reference = {
                            CollectionId = "team-uploads"
                            DocumentId = "up-live-v1"
                            Version = -2
                            Locator = 0
                        }
                        ContentHash = hA
                    }
                    {
                        Reference = {
                            CollectionId = "team-uploads"
                            DocumentId = "up-live-v1"
                            Version = 1
                            Locator = -1
                        }
                        ContentHash = hA
                    }
                    {
                        Reference = {
                            CollectionId = "team-uploads"
                            DocumentId = "up-live-v1"
                            Version = 1
                            Locator = 0
                        }
                        ContentHash = ""
                    }
                ] do
                totalChecks <- totalChecks + 1
                let closedUploads = scopeAUploads |> List.map projectUpload

                let kernelOut =
                    KnowledgeCitationKernel.resolvePinnedUpload
                        (fun _ -> true)
                        closedCols
                        closedUploads
                        (Some badStruct)

                let modelOut =
                    Proved.resolve_pinned_upload
                        (fun _ -> true)
                        (closedCols |> List.map toModelCollection)
                        (closedUploads |> List.map toModelDoc)
                        (Proved.OSome(toModelPinnedRef badStruct))
                    |> ofModelResolution

                Expect.equal kernelOut CitableReferenceUnresolved "invalid struct fields fail closed"
                Expect.equal kernelOut modelOut "kernel vs Custard parity on out-of-grammar struct"

            // Declared-file `KnowledgeCitation.resolve` differential checks against `Proved.resolve_declared_file`.
            let declaredDocs = [
                makeKnowledgeDoc "doc-handbook" "handbook.md" (Some hA) 1 3 (Complete 3) UploadedFile [
                    KnowledgeCollection.tagOf "handbook-files"
                ]
                makeKnowledgeDoc "doc-old-guide" "guide.md" (Some hB) 1 3 (Complete 3) UploadedFile [
                    KnowledgeCollection.tagOf "handbook-files"
                ]
                makeKnowledgeDoc "doc-guide-v2" "guide.md" (Some hC) 2 3 (Complete 3) UploadedFile [
                    KnowledgeCollection.tagOf "handbook-files"
                ]
                makeKnowledgeDoc "doc-board" "board.md" (Some hD) 1 2 (Complete 2) UploadedFile [
                    KnowledgeCollection.tagOf "restricted-files"
                ]
            ]

            let declaredIds = [
                "handbook-files/doc-handbook@1#0"
                "handbook-files/doc-handbook@1#3"
                "handbook-files/doc-handbook@2#0"
                "handbook-files/doc-old-guide@1#0"
                "handbook-files/doc-guide-v2@1#0"
                "handbook-files/doc-guide-v2@2#0"
                "restricted-files/doc-board@1#0"
                "team-uploads/doc-handbook@1#0"
                "unknown/doc-handbook@1#0"
            ]

            for reader in [ plainReader; reviewerReader ] do
                let admits (colId: string) =
                    match colSet.Collections |> List.tryFind (fun c -> c.Id = colId) with
                    | None -> false
                    | Some c -> KnowledgeCollection.admits reader c.Audience

                for id in declaredIds do
                    totalChecks <- totalChecks + 1
                    let prodRes = KnowledgeCitation.resolve colSet declaredDocs reader id
                    let parsed = KnowledgeReference.tryParse id

                    let tagOpt =
                        parsed |> Option.map (fun r -> KnowledgeCollection.tagOf r.CollectionId)

                    let modelDocs =
                        declaredDocs
                        |> List.map (fun d ->
                            toModelDoc {
                                Id = d.Id
                                FileName = d.FileName
                                Version = d.Version
                                ChunkCount = d.ChunkCount
                                ContentHash = d.ContentHash
                                IsLive = true
                                IsUploadedFile = true
                                HasCollectionTag =
                                    match tagOpt with
                                    | None -> false
                                    | Some t -> List.contains t d.Tags
                            })

                    let modelRes =
                        Proved.resolve_declared_file
                            admits
                            (closedCols |> List.map toModelCollection)
                            modelDocs
                            (parsed |> Option.map toModelRef |> toModelOpt)
                        |> ofModelResolution

                    Expect.equal prodRes modelRes (sprintf "resolve declared file parity on %A" id)

            Expect.isGreaterThanOrEqual
                totalChecks
                100
                "at least 100 knowledge citation resolution differential cases executed"

        testCase
            "go-red mutant 1: off-by-one SourceSpan EndOffset + 1 is caught by SourceSpan.resolvesIn and the Custard span differential"
        <| fun () ->
            let src = "First grounded sentence. Second grounded sentence."

            let cfg = {
                ChunkingConfig.defaults with
                    MaxTokens = 6
                    OverlapTokens = 2
                    MinTokens = 1
            }

            let honestPieces = splitByTokensWithSpans cfg src

            let modelPieces =
                Proved.split_by_tokens_with_spans (toModelConfig cfg) Proved.heuristic_count_tokens src
                |> List.map ofModelPiece

            Expect.equal honestPieces modelPieces "honest chunker agrees with Custard oracle"
            Expect.isNonEmpty honestPieces "non-empty chunks emitted"

            // Off-by-one span-end mutant (`EndOffset + 1` without re-slicing or past `src.Length`):
            let offByOneMutantPieces =
                honestPieces
                |> List.map (fun p ->
                    match p.Span with
                    | None -> p
                    | Some sp -> {
                        p with
                            Span = Some { sp with EndOffset = sp.EndOffset + 1 }
                      })

            Expect.notEqual
                offByOneMutantPieces
                modelPieces
                "Custard span differential catches off-by-one EndOffset + 1 mutant"

            let anyResolves =
                offByOneMutantPieces
                |> List.exists (fun p ->
                    match p.Span with
                    | None -> false
                    | Some sp -> SourceSpan.resolvesIn src sp)

            Expect.isFalse anyResolves "every off-by-one mutant span is rejected by SourceSpan.resolvesIn"

        testCase
            "go-red mutant 2: pre-fix regex normaliser leaving phantom [⁴] unstripped over 3 sources is caught by the Custard normaliser differential"
        <| fun () ->
            // Reproduces the exact pre-Phase-1639 regex bug: `bracketDigit` only matched ASCII `\d+`
            // and `bareSuperscript` used `(?<![\[\(])([¹²³⁴⁵⁶⁷⁸⁹])(?!\])`, leaving `[⁴]` and `(⁴)` untouched!
            let legacyBuggyNormaliseStrict (sourceCount: int) (input: string) : string =
                let bracketAscii = Regex(@"\[(\d+)\]")
                let parenAscii = Regex(@"\((\d+)\)")
                let bareSup = Regex(@"(?<![\[\(])([¹²³⁴⁵⁶⁷⁸⁹])(?!\])")

                let step1 =
                    bracketAscii.Replace(
                        input,
                        MatchEvaluator(fun m ->
                            let d = Int32.Parse(m.Groups[1].Value)

                            if d >= 1 && d <= sourceCount then
                                canonicalMarker d
                            else
                                UnverifiedTag)
                    )

                let step2 =
                    parenAscii.Replace(
                        step1,
                        MatchEvaluator(fun m ->
                            let d = Int32.Parse(m.Groups[1].Value)

                            if d >= 1 && d <= sourceCount then
                                canonicalMarker d
                            else
                                UnverifiedTag)
                    )

                bareSup.Replace(
                    step2,
                    MatchEvaluator(fun m ->
                        let d = "¹²³⁴⁵⁶⁷⁸⁹".IndexOf(m.Value[0]) + 1

                        if d >= 1 && d <= sourceCount then
                            canonicalMarker d
                        else
                            UnverifiedTag)
                )

            let probe =
                "Supported claim [¹] and hallucinated superscript citations [⁴] and (⁴)."

            let sources = makeSources 3
            let mutantOut = legacyBuggyNormaliseStrict 3 probe
            let prodOut = (normalise sources Strict probe).Text
            let oracleOut = (Proved.normalise_citations 3I Proved.PolStrict probe).norm_text

            Expect.equal prodOut oracleOut "shipped normaliser agrees with Custard oracle on [⁴] and (⁴)"

            Expect.equal
                prodOut
                "Supported claim [¹] and hallucinated superscript citations [unverified] and [unverified]."
                "phantoms tagged"

            Expect.isTrue
                (mutantOut.Contains "[⁴]" && mutantOut.Contains "(⁴)")
                "legacy regex mutant leaks phantom [⁴] and (⁴)"

            Expect.isTrue (hasSurvivingPhantomOrDrift 3 mutantOut) "phantom detector flags mutant output"
            Expect.notEqual mutantOut oracleOut "Custard normaliser differential catches unstripped [⁴] phantom mutant"

        testCase
            "go-red mutant 3: version-only upload resolver ignoring ~sha256 on mutated bytes at unchanged Version is caught by the Custard resolution differential"
        <| fun () ->
            let origSha = shaHex 'a'
            let mutatedSha = shaHex 'b'

            let uploadsCol: KnowledgeCollection = {
                Id = "team-uploads"
                DisplayName = "Team uploads"
                Description = "Scoped uploaded documents."
                Sources = [ KnowledgeCollectionSource.Uploads "team-uploads" ]
                Audience = KnowledgeCollectionAudience.Authenticated
            }

            let colSet: KnowledgeCollectionSet = {
                Collections = [ uploadsCol ]
                Files = []
            }

            // Document bytes mutated in storage (`ContentHash = Some mutatedSha`) while `Version` stayed `1`.
            let mutatedUpload =
                makeKnowledgeDoc "doc-policy" "policy.pdf" (Some mutatedSha) 1 4 (Complete 4) UploadedFile []

            let reader = KnowledgeCitation.readerOf "analyst-1"
            let citedId = sprintf "team-uploads/doc-policy@1~%s#0" origSha

            // Buggy version-only upload resolver that checks `Version` and `Locator < ChunkCount` while ignoring `~sha256`:
            let versionOnlyMutantResolve (uploads: KnowledgeDocument list) (id: string) : CitableReferenceResolution =
                match PinnedKnowledgeReference.tryParse id with
                | None -> CitableReferenceUnresolved
                | Some pinned ->
                    match uploads |> List.tryFind (fun d -> d.Id = pinned.Reference.DocumentId) with
                    | Some doc when
                        pinned.Reference.Version = doc.Version
                        && pinned.Reference.Locator < doc.ChunkCount
                        ->
                        CitableReferenceCurrent([ doc.FileName ], None)
                    | _ -> CitableReferenceUnresolved

            let mutantVerdict = versionOnlyMutantResolve [ mutatedUpload ] citedId

            let prodVerdict =
                KnowledgeCitation.resolveUpload colSet [ mutatedUpload ] reader citedId

            let oracleVerdict =
                Proved.resolve_pinned_upload
                    (fun _ -> true)
                    [
                        {
                            Proved.col_id = "team-uploads"
                            col_has_files = false
                            col_has_uploads = true
                            col_declared_hashes = []
                        }
                    ]
                    [
                        {
                            Proved.kdoc_id = "doc-policy"
                            kdoc_file_name = "policy.pdf"
                            kdoc_version = 1I
                            kdoc_chunk_count = 4I
                            kdoc_content_hash = Proved.OSome mutatedSha
                            kdoc_is_live = true
                            kdoc_is_uploaded_file = true
                            kdoc_has_collection_tag = false
                        }
                    ]
                    (PinnedKnowledgeReference.tryParse citedId
                     |> Option.map toModelPinnedRef
                     |> toModelOpt)
                |> ofModelResolution

            Expect.equal
                prodVerdict
                CitableReferenceUnresolved
                "hash mismatch at unchanged Version must resolve Unresolved"

            Expect.equal prodVerdict oracleVerdict "shipped upload resolver agrees with Custard oracle"

            Expect.equal
                mutantVerdict
                (CitableReferenceCurrent([ "policy.pdf" ], None))
                "version-only mutant falsely reports Current"

            Expect.notEqual mutantVerdict oracleVerdict "Custard resolution differential catches version-only mutant"
    ]