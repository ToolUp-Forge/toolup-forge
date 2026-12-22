// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.KnowledgeStores.Postgres.Tests.PostgresKnowledgeChunkStoreTests

// Two halves:
//
//  • **Structural (no database).** The binary COPY codec, the option checks,
//    the origin stamps the pushed-down test admits, the citation edge codec,
//    the shape of every search statement, and the citation verdicts.
//  • **Live (env-gated on `TOOLUP_PGVECTOR_CONNECTION_STRING`).** The vector
//    store, keyword index and scored-pipeline contracts bound to the store,
//    the filter pushdown laws, halfvec/vector parity, the shared soft delete,
//    the hybrid statement's citation join, and its plans read with EXPLAIN
//    after VACUUM ANALYZE. Pending without the variable, never failed. The
//    server needs the pgvector extension.

open System
open Expecto
open Npgsql
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Compose
open ToolUp.Platform.Narrative
open ToolUp.Platform.Tests.Contracts
open ToolUp.KnowledgeStores.Postgres.HalfvecBinaryCopy
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema
open ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeChunkStore

let private LiveConnectionEnvVar = "TOOLUP_PGVECTOR_CONNECTION_STRING"

/// The list the `postgres-live` CI job runs by name (`--filter-test-list`).
[<Literal>]
let private LiveList = "PostgresKnowledgeChunkStore (live)"

let private liveConnectionString =
    match Environment.GetEnvironmentVariable LiveConnectionEnvVar with
    | null
    | "" -> None
    | value -> Some value

type private Cite = NarrativeFacts.CitationRef

let private freshTeam (label: string) =
    Team(label + "-" + Guid.NewGuid().ToString "N")

let private chunk (content: string) (metadata: (string * string) list) : TextChunk = {
    Content = content
    Metadata = Map.ofList metadata
}

// ─── Structural ──────────────────────────────────────────────────────

let private codecTests =
    testList "binary COPY codec" [
        testCase "a halfvec field is its width, a zero, then each component as big-endian binary16"
        <| fun _ ->
            Expect.equal
                (encode EmbeddingStorage.Halfvec [| 1.0f; -2.0f |])
                [| 0uy; 2uy; 0uy; 0uy; 0x3Cuy; 0uy; 0xC0uy; 0uy |]
                "halfvec_recv's layout"

        testCase "a vector field is its width, a zero, then each component as big-endian float32"
        <| fun _ ->
            Expect.equal
                (encode EmbeddingStorage.Vector [| 1.0f; -2.0f |])
                [| 0uy; 2uy; 0uy; 0uy; 0x3Fuy; 0x80uy; 0uy; 0uy; 0xC0uy; 0uy; 0uy; 0uy |]
                "vector_recv's layout"

        testCase "a field decodes to the components it encodes"
        <| fun _ ->
            let components = [| 0.5f; -0.25f; 0.125f; 3.0f |]

            for storage in [ EmbeddingStorage.Halfvec; EmbeddingStorage.Vector ] do
                Expect.equal (decode storage (encode storage components)) components $"{storage} round-trips"

        testCase "an empty, over-wide or non-finite embedding is refused"
        <| fun _ ->
            for bad in
                [
                    [||]
                    Array.create (MaxDimensions + 1) 0.0f
                    [| Single.NaN |]
                    [| Single.PositiveInfinity |]
                ] do
                Expect.throwsT<ArgumentException>
                    (fun () -> encode EmbeddingStorage.Halfvec bad |> ignore)
                    $"{bad.Length} components refused"

        testCase "the stream header is the binary COPY signature, a zero flags word and an empty extension"
        <| fun _ ->
            Expect.equal
                CopyStream.header
                (Array.append
                    [| 80uy; 71uy; 67uy; 79uy; 80uy; 89uy; 10uy; 255uy; 13uy; 10uy; 0uy |]
                    (Array.zeroCreate 8))
                "the binary COPY header"

            Expect.equal CopyStream.trailer [| 255uy; 255uy |] "the trailer is a field count of -1"
    ]

let private optionTests =
    testList "options" [
        testCase "the defaults validate"
        <| fun _ -> Expect.isOk (KnowledgeStoreOptions.validate (KnowledgeStoreOptions.forDimensions 384)) "defaults"

        testCase "a table name that is not a plain identifier is refused"
        <| fun _ ->
            for name in [ "chunks; DROP TABLE x"; "a-b"; ""; "1abc" ] do
                Expect.isError
                    (KnowledgeStoreOptions.validate {
                        KnowledgeStoreOptions.forDimensions 8 with
                            ChunkTable = name
                    })
                    $"'{name}' refused"

        testCase "a width the HNSW index cannot hold is refused for its storage"
        <| fun _ ->
            Expect.isOk (KnowledgeStoreOptions.validate (KnowledgeStoreOptions.forDimensions 4000)) "halfvec 4000"
            Expect.isError (KnowledgeStoreOptions.validate (KnowledgeStoreOptions.forDimensions 4001)) "halfvec 4001"

            Expect.isError
                (KnowledgeStoreOptions.validate {
                    KnowledgeStoreOptions.forDimensions 2001 with
                        Storage = EmbeddingStorage.Vector
                })
                "vector 2001"

        testCase "the fact table's citation index is the one the fact store builds"
        <| fun _ ->
            Expect.equal
                (Ddl.factsCitationIndex "facts_x")
                (ToolUp.FactStores.Postgres.Sql.citationIndex "facts_x")
                "one index, built by whichever store starts first"

            Expect.equal
                (Ddl.factsCitationIndexName "facts_x")
                (ToolUp.FactStores.Postgres.Sql.citationIndexName "facts_x")
                "one name"
    ]

let private originTests =
    testList "origin stamps" [
        testCase "a stamp is pushed down exactly when RetrievalFilter.admits reads it as an allowed origin"
        <| fun _ ->
            let stamps = [
                "Document"
                "Note"
                "Narrative"
                "AIContext"
                "Conversation"
                "Fact"
                "Other:x"
                "x"
                "Other:Document"
                "Other:Other:x"
                "Other:"
                "document"
            ]

            let allowedSets = [
                set [ Document ]
                set [ Other "x" ]
                set [ Other "Document" ]
                set [ Other "Other:x"; Note ]
                set [ Other "" ]
                set [ Document; Note; Narrative; AIContext; Conversation; Fact ]
            ]

            for allowed in allowedSets do
                let pushed = originStamps allowed |> Set.ofList

                for stamp in stamps do
                    Expect.equal
                        (pushed.Contains stamp)
                        (allowed.Contains(ChunkOrigin.fromMetadataValue stamp))
                        $"stamp '{stamp}' against {allowed}"
    ]

