// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// A knowledge chunk store over one PostgreSQL table: the dense index, the
/// keyword index and the citation edges of every chunk, read together.
///
/// It is an `IVectorStore` and an `ISparseIndex` over the same rows, so a
/// chunk's text and metadata are stored once, and an `IFilteredRetrievalStore`
/// for both legs, so the retrieval pipeline's slice (its scopes, required
/// metadata and origins) is a `WHERE` clause ahead of each top-k rather than a
/// test applied to what came back. `HybridSearch` answers both legs, their
/// reciprocal-rank fusion and the citation join against the fact table in one
/// statement, from one snapshot.
///
/// How every search statement is built, and why:
///
/// - the slice is pushed into each candidate CTE: `scope = ANY(@scopes)`, the
///   metadata containment test, the collection column and the origin column,
///   beside `is_searchable AND deleted_at IS NULL`, which every partial index
///   carries, so a selective filter narrows the candidates instead of
///   starving the page;
/// - the nearest-neighbour `ORDER BY embedding <=> @qvec LIMIT @pool_k` sits
///   alone in its CTE: a window function in the same block is evaluated
///   before the `LIMIT` and stops the index from returning the top k itself.
///   Ranks are numbered outside it;
/// - the keyword leg runs the query's conjunction (`websearch_to_tsquery`)
///   first, and the disjunction of its lexemes only when the conjunction
///   holds fewer than the pool, so a common term never makes the leg scan
///   every row that holds any term. Both rank with `ts_rank_cd`;
/// - only narrow key columns travel through the candidates and the fusion;
///   `content` and `metadata` are read for the page alone, after its
///   `LIMIT`;
/// - each search runs in its own read-only transaction, which sets
///   `hnsw.ef_search` (and, on pgvector 0.8 on, `hnsw.iterative_scan`) for
///   itself alone; a dense page the approximate index leaves short is run
///   again exactly, with no index, when `ExactFallbackOnShortPage` is on.
///
/// Distributed-ready: every replica reads and writes the one table, and the
/// store holds no state between calls beyond its options.
module ToolUp.KnowledgeStores.Postgres.PostgresKnowledgeChunkStore

open System
open System.Text
open System.Text.Json
open Npgsql
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.KnowledgeStores.Postgres.HalfvecBinaryCopy
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema

// ─── Citations ───────────────────────────────────────────────────────

/// The watermark a citation of a view point or a delegated row carries: the
/// table run it was read from, its Merkle root, and the classifications the
/// run's rows carry. A citation that carries one is judged by its
/// classifications, not by reading the cited value again.
type TableRunWatermark = {
    TableId: string
    RunId: string
    RootHash: string
    Classifications: Set<string>
}

/// What the citation join read for a cited Fact, in the search's snapshot.
[<RequireQualifiedAccess>]
type CitedFactRow =
    /// Not read: the citation is not a Fact, the store is composed without a
    /// fact table, or the search named no fact scope.
    | NotRead
    /// The fact scope holds no fact with the cited id.
    | Absent
    /// The cited fact: whether it is still the head of its lineage, and its
    /// classification (null for a row written before the column existed).
    | Present of isHead: bool * disclosure: string option

/// One reference a chunk cites, as the citation join returned it.
type ChunkCitation = {
    Reference: NarrativeFacts.CitationRef
    Watermark: TableRunWatermark option
    Fact: CitedFactRow
}

/// One page entry of `HybridSearch`.
type HybridHit = {
    /// The chunk, with its fused score (the sum of `1 / (k + rank)` over the
    /// legs that ranked it).
    Match: VectorMatch
    /// The chunk's rank in the dense leg, from 1, when it ranked there.
    DenseRank: int option
    /// The chunk's rank in the keyword leg, from 1, when it ranked there.
    SparseRank: int option
    /// Every reference the chunk cites, in kind then reference order.
    Citations: ChunkCitation list
}

/// A hybrid search: the slice, the two queries, the page size and the fact
/// scope the cited facts are read in (`ResolvedScope.ScopeId` of the caller;
/// `None` reads no fact).
type HybridQuery = {
    Filter: RetrievalFilter
    Vector: float32 array
    Text: string
    TopK: int
    FactScope: string option
}

/// Judging the citations a hybrid search returns, fail-closed.
[<RequireQualifiedAccess>]
module CitationAdmission =

    /// The policy a watermarked citation is withheld under when its run
    /// carries a classification the caller may not read.
    [<Literal>]
    let TableRunClassificationPolicy = "table-run-classification"

    /// The verdict of each citation, in order. A watermarked citation is
    /// disclosable only when every classification its run carries is in
    /// `readable`. A Fact the join read is `Unresolved` when absent and
    /// `Superseded` when no longer the head of its lineage, whatever the gate
    /// says. Every other citation is judged by `gate` (with its session
    /// verifier, when composed) through `CitationDisclosure.judge`, so a kind
    /// the gate cannot judge is never disclosable.
    let verdicts
        (gate: (ICitationDisclosureGate * ResolvedScope) option)
        (principal: string)
        (surface: FactEgressSurface)
        (readable: Set<string>)
        (citations: ChunkCitation list)
        : Async<(ChunkCitation * CitationVerdict) list> =
        async {
            let local (c: ChunkCitation) =
                match c.Watermark, c.Fact with
                | Some w, _ when Set.isSubset w.Classifications readable -> Some CitationVerdict.Disclosable
                | Some _, _ -> Some(CitationVerdict.Withheld TableRunClassificationPolicy)
                | None, CitedFactRow.Absent -> Some CitationVerdict.Unresolved
                | None, CitedFactRow.Present(false, _) -> Some CitationVerdict.Superseded
                | None, _ -> None

            let asked =
                citations
                |> List.filter (local >> Option.isNone)
                |> List.map _.Reference
                |> List.distinct

            let! judged = CitationDisclosure.judge gate principal surface asked

            return
                citations
                |> List.map (fun c ->
                    c,
                    local c
                    |> Option.defaultWith (fun () -> CitationDisclosure.verdictFor judged c.Reference))
        }

    /// The hits whose every citation is disclosable, in order. A hit citing
    /// nothing is kept.
    let admit
        (gate: (ICitationDisclosureGate * ResolvedScope) option)
        (principal: string)
        (surface: FactEgressSurface)
        (readable: Set<string>)
        (hits: HybridHit list)
        : Async<HybridHit list> =
        async {
            let! judged = verdicts gate principal surface readable (hits |> List.collect _.Citations)

            let withheld =
                judged
                |> List.filter (fun (_, v) -> v <> CitationVerdict.Disclosable)
                |> List.map fst
                |> Set.ofList

            return
                hits
                |> List.filter (fun h -> h.Citations |> List.forall (withheld.Contains >> not))
        }

    /// Bitemporal retrieval-time admission: keeps hits
    /// whose citations existed and were disclosable to `principal` even when
    /// superseded at or before `asOf`, while dropping hits carrying any
    /// withheld/unresolved citation and annotating kept hits with structured
    /// `RestatementNotice` lists (`FactSuperseded`, `FactRestatementWithheld`,
    /// `ViewMoved` including table-run watermark revisions, and
    /// `KnowledgeSuperseded`).
    let admitWithRestatements
        (gate: (ICitationDisclosureGate * ResolvedScope) option)
        (principal: string)
        (surface: FactEgressSurface)
        (readable: Set<string>)
        (asOf: DateTimeOffset option)
        (sqlFactSnapshot: NarrativeFacts.CitationStalenessSnapshot)
        (currentWatermarks: Map<string, string * string>)
        (hits: HybridHit list)
        : Async<HybridHit list> =
        async {
            let allCitations = hits |> List.collect _.Citations

            let watermarkAllowed (c: ChunkCitation) =
                match c.Watermark with
                | Some w -> Set.isSubset w.Classifications readable
                | None -> true

            let nonWatermarkRefs =
                allCitations
                |> List.filter (fun c -> c.Watermark.IsNone && c.Fact <> CitedFactRow.Absent)
                |> List.map _.Reference
                |> List.distinct

            let! inspectedOpt, plainVerdicts =
                match gate, nonWatermarkRefs with
                | _, [] -> async.Return(None, Map.empty)
                | Some((:? NarrativeSupersession.IBitemporalCitationInspector as inspector), scope), refs -> async {
                    let! inspection = inspector.Inspect(scope, principal, surface, asOf, refs)
                    return Some inspection, Map.empty
                  }
                | gateOpt, refs -> async {
                    let! judged = CitationDisclosure.judge gateOpt principal surface refs
                    return None, judged
                  }

            let mergedSnapshot =
                match inspectedOpt with
                | None -> sqlFactSnapshot
                | Some inspection -> {
                    Facts =
                        Map.fold
                            (fun (acc: Map<string, NarrativeFacts.BitemporalFactNode>) k v -> acc.Add(k, v))
                            sqlFactSnapshot.Facts
                            inspection.Snapshot.Facts
                    DerivedInputs =
                        Map.fold
                            (fun (acc: Map<NarrativeFacts.CitationRef, string list>) k v -> acc.Add(k, v))
                            sqlFactSnapshot.DerivedInputs
                            inspection.Snapshot.DerivedInputs
                    MovedViews =
                        Map.fold
                            (fun (acc: Map<string, NarrativeFacts.BitemporalMovedSource>) k v -> acc.Add(k, v))
                            sqlFactSnapshot.MovedViews
                            inspection.Snapshot.MovedViews
                    SupersededKnowledge =
                        Map.fold
                            (fun (acc: Map<string, NarrativeFacts.BitemporalMovedSource>) k v -> acc.Add(k, v))
                            sqlFactSnapshot.SupersededKnowledge
                            inspection.Snapshot.SupersededKnowledge
                  }

            let citationAdmitted (c: ChunkCitation) : bool =
                if not (watermarkAllowed c) then
                    false
                elif c.Watermark.IsSome then
                    true
                elif c.Fact = CitedFactRow.Absent then
                    false
                else
                    match inspectedOpt, gate with
                    | Some inspection, _ ->
                        inspection.Verdicts.TryFind c.Reference = Some
                            NarrativeSupersession.BitemporalCitationVerdict.Admitted
                    | None, Some _ ->
                        match CitationDisclosure.verdictFor plainVerdicts c.Reference with
                        | CitationVerdict.Disclosable
                        | CitationVerdict.Superseded -> true
                        | _ -> false
                    | None, None ->
                        match c.Reference, c.Fact with
                        | NarrativeFacts.CitationRef.Fact fid, CitedFactRow.Present(_, Some cls) ->
                            readable.Contains cls
                        | NarrativeFacts.CitationRef.Fact fid, CitedFactRow.Present(_, None) ->
                            mergedSnapshot.Facts.TryFind fid
                            |> Option.map _.Disclosable
                            |> Option.defaultValue false
                        | _ -> false

            let asOfTicks = asOf |> Option.map (fun d -> d.ToUniversalTime().Ticks)

            return
                hits
                |> List.choose (fun hit ->
                    if not (hit.Citations |> List.forall citationAdmitted) then
                        None
                    elif hit.Citations.IsEmpty then
                        Some hit
                    else
                        let watermarkNotices =
                            hit.Citations
                            |> List.choose (fun c ->
                                match c.Watermark with
                                | Some w ->
                                    match currentWatermarks.TryFind w.TableId with
                                    | Some(curRunId, curRoot) when curRunId <> w.RunId || curRoot <> w.RootHash ->
                                        Some(
                                            NarrativeFacts.RestatementNotice.ViewMoved(
                                                NarrativeFacts.CitationRef.render c.Reference,
                                                Some(
                                                    sprintf
                                                        "table %s moved from run %s to %s"
                                                        w.TableId
                                                        w.RunId
                                                        curRunId
                                                )
                                            )
                                        )
                                    | _ -> None
                                | None -> None)

                        let dagNotices =
                            hit.Citations
                            |> List.filter (fun c -> c.Watermark.IsNone)
                            |> List.map _.Reference
                            |> NarrativeFacts.CitationStaleness.evaluateCitations asOfTicks mergedSnapshot

                        let fallbackPlainNotices =
                            match inspectedOpt with
                            | Some _ -> []
                            | None ->
                                let nonFactNotices =
                                    hit.Citations
                                    |> List.choose (fun c ->
                                        if c.Watermark.IsSome then
                                            None
                                        elif
                                            CitationDisclosure.verdictFor plainVerdicts c.Reference = CitationVerdict.Superseded
                                        then
                                            let rendered = NarrativeFacts.CitationRef.render c.Reference

                                            match c.Reference with
                                            | NarrativeFacts.CitationRef.Knowledge _ ->
                                                Some(
                                                    NarrativeFacts.RestatementNotice.KnowledgeSuperseded(
                                                        rendered,
                                                        None
                                                    )
                                                )
                                            | NarrativeFacts.CitationRef.View _
                                            | NarrativeFacts.CitationRef.Calc _
                                            | NarrativeFacts.CitationRef.Forecast _ ->
                                                Some(NarrativeFacts.RestatementNotice.ViewMoved(rendered, None))
                                            | _ -> None
                                        else
                                            None)

                                let unresolvedChainSupersededCount =
                                    if asOfTicks.IsSome then
                                        0
                                    else
                                        hit.Citations
                                        |> List.filter (fun c ->
                                            match c.Reference, c.Fact with
                                            | NarrativeFacts.CitationRef.Fact fid, CitedFactRow.Present(false, _) ->
                                                not (mergedSnapshot.Facts.ContainsKey fid)
                                            | _ -> false)
                                        |> List.length

                                if unresolvedChainSupersededCount > 0 then
                                    nonFactNotices
                                    @ [
                                        NarrativeFacts.RestatementNotice.FactRestatementWithheld
                                            unresolvedChainSupersededCount
                                    ]
                                else
                                    nonFactNotices

                        let allNotices =
                            (dagNotices @ watermarkNotices @ fallbackPlainNotices) |> List.distinct

                        Some {
                            hit with
                                Match = RetrievalRestatements.attach allNotices hit.Match
                        })
        }

