(*
   Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

   Licensed under the Apache License, Version 2.0 (the "License");
   you may not use this file except in compliance with the License.
   You may obtain a copy of the License at

       http://www.apache.org/licenses/LICENSE-2.0

   Unless required by applicable law or agreed to in writing, software
   distributed under the License is distributed on an "AS IS" BASIS,
   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
   See the License for the specific language governing permissions and
   limitations under the License.
*)

/// Retrieval algebra — pre-filter pushdown equivalence, reciprocal rank
/// fusion determinism, and score-normalisation noninterference, modelled
/// in F* and proved over exact rational scores.
///
/// # What this module is
///
/// A hand-written model of the pure retrieval-pipeline kernel in
/// `src/ToolUp.RAG.Server/Server/RetrievalPipeline.fs`
/// (`RetrievalAlgebraKernel`), `RetrievalFilter.admits`
/// (`src/ToolUp.Platform.Server/Server/Rag/IVectorStore.fs`), and
/// `ScoredPool.unitOf` / `RetrievalScoreSpace.admits`
/// (`src/ToolUp.Platform.Server/Server/Rag/IRetrievalPipeline.fs`),
/// alongside the post-hoc boundary shape of `RetrievalAdmission.admitting`
/// (`src/ToolUp.RAG.Server/Server/RetrievalAdmission.fs`) used as the
/// counterexample witness.
///
/// # What is opaque, and why
///
/// Two things are host-supplied rather than re-implemented here:
///
///   * ORDINAL STRING COMPARISON (`cmp_str: string -> string -> int`).
///     F* has no ordinal string comparison axiom in `Prims`, so the
///     ordering is passed by the host and constrained explicitly by
///     `is_str_total_order` in the ordering uniqueness and permutation
///     lemmas.
///   * THE AUDIENCE ADMISSION PREDICATE (`admit: candidate p -> bool`)
///     and the citation verdict lookup (`verdict_for: string -> bool`).
///     Both are pure per-candidate predicates matching the batch-
///     independence contract on `IRetrievalAdmission.Admit`.
///
/// # What is concrete
///
/// Exact rational arithmetic (`rat` with strictly positive denominator),
/// `VectorScope` constructor ordering (`Platform < Deployment < Team <
/// User`), `(Scope, ChunkId)` tuple tie-breaking, RRF contribution
/// `1 / (k + rank)`, `preferred` payload selection `(score desc, leg asc,
/// rank asc)`, `RetrievalFilter.admits`, `derived_disclosed`, the doubling
/// widening loop (`widen_from`), `min_max_normaliser`, `boost_unit_of`,
/// `apply_boost`, `min_score_admits`, `adaptive_count`, and `merge_pool`.
///
/// # The three headline theorems
///
///   * `rrf_total_order_invariant` — for any strict total string order,
///     any `rrf_k > 0`, and any permutation of rank-tagged candidate hits
///     with distinct `(leg_order, rank)` positions, `fuse_ranked_hits`
///     returns the exact same sequence of `(Scope, ChunkId, payload)` with
///     rationally-equal RRF scores matching the independent specification
///     `sum_rrf_for_key` and `best_hit_for_key`; and `sort_rrf` is
///     structurally invariant (`==`) to permutation of distinct-key entries.
///   * `prefilter_pushdown_sound_and_complete` — widening retrieval
///     (`widen_from`) equals unbounded pre-filter top-K
///     (`take k (filter admit corpus)`), filtering commutes with strict
///     total score sorting (`filter_commutes_with_sort`), every returned
///     candidate satisfies the concrete slice, derived-disclosure, and
///     audience predicates (`prefilter_sound`), and post-top-K filtering
///     is sound but constructively incomplete (`post_filter_incomplete_witness`).
///   * `score_normalisation_noninterference` — when admission precedes
///     widening, RRF fusion, min-max normalisation, boost, `MinScore`, and
///     `TopK`, two corpora with the same admissible subsequence (including
///     any insertion, deletion, or rescoring of inadmissible chunks) yield
///     the identical `scored_pool` (space, unit, IDs, order, normalised/
///     boosted scores, and dense similarity); whereas post-normalisation
///     admission fails noninterference and drops an admitted match below
///     `MinScore` (`post_normalise_interferes_witness`).
///
/// # Honest limits
///
/// HNSW approximate graph traversal, neural reranker weights, the runtime
/// `Int32.MaxValue / 2` widening cap, and IEEE-754 rounding when final
/// rational scores are projected to `float` are outside the formal model.

module RetrievalAlgebra

module ML = FStar.Math.Lemmas

