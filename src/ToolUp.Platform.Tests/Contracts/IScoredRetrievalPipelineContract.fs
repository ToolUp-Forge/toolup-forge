module ToolUp.Platform.Tests.Contracts.IScoredRetrievalPipelineContract

open Expecto
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IRetrievalPipeline

// ─── IScoredRetrievalPipeline contract pack ───────────────────────
//
// Parametrised laws for any pipeline that returns the space its scores
// are in. The factory builds a pipeline already holding a corpus the
// request retrieves from, and names the request and the caller; `expected`
// is the space the binding says the pipeline declares.
//
// The laws:
//   - the sibling is EXPLICIT: the pipeline implements
//     `IScoredRetrievalPipeline` (a reader probing for it finds it, so it
//     never falls back to the composed space);
//   - it declares the space the binding expects;
//   - `Matches` is exactly what `Retrieve` returns for the same request:
//     the same chunks, in the same order, with the same scores;
//   - the pool is not empty for a request the corpus answers, so the
//     equality above is not vacuous;
//   - the boost unit is a positive, finite number;
//   - `Relevance`, when present, holds every returned chunk: it is the
//     pool MMR reordered, before truncation.

/// A scored pipeline under test, with a request its corpus answers and the
/// caller it is asked as.
type Subject = {
    Pipeline: IRetrievalPipeline
    Request: RetrievalRequest
    Access: AccessContext
}

let tests (name: string) (expected: RetrievalScoreSpace) (factory: unit -> Async<Subject>) =

    let scored (subject: Subject) =
        match subject.Pipeline with
        | :? IScoredRetrievalPipeline as pipeline -> pipeline
        | _ -> failtest $"{name} does not implement IScoredRetrievalPipeline"

    let identity (m: VectorMatch) = m.Scope, m.ChunkId, m.Score

    testList $"{name} — IScoredRetrievalPipeline contract" [

        testCaseAsync "implements the scored sibling and declares the expected space"
        <| async {
            let! subject = factory ()
            let! pool = (scored subject).RetrieveScored subject.Request subject.Access
            Expect.equal pool.Space expected "declared space"
        }

        testCaseAsync "Matches is exactly what Retrieve returns, and is not empty"
        <| async {
            let! subject = factory ()
            let! pool = (scored subject).RetrieveScored subject.Request subject.Access
            let! matches = subject.Pipeline.Retrieve subject.Request subject.Access
            Expect.isNonEmpty pool.Matches "the corpus answers the request"

            Expect.equal
                (pool.Matches |> List.map identity)
                (matches |> List.map identity)
                "same chunks, order and scores"
        }

        testCaseAsync "the boost unit is positive and finite"
        <| async {
            let! subject = factory ()
            let! pool = (scored subject).RetrieveScored subject.Request subject.Access
            Expect.isTrue (pool.Unit > 0.0 && System.Double.IsFinite pool.Unit) $"unit {pool.Unit}"
        }

        testCaseAsync "Relevance, when present, holds every returned chunk"
        <| async {
            let! subject = factory ()
            let! pool = (scored subject).RetrieveScored subject.Request subject.Access

            match pool.Relevance with
            | None -> ()
            | Some relevance ->
                let held = relevance |> List.map (fun m -> m.Scope, m.ChunkId) |> Set.ofList

                for m in pool.Matches do
                    Expect.isTrue (held.Contains(m.Scope, m.ChunkId)) $"{m.ChunkId} is in the relevance order"
        }
    ]

// ─── Admission laws ───────────────────────────────────────────────
//
// For a pipeline composed with a retrieval admission. The factory builds the
// pipeline over the admissible corpus alone (`false`), or over the same
// corpus plus chunks the caller is not admitted to, each outranking every
// admissible chunk (`true`), and names one request and one caller.
//
// The laws:
//   - non-starvation: with the inadmissible chunks present the caller still
//     receives `min(TopK, admissible)` matches;
//   - no inadmissible match is returned;
//   - noninterference: the admitted matches are the same with and without
//     the inadmissible chunks: the same chunks, in the same order, with the
//     same scores, so no score a caller reads depends on a chunk it may not
//     read.

/// A pipeline under test with an admission, and what the caller may read.
type AdmissionSubject = {
    Retrieval: Subject
    /// How many chunks of the corpus the caller is admitted to and the
    /// request answers from.
    Admissible: int
    /// Whether the caller is admitted to a match.
    IsAdmitted: VectorMatch -> bool
}

let admissionTests (name: string) (factory: bool -> Async<AdmissionSubject>) =

    let retrieve (subject: AdmissionSubject) =
        subject.Retrieval.Pipeline.Retrieve subject.Retrieval.Request subject.Retrieval.Access

    let identity (m: VectorMatch) = m.Scope, m.ChunkId, m.Score

    testList $"{name} — admission laws" [

        testCaseAsync "a caller excluded from higher-ranked chunks still receives TopK admissible matches"
        <| async {
            let! subject = factory true
            let! matches = retrieve subject
            let expected = min subject.Retrieval.Request.TopK subject.Admissible
            Expect.equal matches.Length expected "admissible matches returned"
        }

        testCaseAsync "no match the caller is not admitted to is returned"
        <| async {
            let! subject = factory true
            let! matches = retrieve subject

            for m in matches do
                Expect.isTrue (subject.IsAdmitted m) $"{m.ChunkId} is admitted"
        }

        testCaseAsync "inadmissible chunks leave the admitted matches, their order and their scores unchanged"
        <| async {
            let! without = factory false
            let! within = factory true
            let! alone = retrieve without
            let! beside = retrieve within
            Expect.isNonEmpty alone "the admissible corpus answers the request"

            Expect.equal (beside |> List.map identity) (alone |> List.map identity) "same chunks, order and scores"
        }
    ]