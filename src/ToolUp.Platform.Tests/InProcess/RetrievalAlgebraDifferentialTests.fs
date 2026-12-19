// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.RetrievalAlgebraDifferentialTests

open System
open System.Text.Json
open Expecto
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Compose
open ToolUp.Platform.Narrative

// Bind the extracted F* oracle before opening `ToolUp.RAG` so every model
// call resolves unambiguously to the Custard extraction.
module Proved = RetrievalAlgebra

open ToolUp.RAG
open ToolUp.RAG.RetrievalPipeline

// ─── RetrievalAlgebra — the proved retrieval algebra as oracle ───────
//
// `proofs/RetrievalAlgebra.fst` models the pure ranking, RRF fusion,
// slice/disclosure pre-filter, widening, exact min-max normalisation,
// boost, `MinScore`, adaptive-K, truncation, and merge algebra of
// `RetrievalPipeline.RetrievalAlgebraKernel`, and proves:
//   1. `rrf_total_order_invariant` (plus `rrf_sort_permutation_invariant`)
//   2. `prefilter_pushdown_sound_and_complete` (plus `prefilter_eligible_sound`
//      and `post_filter_incomplete_witness`)
//   3. `score_normalisation_noninterference` (plus `insert_inadmissible_invisible`,
//      `delete_inadmissible_invisible`, `rescore_inadmissible_invisible`, and
//      `post_normalise_interferes_witness`).
//
// Every test below compares production (`RetrievalPipeline` and its internal
// `RetrievalAlgebraKernel`) against the committed Custard extraction over
// evaluation fixtures (`eval-filtered.json`, `platform-readme.json`) and
// adversarial multi-collection pools, and includes a committed go-red mutant
// reusing `RetrievalAdmission.admitting` to reproduce Defect F2 (recall
// starvation and `MinScore` perturbation).

// ─── Bridge between production types and the Custard model ───────────

let private ordinalCmp (a: string) (b: string) : bigint = bigint (String.CompareOrdinal(a, b))

let private toModelRat (r: RetrievalAlgebraKernel.ExactRat) : Proved.rat = {
    Proved.rat_num = r.Num
    rat_den = r.Den
}

let private ofModelRat (r: Proved.rat) : RetrievalAlgebraKernel.ExactRat = { Num = r.rat_num; Den = r.rat_den }

let private toModelScope (s: VectorScope) : Proved.vector_scope =
    match s with
    | Platform -> Proved.ScopePlatform
    | Deployment -> Proved.ScopeDeployment
    | Team id -> Proved.ScopeTeam id
    | User id -> Proved.ScopeUser id

let private ofModelScope (s: Proved.vector_scope) : VectorScope =
    match s with
    | Proved.ScopePlatform -> Platform
    | Proved.ScopeDeployment -> Deployment
    | Proved.ScopeTeam id -> Team id
    | Proved.ScopeUser id -> User id

