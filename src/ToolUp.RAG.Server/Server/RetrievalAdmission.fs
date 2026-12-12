module ToolUp.RAG.RetrievalAdmission

open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IRetrievalPipeline

// ─── Which retrieved matches a caller is admitted to ─────────────────
//
// The pipeline's own scoping is structural: a caller reads the vector
// scopes `authorisedScopes` admits, and a request's metadata filter
// narrows by strict equality. Neither can say "everything except what
// this caller may not read", which is what a declared audience over part
// of a shared scope needs. An admission is that judgement, made by the
// component that knows the audiences, over the matches a retrieval
// returned, before any reader sees them.
//
// Composed by registering an `IRetrievalAdmission` in the container: the
// RAG composition then wraps the pipeline with `admitting`, so the prompt
// builder, the retrieval tools and every container reader — whether the
// pipeline is the default or supplied via `withRetrievalPipeline` — read
// through it. A deployment that registers none retrieves exactly as before
// (GP 11 / GP 13).

/// Decides which retrieved matches a caller may read.
type IRetrievalAdmission =
    /// The subset of `matches` the caller `context` names is admitted to, in
    /// the order given. An admission only removes: a match it does not return
    /// is not read, and it never adds or rescores one.
    abstract Admit: context: AccessContext -> matches: VectorMatch list -> Async<VectorMatch list>

/// The pool `pool` with only the matches `admitted` names. The unit is
/// re-measured over what remains; the dense similarity read before any
/// match was removed may name a match the caller no longer receives, so it
/// survives only when nothing was removed.
let private narrowPool (pool: ScoredPool) (admitted: VectorMatch list) : ScoredPool =
    if List.length admitted = List.length pool.Matches then
        pool
    else
        let kept = admitted |> List.map _.ChunkId |> Set.ofList

        {
            pool with
                Matches = admitted
                Unit = ScoredPool.unitOf pool.Space admitted
                Relevance = pool.Relevance |> Option.map (List.filter (fun m -> kept.Contains m.ChunkId))
                DenseSimilarity = None
        }

/// `pipeline`, returning only the matches `admission` admits. Indexing and
/// deletion pass through unchanged. A pipeline that reports the space its
/// scores are in keeps reporting it.
let admitting (admission: IRetrievalAdmission) (pipeline: IRetrievalPipeline) : IRetrievalPipeline =
    let retrieve request context = async {
        let! matches = pipeline.Retrieve request context
        return! admission.Admit context matches
    }

    match pipeline with
    | :? IScoredRetrievalPipeline as scored ->
        { new IRetrievalPipeline with
            member _.Retrieve request context = retrieve request context
            member _.Index chunkId chunk scope = pipeline.Index chunkId chunk scope
            member _.DeleteByScope scope = pipeline.DeleteByScope scope
          interface IScoredRetrievalPipeline with
              member _.RetrieveScored request context = async {
                  let! pool = scored.RetrieveScored request context
                  let! admitted = admission.Admit context pool.Matches
                  return narrowPool pool admitted
              }
        }
    | _ ->
        { new IRetrievalPipeline with
            member _.Retrieve request context = retrieve request context
            member _.Index chunkId chunk scope = pipeline.Index chunkId chunk scope
            member _.DeleteByScope scope = pipeline.DeleteByScope scope
        }