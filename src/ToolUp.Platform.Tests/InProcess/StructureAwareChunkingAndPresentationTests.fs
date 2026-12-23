// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.StructureAwareChunkingAndPresentationTests

open System
open System.IO
open System.Text
open System.Threading
open Expecto
open DocumentFormat.OpenXml
open DocumentFormat.OpenXml.Packaging
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.AI
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Narrative
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Facts
open ToolUp.Facts.Presentation
open ToolUp.RAG.Chunking
open ToolUp.RAG.IngestionTypes
open ToolUp.RAG.InMemoryBM25Index
open ToolUp.RAG.InMemoryVectorStore
open ToolUp.RAG.RetrievalPipeline
open SharedTypes
open KnowledgeBase.ServerExtractors
open KnowledgeBase.ServerApiDeps
open KnowledgeBase.ServerApiNarrative

// ─── Helpers ──────────────────────────────────────────────────────────

let private noOpOcr = ToolUp.RAG.NoOpDocUnderstanding.createOcrProvider ()
let private noOpTables = ToolUp.RAG.NoOpDocUnderstanding.createTableExtractor ()

let private assertSpanResolvesIn (label: string) (source: string) (span: SourceSpan) =
    Expect.isGreaterThanOrEqual span.StartOffset 0 (sprintf "%s: StartOffset >= 0" label)
    Expect.isGreaterThan span.EndOffset span.StartOffset (sprintf "%s: EndOffset > StartOffset" label)
    Expect.isLessThanOrEqual span.EndOffset source.Length (sprintf "%s: EndOffset <= source.Length" label)

    let expectedSlice =
        source.Substring(span.StartOffset, span.EndOffset - span.StartOffset)

    Expect.equal expectedSlice span.Text (sprintf "%s: source.Substring(Start, End - Start) = Span.Text" label)
    Expect.isTrue (SourceSpan.resolvesIn source span) (sprintf "%s: SourceSpan.resolvesIn holds" label)

/// Deterministic bag-of-words embedder that ALSO counts every embedding call,
/// so tests verify non-searchable parent section containers are never embedded.
type private CountingLexicalEmbedder() =
    let dims = 32
    let mutable calls = 0
    let embeddedTexts = ResizeArray<string>()

    let embedOne (text: string) =
        let v = Array.zeroCreate<float32> dims

        for word in
            text
                .ToLowerInvariant()
                .Split(
                    [| ' '; '\t'; '\r'; '\n'; ','; '.'; '|'; ':'; '-'; '#'; '"'; '['; ']' |],
                    StringSplitOptions.RemoveEmptyEntries
                ) do
            let h = word |> Seq.fold (fun acc c -> (acc * 31 + int c) % 1_000_003) 11
            v[h % dims] <- v[h % dims] + 1.0f

        let norm = v |> Array.sumBy (fun x -> x * x) |> sqrt

        if norm = 0.0f then
            v
        else
            v |> Array.map (fun x -> x / norm)

    member _.EmbedCallTexts = embeddedTexts |> Seq.toList
    member _.TotalCalls = calls

    interface IEmbeddingProvider with
        member _.ProviderId = "test"
        member _.ModelId = "counting-lexical-32"
        member _.Dimensions = dims

        member _.GenerateEmbedding text = async {
            Interlocked.Increment(&calls) |> ignore
            lock embeddedTexts (fun () -> embeddedTexts.Add text)
            return embedOne text
        }

        member _.GenerateEmbeddings texts = async {
            Interlocked.Increment(&calls) |> ignore

            let arr = texts |> Seq.toArray

            lock embeddedTexts (fun () ->
                for t in arr do
                    embeddedTexts.Add t)

            return arr |> Array.map embedOne
        }

let private buildDocxBytes (configure: Wordprocessing.Body -> unit) : byte[] =
    use stream = new MemoryStream()

    do
        use doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document)
        let main = doc.AddMainDocumentPart()
        main.Document <- Wordprocessing.Document()
        let body = Wordprocessing.Body()
        configure body
        main.Document.AppendChild body |> ignore
        main.Document.Save()

    stream.ToArray()