let private everyKind = [
    Cite.Fact "f1"
    Cite.Calc "c1"
    Cite.Forecast "p1"
    Cite.ModelledFact "m1"
    Cite.View "v:1"
    Cite.Knowledge "k1"
    Cite.Session("s1", "abc")
]

let private edgeTests =
    testList "citation edges" [
        testCase "every kind is stored as its kind and id and read back"
        <| fun _ ->
            for reference in everyKind do
                let kind, id = CitationEdge.ofReference reference
                Expect.equal (CitationEdge.tryReference kind id) (Some reference) $"{reference} round-trips"

        testCase "the edges a chunk carries are the references its metadata cites"
        <| fun _ ->
            let metadata =
                Map.ofList [
                    ChunkMetadata.FactRefsKey, NarrativeFacts.CitationRef.encodeMetadata (everyKind @ everyKind)
                ]

            Expect.equal (CitationEdge.ofMetadata metadata) everyKind "distinct, in order"
    ]

let private slice (options: KnowledgeStoreOptions) (filter: RetrievalFilter) = Slice.ofFilter options filter

let private count (needle: string) (text: string) =
    (text.Length - text.Replace(needle, "").Length) / needle.Length

let private statementTests =
    let options = KnowledgeStoreOptions.forDimensions 8

    let filtered = {
        RetrievalFilter.ofScopes [ Team "t" ] with
            RequiredMetadata = Map.ofList [ "dept", "ops" ]
            AllowedOrigins = Some(set [ Document ])
    }

    let block (name: string) (sql: string) =
        let start = sql.IndexOf(name + " AS")
        let next = sql.IndexOf("\n)", start)
        sql.Substring(start, next - start)

    testList "statement shape" [
        testCase "the dense top-k is the nearest-neighbour ORDER BY and LIMIT alone"
        <| fun _ ->
            let top = block "dense_top" (Sql.densePage options (slice options filtered) false)

            Expect.stringContains
                top
                "ORDER BY c.embedding <=> @qvec::halfvec(8)\n    LIMIT @pool_k"
                "ordered by distance, cut"

            Expect.isFalse (top.Contains "OVER") "no window function in the candidate block"

        testCase "ranks are numbered outside the candidate blocks"
        <| fun _ ->
            let sql = Sql.hybrid options (slice options filtered) false true

            for name in [ "dense_top"; "sparse_all"; "sparse_any" ] do
                Expect.isFalse ((block name sql).Contains "OVER") $"{name} holds no window function"

            Expect.stringContains (block "dense_ranked" sql) "ROW_NUMBER() OVER" "the dense rank"
            Expect.stringContains (block "sparse_ranked" sql) "ROW_NUMBER() OVER" "the sparse rank"

        testCase "every candidate block and the edge read carry the scope predicate and the filter"
        <| fun _ ->
            let sql = Sql.hybrid options (slice options filtered) false true

            for name in [ "dense_top"; "sparse_all"; "sparse_any" ] do
                let b = block name sql
                Expect.stringContains b "c.scope = ANY(@scopes)" $"{name} is scoped"
                Expect.stringContains b "c.metadata @> @required::jsonb" $"{name} carries the metadata filter"
                Expect.stringContains b "c.origin = ANY(@origins)" $"{name} carries the origin filter"
                Expect.stringContains b "c.is_searchable AND c.deleted_at IS NULL" $"{name} reads searchable rows"

            Expect.stringContains (block "cited" sql) "e.scope = ANY(@scopes)" "the edge read is scoped"
            Expect.stringContains (block "cited" sql) "f.scope = @fact_scope" "the fact read is scoped"

        testCase "the page's text is read after its LIMIT"
        <| fun _ ->
            let sql = Sql.hybrid options (slice options filtered) false true

            for name in [ "dense_top"; "sparse_all"; "sparse_any"; "fused"; "page" ] do
                Expect.isFalse ((block name sql).Contains "content") $"{name} carries no text"

        testCase "an unfiltered search binds no filter predicate"
        <| fun _ ->
            let sql =
                Sql.densePage options (slice options (RetrievalFilter.ofScopes [ Team "t" ])) false

            Expect.equal (count "@required" sql + count "@origins" sql + count "@collection" sql) 0 "no filter"

        testCase "a required collection reads the collection column"
        <| fun _ ->
            let options = {
                options with
                    CollectionKey = Some "collection"
            }

            let filter = {
                RetrievalFilter.ofScopes [ Team "t" ] with
                    RequiredMetadata = Map.ofList [ "collection", "c1" ]
            }

            Expect.stringContains
                (Sql.densePage options (slice options filter) false)
                "c.collection_id = @collection"
                "the indexed column"
    ]

let private stubFactGate (denied: Set<string>) =
    { new IFactDisclosureGate with
        member _.Check(_, _, _, factIds) =
            async.Return(
                factIds
                |> List.map (fun id ->
                    id,
                    if denied.Contains id then
                        FactNotDisclosable "policy-x"
                    else
                        FactDisclosable)
                |> Map.ofList
            )
    }

let private stubSessions =
    { new ISessionCitationVerifier with
        member _.Verify(_, _, _, _, commitment) =
            async.Return(
                if commitment = "abc" then
                    CitationVerdict.Disclosable
                else
                    CitationVerdict.Withheld "session"
            )
    }

let private citation reference watermark fact = {
    Reference = reference
    Watermark = watermark
    Fact = fact
}

let private watermark (classes: string list) =
    Some {
        TableId = "tbl"
        RunId = "run-1"
        RootHash = "sha256:00"
        Classifications = set classes
    }