/// The edge row a reference is stored as: its kind and its id without the
/// kind prefix.
[<RequireQualifiedAccess>]
module CitationEdge =

    /// `(ref_kind, ref_id)` of `reference`.
    let ofReference (reference: NarrativeFacts.CitationRef) : string * string =
        match reference with
        | NarrativeFacts.CitationRef.Session(sessionId, commitment) ->
            NarrativeFacts.CitationRef.SessionKind, sessionId + ":" + commitment
        | NarrativeFacts.CitationRef.Fact id
        | NarrativeFacts.CitationRef.Calc id
        | NarrativeFacts.CitationRef.Forecast id
        | NarrativeFacts.CitationRef.ModelledFact id
        | NarrativeFacts.CitationRef.View id
        | NarrativeFacts.CitationRef.Knowledge id -> NarrativeFacts.CitationRef.kind reference, id

    /// The reference an edge row names; `None` for a kind outside the seven
    /// or a session id without both of its parts.
    let tryReference (kind: string) (id: string) : NarrativeFacts.CitationRef option =
        match kind with
        | NarrativeFacts.CitationRef.FactKind -> Some(NarrativeFacts.CitationRef.Fact id)
        | _ -> NarrativeFacts.CitationRef.tryParse (kind + ":" + id)

    /// The references a chunk's metadata cites (`ChunkMetadata.FactRefsKey`),
    /// distinct and in order; an entry that reads as no reference is skipped.
    let ofMetadata (metadata: Map<string, string>) : NarrativeFacts.CitationRef list =
        match metadata.TryFind ChunkMetadata.FactRefsKey with
        | None -> []
        | Some value ->
            NarrativeFacts.CitationRef.decodeMetadata value
            |> List.choose (function
                | Ok c -> Some c
                | Error _ -> None)
            |> List.distinct

// ─── Rows ────────────────────────────────────────────────────────────

/// The column values a chunk's metadata and id decide.
type internal ChunkRow = {
    ChunkId: string
    DocId: string option
    Ordinal: int option
    ParentOrdinal: int option
    HeadingPath: string array option
    IsSearchable: bool
    Collection: string option
    Origin: string option
    Content: string
    MetadataJson: string
    Embedding: float32 array option
    Citations: (string * string) list
}

[<RequireQualifiedAccess>]
module internal Metadata =

    let toJson (metadata: Map<string, string>) : string =
        use stream = new IO.MemoryStream()
        use writer = new Utf8JsonWriter(stream)
        writer.WriteStartObject()

        for KeyValue(k, v) in metadata do
            writer.WriteString(k, v)

        writer.WriteEndObject()
        writer.Flush()
        Encoding.UTF8.GetString(stream.ToArray())

    /// A flat JSON object; a non-string value reads as its raw text.
    let fromJson (json: string) : Map<string, string> =
        if String.IsNullOrWhiteSpace json then
            Map.empty
        else
            use doc = JsonDocument.Parse json

            doc.RootElement.EnumerateObject()
            |> Seq.map (fun p ->
                p.Name,
                if p.Value.ValueKind = JsonValueKind.String then
                    p.Value.GetString()
                else
                    p.Value.GetRawText())
            |> Map.ofSeq

[<RequireQualifiedAccess>]
module internal ChunkRow =

    let ofChunk
        (options: KnowledgeStoreOptions)
        (chunkId: string)
        (embedding: float32 array option)
        (chunk: TextChunk)
        : ChunkRow =
        let metadata =
            chunk.Metadata
            |> Map.remove ChunkMetadata.DeletedAtKey
            |> ToolUp.RAG.IngestionTypes.ChunkStructure.stripTransientJoinKeys

        let parsed = ChunkId.tryParse chunkId

        let searchable =
            ToolUp.RAG.IngestionTypes.ChunkStructure.isSearchableMetadata metadata

        {
            ChunkId = chunkId
            DocId = parsed |> Option.map _.DocumentId
            Ordinal = parsed |> Option.map _.Ordinal
            ParentOrdinal = ToolUp.RAG.IngestionTypes.ChunkStructure.tryParentOrdinal metadata
            HeadingPath =
                ToolUp.RAG.IngestionTypes.ChunkStructure.tryHeadingPath metadata
                |> Option.map List.toArray
            IsSearchable = searchable
            Collection = options.CollectionKey |> Option.bind metadata.TryFind
            Origin = metadata.TryFind ChunkMetadata.OriginKey
            Content = chunk.Content
            MetadataJson = Metadata.toJson metadata
            Embedding = if searchable then embedding else None
            Citations = CitationEdge.ofMetadata metadata |> List.map CitationEdge.ofReference
        }

/// The `_origin` stamps a set of origins admits: exactly the stamps
/// `ChunkOrigin.fromMetadataValue` reads as one of them, so the pushed-down
/// test admits what `RetrievalFilter.admits` admits.
let originStamps (origins: Set<ChunkOrigin>) : string list =
    let builtIn =
        set [ "Document"; "Note"; "Narrative"; "AIContext"; "Conversation"; "Fact" ]

    origins
    |> Set.toList
    |> List.collect (fun origin ->
        match origin with
        | Other label when not (builtIn.Contains label) && not (label.StartsWith "Other:") -> [
            ChunkOrigin.toMetadataValue origin
            label
          ]
        | _ -> [ ChunkOrigin.toMetadataValue origin ])
    |> List.distinct

// ─── SQL ─────────────────────────────────────────────────────────────

/// The slice a statement is bound to, as parameters.
type internal Slice = {
    Scopes: string array
    Required: string option
    Collection: string option
    Origins: string array option
    VersionTable: string option
    Temporal: RetrievalTemporalBounds
}