let private docxPara (styleId: string option) (text: string) =
    let p = Wordprocessing.Paragraph()

    styleId
    |> Option.iter (fun id ->
        let pPr = Wordprocessing.ParagraphProperties()
        pPr.ParagraphStyleId <- Wordprocessing.ParagraphStyleId(Val = StringValue id)
        p.AppendChild pPr |> ignore)

    let run = Wordprocessing.Run()

    run.AppendChild(Wordprocessing.Text(Text = text, Space = EnumValue SpaceProcessingModeValues.Preserve))
    |> ignore

    p.AppendChild run |> ignore
    p

let private docxTable (rows: string list list) =
    let tbl = Wordprocessing.Table()

    for row in rows do
        let tr = Wordprocessing.TableRow()

        for cell in row do
            let tc = Wordprocessing.TableCell()
            tc.AppendChild(docxPara None cell) |> ignore
            tr.AppendChild tc |> ignore

        tbl.AppendChild tr |> ignore

    tbl

let private noNotifications =
    { new INotificationChannel with
        member _.Publish(_, _) = async.Return()

        member _.Subscribe(_, _) =
            async.Return Unchecked.defaultof<NotificationSubscriptionId>

        member _.Unsubscribe _ = async.Return()
    }

let private mkKbDeps
    (storage: IBlobStorage)
    (queue: IngestionQueue)
    (gate: ICitationDisclosureGate option)
    (scope: ResolvedScope)
    : KnowledgeApiDeps =
    let services = ServiceCollection()
    services.AddSingleton<IBlobStorage>(storage) |> ignore
    services.AddSingleton<INotificationChannel>(noNotifications) |> ignore
    services.AddSingleton<IngestionQueue>(queue) |> ignore

    gate
    |> Option.iter (fun g -> services.AddSingleton<ICitationDisclosureGate>(g) |> ignore)

    let sp = services.BuildServiceProvider()
    KnowledgeApiDeps.resolveFrom sp scope None "author-1"

let private day (d: int) =
    DateTime(2026, 10, d, 0, 0, 0, DateTimeKind.Utc)

let private seriesPoint (subject: string) (d: int) (value: decimal option) (withheld: bool) : FactSeriesPoint = {
    Subject = "region/" + subject
    SubjectPath = [ subject ]
    PeriodFrom = day d
    PeriodTo = day (d + 1)
    PeriodLabel = None
    Value = if withheld then None else value
    Rendering =
        if withheld then
            None
        else
            value |> Option.map (sprintf "$%M")
    FactId = sprintf "fact-%s-%d" subject d
    AsOf = day 20
    Freshness = "fresh"
    Withheld = withheld
}

let private buildRegionalBlock () =
    let request: PresentationRequest = {
        Kind = PresentationKind.Breakdown
        TableId = "operations.regional"
        Metrics = [ "throughput" ]
        SubjectPrefix = []
        SubjectLevel = Some "region"
        Period = PresentationPeriod.Ending(day 3, 1)
        CompareTo = None
        Title = Some "Regional Throughput Breakdown"
        Annotations = [
            {
                On = day 3
                Label = "Scheduled maintenance window"
            }
        ]
        View = None
    }

    let s: FactSeries = {
        TableId = "operations.regional"
        Metric = "throughput"
        SubjectPrefix = []
        SubjectLevel = "region"
        PeriodFrom = day 3
        PeriodTo = day 4
        DisplayFormat = ""
        RollUp = ""
        Points = [
            seriesPoint "north" 3 (Some 420m) false
            seriesPoint "south" 3 (Some 315m) false
            seriesPoint "west" 3 None true
        ]
        MaxPoints = 2000
        WithheldCount = 1
        Withheld = [
            {
                PolicyRef = "restricted-region"
                Count = 1
            }
        ]
        View = None
        Grain = FactPeriodGrain.Native
    }

    let block =
        match Presentation.build<unit> request [ SeriesAnswer.Answered s ] with
        | Ok built -> built
        | Error defect -> failtestf "expected block to build, got %s" (PresentationDefect.describe defect)

    request, block