let private admissionTests =
    let gate =
        Some(
            CitationDisclosure.ofFactGate (stubFactGate (set [ "f-denied" ]))
            |> CitationDisclosure.withSessions (Some stubSessions),
            ResolvedScope.anonymous
        )

    let judge readable citations =
        CitationAdmission.verdicts gate "u1" FactRetrieval readable citations
        |> Async.RunSynchronously
        |> List.map (fun (c, v) -> c.Reference, v)

    testList "citation admission" [
        testCase "each of the seven kinds is judged, and a kind the gate cannot judge fails closed"
        <| fun _ ->
            let verdicts =
                judge Set.empty [
                    for reference in everyKind do
                        citation
                            reference
                            None
                            (match reference with
                             | Cite.Fact _ -> CitedFactRow.Present(true, Some "public")
                             | _ -> CitedFactRow.NotRead)
                ]

            Expect.equal
                verdicts
                [
                    Cite.Fact "f1", CitationVerdict.Disclosable
                    Cite.Calc "c1", CitationVerdict.KindUncomposed "calc"
                    Cite.Forecast "p1", CitationVerdict.KindUncomposed "fcst"
                    Cite.ModelledFact "m1", CitationVerdict.KindUncomposed "mfact"
                    Cite.View "v:1", CitationVerdict.KindUncomposed "view"
                    Cite.Knowledge "k1", CitationVerdict.KindUncomposed "knowledge"
                    Cite.Session("s1", "abc"), CitationVerdict.Disclosable
                ]
                "the gate's verdicts, in order"

        testCase "a watermarked citation is judged by its run's classifications"
        <| fun _ ->
            let verdicts =
                judge (set [ "public" ]) [
                    citation (Cite.View "v:1") (watermark [ "public" ]) CitedFactRow.NotRead
                    citation (Cite.View "v:2") (watermark [ "public"; "restricted" ]) CitedFactRow.NotRead
                    citation (Cite.Calc "c1") (watermark []) CitedFactRow.NotRead
                ]

            Expect.equal
                verdicts
                [
                    Cite.View "v:1", CitationVerdict.Disclosable
                    Cite.View "v:2", CitationVerdict.Withheld CitationAdmission.TableRunClassificationPolicy
                    Cite.Calc "c1", CitationVerdict.Disclosable
                ]
                "readable runs are disclosable; any unreadable classification withholds"

        testCase "a cited fact the join found absent or superseded fails closed whatever the gate says"
        <| fun _ ->
            let verdicts =
                judge Set.empty [
                    citation (Cite.Fact "f-gone") None CitedFactRow.Absent
                    citation (Cite.Fact "f-old") None (CitedFactRow.Present(false, None))
                    citation (Cite.Fact "f-denied") None (CitedFactRow.Present(true, None))
                    citation (Cite.Fact "f-unread") None CitedFactRow.NotRead
                ]

            Expect.equal
                verdicts
                [
                    Cite.Fact "f-gone", CitationVerdict.Unresolved
                    Cite.Fact "f-old", CitationVerdict.Superseded
                    Cite.Fact "f-denied", CitationVerdict.Withheld "policy-x"
                    Cite.Fact "f-unread", CitationVerdict.Disclosable
                ]
                "absent, superseded, the gate's refusal, and an unread fact judged by the gate"

        testCase "with no gate composed a fact is disclosable and every other kind fails closed"
        <| fun _ ->
            let verdicts =
                CitationAdmission.verdicts None "u1" FactRetrieval Set.empty [
                    citation (Cite.Fact "f1") None (CitedFactRow.Present(true, None))
                    citation (Cite.Session("s1", "abc")) None CitedFactRow.NotRead
                ]
                |> Async.RunSynchronously
                |> List.map snd

            Expect.equal verdicts [ CitationVerdict.Disclosable; CitationVerdict.SessionVerifierUncomposed ] "ungated"

        testCase "a hit is admitted only when every citation it carries is disclosable"
        <| fun _ ->
            let hit id citations = {
                Match = {
                    ChunkId = id
                    Content = ""
                    Score = 1.0
                    Scope = Team "t"
                    Metadata = Map.empty
                }
                DenseRank = Some 1
                SparseRank = None
                Citations = citations
            }

            let hits = [
                hit "clean" []
                hit "cited" [ citation (Cite.Fact "f1") None (CitedFactRow.Present(true, None)) ]
                hit "mixed" [
                    citation (Cite.Fact "f1") None (CitedFactRow.Present(true, None))
                    citation (Cite.Fact "f-gone") None CitedFactRow.Absent
                ]
                hit "denied" [ citation (Cite.Fact "f-denied") None (CitedFactRow.Present(true, None)) ]
            ]

            let admitted =
                CitationAdmission.admit gate "u1" FactRetrieval Set.empty hits
                |> Async.RunSynchronously
                |> List.map _.Match.ChunkId

            Expect.equal admitted [ "clean"; "cited" ] "one withheld citation withholds its hit"
    ]

let private parentChildStatementTests =
    let options = KnowledgeStoreOptions.forDimensions 8
    let slice = Slice.ofFilter options (RetrievalFilter.ofScopes [ Team "t1" ])

    testList "parent-child SQL projection & columns" [
        testCase "upsert and staged COPY write parent_ordinal, heading_path, and is_searchable"
        <| fun _ ->
            for sql in [ Sql.upsert options true; Sql.upsertStaged options true ] do
                Expect.stringContains sql "parent_ordinal" "writes parent_ordinal column"
                Expect.stringContains sql "heading_path" "writes heading_path column"
                Expect.stringContains sql "is_searchable" "writes is_searchable column"

        testCase "post-LIMIT TopK projections join parent section by primary key"
        <| fun _ ->
            for sql in
                [
                    Sql.densePage options slice false
                    Sql.sparsePage options slice
                    Sql.hybrid options slice false true
                ] do
                Expect.stringContains sql "LEFT JOIN" "joins parent container row post-LIMIT"
                Expect.stringContains sql "parent_ordinal" "joins via child parent_ordinal"
    ]

let private structuralTests =
    testList "structural" [
        codecTests
        optionTests
        originTests
        edgeTests
        statementTests
        admissionTests
        parentChildStatementTests
    ]

// ─── Live ────────────────────────────────────────────────────────────

[<Literal>]
let private FactsTable = "kbt_facts"

type private Live = {
    DataSource: NpgsqlDataSource
    /// halfvec(8), with a collection column and the fact join.
    H8: PostgresKnowledgeChunkStore
    /// vector(8), the parity twin.
    V8: PostgresKnowledgeChunkStore
    /// halfvec(64), under the retrieval pipeline.
    H64: PostgresKnowledgeChunkStore
}

let private execute (dataSource: NpgsqlDataSource) (sql: string) =
    use cmd = dataSource.CreateCommand sql
    cmd.CommandTimeout <- 0
    cmd.ExecuteNonQuery() |> ignore

let private dropStore (dataSource: NpgsqlDataSource) (options: KnowledgeStoreOptions) =
    execute dataSource $"DROP TABLE IF EXISTS {options.CitationTable}"
    execute dataSource $"DROP TABLE IF EXISTS {options.ChunkTable}"

let private h8Options = {
    KnowledgeStoreOptions.forDimensions 8 with
        ChunkTable = "kbt_chunk_h8"
        CitationTable = "kbt_cite_h8"
        FactsTable = Some FactsTable
        CollectionKey = Some "collection"
}

let private v8Options = {
    KnowledgeStoreOptions.forDimensions 8 with
        ChunkTable = "kbt_chunk_v8"
        CitationTable = "kbt_cite_v8"
        FactsTable = None
        Storage = EmbeddingStorage.Vector
}