[<RequireQualifiedAccess>]
module internal Slice =

    let ofTemporalFilter
        (versionTable: string option)
        (options: KnowledgeStoreOptions)
        (temporal: RetrievalTemporalBounds)
        (filter: RetrievalFilter)
        : Slice =
        {
            Scopes = filter.SearchScopes |> List.distinct |> List.map VectorScope.key |> Array.ofList
            Required =
                if filter.RequiredMetadata.IsEmpty then
                    None
                else
                    Some(Metadata.toJson filter.RequiredMetadata)
            Collection = options.CollectionKey |> Option.bind filter.RequiredMetadata.TryFind
            Origins = filter.AllowedOrigins |> Option.map (originStamps >> Array.ofList)
            VersionTable = versionTable
            Temporal = temporal
        }

    let ofFilter (options: KnowledgeStoreOptions) (filter: RetrievalFilter) : Slice =
        ofTemporalFilter None options (RetrievalTemporal.ofFilter filter) filter

    let bind (slice: Slice) (cmd: NpgsqlCommand) =
        cmd.Parameters.AddWithValue("scopes", slice.Scopes) |> ignore

        slice.Required
        |> Option.iter (fun r -> cmd.Parameters.AddWithValue("required", r) |> ignore)

        slice.Collection
        |> Option.iter (fun c -> cmd.Parameters.AddWithValue("collection", c) |> ignore)

        slice.Origins
        |> Option.iter (fun o -> cmd.Parameters.AddWithValue("origins", o) |> ignore)

        RetrievalTemporalBounds.asOfTicks slice.Temporal
        |> Option.iter (fun t -> cmd.Parameters.AddWithValue("as_of", t) |> ignore)

        RetrievalTemporalBounds.validFromTicks slice.Temporal
        |> Option.iter (fun vf -> cmd.Parameters.AddWithValue("valid_from", vf) |> ignore)

        RetrievalTemporalBounds.validToTicks slice.Temporal
        |> Option.iter (fun vt -> cmd.Parameters.AddWithValue("valid_to", vt) |> ignore)