// ─── Tests ────────────────────────────────────────────────────────────

[<Tests>]
let tests =
    testList "StructureAwareChunkingAndPresentation" [

        testList "Markdown AST parent-child chunking & SourceSpan invariants" [
            testCaseAsync
                "keeps pipe tables and fenced code blocks intact up to MaxTokens with exact SourceSpans and heading_path"
            <| async {
                let md =
                    String.concat "\r\n" [
                        "# Operations Manual"
                        ""
                        "## Regional Targets"
                        ""
                        "Overview of quarterly regional service thresholds — unicode café 🚀 check."
                        ""
                        "| Region | Target | Ceiling | Status |"
                        "| :--- | ---: | ---: | :--- |"
                        "| North | 99.5% | 120ms | Active |"
                        "| South | 98.0% | 180ms | Review |"
                        "| East | 99.1% | 140ms | Active |"
                        ""
                        "```fsharp"
                        "// ## heading inside fence stays inside code block"
                        "let threshold = 120"
                        "```"
                        ""
                        "Follow-up verification runs every Monday morning."
                    ]

                let! extracted =
                    extractChunks
                        (ExtractDeps.composed noOpOcr noOpTables DocxExtractionMode.Structured)
                        "doc-md-1"
                        "manual.md"
                        (Encoding.UTF8.GetBytes md)

                let chunks = extracted |> List.map fst

                let parents = chunks |> List.filter (fun c -> not (ChunkStructure.isSearchable c))

                let children = chunks |> List.filter ChunkStructure.isSearchable

                Expect.isNonEmpty parents "Markdown extraction emits non-searchable parent section containers"

                Expect.isGreaterThanOrEqual
                    children.Length
                    3
                    "paragraph, table, code block, and trailing paragraph emit child leaves"

                for parent in parents do
                    Expect.isNone
                        (ChunkStructure.tryParentOrdinal parent.Metadata)
                        "parent container has parent_ordinal = None"

                    Expect.equal
                        (ChunkStructure.tryHeadingPath parent.Metadata)
                        (Some [ "Operations Manual"; "Regional Targets" ])
                        "parent container carries heading_path breadcrumbs"

                let tableChild =
                    children
                    |> List.find (fun c ->
                        c.Content.Contains "| North | 99.5% |" && c.Content.Contains "| East | 99.1% |")

                Expect.stringContains
                    tableChild.Content
                    "| Region | Target | Ceiling | Status |"
                    "Markdown pipe table stays intact in one child chunk when within MaxTokens"

                let codeChild =
                    children |> List.find (fun c -> c.Content.Contains "let threshold = 120")

                Expect.stringContains
                    codeChild.Content
                    "// ## heading inside fence"
                    "fenced code block stays intact and does not split on inner #"

                for idx, child in List.indexed children do
                    Expect.isSome
                        (ChunkStructure.tryParentOrdinal child.Metadata)
                        (sprintf "child %d references an enclosing parent_ordinal" idx)

                    Expect.equal
                        (ChunkStructure.tryHeadingPath child.Metadata)
                        (Some [ "Operations Manual"; "Regional Targets" ])
                        (sprintf "child %d carries heading_path breadcrumbs" idx)

                    let span =
                        Expect.wantSome
                            (ChunkStructure.trySpan child.Metadata)
                            (sprintf "child %d carries exact SourceSpan" idx)

                    assertSpanResolvesIn (sprintf "md-child-%d" idx) md span
            }

            testCase
                "oversized Markdown pipe table splits cleanly on row boundaries, repeating header and preserving exact row SourceSpans"
            <| fun () ->
                let rows = [
                    for i in 1..45 ->
                        sprintf "| item-%02d | Region-%02d | Standard operational commentary for row %02d |" i (i % 4) i
                ]

                let md =
                    String.concat
                        "\n"
                        ([
                            "# Inventory"
                            ""
                            "## Stock Table"
                            ""
                            "| SKU | Zone | Notes |"
                            "| --- | --- | --- |"
                         ]
                         @ rows)

                let smallBudget = {
                    ChunkingConfig.defaults with
                        MaxTokens = 90
                        MinTokens = 4
                        OverlapTokens = 0
                }

                let flatCompat = splitByTokensWithSpans smallBudget md
                Expect.isNonEmpty flatCompat "existing flat splitByTokensWithSpans remains source-compatible"

                for piece in flatCompat do
                    let span = Expect.wantSome piece.Span "flat chunker still emits exact SourceSpan"
                    assertSpanResolvesIn "flat-compat" md span

                let staticChunks = ToolUp.RAG.StaticCorpus.Chunker.chunk "inventory.md" 350 md

                Expect.isGreaterThan
                    staticChunks.Length
                    1
                    "StaticCorpus.Chunker splits oversized table across row groups"

                for sc in staticChunks do
                    Expect.equal
                        sc.HeadingPath
                        [ "# Inventory"; "## Stock Table" ]
                        "StaticCorpus preserves raw heading path"

                    Expect.stringContains
                        sc.Body
                        "| SKU | Zone | Notes |"
                        "every split table chunk repeats the table header"
        ]

        testList "OpenXml and NarrativeDocument structure-aware AST chunking" [
            testCaseAsync
                "OpenXml docxStructured emits parent sections and child leaf chunks with heading_path and intact tables"
            <| async {
                let bytes =
                    buildDocxBytes (fun body ->
                        body.AppendChild(docxPara (Some "Heading1") "Architecture") |> ignore
                        body.AppendChild(docxPara (Some "Heading2") "Storage Layer") |> ignore

                        body.AppendChild(docxPara None "Primary relational storage uses half-precision vectors.")
                        |> ignore

                        body.AppendChild(
                            docxTable [
                                [ "Component"; "Role" ]
                                [ "Catalog"; "Document lineage" ]
                                [ "Chunks"; "Hybrid retrieval" ]
                            ]
                        )
                        |> ignore

                        body.AppendChild(docxPara None "Backups run nightly to object storage.")
                        |> ignore)

                let canonicalDocxText, _ = buildDocxStructuredAst bytes

                let! extracted =
                    extractChunks
                        (ExtractDeps.composed noOpOcr noOpTables DocxExtractionMode.Structured)
                        "doc-openxml-1"
                        "spec.docx"
                        bytes

                let chunks = extracted |> List.map fst
                let parents = chunks |> List.filter (ChunkStructure.isSearchable >> not)
                let children = chunks |> List.filter ChunkStructure.isSearchable

                Expect.isNonEmpty parents "docxStructured emits non-searchable parent section containers"

                Expect.isGreaterThanOrEqual
                    children.Length
                    3
                    "prose, table, and trailing prose emit searchable child chunks"

                for idx, c in List.indexed children do
                    Expect.equal
                        (ChunkStructure.tryHeadingPath c.Metadata)
                        (Some [ "Architecture"; "Storage Layer" ])
                        "docxStructured child carries heading_path breadcrumbs"

                    Expect.isSome
                        (ChunkStructure.tryParentOrdinal c.Metadata)
                        "docxStructured child links to parent_ordinal"

                    let span =
                        Expect.wantSome (ChunkStructure.trySpan c.Metadata) "docxStructured child carries SourceSpan"

                    assertSpanResolvesIn (sprintf "docx-child-%d" idx) canonicalDocxText span
            }

            testCaseAsync
                "NarrativeDocument ingestNarrative indexes sections, cards, tabs, and tables with exact SourceSpans into stored Markdown"
            <| async {
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let queue = IngestionQueue()
                let deps = mkKbDeps storage queue None ResolvedScope.anonymous

                let narrativeDoc: NarrativeDocument = {
                    Title = "Weekly Service Review"
                    Subtitle = Some "Automated operational digest"
                    Sections = [
                        {
                            Id = "sec-latency"
                            Heading = "Latency Overview"
                            Subheading = None
                            Elements = [
                                Paragraph [
                                    Text "Median gateway latency held at "
                                    Metric("p50", "18ms", Some "fact-lat-p50")
                                    Text " across edge nodes."
                                ]
                                NarrativeElement.Table(
                                    [ "Tier", Left; "P95", Right ],
                                    [
                                        [ [ Text "Edge" ]; [ Metric("edge-p95", "42ms", Some "fact-lat-edge") ] ]
                                        [ [ Text "Core" ]; [ Metric("core-p95", "65ms", Some "fact-lat-core") ] ]
                                    ]
                                )
                                Card {
                                    Heading = Some "Regional Drilldown"
                                    Image = None
                                    Body = [
                                        Tabs [
                                            "North Tab",
                                            [ Paragraph [ Text "North cluster maintained zero packet loss." ] ]
                                            "South Tab",
                                            [ Paragraph [ Text "South cluster completed scheduled failover." ] ]
                                        ]
                                    ]
                                }
                            ]
                        }
                    ]
                    Provenance =
                        Some {
                            ModuleId = "ops-review"
                            PageRoute = Some "/ops/weekly"
                            GeneratedAt = DateTimeOffset(2026, 10, 20, 8, 0, 0, TimeSpan.Zero)
                            SettingsKey = "week=2026-W42"
                            SettingsDisplay = [ "Week", "2026-W42" ]
                        }
                    Lang = None
                    CanonicalUrl = None
                }

                let! committed =
                    ingestNarrative deps {
                        Document = narrativeDoc
                        Overwrite = false
                    }

                let kbDoc = Expect.wantOk committed "narrative commits cleanly"

                let! storedBytesResult =
                    storage.Download(deps.Scope.Container, sprintf "knowledge/%s/%s" kbDoc.Id kbDoc.FileName)

                let storedMarkdown =
                    Encoding.UTF8.GetString(Expect.wantOk storedBytesResult "stored narrative markdown exists")

                let! dequeued = (queue :> IIngestionQueue).TryDequeue()
                let lease = Expect.wantSome dequeued "narrative enqueued ingestion job"
                let chunks = lease.Job.Chunks |> List.map snd

                let parents = chunks |> List.filter (ChunkStructure.isSearchable >> not)
                let children = chunks |> List.filter ChunkStructure.isSearchable

                Expect.isNonEmpty parents "narrative emits parent section container"

                Expect.isGreaterThanOrEqual
                    children.Length
                    4
                    "intro paragraph, table, and tab paragraphs emit distinct child spans"

                let northTabChild =
                    children |> List.find (fun c -> c.Content.Contains "zero packet loss")

                Expect.equal
                    (ChunkStructure.tryHeadingPath northTabChild.Metadata)
                    (Some [
                        "Weekly Service Review"
                        "Latency Overview"
                        "Regional Drilldown"
                        "North Tab"
                    ])
                    "heading_path tracks Document Title > Section > Card > Tab"

                for idx, child in List.indexed children do
                    let span =
                        Expect.wantSome
                            (ChunkStructure.trySpan child.Metadata)
                            (sprintf "narrative child %d carries SourceSpan" idx)

                    assertSpanResolvesIn (sprintf "narrative-child-%d" idx) storedMarkdown span
            }
        ]

        testList "Small-to-Big Parent-Child retrieval expansion & deduplication (InMemory)" [
            testCaseAsync
                "expands matched sibling children to one deduplicated parent section while preserving all matched child SourceSpans and skipping parent embedding"
            <| async {
                use dir = TempDir.create "small-to-big-inmem"
                let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
                let embedder = CountingLexicalEmbedder()

                use vectorStore =
                    new InMemoryVectorStore(storage, logger = Logger.silent, flushIntervalMs = 60000)

                use sparseStore =
                    new InMemoryBM25Index(storage, logger = Logger.silent, flushIntervalMs = 60000)

                let pipeline =
                    new RetrievalPipeline(vectorStore, embedder, sparseIndex = sparseStore)

                let md =
                    String.concat "\n" [
                        "# Engineering Playbook"
                        ""
                        "## Failover Procedure"
                        ""
                        "Step alpha drains ingress connections before promoting the standby replica."
                        ""
                        "| Phase | Window | Action |"
                        "| --- | --- | --- |"
                        "| Drain | 30s | Quiesce active traffic |"
                        "| Promote | 15s | Switch primary pointer |"
                        ""
                        "Step omega verifies replication lag and restores ingress routing."
                        ""
                        "## Escalation Contacts"
                        ""
                        "Page the on-call coordinator if DNS propagation exceeds five minutes."
                    ]

                let! extracted =
                    extractChunks
                        (ExtractDeps.composed noOpOcr noOpTables DocxExtractionMode.Structured)
                        "doc-playbook"
                        "playbook.md"
                        (Encoding.UTF8.GetBytes md)

                let indexedPairs =
                    extracted
                    |> List.mapi (fun i (chunk, _) ->
                        ChunkId.render {
                            DocumentId = "doc-playbook"
                            Ordinal = i
                        },
                        chunk)

                let scope = Team "team-s2b"
                do! (pipeline :> IBatchIndexer).IndexBatch indexedPairs scope

                let searchableCount =
                    indexedPairs |> List.filter (snd >> ChunkStructure.isSearchable) |> List.length

                Expect.equal
                    embedder.EmbedCallTexts.Length
                    searchableCount
                    "non-searchable parent containers are never sent to the embedding provider"

                let req =
                    RetrievalRequest.create "ingress standby replica omega routing" [ scope ] 5 Interleaved

                let ctx = AccessContexts.forSubject (TeamMember("reader-1", "team-s2b"))

                let! results = (pipeline :> IRetrievalPipeline).Retrieve req ctx

                // Failover Procedure has multiple matching child leaves ("Step alpha ... ingress ... standby replica"
                // and "Step omega ... ingress routing"), which MUST deduplicate into ONE expanded Failover Procedure hit.
                let failoverHits =
                    results
                    |> List.filter (fun m ->
                        ChunkStructure.tryHeadingPath m.Metadata = Some [
                            "Engineering Playbook"
                            "Failover Procedure"
                        ])

                Expect.hasLength
                    failoverHits
                    1
                    "multiple sibling child hits sharing a parent section deduplicate to one expanded parent result"

                let expanded = failoverHits[0]

                Expect.isTrue
                    (ChunkStructure.isSearchableMetadata expanded.Metadata)
                    "returned match is never a raw non-searchable container"

                Expect.stringContains
                    expanded.Content
                    "Step alpha drains ingress"
                    "expanded content includes leading sibling paragraph"

                Expect.stringContains
                    expanded.Content
                    "| Drain | 30s |"
                    "expanded content includes enclosing section's table"

                Expect.stringContains
                    expanded.Content
                    "Step omega verifies replication"
                    "expanded content includes trailing sibling paragraph"

                let highlightSpans = ChunkStructure.childSpans expanded.Metadata

                Expect.isGreaterThanOrEqual
                    highlightSpans.Length
                    2
                    "both matched sibling child SourceSpans are preserved on the deduplicated hit"

                for s in highlightSpans do
                    assertSpanResolvesIn "expanded-highlight" md s
            }
        ]

        testList "PresentationKnowledge.toKnowledgeSection & seven-kind CitationRef disclosure" [
            testCaseAsync
                "projects PresentationBlock with seven-kind CitationRefs, enforces citation disclosure at retrieval, and round-trips PresentationRequest losslessly"
            <| async {
                let originalRequest, block = buildRegionalBlock ()

                let sevenCitations = [
                    NarrativeFacts.CitationRef.Fact "fact-north-3"
                    NarrativeFacts.CitationRef.Fact "fact-south-3"
                    NarrativeFacts.CitationRef.Fact "fact-west-3"
                    NarrativeFacts.CitationRef.Calc "margin-v1/ops"
                    NarrativeFacts.CitationRef.Forecast "arima-v2/throughput"
                    NarrativeFacts.CitationRef.ModelledFact "mmm-run-7/north"
                    NarrativeFacts.CitationRef.View "regional-summary@2#north"
                    NarrativeFacts.CitationRef.Knowledge "policies/sla@1~deadbeef#0"
                    NarrativeFacts.CitationRef.Session("sess-42", "hmac-sha256-99aa")
                ]

                let extraKinds = sevenCitations |> List.skip 3

                let kbSection =
                    block.ToKnowledgeSection(
                        ancestorHeadings = [ "Executive Dashboard"; "Operations" ],
                        additionalCitations = extraKinds
                    )

                Expect.equal
                    kbSection.HeadingPath
                    [ "Executive Dashboard"; "Operations"; "Regional Throughput Breakdown" ]
                    "heading_path combines page/ancestor headings with the block's title"

                for expectedCite in sevenCitations do
                    Expect.contains kbSection.Citations expectedCite (sprintf "carries %A citation" expectedCite)

                Expect.isTrue
                    (kbSection.Notes
                     |> List.exists (fun n -> n.Contains "restricted-region" || n.Contains "west"))
                    "withheld/gap notes survive on the projected knowledge section"

                // Replayable PresentationRequest round-trip from chunk metadata
                let replayed =
                    Expect.wantSome
                        (PresentationKnowledge.tryReplayRequest kbSection.Chunk.Metadata)
                        "chunk metadata carries _presentationRequest"
                    |> fun r -> Expect.wantOk r "PresentationRequest decodes without error"

                Expect.equal replayed originalRequest "replayable PresentationRequest round-trips losslessly"

                // Index into RetrievalPipeline and verify citation disclosure across all seven CitationRef kinds
                use dir = TempDir.create "presentation-kb-disclosure"
                let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
                let embedder = CountingLexicalEmbedder()

                use vectorStore =
                    new InMemoryVectorStore(storage, logger = Logger.silent, flushIntervalMs = 60000)

                let allowAllGate =
                    { new ICitationDisclosureGate with
                        member _.Disclose(_, _, _, citations) =
                            async.Return(citations |> List.map (fun c -> c, CitationVerdict.Disclosable) |> Map.ofList)
                    }

                let denySessionGate =
                    { new ICitationDisclosureGate with
                        member _.Disclose(_, _, _, citations) =
                            async.Return(
                                citations
                                |> List.map (fun c ->
                                    match c with
                                    | NarrativeFacts.CitationRef.Session _ ->
                                        c, CitationVerdict.Withheld "session-expired"
                                    | _ -> c, CitationVerdict.Disclosable)
                                |> Map.ofList
                            )
                    }

                let scope = Team "team-pres"

                let allowedPipeline =
                    new RetrievalPipeline(vectorStore, embedder, citationDisclosure = allowAllGate)
                    :> IRetrievalPipeline

                do! allowedPipeline.Index "pres-doc:chunk:0" kbSection.Chunk scope

                let queryReq =
                    RetrievalRequest.create "Regional Throughput Breakdown maintenance" [ scope ] 5 Interleaved

                let callerCtx = AccessContexts.forSubject (TeamMember("reader-1", "team-pres"))

                let! admittedHits = allowedPipeline.Retrieve queryReq callerCtx
                Expect.hasLength admittedHits 1 "disclosable seven-kind PresentationBlock chunk is retrieved"

                let retrievedReq =
                    Expect.wantSome
                        (PresentationKnowledge.tryReplayRequest admittedHits[0].Metadata)
                        "retrieved VectorMatch preserves replayable _presentationRequest"
                    |> fun r -> Expect.wantOk r "retrieved PresentationRequest parses cleanly"

                Expect.equal
                    retrievedReq
                    originalRequest
                    "retrieved PresentationRequest equals the original authored request"

                let deniedPipeline =
                    new RetrievalPipeline(vectorStore, embedder, citationDisclosure = denySessionGate)
                    :> IRetrievalPipeline

                let! deniedHits = deniedPipeline.Retrieve queryReq callerCtx

                Expect.isEmpty
                    deniedHits
                    "a denied citation on any of the seven CitationRef kinds withholds the PresentationBlock chunk"
            }
        ]
    ]