let private h64Options = {
    KnowledgeStoreOptions.forDimensions 64 with
        ChunkTable = "kbt_chunk_h64"
        CitationTable = "kbt_cite_h64"
        FactsTable = None
}

/// The fact table, as the fact store migrates it.
let private migrateFacts (dataSource: NpgsqlDataSource) =
    for statement in ToolUp.FactStores.Postgres.Sql.migration FactsTable do
        execute dataSource statement

    for statement in ToolUp.FactStores.Postgres.Sql.rowColumns FactsTable do
        execute dataSource statement

    execute dataSource (ToolUp.FactStores.Postgres.Sql.citationIndex FactsTable)

/// Every table the pack uses, dropped and created once per run.
let private startLive (connectionString: string) =
    let dataSource = NpgsqlDataSource.Create connectionString

    for options in [ h8Options; v8Options; h64Options ] do
        dropStore dataSource options

    execute dataSource $"DROP TABLE IF EXISTS {FactsTable}_taint"
    execute dataSource $"DROP TABLE IF EXISTS {FactsTable}"
    migrateFacts dataSource

    {
        DataSource = dataSource
        H8 = createWithDataSource dataSource h8Options
        V8 = createWithDataSource dataSource v8Options
        H64 = createWithDataSource dataSource h64Options
    }

let private insertFact
    (dataSource: NpgsqlDataSource)
    (scope: string)
    (factId: string)
    (isHead: bool)
    (disclosure: string)
    =
    use cmd =
        dataSource.CreateCommand(
            $"""INSERT INTO {FactsTable} (scope, fact_id, hierarchy, path, metric, period_from_ticks, period_to_ticks, method_identity, lineage_hash, as_of_ticks, as_of, supersedes, is_head, magnitude, payload, disclosure)
VALUES (@scope, @id, 'h', ARRAY['p'], 'm', 0, 1, 'mi', @lineage, 0, now(), NULL, @head, NULL, '{{}}', @disclosure)
ON CONFLICT DO NOTHING"""
        )

    cmd.Parameters.AddWithValue("scope", scope) |> ignore
    cmd.Parameters.AddWithValue("id", factId) |> ignore
    cmd.Parameters.AddWithValue("lineage", scope + "/" + factId) |> ignore
    cmd.Parameters.AddWithValue("head", isHead) |> ignore
    cmd.Parameters.AddWithValue("disclosure", disclosure) |> ignore
    cmd.ExecuteNonQuery() |> ignore

/// A unit vector leaning toward axis `axis`, a little toward axis `axis + 1`
/// by `tilt`, so vectors are distinct and their order is known.
let private lean (dims: int) (axis: int) (tilt: float32) =
    let v = Array.zeroCreate<float32> dims
    v[axis % dims] <- 1.0f
    v[(axis + 1) % dims] <- tilt
    let norm = v |> Array.sumBy (fun x -> x * x) |> sqrt
    v |> Array.map (fun x -> x / norm)

let private ids (matches: VectorMatch list) = matches |> List.map _.ChunkId

/// A lexical embedder: each word hashes to one of 64 dimensions and the
/// vector is L2-normalised, so cosine similarity tracks word overlap.
let private lexicalEmbedder =
    let dims = 64

    let embed (text: string) =
        let v = Array.zeroCreate<float32> dims

        for word in text.ToLowerInvariant().Split([| ' '; ','; '.'; '?' |], StringSplitOptions.RemoveEmptyEntries) do
            let h = word |> Seq.fold (fun acc c -> (acc * 31 + int c) % 1_000_003) 7
            v[h % dims] <- v[h % dims] + 1.0f

        let norm = v |> Array.sumBy (fun x -> x * x) |> sqrt

        if norm = 0.0f then
            v
        else
            v |> Array.map (fun x -> x / norm)

    { new IEmbeddingProvider with
        member _.GenerateEmbedding text = async { return embed text }
        member _.GenerateEmbeddings texts = async { return texts |> Seq.map embed |> Seq.toArray }
        member _.ProviderId = "stub"
        member _.ModelId = "lexical"
        member _.Dimensions = dims
    }

let private noBoosts: ToolUp.RAG.RetrievalPipeline.RetrievalPipelineOptions = {
    ToolUp.RAG.RetrievalPipeline.RetrievalPipelineOptions.defaults with
        ActiveModuleBoost = 0.0
        SummaryBoost = 0.0
        FactNarrativeJoinBoost = 0.0
}

[<Literal>]
let private AudienceKey = "audience"

let private openAudience =
    { new ToolUp.RAG.RetrievalAdmission.IRetrievalAdmission with
        member _.Admit _ matches =
            async.Return(matches |> List.filter (fun m -> m.Metadata.TryFind AudienceKey = Some "open"))
    }

let private pipelineTests (live: Lazy<Live>) =
    let pipeline (admission: ToolUp.RAG.RetrievalAdmission.IRetrievalAdmission option) =
        let store = live.Force().H64

        new ToolUp.RAG.RetrievalPipeline.RetrievalPipeline(
            store,
            lexicalEmbedder,
            admission,
            sparseIndex = store,
            options = noBoosts
        )
        :> IRetrievalPipeline

    let indexAll (pipeline: IRetrievalPipeline) scope chunks = async {
        for chunkId, content, meta in chunks do
            do! pipeline.Index chunkId (chunk content meta) scope
    }

    let teamOf scope =
        match scope with
        | Team id -> id
        | _ -> failwith "a team scope"

    let corpus = [
        for word in [ "amber"; "birch"; "cedar"; "delta"; "ember" ] do
            "open-" + word, sprintf "revenue forecast notes %s quarter review" word, [ AudienceKey, "open" ]
    ]

    let scored () = async {
        let scope = freshTeam "scored"
        let p = pipeline None
        do! indexAll p scope corpus

        let subject: IScoredRetrievalPipelineContract.Subject = {
            Pipeline = p
            Request = RetrievalRequest.create "revenue forecast" [ scope ] 5 Interleaved
            Access = AccessContexts.forSubject (TeamMember("u1", teamOf scope))
        }

        return subject
    }

    // Both arms of the admission laws answer one request, so they share one
    // scope, emptied before each arm indexes its corpus.
    let admissionScope = freshTeam "admitted"

    let admitted (withRestricted: bool) = async {
        let scope = admissionScope
        do! (live.Force().H64 :> IVectorStore).DeleteByScope scope
        let p = pipeline (Some openAudience)

        do!
            indexAll p scope [
                yield! corpus
                if withRestricted then
                    for i in 1..10 do
                        sprintf "closed-%02d" i, "revenue forecast revenue forecast", [ AudienceKey, "closed" ]
            ]

        let subject: IScoredRetrievalPipelineContract.AdmissionSubject = {
            Retrieval = {
                Pipeline = p
                Request = RetrievalRequest.create "revenue forecast" [ scope ] 5 Interleaved
                Access = AccessContexts.forSubject (TeamMember("u1", teamOf scope))
            }
            Admissible = 5
            IsAdmitted = fun m -> m.Metadata.TryFind AudienceKey = Some "open"
        }

        return subject
    }

    testList "under the retrieval pipeline" [
        IScoredRetrievalPipelineContract.tests "PostgresKnowledgeChunkStore (fused)" RetrievalScoreSpace.Fused scored
        IScoredRetrievalPipelineContract.admissionTests "PostgresKnowledgeChunkStore (fused, 10 closed)" admitted
    ]