/// Every statement the store issues, as a function of the options.
[<RequireQualifiedAccess>]
module Sql =

    /// The total order of equal scores over `alias` (`""` or `"x."`):
    /// `VectorScope`'s structural order (platform, deployment, teams, users),
    /// then the scope key and the chunk id, byte order.
    let tieOrder (alias: string) =
        $"CASE WHEN {alias}scope = 'platform' THEN 0 WHEN {alias}scope = 'deployment' THEN 1 WHEN {alias}scope LIKE 'team:%%' THEN 2 ELSE 3 END, {alias}scope COLLATE \"C\", {alias}chunk_id COLLATE \"C\""

    /// The slice's predicates over `c`, each after ` AND `: scopes, the
    /// searchable-row predicate, then the filter's own.
    let internal slicePredicate (slice: Slice) =
        let sb =
            StringBuilder("c.scope = ANY(@scopes) AND c.is_searchable AND c.deleted_at IS NULL")

        if slice.Required.IsSome then
            sb.Append(" AND c.metadata @> @required::jsonb") |> ignore

        if slice.Collection.IsSome then
            sb.Append(" AND c.collection_id = @collection") |> ignore

        if slice.Origins.IsSome then
            sb.Append(" AND (c.origin IS NULL OR c.origin = ANY(@origins))") |> ignore

        let hasAsOf = slice.Temporal.AsOf.IsSome
        let hasValidFrom = slice.Temporal.ValidFrom.IsSome
        let hasValidTo = slice.Temporal.ValidTo.IsSome

        let metadataTemporalPredicate () =
            let parts = ResizeArray<string>()

            if hasAsOf then
                parts.Add(
                    "(NOT (c.metadata ? '_asOfTicks') OR ((c.metadata->>'_asOfTicks')::bigint <= @as_of AND (NOT (c.metadata ? '_supersededAtTicks') OR (c.metadata->>'_supersededAtTicks')::bigint > @as_of)))"
                )
            else
                parts.Add("(NOT (c.metadata ? '_supersededAtTicks'))")

            if hasValidFrom || hasValidTo then
                parts.Add("((c.metadata ? '_validFromTicks') OR (c.metadata ? '_validToTicks'))")

                if hasValidFrom then
                    parts.Add(
                        "(CASE WHEN c.metadata ? '_validToTicks' THEN (c.metadata->>'_validToTicks')::bigint >= @valid_from ELSE (c.metadata->>'_validFromTicks')::bigint >= @valid_from END)"
                    )

                if hasValidTo then
                    parts.Add(
                        "(CASE WHEN c.metadata ? '_validFromTicks' THEN (c.metadata->>'_validFromTicks')::bigint <= @valid_to ELSE (c.metadata->>'_validToTicks')::bigint <= @valid_to END)"
                    )

            String.Join(" AND ", parts)

        match slice.VersionTable with
        | Some vt ->
            let txClause =
                if hasAsOf then
                    "v.as_of_ticks <= @as_of AND (v.superseded_at_ticks IS NULL OR v.superseded_at_ticks > @as_of)"
                else
                    "v.superseded_at_ticks IS NULL"

            let validClause =
                let vp = ResizeArray<string>()

                if hasValidFrom || hasValidTo then
                    vp.Add("(v.valid_from_ticks IS NOT NULL OR v.valid_to_ticks IS NOT NULL)")

                    if hasValidFrom then
                        vp.Add(
                            "(CASE WHEN v.valid_to_ticks IS NOT NULL THEN v.valid_to_ticks >= @valid_from ELSE v.valid_from_ticks >= @valid_from END)"
                        )

                    if hasValidTo then
                        vp.Add(
                            "(CASE WHEN v.valid_from_ticks IS NOT NULL THEN v.valid_from_ticks <= @valid_to ELSE v.valid_to_ticks <= @valid_to END)"
                        )

                if vp.Count = 0 then
                    ""
                else
                    " AND " + String.Join(" AND ", vp)

            let fallbackSql = metadataTemporalPredicate ()

            sb.Append(
                $" AND (CASE WHEN c.metadata ? '_docVersion' THEN EXISTS (SELECT 1 FROM {vt} v WHERE v.scope = coalesce(c.metadata->>'_kbScope', c.scope) AND v.doc_id = coalesce(c.metadata->>'_docId', c.doc_id) AND v.version = (c.metadata->>'_docVersion')::int AND {txClause}{validClause}) ELSE {fallbackSql} END)"
            )
            |> ignore
        | None when not (RetrievalTemporalBounds.isUnbounded slice.Temporal) ->
            sb.Append($" AND {metadataTemporalPredicate ()}") |> ignore
        | None -> ()

        sb.ToString()

    let private queryVector (o: KnowledgeStoreOptions) =
        $"@qvec::{EmbeddingStorage.columnType o.Storage o.Dimensions}"

    /// The dense candidates: the nearest-neighbour `ORDER BY ... LIMIT`
    /// alone, so the index returns the pool itself. `exact` materialises the
    /// slice first, so no index can serve the ordering.
    let internal denseTop (o: KnowledgeStoreOptions) (slice: Slice) (exact: bool) =
        let q = queryVector o
        let where = slicePredicate slice

        if exact then
            $"""dense_slice AS MATERIALIZED (
    SELECT c.scope, c.chunk_id, c.embedding FROM {o.ChunkTable} c WHERE {where} AND c.embedding IS NOT NULL
),
dense_top AS (
    SELECT c.scope, c.chunk_id, c.embedding <=> {q} AS distance
    FROM dense_slice c
    ORDER BY c.embedding <=> {q}, {tieOrder "c."}
    LIMIT @pool_k
)"""
        else
            $"""dense_top AS (
    SELECT c.scope, c.chunk_id, c.embedding <=> {q} AS distance
    FROM {o.ChunkTable} c
    WHERE {where} AND c.embedding IS NOT NULL
    ORDER BY c.embedding <=> {q}
    LIMIT @pool_k
)"""

    /// The keyword candidates: the conjunction first, then the disjunction of
    /// the query's lexemes only while the conjunction holds fewer than the
    /// pool, each lexeme quoted for the `tsquery` input syntax so none can
    /// inject an operator.
    let internal sparseTop (o: KnowledgeStoreOptions) (slice: Slice) =
        let cfg = $"'{o.TextSearchConfiguration}'::regconfig"
        let where = slicePredicate slice

        let disjunction =
            $"(SELECT coalesce(string_agg('''' || replace(replace(lex, '\\', '\\\\'), '''', '''''') || '''', ' | '), '')::tsquery FROM unnest(tsvector_to_array(to_tsvector({cfg}, @query))) AS lex)"

        $"""sparse_all AS (
    SELECT c.scope, c.chunk_id, ts_rank_cd(c.tsv, q.query)::float8 AS score
    FROM {o.ChunkTable} c, websearch_to_tsquery({cfg}, @query) AS q(query)
    WHERE {where} AND c.tsv @@ q.query
    ORDER BY score DESC, {tieOrder "c."}
    LIMIT @pool_k
),
sparse_any AS (
    SELECT c.scope, c.chunk_id, ts_rank_cd(c.tsv, q.query)::float8 AS score
    FROM {o.ChunkTable} c, {disjunction} AS q(query)
    WHERE (SELECT count(*) FROM sparse_all) < @pool_k AND {where} AND c.tsv @@ q.query
      AND NOT EXISTS (SELECT 1 FROM sparse_all a WHERE a.scope = c.scope AND a.chunk_id = c.chunk_id)
    ORDER BY score DESC, {tieOrder "c."}
    LIMIT @pool_k
),
sparse_top AS (
    SELECT scope, chunk_id, score FROM sparse_all UNION ALL SELECT scope, chunk_id, score FROM sparse_any
)"""

    let private parentJoinClause (o: KnowledgeStoreOptions) =
        $"LEFT JOIN {o.ChunkTable} parent ON c.doc_id IS NOT NULL AND c.parent_ordinal IS NOT NULL AND parent.scope = c.scope AND parent.chunk_id = (c.doc_id || ':chunk:' || c.parent_ordinal::text) AND parent.deleted_at IS NULL"

    /// One dense page: the candidates, the page cut on narrow columns, then
    /// the text, metadata, and optional parent section container of the page's rows alone.
    let internal densePage (o: KnowledgeStoreOptions) (slice: Slice) (exact: bool) =
        $"""WITH {denseTop o slice exact},
page AS (
    SELECT scope, chunk_id, distance FROM dense_top ORDER BY distance, {tieOrder ""} LIMIT @top_k
)
SELECT p.scope, p.chunk_id, c.content, c.metadata::text, (1 - p.distance)::float8 AS score,
       parent.chunk_id, parent.content, parent.metadata::text, coalesce(c.heading_path, parent.heading_path)
FROM page p
JOIN {o.ChunkTable} c ON c.scope = p.scope AND c.chunk_id = p.chunk_id
{parentJoinClause o}
ORDER BY p.distance, {tieOrder "p."}"""

    /// One keyword page, read the same way.
    let internal sparsePage (o: KnowledgeStoreOptions) (slice: Slice) =
        $"""WITH {sparseTop o slice},
page AS (
    SELECT scope, chunk_id, score FROM sparse_top ORDER BY score DESC, {tieOrder ""} LIMIT @top_k
)
SELECT p.scope, p.chunk_id, c.content, c.metadata::text, p.score,
       parent.chunk_id, parent.content, parent.metadata::text, coalesce(c.heading_path, parent.heading_path)
FROM page p
JOIN {o.ChunkTable} c ON c.scope = p.scope AND c.chunk_id = p.chunk_id
{parentJoinClause o}
ORDER BY p.score DESC, {tieOrder "p."}"""

    /// The hybrid statement: both legs, their fusion, the page, the page's
    /// citation edges joined to the fact table, and the page's text plus
    /// optional parent section container joined post-LIMIT. Every
    /// candidate CTE and the edge read carry the scope predicate; the fact
    /// read carries the fact scope.
    let internal hybrid (o: KnowledgeStoreOptions) (slice: Slice) (exact: bool) (factsJoined: bool) =
        let factJoin, factColumns =
            match o.FactsTable with
            | Some facts when factsJoined ->
                $"LEFT JOIN {facts} f ON e.ref_kind = 'fact' AND f.scope = @fact_scope AND f.fact_id = e.ref_id",
                "array_agg(f.fact_id IS NOT NULL ORDER BY e.ref_kind, e.ref_id), array_agg(f.is_head ORDER BY e.ref_kind, e.ref_id), array_agg(f.disclosure ORDER BY e.ref_kind, e.ref_id)"
            | _ -> "", "NULL::boolean[], NULL::boolean[], NULL::text[]"

        $"""WITH {denseTop o slice exact},
dense_ranked AS (
    SELECT scope, chunk_id, ROW_NUMBER() OVER (ORDER BY distance, {tieOrder ""}) AS rnk FROM dense_top
),
{sparseTop o slice},
sparse_ranked AS (
    SELECT scope, chunk_id, ROW_NUMBER() OVER (ORDER BY score DESC, {tieOrder ""}) AS rnk FROM sparse_top
),
fused AS (
    SELECT coalesce(d.scope, s.scope) AS scope, coalesce(d.chunk_id, s.chunk_id) AS chunk_id,
           coalesce(1.0 / (@rrf_k + d.rnk), 0) + coalesce(1.0 / (@rrf_k + s.rnk), 0) AS score,
           d.rnk AS dense_rank, s.rnk AS sparse_rank
    FROM dense_ranked d FULL OUTER JOIN sparse_ranked s ON s.scope = d.scope AND s.chunk_id = d.chunk_id
),
page AS (
    SELECT scope, chunk_id, score, dense_rank, sparse_rank FROM fused ORDER BY score DESC, {tieOrder ""} LIMIT @top_k
),
cited AS (
    SELECT e.scope, e.chunk_id,
           array_agg(e.ref_kind ORDER BY e.ref_kind, e.ref_id) AS kinds,
           array_agg(e.ref_id ORDER BY e.ref_kind, e.ref_id) AS ids,
           array_agg(e.table_id ORDER BY e.ref_kind, e.ref_id) AS table_ids,
           array_agg(e.run_id ORDER BY e.ref_kind, e.ref_id) AS run_ids,
           array_agg(e.root_hash ORDER BY e.ref_kind, e.ref_id) AS root_hashes,
           array_agg(array_to_string(e.classification_set, chr(31)) ORDER BY e.ref_kind, e.ref_id) AS classes,
           {factColumns}
    FROM page p
    JOIN {o.CitationTable} e ON e.scope = p.scope AND e.chunk_id = p.chunk_id
    {factJoin}
    WHERE e.scope = ANY(@scopes)
    GROUP BY e.scope, e.chunk_id
)
SELECT p.scope, p.chunk_id, c.content, c.metadata::text, p.score::float8, p.dense_rank::int, p.sparse_rank::int,
       (SELECT count(*) FROM dense_top)::int AS dense_count,
       x.*,
       parent.chunk_id, parent.content, coalesce(c.heading_path, parent.heading_path)
FROM page p
JOIN {o.ChunkTable} c ON c.scope = p.scope AND c.chunk_id = p.chunk_id
{parentJoinClause o}
LEFT JOIN LATERAL (SELECT * FROM cited WHERE cited.scope = p.scope AND cited.chunk_id = p.chunk_id) x ON true
ORDER BY p.score DESC, {tieOrder "p."}"""

    /// The columns every write sets from a chunk.
    let private writeColumns =
        "scope, chunk_id, doc_id, ordinal, parent_ordinal, heading_path, is_searchable, collection_id, origin, content, metadata, embedding, deleted_at"

    /// What a conflicting write replaces. A keyword write carries no
    /// embedding: it keeps the row's embedding while the text is unchanged
    /// and clears it otherwise, so an embedding never describes other text.
    /// Non-searchable parent containers always store `embedding = NULL`.
    let private onConflict (o: KnowledgeStoreOptions) (withEmbedding: bool) =
        let embedding =
            if withEmbedding then
                "CASE WHEN EXCLUDED.is_searchable THEN EXCLUDED.embedding ELSE NULL END"
            else
                $"CASE WHEN NOT EXCLUDED.is_searchable THEN NULL WHEN {o.ChunkTable}.content = EXCLUDED.content THEN {o.ChunkTable}.embedding END"

        $"""ON CONFLICT (scope, chunk_id) DO UPDATE
SET doc_id = EXCLUDED.doc_id, ordinal = EXCLUDED.ordinal,
    parent_ordinal = EXCLUDED.parent_ordinal, heading_path = EXCLUDED.heading_path,
    is_searchable = EXCLUDED.is_searchable, collection_id = EXCLUDED.collection_id,
    origin = EXCLUDED.origin, content = EXCLUDED.content, metadata = EXCLUDED.metadata,
    embedding = {embedding}, deleted_at = NULL"""

    /// Insert or replace one chunk, every value a parameter; the embedding
    /// travels as `real[]` and is cast to the column's type.
    let upsert (o: KnowledgeStoreOptions) (withEmbedding: bool) =
        let embedding =
            if withEmbedding then
                $"@embedding::{EmbeddingStorage.columnType o.Storage o.Dimensions}"
            else
                "NULL"

        $"""INSERT INTO {o.ChunkTable} ({writeColumns})
VALUES (@scope, @chunk_id, @doc_id, @ordinal, @parent_ordinal, @heading_path, @is_searchable, @collection, @origin, @content, @metadata::jsonb, {embedding}, NULL)
{onConflict o withEmbedding}"""

    /// The batch staging table, dropped at commit.
    [<Literal>]
    let StageTable = "toolup_kb_stage"

    let createStage (o: KnowledgeStoreOptions) =
        $"CREATE TEMP TABLE {StageTable} (pos integer, chunk_id text, doc_id text, ordinal integer, parent_ordinal integer, heading_path_json jsonb, is_searchable integer, collection_id text, origin text, content text, metadata jsonb, embedding {EmbeddingStorage.columnType o.Storage o.Dimensions}) ON COMMIT DROP"

    /// The binary `COPY` into the staging table; its field order is
    /// `stageRow`'s.
    [<Literal>]
    let CopyStage =
        "COPY toolup_kb_stage (pos, chunk_id, doc_id, ordinal, parent_ordinal, heading_path_json, is_searchable, collection_id, origin, content, metadata, embedding) FROM STDIN (FORMAT BINARY)"

    /// Every staged row into the table, in one statement.
    let upsertStaged (o: KnowledgeStoreOptions) (withEmbedding: bool) =
        $"""INSERT INTO {o.ChunkTable} ({writeColumns})
SELECT @scope, chunk_id, doc_id, ordinal, parent_ordinal,
       CASE WHEN heading_path_json IS NULL THEN NULL ELSE ARRAY(SELECT jsonb_array_elements_text(heading_path_json)) END,
       (is_searchable <> 0), collection_id, origin, content, metadata,
       CASE WHEN is_searchable <> 0 THEN embedding ELSE NULL END, NULL
FROM {StageTable} ORDER BY pos
{onConflict o withEmbedding}"""

    /// Drop the edges of `@chunk_ids` the new edge set no longer names; an
    /// edge still named keeps its watermark.
    let dropStaleEdges (o: KnowledgeStoreOptions) =
        $"""DELETE FROM {o.CitationTable} e
WHERE e.scope = @scope AND e.chunk_id = ANY(@chunk_ids)
  AND NOT EXISTS (
    SELECT 1 FROM unnest(@edge_chunks::text[], @edge_kinds::text[], @edge_ids::text[]) AS n(chunk_id, kind, id)
    WHERE n.chunk_id = e.chunk_id AND n.kind = e.ref_kind AND n.id = e.ref_id)"""

    /// Add the edges the new set names that are not stored yet.
    let addEdges (o: KnowledgeStoreOptions) =
        $"""INSERT INTO {o.CitationTable} (scope, chunk_id, ref_kind, ref_id)
SELECT @scope, n.chunk_id, n.kind, n.id
FROM unnest(@edge_chunks::text[], @edge_kinds::text[], @edge_ids::text[]) AS n(chunk_id, kind, id)
ON CONFLICT DO NOTHING"""

    /// Drop one chunk's edges, ahead of `insertEdges`.
    let clearEdges (o: KnowledgeStoreOptions) =
        $"DELETE FROM {o.CitationTable} WHERE scope = @scope AND chunk_id = @chunk_id"

    /// One chunk's edges, watermarks included. The chunk must be stored.
    let insertEdges (o: KnowledgeStoreOptions) =
        $"""INSERT INTO {o.CitationTable} (scope, chunk_id, ref_kind, ref_id, table_id, run_id, root_hash, classification_set)
SELECT @scope, @chunk_id, n.kind, n.id, n.table_id, n.run_id, n.root_hash,
       CASE WHEN n.table_id IS NULL THEN NULL ELSE string_to_array(n.classes, chr(31)) END
FROM unnest(@kinds::text[], @ids::text[], @table_ids::text[], @run_ids::text[], @root_hashes::text[], @classes::text[])
     AS n(kind, id, table_id, run_id, root_hash, classes)"""

    /// Administrative enumeration, tombstones included on request.
    let listChunks (o: KnowledgeStoreOptions) =
        $"""SELECT chunk_id, content, metadata::text, deleted_at FROM {o.ChunkTable}
WHERE scope = @scope AND (@include_deleted OR deleted_at IS NULL)
ORDER BY chunk_id COLLATE "C"
"""

    /// Tombstone `@chunk_ids`. An already-tombstoned row keeps its stamp, so
    /// a repeated delete cannot extend its retention window.
    let tombstone (o: KnowledgeStoreOptions) =
        $"""UPDATE {o.ChunkTable} SET deleted_at = @deleted_at
WHERE scope = @scope AND chunk_id = ANY(@chunk_ids) AND deleted_at IS NULL"""

    /// Clear a tombstone; a live chunk is untouched.
    let restore (o: KnowledgeStoreOptions) =
        $"""UPDATE {o.ChunkTable} SET deleted_at = NULL
WHERE scope = @scope AND chunk_id = @chunk_id AND deleted_at IS NOT NULL"""

    /// Hard-delete the scope's tombstones older than `@older_than`; their
    /// edges go with them.
    let vacuum (o: KnowledgeStoreOptions) =
        $"DELETE FROM {o.ChunkTable} WHERE scope = @scope AND deleted_at IS NOT NULL AND deleted_at < @older_than"

    /// Hard-delete every row of the scope, tombstones included.
    let deleteByScope (o: KnowledgeStoreOptions) =
        $"DELETE FROM {o.ChunkTable} WHERE scope = @scope"

    /// The one statement with no scope predicate: it exists to enumerate
    /// scopes.
    let listScopes (o: KnowledgeStoreOptions) =
        $"SELECT DISTINCT scope FROM {o.ChunkTable} ORDER BY scope"

    let private subjectMatch =
        "(strpos(content, @subject) > 0 OR EXISTS (SELECT 1 FROM jsonb_each_text(metadata) AS m WHERE strpos(m.value, @subject) > 0))"

    /// A subject's chunks in one scope, tombstones included.
    let countSubject (o: KnowledgeStoreOptions) =
        $"SELECT count(*) FROM {o.ChunkTable} WHERE scope = @scope AND {subjectMatch}"

    /// Hard-delete a subject's chunks in one scope, tombstones included.
    let eraseSubject (o: KnowledgeStoreOptions) =
        $"DELETE FROM {o.ChunkTable} WHERE scope = @scope AND {subjectMatch}"

    /// Search settings for the current transaction only.
    [<Literal>]
    let SetSearchWidth = "SELECT set_config('hnsw.ef_search', @width, true)"

    [<Literal>]
    let SetIterativeScan =
        "SELECT set_config('hnsw.iterative_scan', 'relaxed_order', true)"

    /// Read full bitemporal supersession lineages in `factsTable` for `@fact_ids`
    /// inside `@fact_scope` so retrieval resolves effective heads at `@as_of`
    /// in a single indexed SQL query over `(scope, lineage_hash)`.
    let factLineageForIds (factsTable: string) =
        $"""SELECT DISTINCT f.fact_id, f.as_of_ticks, f.supersedes, f.magnitude::text, f.disclosure
FROM {factsTable} cited
JOIN {factsTable} f ON f.scope = cited.scope AND f.lineage_hash = cited.lineage_hash
WHERE cited.scope = @fact_scope AND cited.fact_id = ANY(@fact_ids)
ORDER BY f.as_of_ticks ASC, f.fact_id ASC"""