let private toModelOpt (o: 'a option) : Proved.opt<'a> =
    match o with
    | Some x -> Proved.OSome x
    | None -> Proved.ONone

let private toModelMerge (s: MergeStrategy) : Proved.merge_strategy =
    match s with
    | Interleaved -> Proved.MergeInterleaved
    | Separate -> Proved.MergeSeparate

let private exactOfFloat (x: float) : RetrievalAlgebraKernel.ExactRat =
    if Double.IsNaN x || Double.IsInfinity x || x = 0.0 then
        RetrievalAlgebraKernel.ratZero
    else
        let bits = BitConverter.DoubleToInt64Bits x
        let neg = (bits >>> 63) <> 0L
        let rawExp = int ((bits >>> 52) &&& 0x7FFL)
        let frac = bits &&& 0xFFFFFFFFFFFFFL

        let mant, exp2 =
            if rawExp = 0 then
                bigint frac, -1074
            else
                bigint (frac ||| (1L <<< 52)), rawExp - 1075

        let signed = if neg then -mant else mant

        if exp2 >= 0 then
            {
                Num = signed * (bigint.Pow(2I, exp2))
                Den = 1I
            }
        else
            RetrievalAlgebraKernel.ratReduce {
                Num = signed
                Den = bigint.Pow(2I, -exp2)
            }

let private toModelCandidate (m: VectorMatch) (score: RetrievalAlgebraKernel.ExactRat) : Proved.candidate<VectorMatch> = {
    Proved.cand_scope = toModelScope m.Scope
    cand_chunk_id = m.ChunkId
    cand_score = toModelRat score
    cand_payload = m
}

let private toModelAttrs (m: VectorMatch) : Proved.chunk_attrs = {
    Proved.attr_metadata =
        m.Metadata
        |> Map.toList
        |> List.map (fun (k, v) -> { Proved.kv_key = k; kv_val = v })
    attr_origin = m.Metadata.TryFind ChunkMetadata.OriginKey |> toModelOpt
    attr_citations =
        RetrievalAlgebraKernel.citationsOf m
        |> List.map (function
            | Ok r -> Proved.CitOk(NarrativeFacts.CitationRef.render r)
            | Error _ -> Proved.CitMalformed)
}

let private toModelAttrCandidate (m: VectorMatch) : Proved.candidate<Proved.chunk_attrs> = {
    cand_scope = toModelScope m.Scope
    cand_chunk_id = m.ChunkId
    cand_score = exactOfFloat m.Score |> toModelRat
    cand_payload = toModelAttrs m
}

let private toModelFilter (f: RetrievalFilter) : Proved.retrieval_filter = {
    Proved.flt_scopes = f.SearchScopes |> List.map toModelScope
    flt_required_metadata =
        f.RequiredMetadata
        |> Map.toList
        |> List.map (fun (k, v) -> { Proved.kv_key = k; kv_val = v })
    flt_allowed_origins =
        f.AllowedOrigins
        |> Option.map (Set.toList >> List.map ChunkOrigin.toMetadataValue)
        |> toModelOpt
}

let private toModelHit (h: RetrievalAlgebraKernel.RankedHit) : Proved.ranked_hit<VectorMatch> = {
    Proved.hit_leg_order = bigint h.LegOrder
    hit_rank = bigint h.Rank
    hit_cand = toModelCandidate h.Match (exactOfFloat h.Match.Score)
}

let private shuffle (rng: Random) (items: 'a list) : 'a list =
    let arr = List.toArray items

    for i = arr.Length - 1 downto 1 do
        let j = rng.Next(i + 1)
        let tmp = arr[i]
        arr[i] <- arr[j]
        arr[j] <- tmp

    Array.toList arr

let private makeMatch
    (scope: VectorScope)
    (id: string)
    (score: float)
    (content: string)
    (meta: (string * string) list)
    =
    {
        ChunkId = id
        Content = content
        Score = score
        Scope = scope
        Metadata = Map.ofList meta
    }

// ─── Minimal deterministic fixtures for real `RetrievalPipeline` ─────

let private teamScope = Team "alpha"
let private teamAccess = AccessContexts.teamMember "u-alpha" "alpha"
let private audienceKey = "audience"

let private openAudience =
    { new RetrievalAdmission.IRetrievalAdmission with
        member _.Admit _ matches =
            async.Return(matches |> List.filter (fun m -> m.Metadata.TryFind audienceKey = Some "open"))
    }

/// Deterministic constant embedder: all vectors are `[1f; 0f]`, so rank order
/// is driven cleanly by the synthetic backing stores below.
let private unitEmbedder =
    { new IEmbeddingProvider with
        member _.ProviderId = "test-algebra"
        member _.ModelId = "unit-2d"
        member _.Dimensions = 2
        member _.GenerateEmbedding _ = async.Return [| 1.0f; 0.0f |]

        member _.GenerateEmbeddings texts =
            async.Return(texts |> Seq.map (fun _ -> [| 1.0f; 0.0f |]) |> Seq.toArray)
    }

/// Fixed-ranking backing store whose row order can be permuted on demand and
/// which optionally implements `IFilteredRetrievalStore` pushdown.
type private RankedMemoryStores(denseItems: VectorMatch list, sparseItems: VectorMatch list, pushdown: bool) =
    let mutable denseRows = denseItems
    let mutable sparseRows = sparseItems

    member _.SetOrder(dense: VectorMatch list, sparse: VectorMatch list) =
        denseRows <- dense
        sparseRows <- sparse

    member _.VectorStore =
        { new IVectorStore with
            member _.Upsert _ _ _ _ = async.Return()

            member _.Search scopes _ topK =
                let allowed = Set.ofList scopes

                denseRows
                |> List.filter (fun m -> allowed.Contains m.Scope)
                |> List.sortWith (fun a b ->
                    let sc = compare b.Score a.Score

                    if sc <> 0 then
                        sc
                    else
                        RetrievalAlgebraKernel.compareKey (a.Scope, a.ChunkId) (b.Scope, b.ChunkId))
                |> List.truncate topK
                |> async.Return

            member _.ListChunks _ _ = async.Return []
            member _.DeleteChunk _ _ = async.Return()
            member _.RestoreChunk _ _ = async.Return()
            member _.Vacuum _ _ = async.Return 0
            member _.DeleteByScope _ = async.Return()

            member _.ListScopes() =
                denseRows |> List.map _.Scope |> List.distinct |> async.Return

            member _.Erase(_, _, _, _) =
                async.Return(
                    Ok {
                        HandlerName = "algebra-test-vector"
                        RecordsAffected = 0
                        Note = None
                    }
                )
          interface IFilteredRetrievalStore with
              member _.SearchFiltered filter query topK =
                  if not pushdown then
                      async.Return None
                  else
                      match query with
                      | FilteredQuery.Dense _ ->
                          denseRows
                          |> List.filter (RetrievalFilter.admits filter)
                          |> List.sortWith (fun a b ->
                              let sc = compare b.Score a.Score

                              if sc <> 0 then
                                  sc
                              else
                                  RetrievalAlgebraKernel.compareKey (a.Scope, a.ChunkId) (b.Scope, b.ChunkId))
                          |> List.truncate topK
                          |> Some
                          |> async.Return
                      | FilteredQuery.Keyword _ -> async.Return None
        }

    member _.SparseIndex =
        { new ISparseIndex with
            member _.Upsert _ _ _ = async.Return()

            member _.Search scopes _ topK =
                let allowed = Set.ofList scopes

                sparseRows
                |> List.filter (fun m -> allowed.Contains m.Scope)
                |> List.sortWith (fun a b ->
                    let sc = compare b.Score a.Score

                    if sc <> 0 then
                        sc
                    else
                        RetrievalAlgebraKernel.compareKey (a.Scope, a.ChunkId) (b.Scope, b.ChunkId))
                |> List.truncate topK
                |> async.Return

            member _.DeleteByScope _ = async.Return()
            member _.DeleteChunk _ _ = async.Return()

            member _.Erase(_, _, _, _) =
                async.Return(
                    Ok {
                        HandlerName = "algebra-test-sparse"
                        RecordsAffected = 0
                        Note = None
                    }
                )
          interface IFilteredRetrievalStore with
              member _.SearchFiltered filter query topK =
                  if not pushdown then
                      async.Return None
                  else
                      match query with
                      | FilteredQuery.Keyword _ ->
                          sparseRows
                          |> List.filter (RetrievalFilter.admits filter)
                          |> List.sortWith (fun a b ->
                              let sc = compare b.Score a.Score

                              if sc <> 0 then
                                  sc
                              else
                                  RetrievalAlgebraKernel.compareKey (a.Scope, a.ChunkId) (b.Scope, b.ChunkId))
                          |> List.truncate topK
                          |> Some
                          |> async.Return
                      | FilteredQuery.Dense _ -> async.Return None
        }

let private zeroBoostOptions: RetrievalPipelineOptions = {
    RetrievalPipelineOptions.defaults with
        ActiveModuleBoost = 0.0
        SummaryBoost = 0.0
        FactNarrativeJoinBoost = 0.0
}

// ─── Minimal loader for linked `ToolUp.RAG.Evaluation` fixtures ──────

type private EvalCorpusRow = {
    ChunkId: string
    Content: string
    Scope: VectorScope
    Metadata: Map<string, string>
}

type private EvalQueryRow = {
    Id: string
    Scopes: VectorScope list
    Filters: Map<string, string>
}

let private parseScope (raw: string) : VectorScope =
    match raw.Trim().ToLowerInvariant() with
    | "platform" -> Platform
    | "deployment" -> Deployment
    | s when s.StartsWith "team:" -> Team(s.Substring 5)
    | s when s.StartsWith "user:" -> User(s.Substring 5)
    | other -> failtestf "Unknown fixture scope '%s'" other

let private loadEvalFixture (name: string) : EvalCorpusRow list * EvalQueryRow list =
    let path = IO.Path.Combine(AppContext.BaseDirectory, "fixtures", name)
    Expect.isTrue (IO.File.Exists path) $"Expected linked fixture {name} at {path}"
    use doc = JsonDocument.Parse(IO.File.ReadAllText path)
    let root = doc.RootElement

    let corpus = [
        for el in root.GetProperty("corpus").EnumerateArray() do
            let meta =
                match el.TryGetProperty "metadata" with
                | true, m when m.ValueKind = JsonValueKind.Object ->
                    m.EnumerateObject()
                    |> Seq.map (fun p -> p.Name, p.Value.GetString())
                    |> Map.ofSeq
                | _ -> Map.empty

            {
                ChunkId = el.GetProperty("chunkId").GetString()
                Content = el.GetProperty("content").GetString()
                Scope = el.GetProperty("scope").GetString() |> parseScope
                Metadata = meta
            }
    ]

    let queries = [
        for el in root.GetProperty("queries").EnumerateArray() do
            let scopes = [
                for s in el.GetProperty("scopes").EnumerateArray() do
                    parseScope (s.GetString())
            ]

            let filters =
                match el.TryGetProperty "filters" with
                | true, f when f.ValueKind = JsonValueKind.Object ->
                    f.EnumerateObject()
                    |> Seq.map (fun p -> p.Name, p.Value.GetString())
                    |> Map.ofSeq
                | _ -> Map.empty

            {
                Id = el.GetProperty("id").GetString()
                Scopes = scopes
                Filters = filters
            }
    ]

    corpus, queries

// ─── Comparison helpers ──────────────────────────────────────────────

let private describeEntry (m: VectorMatch, r: RetrievalAlgebraKernel.ExactRat) =
    m.Scope, m.ChunkId, m.Content, RetrievalAlgebraKernel.ratReduce r

let private compareExactLists
    (label: string)
    (prod: (VectorMatch * RetrievalAlgebraKernel.ExactRat) list)
    (model: Proved.candidate<VectorMatch> list)
    =
    let prodDesc = prod |> List.map describeEntry

    let modelDesc =
        model
        |> List.map (fun c ->
            ofModelScope c.cand_scope,
            c.cand_chunk_id,
            c.cand_payload.Content,
            RetrievalAlgebraKernel.ratReduce (ofModelRat c.cand_score))

    Expect.equal prodDesc modelDesc label

// ─── Differential test pack ──────────────────────────────────────────

[<Tests>]
let tests =
    testList "RetrievalAlgebra - the proved retrieval algebra as oracle" [

        testCase "rrf fusion and sort agree with the Custard oracle under permuted enumeration order"
        <| fun () ->
            let rng = Random 1638

            let dense = [
                makeMatch Platform "c-02" 0.90 "p-c02" [ "audience", "open" ]
                makeMatch Deployment "c-01" 0.80 "d-c01" [ "audience", "open" ]
                makeMatch (Team "alpha") "c-01" 0.70 "ta-c01" [ "audience", "open" ]
                makeMatch (Team "beta") "c-01" 0.60 "tb-c01" [ "audience", "open" ]
                makeMatch (User "u1") "c-01" 0.50 "u1-c01" [ "audience", "open" ]
                makeMatch (User "u2") "c-01" 0.50 "u2-c01" [ "audience", "open" ]
                makeMatch Deployment "shared" 0.50 "dense-shared" [ "audience", "open" ]
            ]

            let sparse = [
                makeMatch (User "u2") "c-01" 0.90 "u2-c01" [ "audience", "open" ]
                makeMatch (User "u1") "c-01" 0.50 "u1-c01" [ "audience", "open" ]
                makeMatch (Team "beta") "c-01" 0.60 "tb-c01" [ "audience", "open" ]
                makeMatch (Team "alpha") "c-01" 0.70 "ta-c01" [ "audience", "open" ]
                makeMatch Deployment "c-01" 0.80 "d-c01" [ "audience", "open" ]
                makeMatch Platform "c-02" 0.90 "p-c02" [ "audience", "open" ]
                makeMatch Deployment "shared" 0.50 "sparse-shared" [ "audience", "open" ]
            ]

            let hits =
                RetrievalAlgebraKernel.tagLeg 0 dense @ RetrievalAlgebraKernel.tagLeg 1 sparse

            let baselineProd =
                RetrievalAlgebraKernel.fuseRRFExact RetrievalAlgebraKernel.rrfKInt dense sparse

            let baselineModel =
                Proved.fuse_rrf
                    RetrievalAlgebraKernel.rrfKInt
                    ordinalCmp
                    (dense |> List.map (fun m -> toModelCandidate m (exactOfFloat m.Score)))
                    (sparse |> List.map (fun m -> toModelCandidate m (exactOfFloat m.Score)))

            compareExactLists "baseline fuseRRF matches Custard oracle" baselineProd baselineModel

            for trial in 1..25 do
                let permuted = shuffle rng hits

                let prodPerm =
                    RetrievalAlgebraKernel.fuseRankedHitsExact RetrievalAlgebraKernel.rrfKInt permuted

                let modelPerm =
                    Proved.fuse_ranked_hits RetrievalAlgebraKernel.rrfKInt ordinalCmp (permuted |> List.map toModelHit)

                compareExactLists $"permuted hit stream #{trial} matches baseline and oracle" prodPerm baselineModel

                Expect.equal
                    (prodPerm |> List.map describeEntry)
                    (baselineProd |> List.map describeEntry)
                    $"permuted hit stream #{trial} is invariant in production"

                let modelSortedPerm = Proved.sort_rrf ordinalCmp (shuffle rng baselineModel)

                compareExactLists $"permuted sort_rrf #{trial} stays identical" baselineProd modelSortedPerm

            let sharedEntry =
                baselineProd
                |> List.find (fun (m, _) -> m.Scope = Deployment && m.ChunkId = "shared")
                |> fst

            Expect.equal sharedEntry.Content "dense-shared" "equal raw score breaks tie toward dense leg"

        testCase "eval fixtures match the Custard pre-filter, normalisation, and merge oracle"
        <| fun () ->
            for fixtureName in [ "eval-filtered.json"; "platform-readme.json" ] do
                let corpus, queries = loadEvalFixture fixtureName

                let matches =
                    corpus
                    |> List.mapi (fun i row ->
                        let score = 1.0 - float i * 0.01
                        makeMatch row.Scope row.ChunkId score row.Content (Map.toList row.Metadata))

                let modelCorpus =
                    matches |> List.map (fun m -> toModelCandidate (m) (exactOfFloat m.Score))

                let modelAttrCorpus = matches |> List.map toModelAttrCandidate

                for q in queries do
                    let filter = {
                        RetrievalFilter.ofScopes q.Scopes with
                            RequiredMetadata = q.Filters
                    }

                    let modelFilter = toModelFilter filter

                    let prodElig =
                        RetrievalAlgebraKernel.eligibleOf
                            32
                            (RetrievalAlgebraKernel.candidateEligible filter Map.empty (fun _ -> true))
                            matches

                    let modelElig =
                        Proved.widened_prefilter
                            (Proved.candidate_eligible modelFilter (fun _ -> true) (fun _ -> true))
                            modelAttrCorpus
                            32I

                    Expect.equal
                        (prodElig |> List.map (fun m -> m.Scope, m.ChunkId))
                        (modelElig |> List.map (fun c -> ofModelScope c.cand_scope, c.cand_chunk_id))
                        $"{fixtureName}/{q.Id} pre-filter eligibility matches Custard oracle"

                    let fusedProd =
                        RetrievalAlgebraKernel.fuseRRFExact RetrievalAlgebraKernel.rrfKInt prodElig (List.rev prodElig)

                    let fusedModel =
                        Proved.fuse_rrf
                            RetrievalAlgebraKernel.rrfKInt
                            ordinalCmp
                            (prodElig |> List.map (fun m -> toModelCandidate m (exactOfFloat m.Score)))
                            (List.rev prodElig
                             |> List.map (fun m -> toModelCandidate m (exactOfFloat m.Score)))

                    let normProd = RetrievalAlgebraKernel.normaliseWithinPoolExact fusedProd
                    let normModel = Proved.normalise_within_pool fusedModel
                    compareExactLists $"{fixtureName}/{q.Id} normalised fused pool matches oracle" normProd normModel

                    for strategy in [ Interleaved; Separate ] do
                        let mergedProd, _ =
                            RetrievalAlgebraKernel.mergeMatches strategy false q.Scopes 5 (normProd |> List.map fst)

                        let mergedModel =
                            Proved.merge_pool
                                ordinalCmp
                                (toModelMerge strategy)
                                (q.Scopes |> List.map toModelScope)
                                5I
                                (normProd |> List.map (fun (m, r) -> toModelCandidate m r))

                        Expect.equal
                            (mergedProd |> List.map (fun m -> m.Scope, m.ChunkId))
                            (mergedModel |> List.map (fun c -> ofModelScope c.cand_scope, c.cand_chunk_id))
                            $"{fixtureName}/{q.Id}/{strategy} merge matches Custard oracle"

                    ignore modelCorpus

        testCase "derived-citation disclosure predicate matches the Custard oracle"
        <| fun () ->
            let okRef = NarrativeFacts.CitationRef.Fact "fact-open"
            let deniedRef = NarrativeFacts.CitationRef.Fact "fact-secret"

            let verdicts =
                Map.ofList [
                    okRef, CitationVerdict.Disclosable
                    deniedRef, CitationVerdict.Withheld "policy-a"
                ]

            let encodedOk = NarrativeFacts.CitationRef.encodeMetadata [ okRef ]
            let encodedDenied = NarrativeFacts.CitationRef.encodeMetadata [ okRef; deniedRef ]

            let encodedUnknown =
                NarrativeFacts.CitationRef.encodeMetadata [ NarrativeFacts.CitationRef.Fact "fact-missing" ]

            let candidates = [
                makeMatch teamScope "no-cits" 0.9 "plain" []
                makeMatch teamScope "ok-cits" 0.8 "open" [ ChunkMetadata.FactRefsKey, encodedOk ]
                makeMatch teamScope "denied-cits" 0.7 "secret" [ ChunkMetadata.FactRefsKey, encodedDenied ]
                makeMatch teamScope "unknown-cits" 0.6 "unknown" [ ChunkMetadata.FactRefsKey, encodedUnknown ]
                makeMatch teamScope "bad-cits" 0.5 "bad" [ ChunkMetadata.FactRefsKey, "not-a-valid-ref:::" ]
            ]

            let filter = RetrievalFilter.ofScopes [ teamScope ]
            let modelFilter = toModelFilter filter

            let modelVerdict (cid: string) =
                cid = NarrativeFacts.CitationRef.render okRef

            let prod =
                candidates
                |> List.filter (RetrievalAlgebraKernel.candidateEligible filter verdicts (fun _ -> true))
                |> List.map _.ChunkId

            let model =
                candidates
                |> List.map toModelAttrCandidate
                |> Proved.filter_list (Proved.candidate_eligible modelFilter modelVerdict (fun _ -> true))
                |> List.map _.cand_chunk_id

            Expect.equal prod model "derived-disclosure decisions match Custard oracle"
            Expect.equal prod [ "no-cits"; "ok-cits" ] "only uncited and affirmatively disclosed chunks survive"

        testCaseAsync "pipeline pushdown, widening, boost, and noninterference match the Custard oracle"
        <| async {
            let openDense = [
                for i in 1..5 do
                    makeMatch teamScope $"open-{i}" (0.60 - float i * 0.05) $"open content {i}" [
                        audienceKey, "open"
                        ChunkMetadata.IsSummaryKey, (if i = 5 then "true" else "false")
                    ]
            ]

            let openSparse =
                openDense |> List.mapi (fun i m -> { m with Score = 0.20 + float i * 0.08 })

            let closedExtra = [
                for i in 1..40 do
                    makeMatch teamScope $"closed-{i:D2}" (0.99 - float i * 0.005) $"restricted content {i}" [
                        audienceKey, "closed"
                    ]
            ]

            let runWith (pushdown: bool) (withClosed: bool) (rescoreClosed: bool) = async {
                let closed =
                    if not withClosed then
                        []
                    elif rescoreClosed then
                        closedExtra |> List.map (fun m -> { m with Score = 0.999 })
                    else
                        closedExtra

                let stores = RankedMemoryStores(closed @ openDense, closed @ openSparse, pushdown)

                let pipeline =
                    new RetrievalPipeline(
                        stores.VectorStore,
                        unitEmbedder,
                        Some openAudience,
                        sparseIndex = stores.SparseIndex,
                        options = {
                            zeroBoostOptions with
                                SummaryBoost = 0.10
                        },
                        platformKnowledgeBase = FeatureMode.Enabled
                    )
                    :> IRetrievalPipeline

                let scored = pipeline :?> IScoredRetrievalPipeline
                let req = RetrievalRequest.create "query" [ teamScope ] 5 Interleaved
                return! scored.RetrieveScored req teamAccess
            }

            let! aloneWiden = runWith false false false
            let! besideWiden = runWith false true false
            let! rescoredWiden = runWith false true true
            let! besidePushdown = runWith true true false

            let summaryOf (pool: ScoredPool) =
                pool.Space,
                pool.Unit,
                pool.DenseSimilarity,
                pool.Matches |> List.map (fun m -> m.Scope, m.ChunkId, m.Score)

            Expect.equal
                (summaryOf besideWiden)
                (summaryOf aloneWiden)
                "inserting 40 closed chunks leaves ScoredPool identical"

            Expect.equal
                (summaryOf rescoredWiden)
                (summaryOf aloneWiden)
                "rescoring 40 closed chunks leaves ScoredPool identical"

            Expect.equal
                (summaryOf besidePushdown)
                (summaryOf aloneWiden)
                "IFilteredRetrievalStore pushdown matches widening"

            Expect.hasLength besideWiden.Matches 5 "no recall starvation across 40 closed chunks"

            let sortDesc (rows: VectorMatch list) =
                rows
                |> List.sortWith (fun a b ->
                    let sc = compare b.Score a.Score

                    if sc <> 0 then
                        sc
                    else
                        RetrievalAlgebraKernel.compareKey (a.Scope, a.ChunkId) (b.Scope, b.ChunkId))

            let modelPool =
                Proved.run_fused_pipeline
                    RetrievalAlgebraKernel.rrfKInt
                    ordinalCmp
                    (fun (c: Proved.candidate<VectorMatch>) ->
                        c.cand_payload.Metadata.TryFind audienceKey = Some "open")
                    32I
                    (fun unitVal (c: Proved.candidate<VectorMatch>) ->
                        if c.cand_payload.Metadata.TryFind ChunkMetadata.IsSummaryKey = Some "true" then
                            {
                                Proved.rat_num = unitVal.rat_num
                                rat_den = unitVal.rat_den * 10I
                            }
                        else
                            { Proved.rat_num = 0I; rat_den = 1I })
                    5I
                    Proved.ONone
                    (sortDesc (closedExtra @ openDense)
                     |> List.map (fun m -> toModelCandidate m (exactOfFloat m.Score)))
                    (sortDesc (closedExtra @ openSparse)
                     |> List.map (fun m -> toModelCandidate m (exactOfFloat m.Score)))

            Expect.equal
                (besideWiden.Matches |> List.map (fun m -> m.Scope, m.ChunkId))
                (modelPool.pool_matches
                 |> List.map (fun c -> ofModelScope c.cand_scope, c.cand_chunk_id))
                "production ScoredPool matches Proved.run_fused_pipeline order and IDs"

            for prodMatch, modelCand in List.zip besideWiden.Matches modelPool.pool_matches do
                let expectedScore =
                    RetrievalAlgebraKernel.ratToFloat (ofModelRat modelCand.cand_score)

                Expect.floatClose
                    Accuracy.high
                    prodMatch.Score
                    expectedScore
                    $"score for {prodMatch.ChunkId} matches exact rational oracle"

            let prodDenseSim =
                Expect.wantSome besideWiden.DenseSimilarity "dense similarity present"

            let modelDenseSim =
                match modelPool.pool_dense_similarity with
                | Proved.OSome r -> RetrievalAlgebraKernel.ratToFloat (ofModelRat r)
                | Proved.ONone -> failtest "expected Some dense similarity from oracle"

            Expect.floatClose Accuracy.high prodDenseSim modelDenseSim "DenseSimilarity matches oracle"
        }

        testCaseAsync "adaptive-K and MinScore gate match the Custard oracle"
        <| async {
            let pool = [
                makeMatch teamScope "a" 1.0 "a" []
                makeMatch teamScope "b" 0.9 "b" []
                makeMatch teamScope "c" 0.2 "c" []
                makeMatch teamScope "d" 0.1 "d" []
            ]

            let hint = { MinK = 1; MaxK = 4; ScoreFloor = 0.5 }
            let prodCount = RetrievalAlgebraKernel.adaptiveCount hint pool

            let modelCount =
                Proved.adaptive_count
                    (bigint hint.MinK)
                    (bigint hint.MaxK)
                    (exactOfFloat hint.ScoreFloor |> toModelRat)
                    (pool |> List.map (fun m -> exactOfFloat m.Score |> toModelRat))

            Expect.equal (bigint prodCount) modelCount "adaptive-K cliff matches Custard oracle"

            for threshold in [ 0.0; 0.2; 0.5; 0.9; 1.0 ] do
                for m in pool do
                    let prodAdmits =
                        RetrievalScoreSpace.admits RetrievalScoreSpace.Fused (Some threshold) m.Score

                    let modelAdmits =
                        Proved.min_score_admits
                            (Proved.OSome(exactOfFloat threshold |> toModelRat))
                            (exactOfFloat m.Score |> toModelRat)

                    Expect.equal prodAdmits modelAdmits $"MinScore {threshold} on {m.Score}"
        }

        testCaseAsync
            "go-red mutant catches post-normalisation RetrievalAdmission on recall starvation and MinScore perturbation"
        <| async {
            let openChunkA = makeMatch teamScope "open-a" 0.40 "open a" [ audienceKey, "open" ]
            let openChunkB = makeMatch teamScope "open-b" 0.30 "open b" [ audienceKey, "open" ]

            let closedHi = [
                for i in 1..6 do
                    makeMatch teamScope $"closed-{i}" (0.99 - float i * 0.01) $"closed {i}" [ audienceKey, "closed" ]
            ]

            let runPipeline (useMutant: bool) (withClosed: bool) (topK: int) = async {
                let allDense = (if withClosed then closedHi else []) @ [ openChunkA; openChunkB ]
                let allSparse = (if withClosed then closedHi else []) @ [ openChunkA; openChunkB ]
                let stores = RankedMemoryStores(allDense, allSparse, false)

                let pipeline =
                    if useMutant then
                        let inner =
                            new RetrievalPipeline(
                                stores.VectorStore,
                                unitEmbedder,
                                None,
                                sparseIndex = stores.SparseIndex,
                                options = zeroBoostOptions,
                                platformKnowledgeBase = FeatureMode.Enabled
                            )
                            :> IRetrievalPipeline

                        RetrievalAdmission.admitting openAudience inner :?> IScoredRetrievalPipeline
                    else
                        new RetrievalPipeline(
                            stores.VectorStore,
                            unitEmbedder,
                            Some openAudience,
                            sparseIndex = stores.SparseIndex,
                            options = zeroBoostOptions,
                            platformKnowledgeBase = FeatureMode.Enabled
                        )
                        :> IScoredRetrievalPipeline

                let req = RetrievalRequest.create "query" [ teamScope ] topK Interleaved
                return! pipeline.RetrieveScored req teamAccess
            }

            // 1. Recall starvation: TopK = 2 with 6 higher-ranked closed chunks.
            let! fixedStarve = runPipeline false true 2
            let! mutantStarve = runPipeline true true 2

            Expect.equal
                fixedStarve.Matches.Length
                2
                "pre-normalisation admission returns full TopK=2 admissible matches"

            Expect.equal
                mutantStarve.Matches.Length
                0
                "post-normalisation mutant suffers complete recall starvation (0 < 2)"

            // 2. MinScore perturbation: TopK = 10 so open chunks survive truncation,
            // yet closed chunks depress their normalised fused scores below MinScore = 0.5.
            let threshold = Some 0.5

            let keep pool =
                pool.Matches
                |> List.filter (fun m -> RetrievalScoreSpace.admits pool.Space threshold m.Score)

            let! fixedAlone = runPipeline false false 10
            let! fixedBeside = runPipeline false true 10
            let! mutantAlone = runPipeline true false 10
            let! mutantBeside = runPipeline true true 10

            let fixedKeptAlone = keep fixedAlone
            let fixedKeptBeside = keep fixedBeside
            let mutantKeptAlone = keep mutantAlone
            let mutantKeptBeside = keep mutantBeside

            Expect.equal
                (fixedKeptBeside |> List.map (fun m -> m.ChunkId, m.Score))
                (fixedKeptAlone |> List.map (fun m -> m.ChunkId, m.Score))
                "pre-normalisation admission preserves exact scores and MinScore survivors"

            Expect.equal fixedKeptAlone.Length 1 "open-a clears MinScore = 0.5 alone (normalised score 1.0)"
            Expect.equal mutantKeptAlone.Length 1 "mutant also keeps open-a when no closed chunks exist"

            Expect.isLessThan
                mutantKeptBeside.Length
                mutantKeptAlone.Length
                "post-normalisation mutant drops open-a below MinScore = 0.5 when closed chunks depress pool bounds"

            // 3. Differential comparator itself catches a post-normalisation mutant oracle.
            let mutantModel =
                let raw =
                    Proved.fuse_rrf
                        RetrievalAlgebraKernel.rrfKInt
                        ordinalCmp
                        ((closedHi @ [ openChunkA; openChunkB ])
                         |> List.map (fun m -> toModelCandidate m (exactOfFloat m.Score)))
                        ((closedHi @ [ openChunkA; openChunkB ])
                         |> List.map (fun m -> toModelCandidate m (exactOfFloat m.Score)))

                raw
                |> Proved.normalise_within_pool
                |> Proved.filter_list (fun c -> c.cand_payload.Metadata.TryFind audienceKey = Some "open")

            let prodIdsAndScores = fixedBeside.Matches |> List.map (fun m -> m.ChunkId, m.Score)

            let mutantIdsAndScores =
                mutantModel
                |> List.map (fun c -> c.cand_chunk_id, RetrievalAlgebraKernel.ratToFloat (ofModelRat c.cand_score))

            Expect.notEqual prodIdsAndScores mutantIdsAndScores "differential catches post-normalisation oracle mutant"
        }
    ]