let private pushdownTests (live: Lazy<Live>) =
    let store () = live.Force().H8

    let filtered (store: PostgresKnowledgeChunkStore) filter query topK =
        (store :> IFilteredRetrievalStore).SearchFiltered filter query topK
        |> Async.RunSynchronously
        |> Option.defaultWith (fun () -> failtest "the store evaluates every filter")

    testList "filter pushdown" [
        testCase "a 1% filter fills the page from the filtered rows, on both legs"
        <| fun _ ->
            let store = store ()
            let scope = freshTeam "selective"
            let query = lean 8 0 0.0f

            // 990 common rows near the query, 10 rare rows far from it: a
            // filter applied after the top-k would return none of them.
            let rows = [
                for i in 0..999 do
                    let rare = i % 100 = 7

                    sprintf "row-%04d" i,
                    (if rare then
                         lean 8 4 (float32 i / 1000.0f)
                     else
                         lean 8 0 (float32 i / 1000.0f)),
                    chunk (sprintf "alpha beta row %d" i) [ "dept", (if rare then "rare" else "common") ]
            ]

            (store :> IVectorStoreBatch).UpsertBatch scope rows |> Async.RunSynchronously

            let filter = {
                RetrievalFilter.ofScopes [ scope ] with
                    RequiredMetadata = Map.ofList [ "dept", "rare" ]
            }

            let rare =
                rows
                |> List.filter (fun (_, _, c) -> c.Metadata["dept"] = "rare")
                |> List.map (fun (id, _, _) -> id)
                |> Set.ofList

            for label, query in [ "dense", FilteredQuery.Dense query; "keyword", FilteredQuery.Keyword "alpha" ] do
                let page = filtered store filter query 10
                Expect.equal (page |> ids |> Set.ofList) rare $"the {label} page is the ten rare rows"

        testCase "the pushed-down slice is the slice RetrievalFilter.admits keeps"
        <| fun _ ->
            let store = store ()
            let scope = freshTeam "slice"
            let other = freshTeam "slice-other"

            let rows = [
                for i, origin in
                    List.indexed [ Some "Document"; Some "Note"; Some "Other:x"; Some "x"; None; Some "Fact" ] do
                    for collection in [ "c1"; "c2" ] do
                        sprintf "%s-%d" collection i,
                        lean 8 i 0.1f,
                        chunk (sprintf "shared words chunk %d" i) [
                            "collection", collection
                            match origin with
                            | Some o -> ChunkMetadata.OriginKey, o
                            | None -> "plain", "yes"
                        ]
            ]

            (store :> IVectorStoreBatch).UpsertBatch scope rows |> Async.RunSynchronously
            (store :> IVectorStoreBatch).UpsertBatch other rows |> Async.RunSynchronously

            let all =
                (store :> IVectorStore).Search [ scope; other ] (lean 8 0 0.0f) 1000
                |> Async.RunSynchronously

            for filter in
                [
                    RetrievalFilter.ofScopes [ scope ]
                    {
                        RetrievalFilter.ofScopes [ scope ] with
                            RequiredMetadata = Map.ofList [ "collection", "c1" ]
                    }
                    {
                        RetrievalFilter.ofScopes [ scope; other ] with
                            AllowedOrigins = Some(set [ Document; Other "x" ])
                    }
                    {
                        RetrievalFilter.ofScopes [ other ] with
                            RequiredMetadata = Map.ofList [ "collection", "c2" ]
                            AllowedOrigins = Some(set [ Note ])
                    }
                ] do
                let expected =
                    all
                    |> List.filter (RetrievalFilter.admits filter)
                    |> List.map (fun m -> m.Scope, m.ChunkId)
                    |> Set.ofList

                for label, query in
                    [
                        "dense", FilteredQuery.Dense(lean 8 0 0.0f)
                        "keyword", FilteredQuery.Keyword "shared words"
                    ] do
                    let page =
                        filtered store filter query 1000
                        |> List.map (fun m -> m.Scope, m.ChunkId)
                        |> Set.ofList

                    Expect.equal page expected $"{label} over {filter}"
    ]