/// The binary `COPY` row a staged chunk is written as (`Sql.CopyStage`).
let internal stageRow (storage: EmbeddingStorage) (pos: int) (row: ChunkRow) : CopyField list =
    let text =
        function
        | Some(s: string) -> CopyField.Text s
        | None -> CopyField.Null

    [
        CopyField.Int32 pos
        CopyField.Text row.ChunkId
        text row.DocId
        (match row.Ordinal with
         | Some n -> CopyField.Int32 n
         | None -> CopyField.Null)
        (match row.ParentOrdinal with
         | Some n -> CopyField.Int32 n
         | None -> CopyField.Null)
        (match row.HeadingPath with
         | Some arr -> CopyField.Jsonb(JsonSerializer.Serialize arr)
         | None -> CopyField.Null)
        CopyField.Int32(if row.IsSearchable then 1 else 0)
        text row.Collection
        text row.Origin
        CopyField.Text row.Content
        CopyField.Jsonb row.MetadataJson
        (match row.Embedding with
         | Some v when row.IsSearchable -> CopyField.Embedding(storage, v)
         | _ -> CopyField.Null)
    ]

// ─── The store ───────────────────────────────────────────────────────

/// The knowledge chunk store. Construct through `create` or
/// `createWithDataSource`, which validate the options and reconcile the
/// schema before returning.
type PostgresKnowledgeChunkStore
    internal (dataSource: NpgsqlDataSource, options: KnowledgeStoreOptions, schema: SchemaState, ownsDataSource: bool) =

    let mutable attachedVersionTable: string option = None

    let validSqlIdentifier (name: string) =
        not (String.IsNullOrWhiteSpace name)
        && name.Length <= 63
        && (Char.IsLetter name[0] || name[0] = '_')
        && name |> Seq.forall (fun ch -> Char.IsLetterOrDigit ch || ch = '_')

    let checkWidth (vector: float32 array) =
        if isNull vector || vector.Length <> options.Dimensions then
            invalidArg
                "vector"
                (sprintf
                    "[KnowledgeStore] The store holds %d-dimensional embeddings; got %d components."
                    options.Dimensions
                    (if isNull vector then 0 else vector.Length))

    let command (conn: NpgsqlConnection) (tx: NpgsqlTransaction) (sql: string) =
        let cmd = new NpgsqlCommand(sql, conn, tx)

        if options.CommandTimeoutSeconds > 0 then
            cmd.CommandTimeout <- options.CommandTimeoutSeconds

        cmd

    let add (cmd: NpgsqlCommand) (name: string) (value: obj) =
        cmd.Parameters.AddWithValue(name, (if isNull value then box DBNull.Value else value))
        |> ignore

    let optional (value: 'a option) : obj =
        match value with
        | Some v -> box v
        | None -> box DBNull.Value

    let exec (cmd: NpgsqlCommand) = async {
        let! n = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        return n
    }

    /// Run `body` in a transaction on a connection of its own.
    let inTransaction (readOnly: bool) (body: NpgsqlConnection -> NpgsqlTransaction -> Async<'a>) = async {
        use! conn = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask

        let isolation =
            if readOnly then
                Data.IsolationLevel.RepeatableRead
            else
                Data.IsolationLevel.ReadCommitted

        use! tx = conn.BeginTransactionAsync(isolation).AsTask() |> Async.AwaitTask

        if readOnly then
            use ro = command conn tx "SET TRANSACTION READ ONLY"
            let! _ = exec ro
            ()

        let! result = body conn tx
        do! tx.CommitAsync() |> Async.AwaitTask
        return result
    }

    /// The search settings, for this transaction only.
    let applySettings (conn: NpgsqlConnection) (tx: NpgsqlTransaction) = async {
        use width = command conn tx Sql.SetSearchWidth
        add width "width" (string options.SearchWidth)
        let! _ = exec width

        if schema.IterativeScan then
            use iterative = command conn tx Sql.SetIterativeScan
            let! _ = exec iterative
            ()
    }

    let readAll (cmd: NpgsqlCommand) (read: Data.Common.DbDataReader -> 'a) = async {
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let rows = ResizeArray<'a>()
        let mutable go = true

        while go do
            let! more = reader.ReadAsync() |> Async.AwaitTask

            if more then rows.Add(read reader) else go <- false

        return List.ofSeq rows
    }

    let scopeOf (key: string) =
        VectorScope.tryOfKey key
        |> Option.defaultWith (fun () ->
            raise (KnowledgeStoreException(sprintf "[KnowledgeStore] Row scope '%s' is not a scope key." key)))

    let readMatch (reader: Data.Common.DbDataReader) : VectorMatch =
        let baseMeta = Metadata.fromJson (reader.GetString 3)

        let metaWithParent =
            if reader.FieldCount >= 9 then
                let m =
                    if
                        not (reader.IsDBNull 8)
                        && not (baseMeta.ContainsKey ToolUp.RAG.IngestionTypes.ChunkStructure.HeadingPathKey)
                    then
                        let hp = reader.GetFieldValue<string array>(8) |> Array.toList

                        if hp.IsEmpty then
                            baseMeta
                        else
                            baseMeta.Add(
                                ToolUp.RAG.IngestionTypes.ChunkStructure.HeadingPathKey,
                                ToolUp.RAG.IngestionTypes.ChunkStructure.encodeHeadingPath hp
                            )
                    else
                        baseMeta

                if not (reader.IsDBNull 5) && not (reader.IsDBNull 6) then
                    let parentId = reader.GetString 5
                    let parentContent = reader.GetString 6

                    let m =
                        m
                        |> Map.add ToolUp.RAG.IngestionTypes.ChunkStructure.ParentChunkIdKey parentId
                        |> Map.add ToolUp.RAG.IngestionTypes.ChunkStructure.JoinedParentContentKey parentContent

                    if not (reader.IsDBNull 7) then
                        let parentMeta = Metadata.fromJson (reader.GetString 7)

                        match parentMeta.TryFind ChunkMetadata.FactRefsKey with
                        | Some refs when not (String.IsNullOrWhiteSpace refs) ->
                            m.Add(ToolUp.RAG.IngestionTypes.ChunkStructure.JoinedParentFactRefsKey, refs)
                        | _ -> m
                    else
                        m
                else
                    m
            else
                baseMeta

        {
            Scope = scopeOf (reader.GetString 0)
            ChunkId = reader.GetString 1
            Content = reader.GetString 2
            Metadata = metaWithParent
            Score = reader.GetDouble 4
        }

    let poolFor (topK: int) = max topK options.CandidatePool

    let bindQuery (cmd: NpgsqlCommand) (slice: Slice) (topK: int) =
        Slice.bind slice cmd
        add cmd "pool_k" (poolFor topK)
        add cmd "top_k" topK

    let densePageOnce (slice: Slice) (vector: float32 array) (topK: int) (exact: bool) =
        inTransaction true (fun conn tx -> async {
            if not exact then
                do! applySettings conn tx

            use cmd = command conn tx (Sql.densePage options slice exact)
            bindQuery cmd slice topK
            add cmd "qvec" vector
            return! readAll cmd readMatch
        })

    let densePageTemporal
        (temporal: RetrievalTemporalBounds)
        (filter: RetrievalFilter)
        (vector: float32 array)
        (topK: int)
        =
        async {
            checkWidth vector
            let slice = Slice.ofTemporalFilter attachedVersionTable options temporal filter

            if topK <= 0 || slice.Scopes.Length = 0 then
                return []
            else
                let! page = densePageOnce slice vector topK false

                if options.ExactFallbackOnShortPage && page.Length < topK then
                    return! densePageOnce slice vector topK true
                else
                    return page
        }

    let densePage (filter: RetrievalFilter) (vector: float32 array) (topK: int) =
        densePageTemporal (RetrievalTemporal.ofFilter filter) filter vector topK

    let sparsePageTemporal (temporal: RetrievalTemporalBounds) (filter: RetrievalFilter) (query: string) (topK: int) = async {
        let slice = Slice.ofTemporalFilter attachedVersionTable options temporal filter

        if topK <= 0 || slice.Scopes.Length = 0 || String.IsNullOrWhiteSpace query then
            return []
        else
            return!
                inTransaction true (fun conn tx -> async {
                    use cmd = command conn tx (Sql.sparsePage options slice)
                    bindQuery cmd slice topK
                    add cmd "query" query
                    return! readAll cmd readMatch
                })
    }

    let sparsePage (filter: RetrievalFilter) (query: string) (topK: int) =
        sparsePageTemporal (RetrievalTemporal.ofFilter filter) filter query topK

    let sorted (matches: VectorMatch list) =
        matches |> List.sortBy (fun m -> -m.Score, m.Scope, m.ChunkId)

    let writeInTransaction
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        (scope: VectorScope)
        (withEmbedding: bool)
        (rows: ChunkRow list)
        =
        async {
            // A chunk id repeated in the batch: the later entry wins, as
            // sequential upserts would leave it.
            let rows = rows |> List.rev |> List.distinctBy _.ChunkId |> List.rev

            if not rows.IsEmpty then
                let scopeKey = VectorScope.key scope

                match rows with
                | [ row ] ->
                    let rowWithEmbedding = withEmbedding && row.IsSearchable && row.Embedding.IsSome
                    use cmd = command conn tx (Sql.upsert options rowWithEmbedding)
                    add cmd "scope" scopeKey
                    add cmd "chunk_id" row.ChunkId
                    add cmd "doc_id" (optional row.DocId)
                    add cmd "ordinal" (optional row.Ordinal)
                    add cmd "parent_ordinal" (optional row.ParentOrdinal)
                    add cmd "heading_path" (optional row.HeadingPath)
                    add cmd "is_searchable" row.IsSearchable
                    add cmd "collection" (optional row.Collection)
                    add cmd "origin" (optional row.Origin)
                    add cmd "content" row.Content
                    add cmd "metadata" row.MetadataJson

                    if rowWithEmbedding then
                        add cmd "embedding" (Option.get row.Embedding)

                    let! _ = exec cmd
                    ()
                | _ ->
                    use stage = command conn tx (Sql.createStage options)
                    let! _ = exec stage

                    do! async {
                        use copy = conn.BeginRawBinaryCopy Sql.CopyStage
                        CopyStream.write copy (rows |> List.mapi (stageRow options.Storage))
                    }

                    use insert = command conn tx (Sql.upsertStaged options withEmbedding)
                    add insert "scope" scopeKey
                    let! _ = exec insert
                    ()

                let edges =
                    rows
                    |> List.collect (fun r -> r.Citations |> List.map (fun (k, i) -> r.ChunkId, k, i))

                let edgeChunks = edges |> List.map (fun (c, _, _) -> c) |> Array.ofList
                let edgeKinds = edges |> List.map (fun (_, k, _) -> k) |> Array.ofList
                let edgeIds = edges |> List.map (fun (_, _, i) -> i) |> Array.ofList

                let bindEdges (cmd: NpgsqlCommand) =
                    add cmd "scope" scopeKey
                    add cmd "edge_chunks" edgeChunks
                    add cmd "edge_kinds" edgeKinds
                    add cmd "edge_ids" edgeIds

                use drop = command conn tx (Sql.dropStaleEdges options)
                bindEdges drop
                add drop "chunk_ids" (rows |> List.map _.ChunkId |> Array.ofList)
                let! _ = exec drop

                if not edges.IsEmpty then
                    use insert = command conn tx (Sql.addEdges options)
                    bindEdges insert
                    let! _ = exec insert
                    ()
        }

    /// Write `rows` into `scope` and reconcile their citation edges, in one
    /// transaction: one parameterised statement for a single row, a binary
    /// `COPY` through the staging table for more.
    let write (scope: VectorScope) (withEmbedding: bool) (rows: ChunkRow list) = async {
        if not rows.IsEmpty then
            do! inTransaction false (fun conn tx -> writeInTransaction conn tx scope withEmbedding rows)
    }

    let tombstoneInTransaction
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        (scope: VectorScope)
        (chunkIds: string list)
        =
        async {
            if not chunkIds.IsEmpty then
                use cmd = command conn tx (Sql.tombstone options)
                add cmd "scope" (VectorScope.key scope)
                add cmd "chunk_ids" (Array.ofList chunkIds)
                add cmd "deleted_at" DateTime.UtcNow
                let! _ = exec cmd
                ()
        }

    let tombstone (scope: VectorScope) (chunkIds: string list) = async {
        if not chunkIds.IsEmpty then
            do! inTransaction false (fun conn tx -> tombstoneInTransaction conn tx scope chunkIds)
    }

    let writeCitationsInTransaction
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        (scope: VectorScope)
        (chunkId: string)
        (citations: (NarrativeFacts.CitationRef * TableRunWatermark option) list)
        =
        async {
            let citations = citations |> List.distinctBy fst
            let edges = citations |> List.map (fst >> CitationEdge.ofReference)

            let column (pick: TableRunWatermark -> string) =
                citations
                |> List.map (fun (_, w) -> w |> Option.map pick |> Option.toObj)
                |> Array.ofList

            use clear = command conn tx (Sql.clearEdges options)
            add clear "scope" (VectorScope.key scope)
            add clear "chunk_id" chunkId
            let! _ = exec clear
            use cmd = command conn tx (Sql.insertEdges options)
            add cmd "scope" (VectorScope.key scope)
            add cmd "chunk_id" chunkId
            add cmd "kinds" (edges |> List.map fst |> Array.ofList)
            add cmd "ids" (edges |> List.map snd |> Array.ofList)
            add cmd "table_ids" (column _.TableId)
            add cmd "run_ids" (column _.RunId)
            add cmd "root_hashes" (column _.RootHash)
            add cmd "classes" (column (fun w -> String.Join('\u001f', w.Classifications)))
            let! _ = exec cmd
            ()
        }

    let scoped (sql: string) (scope: VectorScope) (bind: NpgsqlCommand -> unit) = async {
        return!
            inTransaction false (fun conn tx -> async {
                use cmd = command conn tx sql
                add cmd "scope" (VectorScope.key scope)
                bind cmd
                return! exec cmd
            })
    }

    let readTombstone (reader: Data.Common.DbDataReader) (metadata: Map<string, string>) =
        if reader.IsDBNull 3 then
            metadata
        else
            let ts = DateTime.SpecifyKind(reader.GetDateTime 3, DateTimeKind.Utc)
            metadata |> Map.add ChunkMetadata.DeletedAtKey (DateTimeOffset(ts).ToString "o")

    let readCitations (reader: Data.Common.DbDataReader) : ChunkCitation list =
        let at = 8

        if reader.IsDBNull at then
            []
        else
            let strings i : string array =
                if reader.IsDBNull i then
                    [||]
                else
                    reader.GetFieldValue<string array> i

            let flags i : Nullable<bool> array =
                if reader.IsDBNull i then
                    [||]
                else
                    reader.GetFieldValue<Nullable<bool> array> i

            let kinds = strings (at + 2)
            let ids = strings (at + 3)
            let tableIds = strings (at + 4)
            let runIds = strings (at + 5)
            let roots = strings (at + 6)
            let classes = strings (at + 7)
            let found = flags (at + 8)
            let heads = flags (at + 9)
            let disclosures = strings (at + 10)

            [
                for i in 0 .. kinds.Length - 1 do
                    match CitationEdge.tryReference kinds[i] ids[i] with
                    | None -> ()
                    | Some reference ->
                        let watermark =
                            if isNull tableIds[i] then
                                None
                            else
                                Some {
                                    TableId = tableIds[i]
                                    RunId = runIds[i]
                                    RootHash = roots[i]
                                    Classifications =
                                        (if String.IsNullOrEmpty classes[i] then
                                             Set.empty
                                         else
                                             Set.ofArray (classes[i].Split '\u001f'))
                                }

                        let fact =
                            match reference with
                            | NarrativeFacts.CitationRef.Fact _ when found.Length > i ->
                                if found[i].GetValueOrDefault false then
                                    CitedFactRow.Present(heads[i].GetValueOrDefault false, Option.ofObj disclosures[i])
                                else
                                    CitedFactRow.Absent
                            | _ -> CitedFactRow.NotRead

                        {
                            Reference = reference
                            Watermark = watermark
                            Fact = fact
                        }
            ]

    let expandAndDeduplicateHybridHits
        (rows: (HybridHit * (string * string) option * string list option) list)
        : HybridHit list =
        let grouped =
            System.Collections.Generic.Dictionary<VectorScope * string, ResizeArray<HybridHit>>()

        let orderedEntries = ResizeArray<Choice<HybridHit, VectorScope * string * string>>()

        for (hit, parentInfo, headingPathOpt) in rows do
            let enrichedMeta =
                let cleaned =
                    ToolUp.RAG.IngestionTypes.ChunkStructure.stripTransientJoinKeys hit.Match.Metadata

                match headingPathOpt with
                | Some hp when
                    not hp.IsEmpty
                    && not (cleaned.ContainsKey ToolUp.RAG.IngestionTypes.ChunkStructure.HeadingPathKey)
                    ->
                    cleaned.Add(
                        ToolUp.RAG.IngestionTypes.ChunkStructure.HeadingPathKey,
                        ToolUp.RAG.IngestionTypes.ChunkStructure.encodeHeadingPath hp
                    )
                | _ -> cleaned

            let hit = {
                hit with
                    Match = {
                        hit.Match with
                            Metadata = enrichedMeta
                    }
            }

            match parentInfo with
            | None -> orderedEntries.Add(Choice1Of2 hit)
            | Some(parentChunkId, parentContent) ->
                let key = hit.Match.Scope, parentChunkId

                match grouped.TryGetValue key with
                | true, list -> list.Add hit
                | false, _ ->
                    let list = ResizeArray<HybridHit>()
                    list.Add hit
                    grouped[key] <- list
                    orderedEntries.Add(Choice2Of2(hit.Match.Scope, parentChunkId, parentContent))

        [
            for entry in orderedEntries do
                match entry with
                | Choice1Of2 flatHit -> yield flatHit
                | Choice2Of2(scope, parentChunkId, parentContent) ->
                    let siblings = grouped[scope, parentChunkId] |> Seq.toList
                    let primary = siblings.Head

                    let allSpans =
                        siblings
                        |> List.collect (fun h -> ToolUp.RAG.IngestionTypes.ChunkStructure.childSpans h.Match.Metadata)
                        |> List.distinct

                    let childIds = siblings |> List.map _.Match.ChunkId

                    let meta =
                        primary.Match.Metadata
                        |> Map.add ToolUp.RAG.IngestionTypes.ChunkStructure.ParentChunkIdKey parentChunkId
                        |> Map.add
                            ToolUp.RAG.IngestionTypes.ChunkStructure.MatchedChildIdsKey
                            (ToolUp.RAG.IngestionTypes.ChunkStructure.encodeStringList childIds)

                    let meta =
                        if allSpans.IsEmpty then
                            meta
                        else
                            meta
                            |> Map.add
                                ToolUp.RAG.IngestionTypes.ChunkStructure.ChildSpansKey
                                (ToolUp.RAG.IngestionTypes.ChunkStructure.encodeChildSpans allSpans)

                    let mergedCitations =
                        siblings
                        |> List.collect _.Citations
                        |> List.distinctBy (fun c -> c.Reference, c.Watermark)

                    yield {
                        primary with
                            Match = {
                                primary.Match with
                                    Content = parentContent
                                    Metadata = meta
                            }
                            Citations = mergedCitations
                    }
        ]

    let hybridOnce (query: HybridQuery) (slice: Slice) (exact: bool) =
        let factsRead = schema.FactsJoined && query.FactScope.IsSome

        inTransaction true (fun conn tx -> async {
            if not exact then
                do! applySettings conn tx

            use cmd = command conn tx (Sql.hybrid options slice exact factsRead)
            bindQuery cmd slice query.TopK
            add cmd "qvec" query.Vector
            add cmd "query" query.Text
            add cmd "rrf_k" options.RrfK

            if factsRead then
                add cmd "fact_scope" (Option.get query.FactScope)

            return!
                readAll cmd (fun reader ->
                    let rank i =
                        if reader.IsDBNull i then None else Some(reader.GetInt32 i)

                    let baseMatch = {
                        Scope = scopeOf (reader.GetString 0)
                        ChunkId = reader.GetString 1
                        Content = reader.GetString 2
                        Metadata = Metadata.fromJson (reader.GetString 3)
                        Score = reader.GetDouble 4
                    }

                    let hit = {
                        Match = baseMatch
                        DenseRank = rank 5
                        SparseRank = rank 6
                        Citations = readCitations reader
                    }

                    let parentCol = reader.FieldCount - 3

                    let parentInfo =
                        if
                            parentCol >= 8
                            && not (reader.IsDBNull parentCol)
                            && not (reader.IsDBNull(parentCol + 1))
                        then
                            Some(reader.GetString parentCol, reader.GetString(parentCol + 1))
                        else
                            None

                    let headingPathOpt =
                        let hpCol = reader.FieldCount - 1

                        if hpCol >= 8 && not (reader.IsDBNull hpCol) then
                            Some(reader.GetFieldValue<string array>(hpCol) |> Array.toList)
                        else
                            None

                    (hit, parentInfo, headingPathOpt), reader.GetInt32 7)
        })

    /// The options this store was built with.
    member _.Options = options

    /// What schema reconciliation found at construction.
    member _.Schema = schema

    /// Optional `toolup_kb_document_version` table joined in SQL for head and
    /// historical `AsOf` / valid-time pushdown.
    member _.VersionTable = attachedVersionTable

    /// Bind a PostgreSQL `toolup_kb_document_version` table name so candidate
    /// CTEs evaluate `v.as_of_ticks <= @as_of AND (v.superseded_at_ticks IS NULL OR v.superseded_at_ticks > @as_of)`
    /// (and `v.superseded_at_ticks IS NULL` for head queries) directly in SQL.
    member _.AttachVersionTable(versionTableName: string) : unit =
        if not (validSqlIdentifier versionTableName) then
            invalidArg
                "versionTableName"
                (sprintf "[KnowledgeStore] Invalid version table identifier '%s'." versionTableName)

        attachedVersionTable <- Some versionTableName

    /// Resolve a pure `CitationStalenessSnapshot` from the colocated PostgreSQL
    /// `toolup_facts` table in one batched indexed query over `(scope, lineage_hash)`,
    /// gating each fact's disclosure through `factDisclosure` (when composed)
    /// or `readableClassifications`.
    member _.ResolveFactLineageSnapshot
        (
            factScope: string,
            factIds: string list,
            principal: string,
            surface: FactEgressSurface,
            factDisclosure: (IFactDisclosureGate * ResolvedScope) option,
            readableClassifications: Set<string>
        ) : Async<NarrativeFacts.CitationStalenessSnapshot> =
        async {
            let distinctIds = factIds |> List.distinct

            match options.FactsTable with
            | None -> return NarrativeFacts.CitationStaleness.emptySnapshot
            | Some _ when
                not schema.FactsJoined
                || distinctIds.IsEmpty
                || String.IsNullOrWhiteSpace factScope
                ->
                return NarrativeFacts.CitationStaleness.emptySnapshot
            | Some factsTable ->
                let! rawRows =
                    inTransaction true (fun conn tx -> async {
                        use cmd = command conn tx (Sql.factLineageForIds factsTable)
                        add cmd "fact_scope" factScope
                        add cmd "fact_ids" (Array.ofList distinctIds)

                        return!
                            readAll cmd (fun r ->
                                let fid = r.GetString 0
                                let asOfTicks = r.GetInt64 1
                                let supersedes = if r.IsDBNull 2 then None else Some(r.GetString 2)
                                let mag = if r.IsDBNull 3 then None else Some(r.GetString 3)
                                let disc = if r.IsDBNull 4 then None else Some(r.GetString 4)
                                fid, asOfTicks, supersedes, mag, disc)
                    })

                if rawRows.IsEmpty then
                    return NarrativeFacts.CitationStaleness.emptySnapshot
                else
                    let allIds = rawRows |> List.map (fun (fid, _, _, _, _) -> fid) |> List.distinct

                    let! gateVerdicts =
                        match factDisclosure with
                        | Some(fg, resolvedScope) -> async {
                            let! map = fg.Check(resolvedScope, principal, surface, allIds)
                            return Some map
                          }
                        | None -> async.Return None

                    let successorMap =
                        rawRows
                        |> List.choose (fun (fid, _, supOpt, _, _) -> supOpt |> Option.map (fun pred -> pred, fid))
                        |> Map.ofList

                    let nodes =
                        rawRows
                        |> List.map (fun (fid, asOfTicks, _, mag, discOpt) ->
                            let disclosable =
                                match gateVerdicts with
                                | Some m -> m.TryFind fid = Some FactDisclosable
                                | None ->
                                    match discOpt with
                                    | None -> true
                                    | Some d -> readableClassifications.Contains d

                            let node: NarrativeFacts.BitemporalFactNode = {
                                NarrativeFacts.BitemporalFactNode.FactId = fid
                                AsOfTicks = asOfTicks
                                SupersededBy = successorMap.TryFind fid
                                Rendering = mag
                                Disclosable = disclosable
                            }

                            fid, node)
                        |> Map.ofList

                    return {
                        NarrativeFacts.CitationStaleness.emptySnapshot with
                            Facts = nodes
                    }
        }

    /// Execute `HybridSearch` pushing bitemporal `temporal` (`AsOf` and
    /// valid-time bounds) directly into SQL candidate selection.
    member _.HybridSearchTemporal(query: HybridQuery, temporal: RetrievalTemporalBounds) : Async<HybridHit list> = async {
        checkWidth query.Vector

        let slice =
            Slice.ofTemporalFilter attachedVersionTable options temporal query.Filter

        if query.TopK <= 0 || slice.Scopes.Length = 0 then
            return []
        else
            let! page = hybridOnce query slice false

            let denseShort =
                match page with
                | [] -> true
                | (_, denseCount) :: _ -> denseCount < poolFor query.TopK

            let! page =
                if options.ExactFallbackOnShortPage && page.Length < query.TopK && denseShort then
                    hybridOnce query slice true
                else
                    async.Return page

            return page |> List.map fst |> expandAndDeduplicateHybridHits
    }

    /// A cheap reachability round-trip against the chunk table.
    member _.Probe() : Async<unit> = async {
        use cmd = dataSource.CreateCommand($"SELECT 1 FROM {options.ChunkTable} LIMIT 1")
        let! _ = cmd.ExecuteScalarAsync() |> Async.AwaitTask
        return ()
    }

    /// Both legs over `query.Filter`'s slice, fused by reciprocal rank, with
    /// each page entry's citations and, for a cited Fact, the fact row the
    /// join read in `query.FactScope`: one statement, one snapshot. The
    /// verdicts are `CitationAdmission`'s to give.
    member _.HybridSearch(query: HybridQuery) : Async<HybridHit list> = async {
        checkWidth query.Vector
        let slice = Slice.ofFilter options query.Filter

        if query.TopK <= 0 || slice.Scopes.Length = 0 then
            return []
        else
            let! page = hybridOnce query slice false

            let denseShort =
                match page with
                | [] -> true
                | (_, denseCount) :: _ -> denseCount < poolFor query.TopK

            let! page =
                if options.ExactFallbackOnShortPage && page.Length < query.TopK && denseShort then
                    hybridOnce query slice true
                else
                    async.Return page

            return page |> List.map fst |> expandAndDeduplicateHybridHits
    }

    /// Replace the citation edges of chunk `chunkId` in `scope`, watermarks
    /// included. A later upsert of the chunk keeps every edge its metadata
    /// still names, with its watermark, and drops the rest. Raises when the
    /// chunk is not stored.
    member _.WriteCitations
        (scope: VectorScope, chunkId: string, citations: (NarrativeFacts.CitationRef * TableRunWatermark option) list)
        : Async<unit> =
        inTransaction false (fun conn tx -> writeCitationsInTransaction conn tx scope chunkId citations)

    member internal _.WriteBatchInTransaction
        (
            conn: NpgsqlConnection,
            tx: NpgsqlTransaction,
            scope: VectorScope,
            chunks: (string * float32 array * TextChunk) list
        ) : Async<unit> =
        async {
            for _, vector, chunk in chunks do
                if ToolUp.RAG.IngestionTypes.ChunkStructure.isSearchable chunk then
                    checkWidth vector

            let rows =
                chunks |> List.map (fun (id, v, c) -> ChunkRow.ofChunk options id (Some v) c)

            do! writeInTransaction conn tx scope true rows
        }

    member internal _.WriteCitationsInTransaction
        (
            conn: NpgsqlConnection,
            tx: NpgsqlTransaction,
            scope: VectorScope,
            chunkId: string,
            citations: (NarrativeFacts.CitationRef * TableRunWatermark option) list
        ) : Async<unit> =
        writeCitationsInTransaction conn tx scope chunkId citations

    member internal _.TombstoneInTransaction
        (conn: NpgsqlConnection, tx: NpgsqlTransaction, scope: VectorScope, chunkIds: string list)
        : Async<unit> =
        tombstoneInTransaction conn tx scope chunkIds

    member internal _.EraseScopeInTransaction
        (conn: NpgsqlConnection, tx: NpgsqlTransaction, scope: VectorScope)
        : Async<unit> =
        async {
            use cmd = command conn tx (Sql.deleteByScope options)
            add cmd "scope" (VectorScope.key scope)
            let! _ = exec cmd
            ()
        }

    interface IVectorStoreLocality with
        member _.IndexLocality = Some VectorIndexLocality.Shared

    interface ISparseIndexLocality with
        member _.IndexLocality = Some VectorIndexLocality.Shared

    interface IVectorStore with
        member _.Upsert scope chunkId vector chunk = async {
            let emb =
                if ToolUp.RAG.IngestionTypes.ChunkStructure.isSearchable chunk then
                    checkWidth vector
                    Some vector
                else
                    None

            do! write scope true [ ChunkRow.ofChunk options chunkId emb chunk ]
        }

        member _.Search scopes query topK = async {
            let! page = densePage (RetrievalFilter.ofScopes scopes) query topK
            return sorted page
        }

        member _.ListChunks scope includeDeleted = async {
            return!
                inTransaction true (fun conn tx -> async {
                    use cmd = command conn tx (Sql.listChunks options)
                    add cmd "scope" (VectorScope.key scope)
                    add cmd "include_deleted" includeDeleted

                    return!
                        readAll cmd (fun reader ->
                            reader.GetString 0,
                            {
                                Content = reader.GetString 1
                                Metadata = readTombstone reader (Metadata.fromJson (reader.GetString 2))
                            })
                })
        }

        member _.DeleteChunk scope chunkId = tombstone scope [ chunkId ]

        member _.RestoreChunk scope chunkId = async {
            let! _ = scoped (Sql.restore options) scope (fun cmd -> add cmd "chunk_id" chunkId)
            return ()
        }

        member _.Vacuum scope olderThan =
            scoped (Sql.vacuum options) scope (fun cmd -> add cmd "older_than" olderThan.UtcDateTime)

        member _.DeleteByScope scope = async {
            let! _ = scoped (Sql.deleteByScope options) scope ignore
            return ()
        }

        member _.ListScopes() = async {
            return!
                inTransaction true (fun conn tx -> async {
                    use cmd = command conn tx (Sql.listScopes options)
                    let! keys = readAll cmd (fun reader -> reader.GetString 0)
                    return keys |> List.choose VectorScope.tryOfKey
                })
        }

        member this.Erase(scope, subjectUserId, policy, dryRun) =
            eraseSubject (this :> IVectorStore) scope subjectUserId.Value policy dryRun

    interface IVectorStoreBatch with
        member _.UpsertBatch scope chunks = async {
            for _, vector, chunk in chunks do
                if ToolUp.RAG.IngestionTypes.ChunkStructure.isSearchable chunk then
                    checkWidth vector

            do!
                write
                    scope
                    true
                    (chunks
                     |> List.map (fun (chunkId, vector, chunk) ->
                         let emb =
                             if ToolUp.RAG.IngestionTypes.ChunkStructure.isSearchable chunk then
                                 Some vector
                             else
                                 None

                         ChunkRow.ofChunk options chunkId emb chunk))
        }

    interface ISparseIndex with
        member _.Upsert scope chunkId chunk =
            write scope false [ ChunkRow.ofChunk options chunkId None chunk ]

        member _.Search scopes query topK = async {
            let! page = sparsePage (RetrievalFilter.ofScopes scopes) query topK
            return sorted page
        }

        member _.DeleteByScope scope = async {
            let! _ = scoped (Sql.deleteByScope options) scope ignore
            return ()
        }

        member _.DeleteChunk scope chunkId = tombstone scope [ chunkId ]

        member _.Erase(scope, subjectUserId, _policy, dryRun) = async {
            // Erasure hard-deletes, tombstones included, so an erased chunk
            // can never be restored.
            if ToolUp.Platform.Erasure.isBlankSubject subjectUserId.Value then
                return
                    Ok {
                        HandlerName = "knowledge-store"
                        RecordsAffected = 0
                        Note = Some "blank subject — no-op"
                    }
            else
                let sql =
                    if dryRun then
                        Sql.countSubject options
                    else
                        Sql.eraseSubject options

                let! affected =
                    inTransaction false (fun conn tx -> async {
                        use cmd = command conn tx sql
                        add cmd "scope" (VectorScope.key scope)
                        add cmd "subject" subjectUserId.Value

                        if dryRun then
                            let! count = cmd.ExecuteScalarAsync() |> Async.AwaitTask
                            return Convert.ToInt32 count
                        else
                            return! exec cmd
                    })

                return
                    Ok {
                        HandlerName = "knowledge-store"
                        RecordsAffected = affected
                        Note =
                            Some(
                                sprintf
                                    "%d chunk(s) %s in scope"
                                    affected
                                    (if dryRun then "would be erased" else "erased")
                            )
                    }
        }

    interface ISparseIndexBatch with
        member _.UpsertBatch scope chunks =
            write
                scope
                false
                (chunks
                 |> List.map (fun (chunkId, chunk) -> ChunkRow.ofChunk options chunkId None chunk))

        member _.DeleteBatch scope chunkIds = tombstone scope chunkIds

    interface ISparseIndexLifecycle with
        member this.RestoreChunk scope chunkId =
            (this :> IVectorStore).RestoreChunk scope chunkId

        member this.Vacuum scope olderThan =
            (this :> IVectorStore).Vacuum scope olderThan

    interface IFilteredRetrievalStore with
        member _.SearchFiltered filter query topK = async {
            let temporal = RetrievalTemporal.ofFilter filter

            match query with
            | FilteredQuery.Dense vector ->
                let! page = densePageTemporal temporal filter vector topK
                return Some(sorted page)
            | FilteredQuery.Keyword text ->
                let! page = sparsePageTemporal temporal filter text topK
                return Some(sorted page)
        }

    interface IBitemporalFilteredRetrievalStore with
        member _.SearchFilteredTemporal filter temporal query topK = async {
            match query with
            | FilteredQuery.Dense vector ->
                let! page = densePageTemporal temporal filter vector topK
                return Some(sorted page)
            | FilteredQuery.Keyword text ->
                let! page = sparsePageTemporal temporal filter text topK
                return Some(sorted page)
        }

    interface IDisposable with
        member _.Dispose() =
            if ownsDataSource then
                dataSource.Dispose()

let private validateOrFail (options: KnowledgeStoreOptions) =
    match KnowledgeStoreOptions.validate options with
    | Ok() -> ()
    | Error message -> fail ("[KnowledgeStore] " + message)

/// A store over a data source the caller owns (the one the fact store uses,
/// so the citation join reads the fact table on the same server). The data
/// source is not disposed with the store.
let createWithDataSource (dataSource: NpgsqlDataSource) (options: KnowledgeStoreOptions) : PostgresKnowledgeChunkStore =
    validateOrFail options
    let schema = reconcile dataSource options |> Async.RunSynchronously
    new PostgresKnowledgeChunkStore(dataSource, options, schema, false)

/// A store over its own data source, built from `connectionString` and
/// disposed with the store.
let create (connectionString: string) (options: KnowledgeStoreOptions) : PostgresKnowledgeChunkStore =
    validateOrFail options

    if String.IsNullOrWhiteSpace connectionString then
        fail
            "[KnowledgeStore] The connection string is empty. Supply it from ISecretStore / configuration at compose time."

    let dataSource =
        try
            NpgsqlDataSource.Create connectionString
        with ex ->
            fail (sprintf "[KnowledgeStore] The connection string could not be parsed: %s" ex.Message)

    try
        let schema = reconcile dataSource options |> Async.RunSynchronously
        new PostgresKnowledgeChunkStore(dataSource, options, schema, true)
    with _ ->
        dataSource.Dispose()
        reraise ()