(* ───────────────────────────────────────────────────────────────────
   Small closed types and list helpers (Prims-only extraction).
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `'a option`.
type opt (a: Type0) =
  | ONone : opt a
  | OSome : item: a -> opt a

/// F#: `List.length`.
let rec length (#a: Type0) (xs: list a) : Tot nat (decreases xs) =
  match xs with
  | [] -> 0
  | _ :: rest -> 1 + length rest

/// F#: `List.append`.
let rec append (#a: Type0) (xs: list a) (ys: list a) : Tot (list a) (decreases xs) =
  match xs with
  | [] -> ys
  | x :: rest -> x :: append rest ys

/// F#: `List.filter`.
let rec filter_list (#a: Type0) (pred: a -> bool) (xs: list a) : Tot (list a) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest ->
    if pred x then x :: filter_list pred rest else filter_list pred rest

/// F#: `List.truncate`.
let rec take (#a: Type0) (n: nat) (xs: list a) : Tot (list a) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest -> if n = 0 then [] else x :: take (n - 1) rest

let rec take_length (#a: Type0) (n: nat) (xs: list a)
  : Lemma (ensures length (take n xs) == (if n <= length xs then n else length xs)) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> if n = 0 then () else take_length (n - 1) rest

/// F#: `List.contains` for `string`.
let rec mem_str (x: string) (xs: list string) : Tot bool (decreases xs) =
  match xs with
  | [] -> false
  | y :: rest -> if y = x then true else mem_str x rest

(* ───────────────────────────────────────────────────────────────────
   Exact rational scores — total, zero division-by-zero.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `RetrievalAlgebraKernel.ExactRat` (`Num: bigint; Den: bigint > 0`).
type rat = {
  rat_num: int;
  rat_den: pos;
}

let rat_zero : rat = { rat_num = 0; rat_den = 1 }
let rat_one : rat = { rat_num = 1; rat_den = 1 }

let rat_inv_pos (d: pos) : rat = { rat_num = 1; rat_den = d }

let rat_add (a: rat) (b: rat) : rat =
  { rat_num = a.rat_num * b.rat_den + b.rat_num * a.rat_den; rat_den = a.rat_den * b.rat_den }

let rat_sub (a: rat) (b: rat) : rat =
  { rat_num = a.rat_num * b.rat_den - b.rat_num * a.rat_den; rat_den = a.rat_den * b.rat_den }

/// Cross-multiplied comparison: negative when `a < b`, 0 when `a = b`, positive when `a > b`.
let rat_cmp (a: rat) (b: rat) : int =
  a.rat_num * b.rat_den - b.rat_num * a.rat_den

let rat_le (a: rat) (b: rat) : bool = rat_cmp a b <= 0
let rat_lt (a: rat) (b: rat) : bool = rat_cmp a b < 0
let rat_ge (a: rat) (b: rat) : bool = rat_cmp a b >= 0

/// Total rational division; yields `0/1` only when `b = 0` (unreachable when `range > 0`).
let rat_div (a: rat) (b: rat) : rat =
  let n = a.rat_num * b.rat_den in
  let d = a.rat_den * b.rat_num in
  if d > 0 then { rat_num = n; rat_den = d }
  else if d < 0 then { rat_num = 0 - n; rat_den = 0 - d }
  else rat_zero

(* ───────────────────────────────────────────────────────────────────
   Domain types — VectorScope, VectorMatch, RetrievalFilter, ScoredPool.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `VectorScope` (`ToolUp.Platform.VectorKnowledgeTypes`).
/// Declaration order matches F# structural ordering:
/// `Platform < Deployment < Team < User`.
type vector_scope =
  | ScopePlatform : vector_scope
  | ScopeDeployment : vector_scope
  | ScopeTeam : team_id: string -> vector_scope
  | ScopeUser : user_id: string -> vector_scope

/// Ordinal comparison matching F#'s structural comparison on `VectorScope`.
let cmp_scope (cmp_str: string -> string -> int) (a: vector_scope) (b: vector_scope) : int =
  match a, b with
  | ScopePlatform, ScopePlatform -> 0
  | ScopePlatform, _ -> -1
  | _, ScopePlatform -> 1
  | ScopeDeployment, ScopeDeployment -> 0
  | ScopeDeployment, _ -> -1
  | _, ScopeDeployment -> 1
  | ScopeTeam ta, ScopeTeam tb -> cmp_str ta tb
  | ScopeTeam _, ScopeUser _ -> -1
  | ScopeUser _, ScopeTeam _ -> 1
  | ScopeUser ua, ScopeUser ub -> cmp_str ua ub

let scope_eq (a: vector_scope) (b: vector_scope) : bool =
  match a, b with
  | ScopePlatform, ScopePlatform -> true
  | ScopeDeployment, ScopeDeployment -> true
  | ScopeTeam ta, ScopeTeam tb -> ta = tb
  | ScopeUser ua, ScopeUser ub -> ua = ub
  | _, _ -> false

let rec mem_scope (s: vector_scope) (ss: list vector_scope) : Tot bool (decreases ss) =
  match ss with
  | [] -> false
  | x :: rest -> if scope_eq x s then true else mem_scope s rest

/// F#: `(VectorScope * string)` — unique chunk identity within a corpus.
type chunk_key = {
  key_scope: vector_scope;
  key_chunk_id: string;
}

let key_eq (a: chunk_key) (b: chunk_key) : bool =
  scope_eq a.key_scope b.key_scope && a.key_chunk_id = b.key_chunk_id

let cmp_key (cmp_str: string -> string -> int) (a: chunk_key) (b: chunk_key) : int =
  let sc = cmp_scope cmp_str a.key_scope b.key_scope in
  if sc <> 0 then sc else cmp_str a.key_chunk_id b.key_chunk_id

/// F#: `RetrievalScoreSpace` (`ToolUp.Platform.Infra.IRetrievalPipeline`).
type score_space =
  | SpaceCosine : score_space
  | SpaceFused : score_space
  | SpaceReranked : score_space

/// F#: `MergeStrategy` (`ToolUp.Platform.VectorKnowledgeTypes`).
type merge_strategy =
  | MergeInterleaved : merge_strategy
  | MergeSeparate : merge_strategy

/// F#: `VectorMatch` narrowed to key, exact score, and payload.
type candidate (p: Type0) = {
  cand_scope: vector_scope;
  cand_chunk_id: string;
  cand_score: rat;
  cand_payload: p;
}

let key_of (#p: Type0) (c: candidate p) : chunk_key =
  { key_scope = c.cand_scope; key_chunk_id = c.cand_chunk_id }

/// F#: `ScoredPool` (`ToolUp.Platform.Infra.IRetrievalPipeline`).
type scored_pool (p: Type0) = {
  pool_space: score_space;
  pool_unit: rat;
  pool_matches: list (candidate p);
  pool_relevance: opt (list (candidate p));
  pool_dense_similarity: opt rat;
}

/// F#: key-value metadata entry.
type kv_pair = {
  kv_key: string;
  kv_val: string;
}

/// F#: `Result<CitationRef, string>` simplified to decoded ID or parse error.
type citation_entry =
  | CitOk : cit_id: string -> citation_entry
  | CitMalformed : citation_entry

/// Concrete chunk attributes inspected by `RetrievalFilter.admits` and
/// `derivedChunkDisclosed`.
type chunk_attrs = {
  attr_metadata: list kv_pair;
  attr_origin: opt string;
  attr_citations: list citation_entry;
}

/// F#: `RetrievalFilter` (`ToolUp.Platform.Infra.IVectorStore`).
type retrieval_filter = {
  flt_scopes: list vector_scope;
  flt_required_metadata: list kv_pair;
  flt_allowed_origins: opt (list string);
}

(* ───────────────────────────────────────────────────────────────────
   Concrete slice & derived-disclosure predicates.
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `Map.tryFind key meta`.
let rec lookup_meta (key: string) (meta: list kv_pair) : Tot (opt string) (decreases meta) =
  match meta with
  | [] -> ONone
  | kv :: rest -> if kv.kv_key = key then OSome kv.kv_val else lookup_meta key rest

/// F#: `filter.RequiredMetadata |> Map.forall (fun k v -> m.Metadata.TryFind k = Some v)`.
let rec meta_admits (req: list kv_pair) (meta: list kv_pair) : Tot bool (decreases req) =
  match req with
  | [] -> true
  | kv :: rest ->
    (match lookup_meta kv.kv_key meta with
     | OSome v -> v = kv.kv_val && meta_admits rest meta
     | ONone -> false)

/// F#: `match filter.AllowedOrigins, m.Metadata.TryFind OriginKey with ...`.
let origin_admits (allowed: opt (list string)) (stamp: opt string) : bool =
  match allowed, stamp with
  | OSome origins, OSome s -> mem_str s origins
  | _, _ -> true

/// F#: `RetrievalFilter.admits` (`IVectorStore.fs`).
let filter_admits (flt: retrieval_filter) (attrs: chunk_attrs) (scope: vector_scope) : bool =
  mem_scope scope flt.flt_scopes
  && meta_admits flt.flt_required_metadata attrs.attr_metadata
  && origin_admits flt.flt_allowed_origins attrs.attr_origin

/// F#: `derivedChunkDisclosed` (`RetrievalPipeline.fs`).
/// Empty citations pass; every decoded citation must be affirmatively
/// disclosable; any malformed citation entry fails closed.
let rec derived_disclosed (verdict_for: string -> bool) (cits: list citation_entry)
  : Tot bool (decreases cits) =
  match cits with
  | [] -> true
  | CitOk cid :: rest -> verdict_for cid && derived_disclosed verdict_for rest
  | CitMalformed :: _ -> false

/// Combined pre-filter eligibility predicate inside `RetrievalPipeline.candidates`.
let candidate_eligible
  (flt: retrieval_filter)
  (verdict_for: string -> bool)
  (audience_admit: candidate chunk_attrs -> bool)
  (c: candidate chunk_attrs)
  : bool =
  filter_admits flt c.cand_payload c.cand_scope
  && derived_disclosed verdict_for c.cand_payload.attr_citations
  && audience_admit c

(* ───────────────────────────────────────────────────────────────────
   Ordering, sorting, and Reciprocal Rank Fusion (`fuseRRF`).
   ─────────────────────────────────────────────────────────────────── *)

/// F#: comparison for `List.sortBy (fun m -> -m.Score, m.Scope, m.ChunkId)`.
/// Returns true iff `a` sorts strictly before `b`.
let cand_before (cmp_str: string -> string -> int) (#p: Type0) (a: candidate p) (b: candidate p) : bool =
  let sc = rat_cmp b.cand_score a.cand_score in
  if sc <> 0 then sc < 0 else cmp_key cmp_str (key_of a) (key_of b) < 0

/// Insertion step of `sort_candidates`.
let rec insert_cand (cmp_str: string -> string -> int) (#p: Type0) (x: candidate p) (xs: list (candidate p))
  : Tot (list (candidate p)) (decreases xs) =
  match xs with
  | [] -> [x]
  | y :: rest ->
    if cand_before cmp_str y x then y :: insert_cand cmp_str x rest
    else x :: xs

/// F#: `List.sortBy (fun m -> -m.Score, m.Scope, m.ChunkId)`.
let rec sort_candidates (cmp_str: string -> string -> int) (#p: Type0) (xs: list (candidate p))
  : Tot (list (candidate p)) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest -> insert_cand cmp_str x (sort_candidates cmp_str rest)

/// Alias naming the RRF final sort explicitly.
let sort_rrf (cmp_str: string -> string -> int) (#p: Type0) (entries: list (candidate p))
  : list (candidate p) =
  sort_candidates cmp_str entries

/// A rank-tagged candidate hit emitted by one retrieval leg (`leg_order = 0`
/// for dense, `1` for sparse; `hit_rank` is 1-based position within that leg).
type ranked_hit (p: Type0) = {
  hit_leg_order: nat;
  hit_rank: pos;
  hit_cand: candidate p;
}

/// Tag a leg's candidates with 1-based ranks and the leg index.
let rec tag_leg_from (#p: Type0) (leg_order: nat) (next_rank: pos) (cs: list (candidate p))
  : Tot (list (ranked_hit p)) (decreases cs) =
  match cs with
  | [] -> []
  | c :: rest ->
    { hit_leg_order = leg_order; hit_rank = next_rank; hit_cand = c }
    :: tag_leg_from leg_order (next_rank + 1) rest

/// Deterministic payload tie-breaker matching `RetrievalPipeline.fs` L129:
/// higher raw score wins; on equal raw score, lower `(leg_order, rank)` wins
/// (so dense wins over sparse on equal raw score).
let hit_preferred (#p: Type0) (a: ranked_hit p) (b: ranked_hit p) : bool =
  let sc = rat_cmp a.hit_cand.cand_score b.hit_cand.cand_score in
  if sc > 0 then true
  else if sc < 0 then false
  else if a.hit_leg_order < b.hit_leg_order then true
  else if a.hit_leg_order > b.hit_leg_order then false
  else a.hit_rank <= b.hit_rank

/// Accumulated entry for one `(Scope, ChunkId)` key during RRF fusion.
type rrf_acc (p: Type0) = {
  acc_key: chunk_key;
  acc_score: rat;
  acc_best: ranked_hit p;
}

/// Merge one rank-tagged hit into the accumulator list.
let rec accumulate_hit (#p: Type0) (rrf_k: pos) (h: ranked_hit p) (acc: list (rrf_acc p))
  : Tot (list (rrf_acc p)) (decreases acc) =
  let contrib = rat_inv_pos (rrf_k + h.hit_rank) in
  let k = key_of h.hit_cand in
  match acc with
  | [] -> [{ acc_key = k; acc_score = contrib; acc_best = h }]
  | e :: rest ->
    if key_eq e.acc_key k then
      let best = if hit_preferred h e.acc_best then h else e.acc_best in
      { acc_key = e.acc_key; acc_score = rat_add e.acc_score contrib; acc_best = best } :: rest
    else
      e :: accumulate_hit rrf_k h rest

let rec accumulate_hits (#p: Type0) (rrf_k: pos) (hits: list (ranked_hit p)) (acc: list (rrf_acc p))
  : Tot (list (rrf_acc p)) (decreases hits) =
  match hits with
  | [] -> acc
  | h :: rest -> accumulate_hits rrf_k rest (accumulate_hit rrf_k h acc)

let rec acc_to_candidates (#p: Type0) (acc: list (rrf_acc p)) : Tot (list (candidate p)) (decreases acc) =
  match acc with
  | [] -> []
  | e :: rest ->
    { e.acc_best.hit_cand with cand_score = e.acc_score } :: acc_to_candidates rest

/// F#: `RetrievalAlgebraKernel.fuseRankedHits` — fuse rank-tagged hits in any
/// enumeration order, then sort by `(-rrf_score, Scope, ChunkId)`.
let fuse_ranked_hits (#p: Type0) (rrf_k: pos) (cmp_str: string -> string -> int) (hits: list (ranked_hit p))
  : list (candidate p) =
  sort_rrf cmp_str (acc_to_candidates (accumulate_hits rrf_k hits []))

/// F#: `RetrievalAlgebraKernel.fuseRRF` (`RetrievalPipeline.fs`).
let fuse_rrf
  (#p: Type0)
  (rrf_k: pos)
  (cmp_str: string -> string -> int)
  (dense: list (candidate p))
  (sparse: list (candidate p))
  : list (candidate p) =
  fuse_ranked_hits rrf_k cmp_str (append (tag_leg_from 0 1 dense) (tag_leg_from 1 1 sparse))

(* ───────────────────────────────────────────────────────────────────
   Widening pre-filter (`widen` in `RetrievalPipeline.fs`).
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `RetrievalAlgebraKernel.needsWidening`.
let needs_widening (target: nat) (asked: nat) (returned: nat) (eligible_count: nat) : bool =
  eligible_count < target && returned >= asked

/// F#: the doubling widening loop in `RetrievalPipeline.candidates`.
/// Terminates because every recursive step doubles `asked` while
/// `length corpus >= asked`.
let rec widen_from
  (#p: Type0)
  (admit: candidate p -> bool)
  (corpus: list (candidate p))
  (target: nat)
  (asked: pos)
  : Tot (list (candidate p))
        (decreases (if length corpus >= asked then length corpus + 1 - asked else 0)) =
  let raw = take asked corpus in
  let elig = filter_list admit raw in
  if needs_widening target asked (length raw) (length elig) then (
    take_length asked corpus;
    widen_from admit corpus target (asked + asked)
  ) else take target elig

/// F#: `eligibleOf` over widening, guarding `pool_size = 0`.
let widened_prefilter (#p: Type0) (admit: candidate p -> bool) (corpus: list (candidate p)) (pool_size: nat)
  : list (candidate p) =
  if pool_size = 0 then [] else widen_from admit corpus pool_size pool_size

(* ───────────────────────────────────────────────────────────────────
   Normalisation, boost unit, boosts, MinScore, adaptive-K, merge.
   ─────────────────────────────────────────────────────────────────── *)

let rec min_rat_acc (cur: rat) (xs: list rat) : Tot rat (decreases xs) =
  match xs with
  | [] -> cur
  | x :: rest -> min_rat_acc (if rat_lt x cur then x else cur) rest

let rec max_rat_acc (cur: rat) (xs: list rat) : Tot rat (decreases xs) =
  match xs with
  | [] -> cur
  | x :: rest -> max_rat_acc (if rat_lt cur x then x else cur) rest

let rec scores_of (#p: Type0) (cs: list (candidate p)) : Tot (list rat) (decreases cs) =
  match cs with
  | [] -> []
  | c :: rest -> c.cand_score :: scores_of rest

/// F#: `minMaxNormaliser` (`RetrievalPipeline.fs`) over exact rationals.
/// Equal-score pools map every score to `1/1`; otherwise `(s - minS) / (maxS - minS)`.
let min_max_normaliser (scores: list rat) : rat -> rat =
  match scores with
  | [] -> (fun s -> s)
  | s0 :: rest ->
    let min_s = min_rat_acc s0 rest in
    let max_s = max_rat_acc s0 rest in
    let range = rat_sub max_s min_s in
    if rat_cmp range rat_zero = 0
    then (fun _ -> rat_one)
    else (fun s -> rat_div (rat_sub s min_s) range)

let rec map_scores (#p: Type0) (f: rat -> rat) (cs: list (candidate p))
  : Tot (list (candidate p)) (decreases cs) =
  match cs with
  | [] -> []
  | c :: rest -> { c with cand_score = f c.cand_score } :: map_scores f rest

/// F#: `RetrievalAlgebraKernel.normaliseWithinPoolExact`.
let normalise_within_pool (#p: Type0) (pool: list (candidate p)) : list (candidate p) =
  let norm = min_max_normaliser (scores_of pool) in
  map_scores norm pool

/// F#: `RetrievalScoreSpace.admits` (`IRetrievalPipeline.fs`).
/// No threshold admits all; a threshold admits scores strictly ABOVE it.
let min_score_admits (threshold: opt rat) (s: rat) : bool =
  match threshold with
  | ONone -> true
  | OSome t -> rat_cmp s t > 0

/// F#: `ScoredPool.unitOf` (`IRetrievalPipeline.fs`).
let boost_unit_of (#p: Type0) (space: score_space) (matches: list (candidate p)) : rat =
  match space, matches with
  | SpaceReranked, c0 :: rest ->
    let rs = scores_of rest in
    let min_s = min_rat_acc c0.cand_score rs in
    let max_s = max_rat_acc c0.cand_score rs in
    let range = rat_sub max_s min_s in
    if rat_cmp range rat_zero > 0 then range else rat_one
  | _, _ -> rat_one

let rec add_deltas (#p: Type0) (delta: candidate p -> rat) (cs: list (candidate p))
  : Tot (list (candidate p)) (decreases cs) =
  match cs with
  | [] -> []
  | c :: rest -> { c with cand_score = rat_add c.cand_score (delta c) } :: add_deltas delta rest

/// F#: `boost` pure step (`RetrievalPipeline.fs`).
let apply_boost (#p: Type0) (cmp_str: string -> string -> int) (delta: candidate p -> rat) (pool: list (candidate p))
  : list (candidate p) =
  sort_candidates cmp_str (add_deltas delta pool)

/// F#: `adaptiveCount` (`RetrievalPipeline.fs`).
let rec find_cliff (idx: nat) (min_k: int) (score_floor: rat) (scores: list rat)
  : Tot (opt nat) (decreases scores) =
  match scores with
  | a :: b :: rest ->
    if rat_ge (rat_sub a b) score_floor && idx + 1 >= min_k
    then OSome (idx + 1)
    else find_cliff (idx + 1) min_k score_floor (b :: rest)
  | _ -> ONone

let adaptive_count (min_k: int) (max_k: int) (score_floor: rat) (scores: list rat) : int =
  let len = length scores in
  let cut =
    match find_cliff 0 min_k score_floor scores with
    | OSome at -> if at < max_k then at else max_k
    | ONone -> if len < max_k then len else max_k
  in
  let floored = if cut > min_k then cut else min_k in
  if floored < len then floored else len

/// F#: `groupByScope` (`RetrievalPipeline.fs`).
let rec scope_rank (scopes: list vector_scope) (s: vector_scope) : Tot nat (decreases scopes) =
  match scopes with
  | [] -> 0
  | x :: rest -> if scope_eq x s then 0 else 1 + scope_rank rest s

let rec insert_by_scope (#p: Type0) (scopes: list vector_scope) (x: candidate p) (xs: list (candidate p))
  : Tot (list (candidate p)) (decreases xs) =
  match xs with
  | [] -> [x]
  | y :: rest ->
    if scope_rank scopes y.cand_scope < scope_rank scopes x.cand_scope
    then y :: insert_by_scope scopes x rest
    else x :: xs

let rec group_by_scope (#p: Type0) (scopes: list vector_scope) (cs: list (candidate p))
  : Tot (list (candidate p)) (decreases cs) =
  match cs with
  | [] -> []
  | c :: rest -> insert_by_scope scopes c (group_by_scope scopes rest)

/// F#: `merge` pure step (`RetrievalPipeline.fs`).
let merge_pool
  (#p: Type0)
  (cmp_str: string -> string -> int)
  (strategy: merge_strategy)
  (scopes: list vector_scope)
  (top_k: nat)
  (pool: list (candidate p))
  : list (candidate p) =
  match strategy with
  | MergeInterleaved -> take top_k (sort_candidates cmp_str pool)
  | MergeSeparate -> group_by_scope scopes (take top_k pool)

let rec try_find_score (#p: Type0) (k: chunk_key) (cs: list (candidate p))
  : Tot (opt rat) (decreases cs) =
  match cs with
  | [] -> ONone
  | c :: rest -> if key_eq (key_of c) k then OSome c.cand_score else try_find_score k rest

let rec collect_dense_sims (#p: Type0) (dense_leg: list (candidate p)) (final: list (candidate p))
  : Tot (list rat) (decreases final) =
  match final with
  | [] -> []
  | c :: rest ->
    (match try_find_score (key_of c) dense_leg with
     | OSome s -> s :: collect_dense_sims dense_leg rest
     | ONone -> collect_dense_sims dense_leg rest)

let max_dense_similarity (#p: Type0) (dense_leg: list (candidate p)) (final: list (candidate p)) : opt rat =
  match collect_dense_sims dense_leg final with
  | [] -> ONone
  | s0 :: rest -> OSome (max_rat_acc s0 rest)

/// F#: the pure fused retrieval pipeline with pre-normalisation admission.
let run_fused_pipeline
  (#p: Type0)
  (rrf_k: pos)
  (cmp_str: string -> string -> int)
  (admit: candidate p -> bool)
  (pool_size: nat)
  (boost_fn: rat -> candidate p -> rat)
  (top_k: nat)
  (min_score: opt rat)
  (dense_corpus: list (candidate p))
  (sparse_corpus: list (candidate p))
  : scored_pool p =
  let dense_elig = widened_prefilter admit dense_corpus pool_size in
  let sparse_elig = widened_prefilter admit sparse_corpus pool_size in
  let fused = fuse_rrf rrf_k cmp_str dense_elig sparse_elig in
  let normed = normalise_within_pool fused in
  let unit_val = boost_unit_of SpaceFused normed in
  let boosted = apply_boost cmp_str (boost_fn unit_val) normed in
  let gated = filter_list (fun c -> min_score_admits min_score c.cand_score) boosted in
  let final = take top_k gated in
  {
    pool_space = SpaceFused;
    pool_unit = unit_val;
    pool_matches = final;
    pool_relevance = ONone;
    pool_dense_similarity = max_dense_similarity dense_elig final;
  }

(* ───────────────────────────────────────────────────────────────────
   THE THEOREMS

   Everything below is ghost (`noextract_to "FSharp"` on predicates,
   erased lemmas), so extraction emits only the executable definitions
   above.
   ─────────────────────────────────────────────────────────────────── *)

// ─── Rational equivalence and ring lemmas ────────────────────────────

[@@ noextract_to "FSharp"]
let rat_eq (a: rat) (b: rat) : prop =
  a.rat_num * b.rat_den == b.rat_num * a.rat_den

#push-options "--fuel 0 --ifuel 0"

private let mul_right_cong (x y k: int) : Lemma (requires x == y) (ensures x * k == y * k) = ()
private let mul_left_cong (k x y: int) : Lemma (requires x == y) (ensures k * x == k * y) = ()

private let cancel_mul_pos_r (x y: int) (d: pos)
  : Lemma (requires x * d == y * d) (ensures x == y) =
  if x < y then ML.lemma_mult_lt_right d x y
  else if x > y then ML.lemma_mult_lt_right d y x
  else ()

private let mul_comm_3 (a b c: int) : Lemma (a * b * c == a * c * b) =
  ML.paren_mul_right a b c;
  ML.swap_mul b c;
  ML.paren_mul_right a c b

private let rat_add_num_assoc (an bn cn ad bd cd: int)
  : Lemma ((an * bd + bn * ad) * cd + cn * (ad * bd) == an * (bd * cd) + (bn * cd + cn * bd) * ad) =
  ML.distributivity_add_left (an * bd) (bn * ad) cd;
  ML.distributivity_add_left (bn * cd) (cn * bd) ad;
  ML.paren_mul_right an bd cd;
  mul_comm_3 bn ad cd;
  ML.swap_mul cn (ad * bd);
  ML.paren_mul_right ad bd cn;
  mul_comm_3 cn ad bd;
  ML.swap_mul (ad * bd) cn;
  mul_comm_3 cn bd ad;
  ML.paren_mul_right bn cd ad;
  assert (an * bd * cd == an * (bd * cd));
  assert (bn * ad * cd == bn * cd * ad);
  assert (cn * (ad * bd) == cn * bd * ad)

let rat_eq_refl (a: rat) : Lemma (rat_eq a a) = ()

let rat_eq_sym (a b: rat) : Lemma (requires rat_eq a b) (ensures rat_eq b a) = ()

let rat_eq_trans (a b c: rat)
  : Lemma (requires rat_eq a b /\ rat_eq b c) (ensures rat_eq a c) =
  let an = a.rat_num in
  let ad = a.rat_den in
  let bn = b.rat_num in
  let bd = b.rat_den in
  let cn = c.rat_num in
  let cd = c.rat_den in
  mul_right_cong (an * bd) (bn * ad) cd;
  mul_comm_3 bn ad cd;
  mul_right_cong (bn * cd) (cn * bd) ad;
  mul_comm_3 cn bd ad;
  mul_comm_3 an bd cd;
  cancel_mul_pos_r (an * cd) (cn * ad) bd

let rat_add_comm (a b: rat) : Lemma (rat_eq (rat_add a b) (rat_add b a)) =
  ML.swap_mul a.rat_den b.rat_den

let rat_add_assoc (a b c: rat)
  : Lemma (rat_eq (rat_add (rat_add a b) c) (rat_add a (rat_add b c))) =
  ML.paren_mul_right a.rat_den b.rat_den c.rat_den;
  rat_add_num_assoc a.rat_num b.rat_num c.rat_num a.rat_den b.rat_den c.rat_den

let rat_add_cong (a1 a2 b1 b2: rat)
  : Lemma (requires rat_eq a1 a2 /\ rat_eq b1 b2) (ensures rat_eq (rat_add a1 b1) (rat_add a2 b2)) =
  let an1 = a1.rat_num in
  let ad1 = a1.rat_den in
  let an2 = a2.rat_num in
  let ad2 = a2.rat_den in
  let bn1 = b1.rat_num in
  let bd1 = b1.rat_den in
  let bn2 = b2.rat_num in
  let bd2 = b2.rat_den in
  ML.distributivity_add_right (an1 * bd1) (bn1 * ad1) (ad2 * bd2);
  ML.distributivity_add_right (an2 * bd2) (bn2 * ad2) (ad1 * bd1);
  // Show (an1 * bd1) * (ad2 * bd2) == (an2 * bd2) * (ad1 * bd1)
  ML.paren_mul_right (an1 * bd1) ad2 bd2;
  mul_comm_3 an1 bd1 ad2;
  mul_right_cong (an1 * ad2) (an2 * ad1) bd1;
  mul_comm_3 an2 ad1 bd1;
  ML.paren_mul_right (an2 * bd1) ad1 bd2;
  mul_comm_3 an2 bd1 ad1;
  ML.paren_mul_right (an2 * ad1) bd1 bd2;
  ML.swap_mul bd1 bd2;
  ML.paren_mul_right (an2 * ad1) bd2 bd1;
  mul_comm_3 an2 ad1 bd2;
  ML.paren_mul_right (an2 * bd2) ad1 bd1;
  // Show (bn1 * ad1) * (ad2 * bd2) == (bn2 * ad2) * (ad1 * bd1)
  ML.paren_mul_right (bn1 * ad1) ad2 bd2;
  ML.swap_mul ad2 bd2;
  ML.paren_mul_right (bn1 * ad1) bd2 ad2;
  mul_comm_3 bn1 ad1 bd2;
  mul_right_cong (bn1 * bd2) (bn2 * bd1) ad1;
  mul_comm_3 bn2 bd1 ad1;
  ML.paren_mul_right (bn2 * ad1) bd1 ad2;
  ML.swap_mul bd1 ad2;
  ML.paren_mul_right (bn2 * ad1) ad2 bd1;
  mul_comm_3 bn2 ad1 ad2;
  ML.paren_mul_right (bn2 * ad2) ad1 bd1;
  ML.swap_mul (ad2 * bd2) (ad1 * bd1);
  ML.distributivity_add_left (an1 * bd1) (bn1 * ad1) (ad2 * bd2);
  ML.distributivity_add_left (an2 * bd2) (bn2 * ad2) (ad1 * bd1)

let rat_add_left_comm (a b c: rat)
  : Lemma (rat_eq (rat_add a (rat_add b c)) (rat_add b (rat_add a c))) =
  rat_add_assoc a b c;
  rat_eq_sym (rat_add (rat_add a b) c) (rat_add a (rat_add b c));
  rat_add_comm a b;
  rat_add_cong (rat_add a b) (rat_add b a) c c;
  rat_add_assoc b a c;
  rat_eq_trans (rat_add a (rat_add b c)) (rat_add (rat_add a b) c) (rat_add (rat_add b a) c);
  rat_eq_trans (rat_add a (rat_add b c)) (rat_add (rat_add b a) c) (rat_add b (rat_add a c))

private let rat_cmp_scale (a b: rat) (k: pos)
  : Lemma (ensures (rat_cmp a b < 0 <==> rat_cmp a b * k < 0) /\
                   (rat_cmp a b = 0 <==> rat_cmp a b * k = 0) /\
                   (rat_cmp a b > 0 <==> rat_cmp a b * k > 0)) =
  let c = rat_cmp a b in
  if c < 0 then ML.lemma_mult_lt_right k c 0
  else if c > 0 then ML.lemma_mult_lt_right k 0 c
  else ()

let rat_cmp_sign_cong (a1 a2 b1 b2: rat)
  : Lemma
      (requires rat_eq a1 a2 /\ rat_eq b1 b2)
      (ensures
        (rat_cmp a1 b1 < 0 <==> rat_cmp a2 b2 < 0) /\
        (rat_cmp a1 b1 = 0 <==> rat_cmp a2 b2 = 0) /\
        (rat_cmp a1 b1 > 0 <==> rat_cmp a2 b2 > 0)) =
  let p1 : pos = a1.rat_den * b1.rat_den in
  let p2 : pos = a2.rat_den * b2.rat_den in
  ML.distributivity_sub_left (a1.rat_num * b1.rat_den) (b1.rat_num * a1.rat_den) p2;
  ML.distributivity_sub_left (a2.rat_num * b2.rat_den) (b2.rat_num * a2.rat_den) p1;
  // First term: a1.n * b1.d * (a2.d * b2.d) == a2.n * b2.d * (a1.d * b1.d)
  ML.paren_mul_right (a1.rat_num * b1.rat_den) a2.rat_den b2.rat_den;
  mul_comm_3 a1.rat_num b1.rat_den a2.rat_den;
  mul_right_cong (a1.rat_num * a2.rat_den) (a2.rat_num * a1.rat_den) b1.rat_den;
  mul_comm_3 a2.rat_num a1.rat_den b1.rat_den;
  ML.paren_mul_right (a2.rat_num * b1.rat_den) a1.rat_den b2.rat_den;
  mul_comm_3 a2.rat_num b1.rat_den a1.rat_den;
  ML.paren_mul_right (a2.rat_num * a1.rat_den) b1.rat_den b2.rat_den;
  ML.swap_mul b1.rat_den b2.rat_den;
  ML.paren_mul_right (a2.rat_num * a1.rat_den) b2.rat_den b1.rat_den;
  mul_comm_3 a2.rat_num a1.rat_den b2.rat_den;
  ML.paren_mul_right (a2.rat_num * b2.rat_den) a1.rat_den b1.rat_den;
  // Second term: b1.n * a1.d * (a2.d * b2.d) == b2.n * a2.d * (a1.d * b1.d)
  ML.paren_mul_right (b1.rat_num * a1.rat_den) a2.rat_den b2.rat_den;
  ML.swap_mul a2.rat_den b2.rat_den;
  ML.paren_mul_right (b1.rat_num * a1.rat_den) b2.rat_den a2.rat_den;
  mul_comm_3 b1.rat_num a1.rat_den b2.rat_den;
  mul_right_cong (b1.rat_num * b2.rat_den) (b2.rat_num * b1.rat_den) a1.rat_den;
  mul_comm_3 b2.rat_num b1.rat_den a1.rat_den;
  ML.paren_mul_right (b2.rat_num * a1.rat_den) b1.rat_den a2.rat_den;
  ML.swap_mul b1.rat_den a2.rat_den;
  ML.paren_mul_right (b2.rat_num * a1.rat_den) a2.rat_den b1.rat_den;
  mul_comm_3 b2.rat_num a1.rat_den a2.rat_den;
  ML.paren_mul_right (b2.rat_num * a2.rat_den) a1.rat_den b1.rat_den;
  assert (rat_cmp a1 b1 * p2 == rat_cmp a2 b2 * p1);
  rat_cmp_scale a1 b1 p2;
  rat_cmp_scale a2 b2 p1

private let rat_cmp_trans (a b c: rat)
  : Lemma (ensures
      (rat_cmp a b <= 0 /\ rat_cmp b c <= 0 ==> rat_cmp a c <= 0) /\
      (rat_cmp a b < 0 /\ rat_cmp b c <= 0 ==> rat_cmp a c < 0) /\
      (rat_cmp a b <= 0 /\ rat_cmp b c < 0 ==> rat_cmp a c < 0)) =
  let an = a.rat_num in
  let ad = a.rat_den in
  let bn = b.rat_num in
  let bd = b.rat_den in
  let cn = c.rat_num in
  let cd = c.rat_den in
  ML.distributivity_sub_left (an * bd) (bn * ad) cd;
  ML.distributivity_sub_left (bn * cd) (cn * bd) ad;
  ML.distributivity_sub_left (an * cd) (cn * ad) bd;
  mul_comm_3 an bd cd;
  mul_comm_3 bn ad cd;
  mul_comm_3 cn bd ad;
  assert (rat_cmp a c * bd == rat_cmp a b * cd + rat_cmp b c * ad);
  if rat_cmp a b <= 0 then ML.lemma_mult_le_right cd (rat_cmp a b) 0;
  if rat_cmp b c <= 0 then ML.lemma_mult_le_right ad (rat_cmp b c) 0;
  if rat_cmp a b < 0 then ML.lemma_mult_lt_right cd (rat_cmp a b) 0;
  if rat_cmp b c < 0 then ML.lemma_mult_lt_right ad (rat_cmp b c) 0;
  if rat_cmp a c > 0 then ML.lemma_mult_lt_right bd 0 (rat_cmp a c);
  if rat_cmp a c = 0 then ()

#pop-options

// ─── Strict total order on strings, scopes, keys, candidates ─────────

/// Explicit host-supplied ordinal string comparator laws.
[@@ noextract_to "FSharp"]
let is_str_total_order (cmp_str: string -> string -> int) : prop =
  (forall (a: string). cmp_str a a = 0) /\
  (forall (a b: string). cmp_str a b = 0 ==> a == b) /\
  (forall (a b: string). (cmp_str a b < 0 <==> cmp_str b a > 0)) /\
  (forall (a b c: string). cmp_str a b < 0 /\ cmp_str b c < 0 ==> cmp_str a c < 0) /\
  (forall (a b: string). cmp_str a b < 0 \/ cmp_str a b = 0 \/ cmp_str a b > 0)

let cmp_scope_total (cmp_str: string -> string -> int)
  : Lemma
      (requires is_str_total_order cmp_str)
      (ensures
        (forall (a: vector_scope). cmp_scope cmp_str a a = 0) /\
        (forall (a b: vector_scope). cmp_scope cmp_str a b = 0 ==> scope_eq a b) /\
        (forall (a b: vector_scope). (cmp_scope cmp_str a b < 0 <==> cmp_scope cmp_str b a > 0)) /\
        (forall (a b c: vector_scope). cmp_scope cmp_str a b < 0 /\ cmp_scope cmp_str b c < 0 ==> cmp_scope cmp_str a c < 0) /\
        (forall (a b: vector_scope). cmp_scope cmp_str a b < 0 \/ cmp_scope cmp_str a b = 0 \/ cmp_scope cmp_str a b > 0)) = ()

let cmp_key_total (cmp_str: string -> string -> int)
  : Lemma
      (requires is_str_total_order cmp_str)
      (ensures
        (forall (a: chunk_key). cmp_key cmp_str a a = 0) /\
        (forall (a b: chunk_key). cmp_key cmp_str a b = 0 ==> a == b) /\
        (forall (a b: chunk_key). (cmp_key cmp_str a b < 0 <==> cmp_key cmp_str b a > 0)) /\
        (forall (a b c: chunk_key). cmp_key cmp_str a b < 0 /\ cmp_key cmp_str b c < 0 ==> cmp_key cmp_str a c < 0) /\
        (forall (a b: chunk_key). cmp_key cmp_str a b < 0 \/ cmp_key cmp_str a b = 0 \/ cmp_key cmp_str a b > 0)) =
  cmp_scope_total cmp_str

let cand_before_irrefl (cmp_str: string -> string -> int) (#p: Type0) (a: candidate p)
  : Lemma (requires is_str_total_order cmp_str) (ensures not (cand_before cmp_str a a)) =
  cmp_key_total cmp_str

let cand_before_asym (cmp_str: string -> string -> int) (#p: Type0) (a b: candidate p)
  : Lemma
      (requires is_str_total_order cmp_str /\ cand_before cmp_str a b)
      (ensures not (cand_before cmp_str b a)) =
  cmp_key_total cmp_str

let cand_before_trans (cmp_str: string -> string -> int) (#p: Type0) (a b c: candidate p)
  : Lemma
      (requires is_str_total_order cmp_str /\ cand_before cmp_str a b /\ cand_before cmp_str b c)
      (ensures cand_before cmp_str a c) =
  cmp_key_total cmp_str;
  rat_cmp_trans c.cand_score b.cand_score a.cand_score

let cand_before_trichotomy (cmp_str: string -> string -> int) (#p: Type0) (a b: candidate p)
  : Lemma
      (requires is_str_total_order cmp_str /\ not (key_eq (key_of a) (key_of b)))
      (ensures cand_before cmp_str a b \/ cand_before cmp_str b a) =
  cmp_key_total cmp_str

// ─── Permutation and key predicates ──────────────────────────────────

/// Standard inductive permutation relation over any `Type0`.
noeq type perm (#a: Type0) : list a -> list a -> Type0 =
  | PermNil  : perm #a [] []
  | PermSkip : x: a -> #xs: list a -> #ys: list a -> perm #a xs ys -> perm #a (x :: xs) (x :: ys)
  | PermSwap : x: a -> y: a -> xs: list a -> perm #a (x :: y :: xs) (y :: x :: xs)
  | PermTrans : #xs: list a -> #ys: list a -> #zs: list a -> perm #a xs ys -> perm #a ys zs -> perm #a xs zs

[@@ noextract_to "FSharp"]
let rec key_in_cands (#p: Type0) (k: chunk_key) (cs: list (candidate p)) : Tot bool (decreases cs) =
  match cs with
  | [] -> false
  | c :: rest -> key_eq (key_of c) k || key_in_cands k rest

[@@ noextract_to "FSharp"]
let rec no_dup_keys (#p: Type0) (cs: list (candidate p)) : Tot bool (decreases cs) =
  match cs with
  | [] -> true
  | c :: rest -> not (key_in_cands (key_of c) rest) && no_dup_keys rest

[@@ noextract_to "FSharp"]
let cand_equiv (#p: Type0) (a: candidate p) (b: candidate p) : prop =
  a.cand_scope == b.cand_scope /\
  a.cand_chunk_id == b.cand_chunk_id /\
  a.cand_payload == b.cand_payload /\
  rat_eq a.cand_score b.cand_score

[@@ noextract_to "FSharp"]
let rec all_equiv_cand (#p: Type0) (xs: list (candidate p)) (ys: list (candidate p))
  : Tot prop (decreases xs) =
  match xs, ys with
  | [], [] -> True
  | x :: xr, y :: yr -> cand_equiv x y /\ all_equiv_cand xr yr
  | _, _ -> False

[@@ noextract_to "FSharp"]
let rec mem_cand_equiv (#p: Type0) (x: candidate p) (xs: list (candidate p)) : Tot prop (decreases xs) =
  match xs with
  | [] -> False
  | y :: rest -> cand_equiv x y \/ mem_cand_equiv x rest

/// Independent specification of strict RRF ordering.
[@@ noextract_to "FSharp"]
let rec all_cand_before (cmp_str: string -> string -> int) (#p: Type0) (x: candidate p) (xs: list (candidate p))
  : Tot prop (decreases xs) =
  match xs with
  | [] -> True
  | y :: rest -> cand_before cmp_str x y /\ all_cand_before cmp_str x rest

[@@ noextract_to "FSharp"]
let rec is_sorted_rrf (cmp_str: string -> string -> int) (#p: Type0) (xs: list (candidate p))
  : Tot prop (decreases xs) =
  match xs with
  | [] -> True
  | x :: rest -> all_cand_before cmp_str x rest /\ is_sorted_rrf cmp_str rest

let cand_equiv_preserves_before (cmp_str: string -> string -> int) (#p: Type0) (a1 a2 b1 b2: candidate p)
  : Lemma
      (requires cand_equiv a1 a2 /\ cand_equiv b1 b2)
      (ensures cand_before cmp_str a1 b1 == cand_before cmp_str a2 b2) =
  rat_cmp_sign_cong b1.cand_score b2.cand_score a1.cand_score a2.cand_score

// ─── Theorem 1a: `rrf_sort_permutation_invariant` ────────────────────

let rec key_in_insert_cand (cmp_str: string -> string -> int) (#p: Type0) (k: chunk_key) (x: candidate p) (xs: list (candidate p))
  : Lemma (ensures key_in_cands k (insert_cand cmp_str x xs) == (key_eq (key_of x) k || key_in_cands k xs))
          (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> key_in_insert_cand cmp_str k x rest

let rec key_in_sort_cand (cmp_str: string -> string -> int) (#p: Type0) (k: chunk_key) (xs: list (candidate p))
  : Lemma (ensures key_in_cands k (sort_candidates cmp_str xs) == key_in_cands k xs)
          (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    key_in_insert_cand cmp_str k x (sort_candidates cmp_str rest);
    key_in_sort_cand cmp_str k rest

let rec key_in_perm (#p: Type0) (k: chunk_key) (#xs #ys: list (candidate p)) (hp: perm xs ys)
  : Lemma (ensures key_in_cands k xs == key_in_cands k ys) (decreases hp) =
  match hp with
  | PermNil -> ()
  | PermSkip _ h -> key_in_perm k h
  | PermSwap _ _ _ -> ()
  | PermTrans h1 h2 -> key_in_perm k h1; key_in_perm k h2

let rec no_dup_perm (#p: Type0) (#xs #ys: list (candidate p)) (hp: perm xs ys)
  : Lemma (requires no_dup_keys xs) (ensures no_dup_keys ys) (decreases hp) =
  match hp with
  | PermNil -> ()
  | PermSkip x h -> key_in_perm (key_of x) h; no_dup_perm h
  | PermSwap _ _ _ -> ()
  | PermTrans h1 h2 -> no_dup_perm h1; no_dup_perm h2

let rec insert_cand_comm (cmp_str: string -> string -> int) (#p: Type0) (x y: candidate p) (xs: list (candidate p))
  : Lemma
      (requires is_str_total_order cmp_str /\ not (key_eq (key_of x) (key_of y)))
      (ensures insert_cand cmp_str x (insert_cand cmp_str y xs) == insert_cand cmp_str y (insert_cand cmp_str x xs))
      (decreases xs) =
  cand_before_trichotomy cmp_str x y;
  if cand_before cmp_str x y then cand_before_asym cmp_str x y else cand_before_asym cmp_str y x;
  match xs with
  | [] -> ()
  | z :: rest ->
    if cand_before cmp_str z x && cand_before cmp_str z y then
      insert_cand_comm cmp_str x y rest
    else if cand_before cmp_str z x && not (cand_before cmp_str z y) then (
      if cand_before cmp_str x y then cand_before_trans cmp_str z x y else ()
    )
    else if not (cand_before cmp_str z x) && cand_before cmp_str z y then (
      if cand_before cmp_str y x then cand_before_trans cmp_str z y x else ()
    )
    else ()

/// **`rrf_sort_permutation_invariant`.** Permuting distinct-key RRF entries
/// (hash-table or database row enumeration order) leaves `sort_rrf`
/// structurally identical (`==`).
let rec rrf_sort_permutation_invariant
  (cmp_str: string -> string -> int)
  (#p: Type0)
  (#xs #ys: list (candidate p))
  (hp: perm xs ys)
  : Lemma
      (requires is_str_total_order cmp_str /\ no_dup_keys xs)
      (ensures sort_rrf cmp_str xs == sort_rrf cmp_str ys)
      (decreases hp) =
  match hp with
  | PermNil -> ()
  | PermSkip x h -> rrf_sort_permutation_invariant cmp_str h
  | PermSwap x y rest -> insert_cand_comm cmp_str x y (sort_candidates cmp_str rest)
  | PermTrans h1 h2 ->
    rrf_sort_permutation_invariant cmp_str h1;
    no_dup_perm h1;
    rrf_sort_permutation_invariant cmp_str h2

// ─── Theorem 1b: Independent RRF specification & `rrf_total_order_invariant` ──

/// Independent specification: exact sum of `1 / (rrf_k + rank)` over all hits for `k`.
[@@ noextract_to "FSharp"]
let rec sum_rrf_for_key (#p: Type0) (rrf_k: pos) (k: chunk_key) (hits: list (ranked_hit p))
  : Tot rat (decreases hits) =
  match hits with
  | [] -> rat_zero
  | h :: rest ->
    let tail_sum = sum_rrf_for_key rrf_k k rest in
    if key_eq (key_of h.hit_cand) k
    then rat_add (rat_inv_pos (rrf_k + h.hit_rank)) tail_sum
    else tail_sum

/// Independent specification: preferred hit for `k` under `(score desc, leg asc, rank asc)`.
[@@ noextract_to "FSharp"]
let rec best_hit_for_key (#p: Type0) (k: chunk_key) (hits: list (ranked_hit p))
  : Tot (opt (ranked_hit p)) (decreases hits) =
  match hits with
  | [] -> ONone
  | h :: rest ->
    let tail_best = best_hit_for_key k rest in
    if key_eq (key_of h.hit_cand) k then
      match tail_best with
      | ONone -> OSome h
      | OSome b -> if hit_preferred h b then OSome h else OSome b
    else tail_best

[@@ noextract_to "FSharp"]
let hit_pos_eq (#p: Type0) (a: ranked_hit p) (b: ranked_hit p) : bool =
  a.hit_leg_order = b.hit_leg_order && a.hit_rank = b.hit_rank

[@@ noextract_to "FSharp"]
let rec pos_in_hits (#p: Type0) (h: ranked_hit p) (hits: list (ranked_hit p)) : Tot bool (decreases hits) =
  match hits with
  | [] -> false
  | x :: rest -> hit_pos_eq x h || pos_in_hits h rest

[@@ noextract_to "FSharp"]
let rec distinct_hit_positions (#p: Type0) (hits: list (ranked_hit p)) : Tot bool (decreases hits) =
  match hits with
  | [] -> true
  | h :: rest -> not (pos_in_hits h rest) && distinct_hit_positions rest

let hit_preferred_antisym (#p: Type0) (a b: ranked_hit p)
  : Lemma
      (requires not (hit_pos_eq a b))
      (ensures hit_preferred a b = not (hit_preferred b a)) =
  let sc = rat_cmp a.hit_cand.cand_score b.hit_cand.cand_score in
  let sr = rat_cmp b.hit_cand.cand_score a.hit_cand.cand_score in
  assert (sr == -sc)

let hit_preferred_trans (#p: Type0) (a b c: ranked_hit p)
  : Lemma
      (requires hit_preferred a b /\ hit_preferred b c)
      (ensures hit_preferred a c) =
  rat_cmp_trans c.hit_cand.cand_score b.hit_cand.cand_score a.hit_cand.cand_score

let rec pos_in_hits_perm (#p: Type0) (x: ranked_hit p) (#h1 #h2: list (ranked_hit p)) (hp: perm h1 h2)
  : Lemma (ensures pos_in_hits x h1 == pos_in_hits x h2) (decreases hp) =
  match hp with
  | PermNil -> ()
  | PermSkip _ h -> pos_in_hits_perm x h
  | PermSwap _ _ _ -> ()
  | PermTrans hp1 hp2 -> pos_in_hits_perm x hp1; pos_in_hits_perm x hp2

let rec distinct_pos_perm (#p: Type0) (#h1 #h2: list (ranked_hit p)) (hp: perm h1 h2)
  : Lemma (requires distinct_hit_positions h1) (ensures distinct_hit_positions h2) (decreases hp) =
  match hp with
  | PermNil -> ()
  | PermSkip x h -> pos_in_hits_perm x h; distinct_pos_perm h
  | PermSwap _ _ _ -> ()
  | PermTrans hp1 hp2 -> distinct_pos_perm hp1; distinct_pos_perm hp2

let rec best_hit_in_hits (#p: Type0) (k: chunk_key) (hits: list (ranked_hit p))
  : Lemma
      (ensures
        (match best_hit_for_key k hits with
         | ONone -> True
         | OSome b -> pos_in_hits b hits))
      (decreases hits) =
  match hits with
  | [] -> ()
  | _ :: rest -> best_hit_in_hits k rest

#push-options "--fuel 1 --ifuel 1"

private let sum_rrf_cons (#p: Type0) (rrf_k: pos) (k: chunk_key) (x: ranked_hit p) (xs: list (ranked_hit p))
  : Lemma (sum_rrf_for_key rrf_k k (x :: xs) ==
           (if key_eq (key_of x.hit_cand) k
            then rat_add (rat_inv_pos (rrf_k + x.hit_rank)) (sum_rrf_for_key rrf_k k xs)
            else sum_rrf_for_key rrf_k k xs)) = ()

private let sum_rrf_skip (#p: Type0) (rrf_k: pos) (k: chunk_key) (x: ranked_hit p) (xs ys: list (ranked_hit p))
  : Lemma
      (requires rat_eq (sum_rrf_for_key rrf_k k xs) (sum_rrf_for_key rrf_k k ys))
      (ensures rat_eq (sum_rrf_for_key rrf_k k (x :: xs)) (sum_rrf_for_key rrf_k k (x :: ys))) =
  sum_rrf_cons rrf_k k x xs;
  sum_rrf_cons rrf_k k x ys;
  if key_eq (key_of x.hit_cand) k then
    let c = rat_inv_pos (rrf_k + x.hit_rank) in
    rat_add_cong c c (sum_rrf_for_key rrf_k k xs) (sum_rrf_for_key rrf_k k ys)
  else ()

private let sum_rrf_swap (#p: Type0) (rrf_k: pos) (k: chunk_key) (x y: ranked_hit p) (rest: list (ranked_hit p))
  : Lemma (rat_eq (sum_rrf_for_key rrf_k k (x :: y :: rest)) (sum_rrf_for_key rrf_k k (y :: x :: rest))) =
  let tail_s = sum_rrf_for_key rrf_k k rest in
  let cx = rat_inv_pos (rrf_k + x.hit_rank) in
  let cy = rat_inv_pos (rrf_k + y.hit_rank) in
  sum_rrf_cons rrf_k k y rest;
  sum_rrf_cons rrf_k k x (y :: rest);
  sum_rrf_cons rrf_k k x rest;
  sum_rrf_cons rrf_k k y (x :: rest);
  if key_eq (key_of x.hit_cand) k && key_eq (key_of y.hit_cand) k then
    rat_add_left_comm cx cy tail_s
  else ()

#pop-options

#push-options "--fuel 0 --ifuel 1"

let rec sum_rrf_perm (#p: Type0) (rrf_k: pos) (k: chunk_key) (#h1 #h2: list (ranked_hit p)) (hp: perm h1 h2)
  : Lemma (ensures rat_eq (sum_rrf_for_key rrf_k k h1) (sum_rrf_for_key rrf_k k h2)) (decreases hp) =
  match hp with
  | PermNil -> ()
  | PermSkip x h ->
    sum_rrf_perm rrf_k k h;
    (match h1, h2 with
     | _ :: xs, _ :: ys -> sum_rrf_skip rrf_k k x xs ys
     | _, _ -> ())
  | PermSwap x y rest -> sum_rrf_swap rrf_k k x y rest
  | PermTrans #_ #ym #_ hp1 hp2 ->
    let s1 = sum_rrf_for_key rrf_k k h1 in
    let s2 = sum_rrf_for_key rrf_k k ym in
    let s3 = sum_rrf_for_key rrf_k k h2 in
    sum_rrf_perm rrf_k k hp1;
    sum_rrf_perm rrf_k k hp2;
    rat_eq_trans s1 s2 s3

#pop-options

let rec pos_in_hits_neq (#p: Type0) (x b: ranked_hit p) (hits: list (ranked_hit p))
  : Lemma
      (requires pos_in_hits b hits /\ not (pos_in_hits x hits))
      (ensures not (hit_pos_eq x b))
      (decreases hits) =
  match hits with
  | [] -> ()
  | z :: rest -> if hit_pos_eq z b then () else pos_in_hits_neq x b rest

let rec best_hit_perm (#p: Type0) (k: chunk_key) (#h1 #h2: list (ranked_hit p)) (hp: perm h1 h2)
  : Lemma
      (requires distinct_hit_positions h1)
      (ensures best_hit_for_key k h1 == best_hit_for_key k h2)
      (decreases hp) =
  match hp with
  | PermNil -> ()
  | PermSkip _ h -> best_hit_perm k h
  | PermSwap x y rest ->
    best_hit_in_hits k rest;
    if key_eq (key_of x.hit_cand) k && key_eq (key_of y.hit_cand) k then (
      hit_preferred_antisym x y;
      match best_hit_for_key k rest with
      | ONone -> ()
      | OSome b ->
        pos_in_hits_neq x b rest;
        pos_in_hits_neq y b rest;
        hit_preferred_antisym x b;
        hit_preferred_antisym y b;
        if hit_preferred x y then (
          if hit_preferred y b then hit_preferred_trans x y b else ()
        ) else (
          if hit_preferred x b then hit_preferred_trans y x b else ()
        )
    ) else ()
  | PermTrans hp1 hp2 ->
    best_hit_perm k hp1;
    distinct_pos_perm hp1;
    best_hit_perm k hp2

[@@ noextract_to "FSharp"]
let rec acc_lookup (#p: Type0) (k: chunk_key) (acc: list (rrf_acc p)) : Tot (opt (rrf_acc p)) (decreases acc) =
  match acc with
  | [] -> ONone
  | e :: rest -> if key_eq e.acc_key k then OSome e else acc_lookup k rest

[@@ noextract_to "FSharp"]
let rec acc_no_dup (#p: Type0) (acc: list (rrf_acc p)) : Tot bool (decreases acc) =
  match acc with
  | [] -> true
  | e :: rest ->
    (match acc_lookup e.acc_key rest with
     | ONone -> acc_no_dup rest
     | OSome _ -> false)

let rec acc_lookup_accumulate_hit (#p: Type0) (rrf_k: pos) (h: ranked_hit p) (acc: list (rrf_acc p)) (k: chunk_key)
  : Lemma
      (ensures
        (match acc_lookup k (accumulate_hit rrf_k h acc), acc_lookup k acc with
         | OSome e2, OSome e1 ->
           if key_eq (key_of h.hit_cand) k then
             key_eq e2.acc_key k /\
             rat_eq e2.acc_score (rat_add e1.acc_score (rat_inv_pos (rrf_k + h.hit_rank))) /\
             e2.acc_best == (if hit_preferred h e1.acc_best then h else e1.acc_best)
           else e2 == e1
         | OSome e2, ONone ->
           key_eq (key_of h.hit_cand) k /\
           key_eq e2.acc_key k /\
           rat_eq e2.acc_score (rat_inv_pos (rrf_k + h.hit_rank)) /\
           e2.acc_best == h
         | ONone, ONone -> not (key_eq (key_of h.hit_cand) k)
         | ONone, OSome _ -> False))
      (decreases acc) =
  match acc with
  | [] -> ()
  | e :: rest ->
    if key_eq e.acc_key (key_of h.hit_cand) then ()
    else acc_lookup_accumulate_hit rrf_k h rest k

[@@ noextract_to "FSharp"]
let acc_spec_at (#p: Type0) (rrf_k: pos) (hits: list (ranked_hit p)) (acc: list (rrf_acc p)) (k: chunk_key) : prop =
  match acc_lookup k acc, best_hit_for_key k hits with
  | ONone, ONone -> True
  | OSome e, OSome b ->
    e.acc_key == k /\
    rat_eq e.acc_score (sum_rrf_for_key rrf_k k hits) /\
    e.acc_best == b
  | _, _ -> False

[@@ noextract_to "FSharp"]
let acc_spec (#p: Type0) (rrf_k: pos) (hits: list (ranked_hit p)) (acc: list (rrf_acc p)) : prop =
  forall (k: chunk_key). acc_spec_at rrf_k hits acc k

let rec acc_no_dup_hit (#p: Type0) (rrf_k: pos) (h: ranked_hit p) (acc: list (rrf_acc p))
  : Lemma (requires acc_no_dup acc) (ensures acc_no_dup (accumulate_hit rrf_k h acc)) (decreases acc) =
  match acc with
  | [] -> ()
  | e :: rest ->
    if key_eq e.acc_key (key_of h.hit_cand) then ()
    else (
      acc_lookup_accumulate_hit rrf_k h rest e.acc_key;
      acc_no_dup_hit rrf_k h rest
    )

private let key_eq_sound (a b: chunk_key) : Lemma (requires key_eq a b) (ensures a == b) = ()

private let rat_add_zero_r (a: rat) : Lemma (rat_eq a (rat_add a rat_zero)) = ()

private let rec sum_zero_when_no_hit (#p: Type0) (rrf_k: pos) (k: chunk_key) (hits: list (ranked_hit p))
  : Lemma (requires ONone? (best_hit_for_key k hits))
          (ensures sum_rrf_for_key rrf_k k hits == rat_zero)
          (decreases hits) =
  match hits with
  | [] -> ()
  | _ :: rest -> sum_zero_when_no_hit rrf_k k rest

#push-options "--fuel 1 --ifuel 1 --z3rlimit 15"

private let acc_step_at_key_aux (#p: Type0) (rrf_k: pos) (h: ranked_hit p) (seen: list (ranked_hit p)) (acc: list (rrf_acc p)) (k: chunk_key)
  : Lemma
      (requires acc_spec_at rrf_k seen acc k)
      (ensures acc_spec_at rrf_k (h :: seen) (accumulate_hit rrf_k h acc) k) =
  acc_lookup_accumulate_hit rrf_k h acc k;
  let contrib = rat_inv_pos (rrf_k + h.hit_rank) in
  if key_eq (key_of h.hit_cand) k then (
    match acc_lookup k acc, best_hit_for_key k seen with
    | ONone, ONone ->
      (match acc_lookup k (accumulate_hit rrf_k h acc) with
       | OSome e2 ->
         key_eq_sound e2.acc_key k;
         sum_zero_when_no_hit rrf_k k seen;
         rat_add_zero_r contrib;
         rat_eq_trans e2.acc_score contrib (rat_add contrib rat_zero)
       | ONone -> ())
    | OSome e1, OSome _ ->
      (match acc_lookup k (accumulate_hit rrf_k h acc) with
       | OSome e2 ->
         key_eq_sound e2.acc_key k;
         let s0 = sum_rrf_for_key rrf_k k seen in
         rat_add_comm e1.acc_score contrib;
         rat_add_cong contrib contrib e1.acc_score s0;
         rat_eq_trans (rat_add e1.acc_score contrib) (rat_add contrib e1.acc_score) (rat_add contrib s0);
         rat_eq_trans e2.acc_score (rat_add e1.acc_score contrib) (rat_add contrib s0)
       | ONone -> ())
    | _, _ -> ()
  ) else ()

let acc_step_preserves_spec (#p: Type0) (rrf_k: pos) (h: ranked_hit p) (seen: list (ranked_hit p)) (acc: list (rrf_acc p))
  : Lemma
      (requires acc_spec rrf_k seen acc)
      (ensures acc_spec rrf_k (h :: seen) (accumulate_hit rrf_k h acc)) =
  introduce forall (k: chunk_key). acc_spec_at rrf_k (h :: seen) (accumulate_hit rrf_k h acc) k
  with acc_step_at_key_aux rrf_k h seen acc k

#pop-options

let rec perm_refl (#a: Type0) (xs: list a) : Tot (perm #a xs xs) (decreases xs) =
  match xs with
  | [] -> PermNil
  | x :: r -> PermSkip x (perm_refl r)

let rec app_move_perm (#a: Type0) (x: a) (b: list a) (a_list: list a)
  : Tot (perm (append (x :: a_list) b) (append a_list (x :: b))) (decreases a_list) =
  match a_list with
  | [] -> perm_refl (x :: b)
  | y :: r -> PermTrans (PermSwap x y (append r b)) (PermSkip y (app_move_perm x b r))

let rec perm_sym (#a: Type0) (#xs #ys: list a) (hp: perm xs ys) : Tot (perm ys xs) (decreases hp) =
  match hp with
  | PermNil -> PermNil
  | PermSkip x h' -> PermSkip x (perm_sym h')
  | PermSwap x y r -> PermSwap y x r
  | PermTrans h1 h2 -> PermTrans (perm_sym h2) (perm_sym h1)

#push-options "--fuel 1 --ifuel 1 --z3rlimit 15"

private let acc_spec_perm_at (#p: Type0) (rrf_k: pos) (#h1 #h2: list (ranked_hit p)) (hp: perm h1 h2) (acc: list (rrf_acc p)) (k: chunk_key)
  : Lemma
      (requires distinct_hit_positions h1 /\ acc_spec_at rrf_k h1 acc k)
      (ensures acc_spec_at rrf_k h2 acc k) =
  best_hit_perm k hp;
  sum_rrf_perm rrf_k k hp;
  match acc_lookup k acc, best_hit_for_key k h1 with
  | ONone, ONone -> ()
  | OSome e, OSome _ ->
    rat_eq_trans e.acc_score (sum_rrf_for_key rrf_k k h1) (sum_rrf_for_key rrf_k k h2)
  | _, _ -> ()

let rec acc_hits_spec (#p: Type0) (rrf_k: pos) (hits: list (ranked_hit p)) (seen: list (ranked_hit p)) (acc: list (rrf_acc p))
  : Lemma
      (requires
        acc_spec rrf_k seen acc /\
        acc_no_dup acc /\
        distinct_hit_positions (append hits seen))
      (ensures
        acc_spec rrf_k (append hits seen) (accumulate_hits rrf_k hits acc) /\
        acc_no_dup (accumulate_hits rrf_k hits acc))
      (decreases hits) =
  match hits with
  | [] -> ()
  | h :: rest ->
    let hp_fwd = app_move_perm h seen rest in
    distinct_pos_perm hp_fwd;
    acc_step_preserves_spec rrf_k h seen acc;
    acc_no_dup_hit rrf_k h acc;
    acc_hits_spec rrf_k rest (h :: seen) (accumulate_hit rrf_k h acc);
    let hp_rev = perm_sym hp_fwd in
    let acc' = accumulate_hits rrf_k rest (accumulate_hit rrf_k h acc) in
    introduce forall (k: chunk_key). acc_spec_at rrf_k (append (h :: rest) seen) acc' k
    with acc_spec_perm_at rrf_k hp_rev acc' k

#pop-options

let rec insert_cand_sorted (cmp_str: string -> string -> int) (#p: Type0) (x: candidate p) (xs: list (candidate p))
  : Lemma
      (requires is_str_total_order cmp_str /\ is_sorted_rrf cmp_str xs /\ not (key_in_cands (key_of x) xs))
      (ensures is_sorted_rrf cmp_str (insert_cand cmp_str x xs))
      (decreases xs) =
  let rec all_before_insert (a b: candidate p) (ys: list (candidate p))
    : Lemma
        (requires is_str_total_order cmp_str /\ cand_before cmp_str a b /\ all_cand_before cmp_str a ys)
        (ensures all_cand_before cmp_str a (insert_cand cmp_str b ys))
        (decreases ys) =
    match ys with
    | [] -> ()
    | _ :: r -> all_before_insert a b r
  in
  let rec all_before_of_head (a b: candidate p) (ys: list (candidate p))
    : Lemma
        (requires is_str_total_order cmp_str /\ cand_before cmp_str a b /\ all_cand_before cmp_str b ys)
        (ensures all_cand_before cmp_str a ys)
        (decreases ys) =
    match ys with
    | [] -> ()
    | c :: r -> cand_before_trans cmp_str a b c; all_before_of_head a b r
  in
  match xs with
  | [] -> ()
  | y :: rest ->
    if cand_before cmp_str y x then (
      insert_cand_sorted cmp_str x rest;
      all_before_insert y x rest
    ) else (
      cand_before_trichotomy cmp_str x y;
      all_before_of_head x y rest
    )

let rec sort_candidates_is_sorted (cmp_str: string -> string -> int) (#p: Type0) (xs: list (candidate p))
  : Lemma
      (requires is_str_total_order cmp_str /\ no_dup_keys xs)
      (ensures is_sorted_rrf cmp_str (sort_candidates cmp_str xs))
      (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    sort_candidates_is_sorted cmp_str rest;
    key_in_sort_cand cmp_str (key_of x) rest;
    insert_cand_sorted cmp_str x (sort_candidates cmp_str rest)

let rec mem_cand_equiv_insert (cmp_str: string -> string -> int) (#p: Type0) (z x: candidate p) (xs: list (candidate p))
  : Lemma
      (ensures mem_cand_equiv z (insert_cand cmp_str x xs) <==> (cand_equiv z x \/ mem_cand_equiv z xs))
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> mem_cand_equiv_insert cmp_str z x rest

let rec mem_cand_equiv_sort (cmp_str: string -> string -> int) (#p: Type0) (z: candidate p) (xs: list (candidate p))
  : Lemma (ensures mem_cand_equiv z (sort_candidates cmp_str xs) <==> mem_cand_equiv z xs) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    mem_cand_equiv_insert cmp_str z x (sort_candidates cmp_str rest);
    mem_cand_equiv_sort cmp_str z rest

let rec key_of_mem_equiv (#p: Type0) (z: candidate p) (xs: list (candidate p))
  : Lemma (requires mem_cand_equiv z xs) (ensures key_in_cands (key_of z) xs) (decreases xs) =
  match xs with
  | [] -> ()
  | y :: rest -> if key_eq (key_of y) (key_of z) then () else key_of_mem_equiv z rest

let rec all_before_of_mem (cmp_str: string -> string -> int) (#p: Type0) (x z: candidate p) (xs: list (candidate p))
  : Lemma
      (requires all_cand_before cmp_str x xs /\ mem_cand_equiv z xs)
      (ensures cand_before cmp_str x z)
      (decreases xs) =
  match xs with
  | [] -> ()
  | y :: rest ->
    introduce cand_equiv z y ==> cand_before cmp_str x z
    with cand_equiv_preserves_before cmp_str x x z y;
    introduce not (cand_equiv z y) ==> cand_before cmp_str x z
    with all_before_of_mem cmp_str x z rest

let rec sorted_unique (cmp_str: string -> string -> int) (#p: Type0) (xs ys: list (candidate p))
  : Lemma
      (requires
        is_str_total_order cmp_str /\
        is_sorted_rrf cmp_str xs /\
        is_sorted_rrf cmp_str ys /\
        (forall (z: candidate p). mem_cand_equiv z xs <==> mem_cand_equiv z ys))
      (ensures all_equiv_cand xs ys)
      (decreases xs) =
  match xs, ys with
  | [], [] -> ()
  | [], y :: _ ->
    assert (cand_equiv y y);
    assert (mem_cand_equiv y ys);
    assert (mem_cand_equiv y [])
  | x :: _, [] ->
    assert (cand_equiv x x);
    assert (mem_cand_equiv x xs);
    assert (mem_cand_equiv x [])
  | x :: xr, y :: yr ->
    assert (cand_equiv x x);
    assert (cand_equiv y y);
    assert (mem_cand_equiv x (y :: yr));
    assert (mem_cand_equiv y (x :: xr));
    let head_eq : squash (cand_equiv x y) =
      introduce not (cand_equiv x y) ==> False
      with (
        all_before_of_mem cmp_str y x yr;
        all_before_of_mem cmp_str x y xr;
        cand_before_asym cmp_str x y
      )
    in
    head_eq;
    introduce forall (z: candidate p). (mem_cand_equiv z xr <==> mem_cand_equiv z yr)
    with (
      introduce mem_cand_equiv z xr ==> mem_cand_equiv z yr
      with (
        all_before_of_mem cmp_str x z xr;
        introduce cand_equiv z y ==> False
        with (cand_equiv_preserves_before cmp_str x x z y; cand_before_irrefl cmp_str x)
      );
      introduce mem_cand_equiv z yr ==> mem_cand_equiv z xr
      with (
        all_before_of_mem cmp_str y z yr;
        introduce cand_equiv z x ==> False
        with (cand_equiv_preserves_before cmp_str y x z x; cand_before_irrefl cmp_str x)
      )
    );
    sorted_unique cmp_str xr yr

[@@ noextract_to "FSharp"]
let rec acc_keys_consistent (#p: Type0) (acc: list (rrf_acc p)) : Tot bool (decreases acc) =
  match acc with
  | [] -> true
  | e :: rest -> key_eq e.acc_key (key_of e.acc_best.hit_cand) && acc_keys_consistent rest

let rec acc_keys_consistent_hit (#p: Type0) (rrf_k: pos) (h: ranked_hit p) (acc: list (rrf_acc p))
  : Lemma (requires acc_keys_consistent acc)
          (ensures acc_keys_consistent (accumulate_hit rrf_k h acc))
          (decreases acc) =
  match acc with
  | [] -> ()
  | e :: rest ->
    if key_eq e.acc_key (key_of h.hit_cand) then ()
    else acc_keys_consistent_hit rrf_k h rest

let rec acc_keys_consistent_hits (#p: Type0) (rrf_k: pos) (hits: list (ranked_hit p)) (acc: list (rrf_acc p))
  : Lemma (requires acc_keys_consistent acc)
          (ensures acc_keys_consistent (accumulate_hits rrf_k hits acc))
          (decreases hits) =
  match hits with
  | [] -> ()
  | h :: rest ->
    acc_keys_consistent_hit rrf_k h acc;
    acc_keys_consistent_hits rrf_k rest (accumulate_hit rrf_k h acc)

let rec acc_lookup_mem_cand (#p: Type0) (z: candidate p) (acc: list (rrf_acc p))
  : Lemma
      (requires acc_no_dup acc /\ acc_keys_consistent acc)
      (ensures
        mem_cand_equiv z (acc_to_candidates acc) <==>
        (match acc_lookup (key_of z) acc with
         | ONone -> False
         | OSome e ->
           cand_equiv z ({ e.acc_best.hit_cand with cand_score = e.acc_score })))
      (decreases acc) =
  match acc with
  | [] -> ()
  | e :: rest ->
    if key_eq e.acc_key (key_of z) then (
      let rec not_in_rest (a: list (rrf_acc p))
        : Lemma (requires acc_keys_consistent a /\ ONone? (acc_lookup (key_of z) a))
                (ensures ~(mem_cand_equiv z (acc_to_candidates a))) (decreases a) =
        match a with | [] -> () | _ :: r -> not_in_rest r
      in
      match acc_lookup (key_of z) rest with
      | ONone -> not_in_rest rest
      | OSome _ -> ()
    ) else acc_lookup_mem_cand z rest

let rec acc_to_cands_no_dup (#p: Type0) (acc: list (rrf_acc p))
  : Lemma (requires acc_no_dup acc /\ acc_keys_consistent acc) (ensures no_dup_keys (acc_to_candidates acc)) (decreases acc) =
  let rec key_in_acc_cands (k: chunk_key) (a: list (rrf_acc p))
    : Lemma (requires acc_keys_consistent a)
            (ensures key_in_cands k (acc_to_candidates a) == OSome? (acc_lookup k a)) (decreases a) =
    match a with | [] -> () | _ :: r -> key_in_acc_cands k r
  in
  match acc with
  | [] -> ()
  | e :: rest ->
    key_in_acc_cands e.acc_key rest;
    acc_to_cands_no_dup rest

let rec app_nil_r (#a: Type0) (xs: list a) : Lemma (ensures append xs [] == xs) (decreases xs) =
  match xs with | [] -> () | _ :: r -> app_nil_r r

private let rec no_dup_ins (cmp_str: string -> string -> int) (#p: Type0) (x: candidate p) (ys: list (candidate p))
  : Lemma (requires no_dup_keys ys /\ not (key_in_cands (key_of x) ys))
          (ensures no_dup_keys (insert_cand cmp_str x ys))
          (decreases ys) =
  match ys with
  | [] -> ()
  | y :: r ->
    if cand_before cmp_str y x then (
      key_in_insert_cand cmp_str (key_of y) x r;
      no_dup_ins cmp_str x r
    ) else ()

private let rec no_dup_sort (cmp_str: string -> string -> int) (#p: Type0) (xs: list (candidate p))
  : Lemma (requires no_dup_keys xs)
          (ensures no_dup_keys (sort_candidates cmp_str xs))
          (decreases xs) =
  match xs with
  | [] -> ()
  | x :: r ->
    no_dup_sort cmp_str r;
    key_in_sort_cand cmp_str (key_of x) r;
    no_dup_ins cmp_str x (sort_candidates cmp_str r)

#push-options "--fuel 1 --ifuel 1 --z3rlimit 15"

private let rrf_mem_equiv_at
  (cmp_str: string -> string -> int)
  (#p: Type0)
  (rrf_k: pos)
  (#h1 #h2: list (ranked_hit p))
  (hp: perm h1 h2)
  (acc1 acc2: list (rrf_acc p))
  (z: candidate p)
  : Lemma
      (requires
        distinct_hit_positions h1 /\
        acc_no_dup acc1 /\
        acc_no_dup acc2 /\
        acc_keys_consistent acc1 /\
        acc_keys_consistent acc2 /\
        acc_spec_at rrf_k h1 acc1 (key_of z) /\
        acc_spec_at rrf_k h2 acc2 (key_of z))
      (ensures
        mem_cand_equiv z (sort_rrf cmp_str (acc_to_candidates acc1)) <==>
        mem_cand_equiv z (sort_rrf cmp_str (acc_to_candidates acc2))) =
  let k = key_of z in
  let c1 = acc_to_candidates acc1 in
  let c2 = acc_to_candidates acc2 in
  mem_cand_equiv_sort cmp_str z c1;
  mem_cand_equiv_sort cmp_str z c2;
  acc_lookup_mem_cand z acc1;
  acc_lookup_mem_cand z acc2;
  sum_rrf_perm rrf_k k hp;
  best_hit_perm k hp;
  match acc_lookup k acc1, acc_lookup k acc2, best_hit_for_key k h1 with
  | ONone, ONone, ONone -> ()
  | OSome e1, OSome e2, OSome _ ->
    rat_eq_trans e1.acc_score (sum_rrf_for_key rrf_k k h1) (sum_rrf_for_key rrf_k k h2);
    rat_eq_sym e2.acc_score (sum_rrf_for_key rrf_k k h2);
    rat_eq_trans e1.acc_score (sum_rrf_for_key rrf_k k h2) e2.acc_score;
    rat_eq_sym e1.acc_score e2.acc_score;
    let m1 = { e1.acc_best.hit_cand with cand_score = e1.acc_score } in
    let m2 = { e2.acc_best.hit_cand with cand_score = e2.acc_score } in
    introduce cand_equiv z m1 ==> cand_equiv z m2
    with rat_eq_trans z.cand_score e1.acc_score e2.acc_score;
    introduce cand_equiv z m2 ==> cand_equiv z m1
    with rat_eq_trans z.cand_score e2.acc_score e1.acc_score
  | _, _, _ -> ()

/// **`rrf_total_order_invariant`.** Fusing any two permutations of rank-tagged
/// candidate hits with distinct `(leg_order, rank)` positions produces the
/// exact same ordered list of `(Scope, ChunkId, payload)` with rationally-equal
/// RRF scores matching `sum_rrf_for_key` and `best_hit_for_key`.
let rrf_total_order_invariant
  (cmp_str: string -> string -> int)
  (#p: Type0)
  (rrf_k: pos)
  (#h1 #h2: list (ranked_hit p))
  (hp: perm h1 h2)
  : Lemma
      (requires is_str_total_order cmp_str /\ distinct_hit_positions h1)
      (ensures
        is_sorted_rrf cmp_str (fuse_ranked_hits rrf_k cmp_str h1) /\
        no_dup_keys (fuse_ranked_hits rrf_k cmp_str h1) /\
        all_equiv_cand (fuse_ranked_hits rrf_k cmp_str h1) (fuse_ranked_hits rrf_k cmp_str h2)) =
  app_nil_r h1;
  app_nil_r h2;
  distinct_pos_perm hp;
  acc_hits_spec rrf_k h1 [] [];
  acc_hits_spec rrf_k h2 [] [];
  let acc1 = accumulate_hits rrf_k h1 [] in
  let acc2 = accumulate_hits rrf_k h2 [] in
  acc_keys_consistent_hits rrf_k h1 [];
  acc_keys_consistent_hits rrf_k h2 [];
  let c1 = acc_to_candidates acc1 in
  let c2 = acc_to_candidates acc2 in
  acc_to_cands_no_dup acc1;
  acc_to_cands_no_dup acc2;
  sort_candidates_is_sorted cmp_str c1;
  sort_candidates_is_sorted cmp_str c2;
  no_dup_sort cmp_str c1;
  introduce forall (z: candidate p).
    (mem_cand_equiv z (fuse_ranked_hits rrf_k cmp_str h1) <==>
     mem_cand_equiv z (fuse_ranked_hits rrf_k cmp_str h2))
  with rrf_mem_equiv_at cmp_str rrf_k hp acc1 acc2 z;
  sorted_unique cmp_str (fuse_ranked_hits rrf_k cmp_str h1) (fuse_ranked_hits rrf_k cmp_str h2)

#pop-options

// ─── Theorem 2: `prefilter_pushdown_sound_and_complete` ───────────────

[@@ noextract_to "FSharp"]
let rec all_satisfy (#a: Type0) (pred: a -> bool) (xs: list a) : Tot bool (decreases xs) =
  match xs with
  | [] -> true
  | x :: rest -> pred x && all_satisfy pred rest

let rec filter_all_satisfy (#a: Type0) (pred: a -> bool) (xs: list a)
  : Lemma (ensures all_satisfy pred (filter_list pred xs)) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> filter_all_satisfy pred rest

let rec take_preserves_all (#a: Type0) (pred: a -> bool) (n: nat) (xs: list a)
  : Lemma (requires all_satisfy pred xs) (ensures all_satisfy pred (take n xs)) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> if n = 0 then () else take_preserves_all pred (n - 1) rest

let rec take_all_when_ge (#a: Type0) (n: nat) (xs: list a)
  : Lemma (requires n >= length xs) (ensures take n xs == xs) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> take_all_when_ge (n - 1) rest

let rec take_filter_prefix (#a: Type0) (pred: a -> bool) (m: nat) (target: nat) (xs: list a)
  : Lemma
      (requires length (filter_list pred (take m xs)) >= target)
      (ensures take target (filter_list pred (take m xs)) == take target (filter_list pred xs))
      (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    if target = 0 then ()
    else if m = 0 then ()
    else if pred x then take_filter_prefix pred (m - 1) (target - 1) rest
    else take_filter_prefix pred (m - 1) target rest

/// Widening retrieval matches unbounded pre-filter top-K exactly.
let rec widen_from_eq_prefilter
  (#p: Type0)
  (admit: candidate p -> bool)
  (corpus: list (candidate p))
  (target: nat)
  (asked: pos)
  : Lemma
      (ensures widen_from admit corpus target asked == take target (filter_list admit corpus))
      (decreases (if length corpus >= asked then length corpus + 1 - asked else 0)) =
  let raw = take asked corpus in
  let elig = filter_list admit raw in
  take_length asked corpus;
  if needs_widening target asked (length raw) (length elig) then
    widen_from_eq_prefilter admit corpus target (asked + asked)
  else if length elig >= target then
    take_filter_prefix admit asked target corpus
  else
    take_all_when_ge asked corpus

/// Filtering commutes with `sort_candidates` (SQL `WHERE` + `ORDER BY`
/// equals `ORDER BY` then `WHERE`) for ANY strict total string order,
/// including pools containing duplicate keys.
[@@ noextract_to "FSharp"]
let rec all_not_before (cmp_str: string -> string -> int) (#p: Type0) (x: candidate p) (xs: list (candidate p))
  : Tot prop (decreases xs) =
  match xs with
  | [] -> True
  | y :: rest -> not (cand_before cmp_str y x) /\ all_not_before cmp_str x rest

[@@ noextract_to "FSharp"]
let rec is_sorted_le (cmp_str: string -> string -> int) (#p: Type0) (xs: list (candidate p))
  : Tot prop (decreases xs) =
  match xs with
  | [] -> True
  | x :: rest -> all_not_before cmp_str x rest /\ is_sorted_le cmp_str rest

#push-options "--fuel 0 --ifuel 1"

private let not_before_trans (cmp_str: string -> string -> int) (#p: Type0) (a b c: candidate p)
  : Lemma
      (requires is_str_total_order cmp_str /\ not (cand_before cmp_str b a) /\ not (cand_before cmp_str c b))
      (ensures not (cand_before cmp_str c a)) =
  cmp_key_total cmp_str;
  rat_cmp_trans a.cand_score b.cand_score c.cand_score

#pop-options

private let rec all_not_before_insert (cmp_str: string -> string -> int) (#p: Type0) (a b: candidate p) (ys: list (candidate p))
  : Lemma
      (requires is_str_total_order cmp_str /\ not (cand_before cmp_str b a) /\ all_not_before cmp_str a ys)
      (ensures all_not_before cmp_str a (insert_cand cmp_str b ys))
      (decreases ys) =
  match ys with
  | [] -> ()
  | _ :: r -> all_not_before_insert cmp_str a b r

private let rec all_not_before_of_head (cmp_str: string -> string -> int) (#p: Type0) (a b: candidate p) (ys: list (candidate p))
  : Lemma
      (requires is_str_total_order cmp_str /\ not (cand_before cmp_str b a) /\ all_not_before cmp_str b ys)
      (ensures all_not_before cmp_str a ys)
      (decreases ys) =
  match ys with
  | [] -> ()
  | c :: r -> not_before_trans cmp_str a b c; all_not_before_of_head cmp_str a b r

private let rec insert_cand_sorted_le (cmp_str: string -> string -> int) (#p: Type0) (x: candidate p) (xs: list (candidate p))
  : Lemma
      (requires is_str_total_order cmp_str /\ is_sorted_le cmp_str xs)
      (ensures is_sorted_le cmp_str (insert_cand cmp_str x xs))
      (decreases xs) =
  match xs with
  | [] -> ()
  | y :: rest ->
    if cand_before cmp_str y x then (
      cand_before_asym cmp_str y x;
      insert_cand_sorted_le cmp_str x rest;
      all_not_before_insert cmp_str y x rest
    ) else (
      all_not_before_of_head cmp_str x y rest
    )

private let rec sort_candidates_is_sorted_le (cmp_str: string -> string -> int) (#p: Type0) (xs: list (candidate p))
  : Lemma (requires is_str_total_order cmp_str) (ensures is_sorted_le cmp_str (sort_candidates cmp_str xs)) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    sort_candidates_is_sorted_le cmp_str rest;
    insert_cand_sorted_le cmp_str x (sort_candidates cmp_str rest)

private let rec filter_preserves_all_not_before (cmp_str: string -> string -> int) (#p: Type0) (pred: candidate p -> bool) (x: candidate p) (xs: list (candidate p))
  : Lemma (requires all_not_before cmp_str x xs) (ensures all_not_before cmp_str x (filter_list pred xs)) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: r -> filter_preserves_all_not_before cmp_str pred x r

private let insert_cand_at_head (cmp_str: string -> string -> int) (#p: Type0) (x: candidate p) (xs: list (candidate p))
  : Lemma (requires all_not_before cmp_str x xs) (ensures insert_cand cmp_str x xs == x :: xs) =
  match xs with | [] -> () | _ :: _ -> ()

let rec filter_insert_cand (cmp_str: string -> string -> int) (#p: Type0) (pred: candidate p -> bool) (x: candidate p) (xs: list (candidate p))
  : Lemma
      (requires is_str_total_order cmp_str /\ is_sorted_le cmp_str xs)
      (ensures
        filter_list pred (insert_cand cmp_str x xs) ==
        (if pred x then insert_cand cmp_str x (filter_list pred xs) else filter_list pred xs))
      (decreases xs) =
  match xs with
  | [] -> ()
  | y :: rest ->
    if cand_before cmp_str y x then filter_insert_cand cmp_str pred x rest
    else (
      all_not_before_of_head cmp_str x y rest;
      filter_preserves_all_not_before cmp_str pred x (y :: rest);
      insert_cand_at_head cmp_str x (filter_list pred (y :: rest))
    )

let rec filter_commutes_with_sort (cmp_str: string -> string -> int) (#p: Type0) (pred: candidate p -> bool) (xs: list (candidate p))
  : Lemma (requires is_str_total_order cmp_str)
          (ensures filter_list pred (sort_candidates cmp_str xs) == sort_candidates cmp_str (filter_list pred xs))
          (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    sort_candidates_is_sorted_le cmp_str rest;
    filter_insert_cand cmp_str pred x (sort_candidates cmp_str rest);
    filter_commutes_with_sort cmp_str pred rest

/// **`prefilter_pushdown_sound_and_complete`.**
///   1. Soundness: every returned candidate satisfies `admit`.
///   2. Completeness & exact equivalence: widening retrieval equals filtering
///      the unbounded corpus and taking top-K (`==`).
///   3. Sort-commutativity: pre-filter + sort + top-K equals sort +
///      post-filter + top-K (`==`).
let prefilter_pushdown_sound_and_complete
  (cmp_str: string -> string -> int)
  (#p: Type0)
  (admit: candidate p -> bool)
  (corpus: list (candidate p))
  (k: nat)
  : Lemma
      (requires is_str_total_order cmp_str)
      (ensures
        (let pushed = widened_prefilter admit corpus k in
         let spec = take k (filter_list admit corpus) in
         all_satisfy admit pushed /\
         pushed == spec /\
         take k (sort_candidates cmp_str (filter_list admit corpus)) ==
         take k (filter_list admit (sort_candidates cmp_str corpus)))) =
  if k = 0 then () else widen_from_eq_prefilter admit corpus k k;
  filter_all_satisfy admit corpus;
  take_preserves_all admit k (filter_list admit corpus);
  filter_commutes_with_sort cmp_str admit corpus

/// Soundness of the concrete `candidate_eligible` predicate: every element
/// returned by `widened_prefilter` satisfies scope, required metadata,
/// origin filter, derived-citation disclosure, and audience admission.
let prefilter_eligible_sound
  (flt: retrieval_filter)
  (verdict_for: string -> bool)
  (audience_admit: candidate chunk_attrs -> bool)
  (corpus: list (candidate chunk_attrs))
  (k: nat)
  : Lemma
      (let elig = candidate_eligible flt verdict_for audience_admit in
       let res = widened_prefilter elig corpus k in
       all_satisfy (fun c -> mem_scope c.cand_scope flt.flt_scopes) res /\
       all_satisfy (fun c -> meta_admits flt.flt_required_metadata c.cand_payload.attr_metadata) res /\
       all_satisfy (fun c -> origin_admits flt.flt_allowed_origins c.cand_payload.attr_origin) res /\
       all_satisfy (fun c -> derived_disclosed verdict_for c.cand_payload.attr_citations) res /\
       all_satisfy audience_admit res) =
  let elig = candidate_eligible flt verdict_for audience_admit in
  if k = 0 then () else widen_from_eq_prefilter elig corpus k k;
  filter_all_satisfy elig corpus;
  take_preserves_all elig k (filter_list elig corpus);
  let rec weaken (xs: list (candidate chunk_attrs))
    : Lemma
        (requires all_satisfy elig xs)
        (ensures
          all_satisfy (fun c -> mem_scope c.cand_scope flt.flt_scopes) xs /\
          all_satisfy (fun c -> meta_admits flt.flt_required_metadata c.cand_payload.attr_metadata) xs /\
          all_satisfy (fun c -> origin_admits flt.flt_allowed_origins c.cand_payload.attr_origin) xs /\
          all_satisfy (fun c -> derived_disclosed verdict_for c.cand_payload.attr_citations) xs /\
          all_satisfy audience_admit xs)
        (decreases xs) =
    match xs with
    | [] -> ()
    | _ :: r -> weaken r
  in
  weaken (take k (filter_list elig corpus))

/// Post-top-K filtering (`RetrievalAdmission.admitting` over an external
/// pipeline) is sound (never returns an inadmissible chunk) yet may return
/// strictly fewer than `min k (length (filter_list admit corpus))` chunks.
let post_filter_sound (#p: Type0) (admit: candidate p -> bool) (corpus: list (candidate p)) (k: nat)
  : Lemma (all_satisfy admit (filter_list admit (take k corpus))) =
  filter_all_satisfy admit (take k corpus)

/// Constructive witness that post-top-K filtering is incomplete.
let post_filter_incomplete_witness (p: Type0) (payload: p)
  : Lemma
      (let c_denied : candidate p =
         { cand_scope = ScopeDeployment; cand_chunk_id = "denied-0"; cand_score = rat_one; cand_payload = payload } in
       let c_allowed : candidate p =
         { cand_scope = ScopeDeployment; cand_chunk_id = "allowed-1"; cand_score = rat_zero; cand_payload = payload } in
       let corpus = [c_denied; c_allowed] in
       let admit = fun (c: candidate p) -> c.cand_chunk_id = "allowed-1" in
       let pushed = widened_prefilter admit corpus 1 in
       let post = filter_list admit (take 1 corpus) in
       pushed == [c_allowed] /\ length pushed = 1 /\ post == [] /\ length post = 0) = ()

// ─── Theorem 3: `score_normalisation_noninterference` ─────────────────

let filter_skips_inadmissible (#p: Type0) (admit: candidate p -> bool) (x: candidate p) (rest: list (candidate p))
  : Lemma
      (requires not (admit x))
      (ensures filter_list admit (x :: rest) == filter_list admit rest) = ()

/// Inserting an inadmissible chunk anywhere leaves `filter_list admit` identical.
let rec insert_inadmissible_invisible
  (#p: Type0)
  (admit: candidate p -> bool)
  (prefix: list (candidate p))
  (x: candidate p)
  (suffix: list (candidate p))
  : Lemma
      (requires not (admit x))
      (ensures filter_list admit (append prefix (x :: suffix)) == filter_list admit (append prefix suffix))
      (decreases prefix) =
  match prefix with
  | [] -> ()
  | _ :: r -> insert_inadmissible_invisible admit r x suffix

/// Deleting an inadmissible chunk anywhere leaves `filter_list admit` identical.
let delete_inadmissible_invisible
  (#p: Type0)
  (admit: candidate p -> bool)
  (prefix: list (candidate p))
  (x: candidate p)
  (suffix: list (candidate p))
  : Lemma
      (requires not (admit x))
      (ensures filter_list admit (append prefix suffix) == filter_list admit (append prefix (x :: suffix))) =
  insert_inadmissible_invisible admit prefix x suffix

/// Rescoring an inadmissible chunk (when admissibility does not depend on score)
/// leaves `filter_list admit` identical — and after re-sorting as well.
let rescore_inadmissible_invisible
  (cmp_str: string -> string -> int)
  (#p: Type0)
  (admit: candidate p -> bool)
  (prefix: list (candidate p))
  (x: candidate p)
  (new_score: rat)
  (suffix: list (candidate p))
  : Lemma
      (requires is_str_total_order cmp_str /\ not (admit x) /\ not (admit ({ x with cand_score = new_score })))
      (ensures
        filter_list admit (sort_candidates cmp_str (append prefix ({ x with cand_score = new_score } :: suffix))) ==
        filter_list admit (sort_candidates cmp_str (append prefix (x :: suffix)))) =
  let x' = { x with cand_score = new_score } in
  filter_commutes_with_sort cmp_str admit (append prefix (x' :: suffix));
  filter_commutes_with_sort cmp_str admit (append prefix (x :: suffix));
  insert_inadmissible_invisible admit prefix x' suffix;
  insert_inadmissible_invisible admit prefix x suffix

/// **`score_normalisation_noninterference`.** When admission runs ahead of
/// widening, RRF fusion, min-max normalisation, boost, `MinScore`, and `TopK`,
/// two dense/sparse corpora sharing the same admissible subsequence produce
/// the IDENTICAL `scored_pool` — same space, unit, IDs, order, normalised/
/// boosted scores, and dense similarity.
let score_normalisation_noninterference
  (rrf_k: pos)
  (cmp_str: string -> string -> int)
  (#p: Type0)
  (admit: candidate p -> bool)
  (pool_size: nat)
  (boost_fn: rat -> candidate p -> rat)
  (top_k: nat)
  (min_score: opt rat)
  (dense1 dense2: list (candidate p))
  (sparse1 sparse2: list (candidate p))
  : Lemma
      (requires
        filter_list admit dense1 == filter_list admit dense2 /\
        filter_list admit sparse1 == filter_list admit sparse2)
      (ensures
        run_fused_pipeline rrf_k cmp_str admit pool_size boost_fn top_k min_score dense1 sparse1 ==
        run_fused_pipeline rrf_k cmp_str admit pool_size boost_fn top_k min_score dense2 sparse2) =
  if pool_size > 0 then (
    widen_from_eq_prefilter admit dense1 pool_size pool_size;
    widen_from_eq_prefilter admit dense2 pool_size pool_size;
    widen_from_eq_prefilter admit sparse1 pool_size pool_size;
    widen_from_eq_prefilter admit sparse2 pool_size pool_size
  ) else ()

/// Bounds lemma: `normalise_within_pool` maps every score into `[0, 1]`.
let rec min_rat_le (cur: rat) (xs: list rat)
  : Lemma (ensures rat_le (min_rat_acc cur xs) cur) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    let next = if rat_lt x cur then x else cur in
    min_rat_le next rest;
    rat_cmp_trans (min_rat_acc next rest) next cur

let rec max_rat_ge (cur: rat) (xs: list rat)
  : Lemma (ensures rat_le cur (max_rat_acc cur xs)) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    let next = if rat_lt cur x then x else cur in
    max_rat_ge next rest;
    rat_cmp_trans cur next (max_rat_acc next rest)

private let rat_sub_le_sub (s min_s max_s: rat)
  : Lemma (requires rat_le min_s s /\ rat_le s max_s)
          (ensures (rat_sub s min_s).rat_num >= 0 /\
                   rat_cmp (rat_sub max_s min_s) rat_zero >= 0 /\
                   rat_le (rat_sub s min_s) (rat_sub max_s min_s)) =
  rat_cmp_trans min_s s max_s;
  let sn = s.rat_num in
  let sd = s.rat_den in
  let mn = min_s.rat_num in
  let md = min_s.rat_den in
  let xn = max_s.rat_num in
  let xd = max_s.rat_den in
  ML.distributivity_sub_left (sn * md) (mn * sd) (xd * md);
  ML.distributivity_sub_left (xn * md) (mn * xd) (sd * md);
  ML.paren_mul_right (sn * md) xd md;
  mul_comm_3 sn md xd;
  ML.paren_mul_right (xn * md) sd md;
  mul_comm_3 xn md sd;
  ML.paren_mul_right (mn * sd) xd md;
  mul_comm_3 mn sd xd;
  ML.paren_mul_right (mn * xd) sd md;
  mul_comm_3 mn xd sd;
  assert (mn * sd * xd * md == mn * xd * sd * md);
  ML.distributivity_sub_left (sn * xd) (xn * sd) (md * md);
  ML.paren_mul_right (sn * xd) md md;
  ML.paren_mul_right (xn * sd) md md;
  assert (rat_cmp (rat_sub s min_s) (rat_sub max_s min_s) == rat_cmp s max_s * (md * md));
  ML.lemma_mult_le_right (md * md) (rat_cmp s max_s) 0

let min_max_in_unit_interval (scores: list rat) (s: rat)
  : Lemma
      (requires
        (match scores with
         | [] -> False
         | s0 :: rest -> rat_le (min_rat_acc s0 rest) s /\ rat_le s (max_rat_acc s0 rest)))
      (ensures
        rat_le rat_zero (min_max_normaliser scores s) /\
        rat_le (min_max_normaliser scores s) rat_one) =
  match scores with
  | [] -> ()
  | s0 :: rest ->
    let min_s = min_rat_acc s0 rest in
    let max_s = max_rat_acc s0 rest in
    let range = rat_sub max_s min_s in
    if rat_cmp range rat_zero = 0 then ()
    else (
      rat_sub_le_sub s min_s max_s;
      let num = rat_sub s min_s in
      let d : pos = num.rat_den * range.rat_num in
      ML.lemma_mult_le_right range.rat_den 0 num.rat_num;
      assert (rat_cmp rat_zero (rat_div num range) <= 0);
      assert (rat_cmp (rat_div num range) rat_one <= 0)
    )

/// Constructive go-red witness for post-normalisation admission (Defect F2):
/// adding one high-scoring inadmissible chunk moves an admitted chunk's
/// normalised score from `1` (passes `MinScore = 1/2`) to `0` (dropped!).
let post_normalise_interferes_witness (p: Type0) (payload: p)
  : Lemma
      (let c_hi_denied : candidate p =
         { cand_scope = ScopeDeployment; cand_chunk_id = "denied-hi";
           cand_score = { rat_num = 1; rat_den = 1 }; cand_payload = payload } in
       let c_admitted : candidate p =
         { cand_scope = ScopeDeployment; cand_chunk_id = "admitted-lo";
           cand_score = { rat_num = 1; rat_den = 2 }; cand_payload = payload } in
       let admit = fun (c: candidate p) -> c.cand_chunk_id = "admitted-lo" in
       let threshold = OSome ({ rat_num = 1; rat_den = 2 }) in
       let alone_post =
         filter_list (fun c -> min_score_admits threshold c.cand_score)
           (filter_list admit (normalise_within_pool [c_admitted])) in
       let beside_post =
         filter_list (fun c -> min_score_admits threshold c.cand_score)
           (filter_list admit (normalise_within_pool [c_hi_denied; c_admitted])) in
       length alone_post = 1 /\ length beside_post = 0) =
  let c_hi_denied : candidate p =
    { cand_scope = ScopeDeployment; cand_chunk_id = "denied-hi";
      cand_score = { rat_num = 1; rat_den = 1 }; cand_payload = payload } in
  let c_admitted : candidate p =
    { cand_scope = ScopeDeployment; cand_chunk_id = "admitted-lo";
      cand_score = { rat_num = 1; rat_den = 2 }; cand_payload = payload } in
  let admit = fun (c: candidate p) -> c.cand_chunk_id = "admitted-lo" in
  let threshold = OSome ({ rat_num = 1; rat_den = 2 }) in
  let s_hi = { rat_num = 1; rat_den = 1 } in
  let s_lo = { rat_num = 1; rat_den = 2 } in
  assert_norm (rat_cmp s_hi s_lo > 0);
  assert_norm (rat_cmp (min_max_normaliser [s_lo] s_lo) ({ rat_num = 1; rat_den = 2 }) > 0);
  assert_norm (rat_cmp (min_max_normaliser [s_hi; s_lo] s_lo) ({ rat_num = 1; rat_den = 2 }) <= 0);
  assert (normalise_within_pool [c_admitted] == [{ c_admitted with cand_score = min_max_normaliser [s_lo] s_lo }]);
  assert (normalise_within_pool [c_hi_denied; c_admitted] ==
    [{ c_hi_denied with cand_score = min_max_normaliser [s_hi; s_lo] s_hi };
     { c_admitted with cand_score = min_max_normaliser [s_hi; s_lo] s_lo }]);
  assert (filter_list (fun c -> min_score_admits threshold c.cand_score)
            (filter_list admit (normalise_within_pool [c_hi_denied; c_admitted])) == [])