let private storageTests (live: Lazy<Live>) =
    testList "one row per chunk" [
        testCase "halfvec and vector storage rank a corpus alike"
        <| fun _ ->
            let live = live.Force()
            let scope = freshTeam "parity"

            let rows = [
                for i in 0..49 do
                    sprintf "p-%02d" i, lean 8 (i % 8) (float32 i / 50.0f), chunk $"parity {i}" []
            ]

            let query = lean 8 3 0.3f

            let search (store: PostgresKnowledgeChunkStore) =
                (store :> IVectorStoreBatch).UpsertBatch scope rows |> Async.RunSynchronously
                (store :> IVectorStore).Search [ scope ] query 10 |> Async.RunSynchronously

            let half = search live.H8
            let full = search live.V8
            Expect.equal (ids half) (ids full) "the same ten, in the same order"

            for h, f in List.zip half full do
                Expect.floatClose { absolute = 1e-3; relative = 0.0 } h.Score f.Score $"{h.ChunkId}'s score"

        testCase "a batch writes each chunk once, the later of a repeated id, and keeps its metadata"
        <| fun _ ->
            let store = live.Force().H8
            let scope = freshTeam "batch"

            let rows = [
                for i in 0..299 do
                    sprintf "b-%03d" i,
                    lean 8 i 0.2f,
                    chunk $"batch {i}" [ "quote", "it's \"quoted\" ünïcode"; "n", string i ]
                "b-007",
                lean 8 1 0.5f,
                chunk "batch seven, rewritten" [ ChunkMetadata.DeletedAtKey, "2020-01-01T00:00:00Z" ]
            ]

            (store :> IVectorStoreBatch).UpsertBatch scope rows |> Async.RunSynchronously

            let listed =
                (store :> IVectorStore).ListChunks scope false
                |> Async.RunSynchronously
                |> Map.ofList

            Expect.equal listed.Count 300 "one row per id"
            Expect.equal listed["b-007"].Content "batch seven, rewritten" "the later write wins"
            Expect.isFalse (listed["b-007"].Metadata.ContainsKey ChunkMetadata.DeletedAtKey) "a write never tombstones"
            Expect.equal listed["b-123"].Metadata["quote"] "it's \"quoted\" ünïcode" "metadata round-trips"

        testCase "a delete through either interface hides the chunk from both, and a restore returns it"
        <| fun _ ->
            let store = live.Force().H8
            let scope = freshTeam "softdelete"
            let query = lean 8 2 0.0f

            (store :> IVectorStore).Upsert scope "doc:chunk:0" query (chunk "softly deleted words" [])
            |> Async.RunSynchronously

            let dense () =
                (store :> IVectorStore).Search [ scope ] query 5
                |> Async.RunSynchronously
                |> ids

            let sparse () =
                (store :> ISparseIndex).Search [ scope ] "softly" 5
                |> Async.RunSynchronously
                |> ids

            Expect.equal (dense (), sparse ()) ([ "doc:chunk:0" ], [ "doc:chunk:0" ]) "found on both legs"

            (store :> ISparseIndex).DeleteChunk scope "doc:chunk:0"
            |> Async.RunSynchronously

            Expect.equal (dense (), sparse ()) ([], []) "hidden from both legs"

            let tombstoned =
                (store :> IVectorStore).ListChunks scope true |> Async.RunSynchronously

            Expect.isTrue
                (tombstoned
                 |> List.exists (fun (_, c) -> c.Metadata.ContainsKey ChunkMetadata.DeletedAtKey))
                "the tombstone is listed with its stamp"

            (store :> IVectorStore).RestoreChunk scope "doc:chunk:0"
            |> Async.RunSynchronously

            Expect.equal (dense (), sparse ()) ([ "doc:chunk:0" ], [ "doc:chunk:0" ]) "restored on both legs"

        testCase "a keyword write keeps the embedding of unchanged text and drops it for new text"
        <| fun _ ->
            let store = live.Force().H8
            let scope = freshTeam "rewrite"
            let query = lean 8 5 0.0f

            (store :> IVectorStore).Upsert scope "c" query (chunk "first text" [])
            |> Async.RunSynchronously

            (store :> ISparseIndex).Upsert scope "c" (chunk "first text" [ "k", "v" ])
            |> Async.RunSynchronously

            let dense () =
                (store :> IVectorStore).Search [ scope ] query 5
                |> Async.RunSynchronously
                |> ids

            Expect.equal (dense ()) [ "c" ] "the embedding still describes the text"

            (store :> ISparseIndex).Upsert scope "c" (chunk "second text" [])
            |> Async.RunSynchronously

            Expect.equal (dense ()) [] "an embedding never describes other text"
    ]

let private hybridTests (live: Lazy<Live>) =
    let factScope = "fs-" + Guid.NewGuid().ToString "N"
    let otherFactScope = "fs-other-" + Guid.NewGuid().ToString "N"

    let seed () =
        let live = live.Force()
        let store = live.H8
        let scope = freshTeam "hybrid"
        insertFact live.DataSource factScope "f-head" true "public"
        insertFact live.DataSource factScope "f-old" false "public"
        insertFact live.DataSource otherFactScope "f-other" true "public"

        let cites (refs: Cite list) = [ ChunkMetadata.FactRefsKey, NarrativeFacts.CitationRef.encodeMetadata refs ]

        let rows = [
            "c-head", cites [ Cite.Fact "f-head" ]
            "c-old", cites [ Cite.Fact "f-old" ]
            "c-gone", cites [ Cite.Fact "f-gone" ]
            "c-other", cites [ Cite.Fact "f-other" ]
            "c-view", cites [ Cite.View "v:1" ]
            "c-plain", []
        ]

        (store :> IVectorStoreBatch).UpsertBatch scope [
            for i, (id, meta) in List.indexed rows do
                id, lean 8 0 (float32 i / 10.0f), chunk $"quarterly revenue {id}" meta
        ]
        |> Async.RunSynchronously

        store.WriteCitations(scope, "c-view", [ Cite.View "v:1", watermark [ "restricted" ] ])
        |> Async.RunSynchronously

        store, scope

    let search (store: PostgresKnowledgeChunkStore) scopes fact =
        store.HybridSearch {
            Filter = RetrievalFilter.ofScopes scopes
            Vector = lean 8 0 0.0f
            Text = "quarterly revenue"
            TopK = 10
            FactScope = fact
        }
        |> Async.RunSynchronously

    testList "hybrid search" [
        testCase "both legs are fused by reciprocal rank"
        <| fun _ ->
            let store, scope = seed ()
            let hits = search store [ scope ] (Some factScope)
            Expect.equal hits.Length 6 "every chunk"

            for hit in hits do
                let part rank =
                    rank |> Option.map (fun r -> 1.0 / float (60 + r)) |> Option.defaultValue 0.0

                Expect.floatClose
                    Accuracy.high
                    hit.Match.Score
                    (part hit.DenseRank + part hit.SparseRank)
                    $"{hit.Match.ChunkId}'s fused score"

            Expect.equal hits.Head.Match.ChunkId "c-head" "nearest on both legs"

        testCase "the citation join reads each cited fact in the fact scope, in the search's snapshot"
        <| fun _ ->
            let store, scope = seed ()

            let read =
                search store [ scope ] (Some factScope)
                |> List.map (fun h -> h.Match.ChunkId, h.Citations |> List.map (fun c -> c.Reference, c.Fact))
                |> Map.ofList

            Expect.equal read["c-head"] [ Cite.Fact "f-head", CitedFactRow.Present(true, Some "public") ] "the head"
            Expect.equal read["c-old"] [ Cite.Fact "f-old", CitedFactRow.Present(false, Some "public") ] "superseded"
            Expect.equal read["c-gone"] [ Cite.Fact "f-gone", CitedFactRow.Absent ] "absent"

            Expect.equal
                read["c-other"]
                [ Cite.Fact "f-other", CitedFactRow.Absent ]
                "a fact of another fact scope is not read"

            Expect.equal read["c-view"] [ Cite.View "v:1", CitedFactRow.NotRead ] "a view is not a fact"
            Expect.equal read["c-plain"] [] "no citation"

        testCase "with no fact scope no fact is read"
        <| fun _ ->
            let store, scope = seed ()

            for hit in search store [ scope ] None do
                for c in hit.Citations do
                    Expect.equal c.Fact CitedFactRow.NotRead $"{hit.Match.ChunkId}"

        testCase "a watermark survives a re-upsert that still names its edge"
        <| fun _ ->
            let store, scope = seed ()

            (store :> IVectorStore).Upsert
                scope
                "c-view"
                (lean 8 0 0.5f)
                (chunk "quarterly revenue c-view again" [
                    ChunkMetadata.FactRefsKey, NarrativeFacts.CitationRef.encodeMetadata [ Cite.View "v:1" ]
                ])
            |> Async.RunSynchronously

            let view =
                search store [ scope ] (Some factScope)
                |> List.find (fun h -> h.Match.ChunkId = "c-view")

            Expect.equal (view.Citations |> List.map _.Watermark) [ watermark [ "restricted" ] ] "the watermark is kept"

        testCase
            "only the chunks whose every citation is disclosable are admitted, cross-scope citations failing closed"
        <| fun _ ->
            let store, scope = seed ()

            let admitted =
                search store [ scope ] (Some factScope)
                |> CitationAdmission.admit None "u1" FactRetrieval Set.empty
                |> Async.RunSynchronously
                |> List.map _.Match.ChunkId
                |> Set.ofList

            Expect.equal
                admitted
                (set [ "c-head"; "c-plain" ])
                "superseded, absent, cross-scope and restricted withheld"

        testCase "a search reads neither the chunks nor the edges of a scope it does not name"
        <| fun _ ->
            let store, scope = seed ()
            let _, other = seed ()
            let hits = search store [ scope ] (Some factScope)
            Expect.isTrue (hits |> List.forall (fun h -> h.Match.Scope = scope)) "one scope's chunks"
            Expect.equal (search store [ other ] (Some factScope)).Length 6 "the other scope holds its own"
    ]

/// The plan of `sql` with `bind`'s parameters, with sequential scans priced
/// out so a small fixture plans as a large table would: through its indexes.
let private explain (dataSource: NpgsqlDataSource) (sql: string) (bind: NpgsqlCommand -> unit) =
    use conn = dataSource.OpenConnection()
    use tx = conn.BeginTransaction()

    do
        use cmd = new NpgsqlCommand("SET LOCAL enable_seqscan = off", conn, tx)
        cmd.ExecuteNonQuery() |> ignore

    use cmd =
        new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, COSTS OFF) " + sql, conn, tx)

    bind cmd
    use reader = cmd.ExecuteReader()
    let lines = ResizeArray<string>()

    while reader.Read() do
        lines.Add(reader.GetString 0)

    String.Join("\n", lines)

let private planTests (live: Lazy<Live>) =
    let planOptions = {
        h8Options with
            ChunkTable = "kbt_plan_chunk"
            CitationTable = "kbt_plan_cite"
    }

    let planned =
        lazy
            (let live = live.Force()
             dropStore live.DataSource planOptions
             let store = createWithDataSource live.DataSource planOptions
             let scope = freshTeam "plan"
             let factScope = "fs-plan"

             for i in 0..199 do
                 insertFact live.DataSource factScope (sprintf "pf-%03d" i) true "public"

             (store :> IVectorStoreBatch).UpsertBatch scope [
                 for i in 0..1999 do
                     sprintf "d:chunk:%d" i,
                     lean 8 (i % 8) (float32 (i % 97) / 97.0f),
                     chunk (sprintf "planned words row %d" i) [
                         ChunkMetadata.FactRefsKey,
                         NarrativeFacts.CitationRef.encodeMetadata [ Cite.Fact(sprintf "pf-%03d" (i % 200)) ]
                     ]
             ]
             |> Async.RunSynchronously

             for table in [ planOptions.ChunkTable; planOptions.CitationTable; FactsTable ] do
                 execute live.DataSource $"VACUUM ANALYZE {table}"

             live.DataSource, scope, factScope)

    let bind scope factScope topK (cmd: NpgsqlCommand) =
        let filter = RetrievalFilter.ofScopes [ scope ]
        Slice.bind (Slice.ofFilter planOptions filter) cmd

        cmd.Parameters.AddWithValue("pool_k", max topK planOptions.CandidatePool)
        |> ignore

        cmd.Parameters.AddWithValue("top_k", topK) |> ignore
        cmd.Parameters.AddWithValue("qvec", lean 8 3 0.1f) |> ignore
        cmd.Parameters.AddWithValue("query", "planned words") |> ignore
        cmd.Parameters.AddWithValue("rrf_k", planOptions.RrfK) |> ignore
        cmd.Parameters.AddWithValue("fact_scope", factScope) |> ignore

    let sliceOf scope =
        Slice.ofFilter planOptions (RetrievalFilter.ofScopes [ scope ])

    testList "plans (EXPLAIN after VACUUM ANALYZE)" [
        testCase "the dense candidates are read through the HNSW index under the LIMIT"
        <| fun _ ->
            let dataSource, scope, factScope = planned.Force()

            let plan =
                explain dataSource (Sql.densePage planOptions (sliceOf scope) false) (bind scope factScope 10)

            Expect.stringContains plan "Index Scan using kbt_plan_chunk_hnsw" plan
            Expect.stringContains plan "Limit" plan

        testCase "the exact fallback reads no HNSW index (the probe discriminates)"
        <| fun _ ->
            let dataSource, scope, factScope = planned.Force()

            let plan =
                explain dataSource (Sql.densePage planOptions (sliceOf scope) true) (bind scope factScope 10)

            Expect.isFalse (plan.Contains "kbt_plan_chunk_hnsw") plan

        testCase "the hybrid statement reads cited facts index-only, with no heap fetch"
        <| fun _ ->
            let dataSource, scope, factScope = planned.Force()

            let plan =
                explain dataSource (Sql.hybrid planOptions (sliceOf scope) false true) (bind scope factScope 10)

            Expect.stringContains plan $"Index Only Scan using {FactsTable}_cite_idx" plan
            Expect.stringContains plan "Heap Fetches: 0" plan
            Expect.stringContains plan "Index Scan using kbt_plan_chunk_hnsw" plan
    ]

let private parentChildLiveTests (live: Lazy<Live>) =
    testList "parent-child storage & small-to-big expansion" [
        testCaseAsync
            "persists parent_ordinal, heading_path, and is_searchable=false (null embedding) and deduplicates sibling hits in HybridSearch and RetrievalPipeline"
        <| async {
            let holder = live.Force()
            let store = holder.H64
            let scope = freshTeam "parent-child"
            let scopeKey = VectorScope.key scope

            let docSource =
                "# Service Runbook\n\n## Failover Steps\n\nAlpha drains active ingress traffic cleanly.\n\nOmega promotes replica and verifies routing."

            let alphaStart = docSource.IndexOf("Alpha drains", StringComparison.Ordinal)
            let alphaText = "Alpha drains active ingress traffic cleanly."
            let omegaStart = docSource.IndexOf("Omega promotes", StringComparison.Ordinal)
            let omegaText = "Omega promotes replica and verifies routing."

            let alphaSpan =
                (SourceSpan.create docSource alphaStart (alphaStart + alphaText.Length)).Value

            let omegaSpan =
                (SourceSpan.create docSource omegaStart (omegaStart + omegaText.Length)).Value

            let headings = [ "Service Runbook"; "Failover Steps" ]

            let parentChunk =
                chunk docSource []
                |> ToolUp.RAG.IngestionTypes.ChunkStructure.stampParentContainer headings

            let childAlpha =
                chunk alphaText []
                |> ToolUp.RAG.IngestionTypes.ChunkStructure.stampChildLeaf (Some 0) headings (Some alphaSpan)

            let childOmega =
                chunk omegaText []
                |> ToolUp.RAG.IngestionTypes.ChunkStructure.stampChildLeaf (Some 0) headings (Some omegaSpan)

            let pipeline =
                new ToolUp.RAG.RetrievalPipeline.RetrievalPipeline(
                    store,
                    lexicalEmbedder,
                    None,
                    sparseIndex = store,
                    options = noBoosts
                )

            do!
                (pipeline :> ToolUp.RAG.RetrievalPipeline.IBatchIndexer).IndexBatch
                    [
                        "runbook:chunk:0", parentChunk
                        "runbook:chunk:1", childAlpha
                        "runbook:chunk:2", childOmega
                    ]
                    scope

            // Verify underlying PostgreSQL column values directly on toolup_kb_chunk
            use checkCmd =
                holder.DataSource.CreateCommand(
                    $"SELECT ordinal, parent_ordinal, heading_path, is_searchable, embedding IS NULL FROM {h64Options.ChunkTable} WHERE scope = @scope AND doc_id = 'runbook' ORDER BY ordinal"
                )

            checkCmd.Parameters.AddWithValue("scope", scopeKey) |> ignore
            use! reader = checkCmd.ExecuteReaderAsync() |> Async.AwaitTask

            let rows = ResizeArray<int * int option * string list * bool * bool>()

            while reader.Read() do
                let ord = reader.GetInt32 0
                let pOrd = if reader.IsDBNull 1 then None else Some(reader.GetInt32 1)

                let hPath =
                    if reader.IsDBNull 2 then
                        []
                    else
                        reader.GetFieldValue<string array>(2) |> Array.toList

                let searchable = reader.GetBoolean 3
                let embNull = reader.GetBoolean 4
                rows.Add(ord, pOrd, hPath, searchable, embNull)

            reader.Close()

            Expect.equal
                (rows |> Seq.toList)
                [
                    0, None, headings, false, true
                    1, Some 0, headings, true, false
                    2, Some 0, headings, true, false
                ]
                "toolup_kb_chunk stores parent container (is_searchable=false, embedding IS NULL) and linked child leaves"

            // Verify HybridSearch post-LIMIT TopK parent expansion & sibling deduplication
            let! qVec = lexicalEmbedder.GenerateEmbedding "Alpha drains ingress Omega promotes replica routing"

            let! hybridHits =
                store.HybridSearch {
                    Filter = RetrievalFilter.ofScopes [ scope ]
                    Vector = qVec
                    Text = "ingress replica routing"
                    TopK = 5
                    FactScope = None
                }

            Expect.hasLength hybridHits 1 "HybridSearch deduplicates sibling hits sharing parent_ordinal=0"

            Expect.equal
                hybridHits[0].Match.Content
                docSource
                "HybridSearch expands matched child to parent section content"

            let hybridSpans =
                ToolUp.RAG.IngestionTypes.ChunkStructure.childSpans hybridHits[0].Match.Metadata

            Expect.hasLength hybridSpans 2 "HybridSearch preserves both matched sibling SourceSpans"

            // Verify RetrievalPipeline end-to-end over PostgresKnowledgeChunkStore
            let req =
                RetrievalRequest.create "Alpha drains ingress Omega promotes replica routing" [ scope ] 5 Interleaved

            let ctx = AccessContexts.forSubject (TeamMember("reader-1", scopeKey.Substring 5))
            let! retrieved = (pipeline :> IRetrievalPipeline).Retrieve req ctx

            Expect.hasLength retrieved 1 "RetrievalPipeline deduplicates sibling hits over PostgresKnowledgeChunkStore"
            Expect.equal retrieved[0].Content docSource "RetrievalPipeline returns expanded parent section context"

            Expect.equal
                (ToolUp.RAG.IngestionTypes.ChunkStructure.tryHeadingPath retrieved[0].Metadata)
                (Some headings)
                "heading_path breadcrumbs preserved"

            let pipelineSpans =
                ToolUp.RAG.IngestionTypes.ChunkStructure.childSpans retrieved[0].Metadata

            Expect.hasLength
                pipelineSpans
                2
                "both matched child highlight SourceSpans preserved through RetrievalPipeline"
        }
    ]

let private liveTests (connectionString: string) =
    let live = lazy (startLive connectionString)

    let harness () : ISparseIndexContract.SparseIndexHarness = {
        Open = fun () -> live.Force().H8 :> ISparseIndex
        Close = ignore
        Dispose = ignore
    }

    // Each open is a new store over the same tables, so the pack's reopen
    // reads back what an earlier instance wrote.
    let batchHarness (options: KnowledgeStoreOptions) () : IVectorStoreBatchContract.VectorStoreHarness = {
        Dimensions = options.Dimensions
        Open = fun () -> createWithDataSource (live.Force().DataSource) options :> IVectorStore
        Close = fun store -> (store :?> IDisposable).Dispose()
        Dispose = ignore
    }

    testList LiveList [
        IVectorStoreContract.tests "PostgresKnowledgeChunkStore" (fun _ -> live.Force().H8 :> IVectorStore)
        IVectorStoreBatchContract.tests "PostgresKnowledgeChunkStore (halfvec)" (batchHarness h8Options)
        IVectorStoreBatchContract.tests "PostgresKnowledgeChunkStore (vector)" (batchHarness v8Options)
        ISparseIndexContract.tests "PostgresKnowledgeChunkStore" harness
        ISparseIndexBatchContract.tests "PostgresKnowledgeChunkStore" harness
        ISparseIndexLifecycleContract.tests "PostgresKnowledgeChunkStore" harness
        pipelineTests live
        pushdownTests live
        storageTests live
        hybridTests live
        parentChildLiveTests live
        planTests live
    ]

let tests =
    testList "knowledge chunk store" [
        structuralTests

        match liveConnectionString with
        | Some connectionString -> liveTests connectionString
        | None -> testList LiveList [ ptestCase $"skipped — {LiveConnectionEnvVar} not set" <| fun _ -> () ]
    ]