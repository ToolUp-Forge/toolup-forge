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

/// Citation integrity — chunker termination and exact `SourceSpan` slicing,
/// phantom-free and idempotent `[i]` citation normalisation, and hash-pinned
/// `knowledge:` citation resolution soundness, modelled in F* and proved.
///
/// # What this module is
///
/// A hand-written model of three pure citation-integrity kernels:
///
///   1. `Chunking.ChunkingKernel` (`src/ToolUp.RAG.Server/Server/Chunking.fs`)
///      — `ChunkingConfig.validate`, `.NET`-exact UTF-16 whitespace trimming
///      (`tighten_bounds`), offset-preserving sentence and word splitting
///      (`split_sentences_with_offsets`, `words_with_offsets`), oversized-unit
///      expansion, overlap-seed collection, and `split_by_tokens_with_spans`.
///   2. `CitationNormaliser.CitationNormaliserKernel`
///      (`src/ToolUp.RAG.Server/Server/CitationNormaliser.fs`, bridged to
///      `ICitationNormaliser` in `CitationNormaliserImpl.fs`) — deterministic
///      character-level recognition and rewriting of `Source d`, `[d]`,
///      `[¹]..[⁹]`, `(d)`, `(¹)..(⁹)`, `^d`, and bare `¹..⁹` markers under
///      `Strict`, `LenientNormalise` (with deletion-coalescing fixpoint
///      iteration), and `Off`.
///   3. `KnowledgeCitation.KnowledgeCitationKernel`
///      (`src/ToolUp.KnowledgeBase.Server/Server/KnowledgeCitableReference.fs`)
///      — `KnowledgeCitation.resolveUpload` over `PinnedKnowledgeReference`
///      (`collection/doc@v~sha256#loc`) and `KnowledgeCitation.resolve` over
///      declared collection files (`collection/doc@v#loc`).
///
/// # Model parameters (explicit assumptions when instantiating the theorems)
///
///   * `count_tokens: string -> nat` in `split_by_tokens_with_spans` — models
///     any `ITokenCounter` implementation (`heuristic_count_tokens` is also
///     modelled concretely).
///   * `admits_reader: string -> bool` in `resolve_pinned_upload` and
///     `resolve_declared_file` — models `KnowledgeCollection.admits` evaluated
///     at the caller's `AccessContext` for a collection id.
///   * `CitationNormaliser` has ZERO opaque parameters: character scanning,
///     digit parsing, canonical rendering, and fixpoint termination are 100%
///     concrete.
///
/// # The three formally verified headline theorems
///
///   * `chunker_terminates_and_slices_exact` — under `valid_chunking_config`
///     (`1 <= MinTokens <= MaxTokens` and `0 <= OverlapTokens < MaxTokens`),
///     `split_by_tokens_with_spans` is a total terminating function (by a
///     strictly advancing remaining-unit measure even with overlap seeds) and
///     every emitted `chunk_piece` carries `OSome sp` satisfying
///     `0 <= sp.span_start < sp.span_end <= str_len source`, exact slice
///     equality `slice_string (list_of_string source) sp.span_start sp.span_end == sp.span_text`,
///     and monotone non-decreasing `span_start` progression.
///   * `normaliser_eliminates_phantoms` — under `PolStrict` or
///     `PolLenientNormalise`, every surviving bracketed citation marker in
///     `(normalise_citations source_count policy text).norm_text` is a
///     canonical marker `[¹]..[⁹]` or `[10]..` with `1 <= i <= source_count`,
///     no stray bare or parenthesised Unicode superscripts survive, and a
///     second pass is idempotent on both text and events.
///   * `pinned_knowledge_citation_sound` — `resolve_pinned_upload` returns
///     `ResCurrent` iff the reference is well-formed (`v >= 1`, `loc >= 0`,
///     non-empty `sha256`), names an upload-enabled declared collection whose
///     audience admits the reader, and matches a live uploaded document at
///     `Version = v` with `ContentHash = Some sha256` and `loc < ChunkCount`;
///     byte/hash mutation at unchanged `v` yields `ResUnresolved`,
///     `live.Version > v` yields `ResSuperseded`, and unadmitted readers
///     receive `ResWithheld` independently of the upload list.

module CitationIntegrity

(* ───────────────────────────────────────────────────────────────────
   Small closed types and list/character helpers (Custard-clean).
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

/// F#: tail-recursive `List.rev` helper.
let rec rev_acc (#a: Type0) (xs: list a) (acc: list a) : Tot (list a) (decreases xs) =
  match xs with
  | [] -> acc
  | x :: rest -> rev_acc rest (x :: acc)

let rev_list (#a: Type0) (xs: list a) : list a = rev_acc xs []

/// F#: `List.filter`.
let rec filter_list (#a: Type0) (pred: a -> bool) (xs: list a) : Tot (list a) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest -> if pred x then x :: filter_list pred rest else filter_list pred rest

/// F#: `String.concat sep parts`.
let rec join_strings (sep: string) (parts: list string) : Tot string (decreases parts) =
  match parts with
  | [] -> ""
  | [p] -> p
  | p :: rest -> p ^ sep ^ join_strings sep rest

/// Structural equality on `list FStar.Char.char`.
let rec chars_eq (xs: list FStar.Char.char) (ys: list FStar.Char.char) : Tot bool (decreases xs) =
  match xs, ys with
  | [], [] -> true
  | x :: xr, y :: yr -> x = y && chars_eq xr yr
  | _, _ -> false

/// Drop `n` leading characters.
let rec drop_chars (n: nat) (cs: list FStar.Char.char) : Tot (list FStar.Char.char) (decreases cs) =
  match cs with
  | [] -> []
  | _ :: rest -> if n = 0 then cs else drop_chars (n - 1) rest

/// Take `n` leading characters.
let rec take_chars (n: nat) (cs: list FStar.Char.char) : Tot (list FStar.Char.char) (decreases cs) =
  match cs with
  | [] -> []
  | c :: rest -> if n = 0 then [] else c :: take_chars (n - 1) rest

/// Exact `[s, e)` slice of a UTF-16 character list.
let slice_chars (cs: list FStar.Char.char) (s: nat) (e: nat) : list FStar.Char.char =
  if e <= s then [] else take_chars (e - s) (drop_chars s cs)

/// Exact `[s, e)` substring of the string denoted by `cs`.
let slice_string (cs: list FStar.Char.char) (s: nat) (e: nat) : string =
  FStar.String.string_of_list (slice_chars cs s e)

/// String length in UTF-16 code units.
let str_len (s: string) : nat =
  length (FStar.String.list_of_string s)

/// Exact `.NET` `System.Char.IsWhiteSpace` / Regex `\s` predicate across all
/// 65,536 UTF-16 code units (the 25 Unicode whitespace code points in BMP).
let is_ws (c: FStar.Char.char) : bool =
  let n = FStar.Char.int_of_char c in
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

let rec all_ws_chars (cs: list FStar.Char.char) : Tot bool (decreases cs) =
  match cs with
  | [] -> true
  | c :: rest -> is_ws c && all_ws_chars rest

let is_null_or_whitespace (s: string) : bool =
  all_ws_chars (FStar.String.list_of_string s)

(* ───────────────────────────────────────────────────────────────────
   PART 1 — Chunker configuration, `SourceSpan` slicing, and windowing
   (`src/ToolUp.RAG.Server/Server/Chunking.fs`).
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `ChunkingConfig` (pure numeric fields; `Counter` passed separately).
type chunking_config = {
  cfg_max_tokens: int;
  cfg_overlap_tokens: int;
  cfg_min_tokens: int;
}

/// F#: `ChunkingConfig.validate` acceptance condition:
/// `1 <= MinTokens <= MaxTokens` and `0 <= OverlapTokens < MaxTokens`.
let valid_chunking_config (cfg: chunking_config) : bool =
  1 <= cfg.cfg_min_tokens
  && cfg.cfg_min_tokens <= cfg.cfg_max_tokens
  && 0 <= cfg.cfg_overlap_tokens
  && cfg.cfg_overlap_tokens < cfg.cfg_max_tokens

/// F#: `HeuristicTokenCounter.CountTokens`.
let heuristic_count_tokens (s: string) : nat =
  let n = str_len s in
  if n = 0 then 0 else (n + 3) / 4

/// F#: `SourceSpan` (`ToolUp.Platform.VectorKnowledgeTypes`).
type source_span = {
  span_start: nat;
  span_end: nat;
  span_text: string;
}

/// F#: `ChunkPiece` (`Chunking.fs`).
type chunk_piece = {
  piece_text: string;
  piece_span: opt source_span;
}

/// F#: `SourceSpan.isWellFormed` (includes explicit `0 <= sp.span_start` so
/// Custard extraction enforces the non-negativity guard after `nat` erasure).
let span_is_well_formed (sp: source_span) : bool =
  0 <= sp.span_start && sp.span_start < sp.span_end && str_len sp.span_text = sp.span_end - sp.span_start

/// F#: `SourceSpan.resolvesIn`.
let span_resolves_in (source_text: string) (sp: source_span) : bool =
  let cs = FStar.String.list_of_string source_text in
  span_is_well_formed sp
  && sp.span_end <= length cs
  && slice_string cs sp.span_start sp.span_end = sp.span_text

/// F#: `SourceSpan.create`.
let create_source_span (source_text: string) (start_offset: int) (end_offset: int) : opt source_span =
  let cs = FStar.String.list_of_string source_text in
  let len = length cs in
  if start_offset < 0 || end_offset <= start_offset || end_offset > len then
    ONone
  else
    OSome {
      span_start = start_offset;
      span_end = end_offset;
      span_text = slice_string cs start_offset end_offset;
    }

/// F#: `SourceSpan.sanitise`.
let sanitise_source_span (sp: opt source_span) : opt source_span =
  match sp with
  | ONone -> ONone
  | OSome s -> if span_is_well_formed s then OSome s else ONone

/// Half-open `[pair_start, pair_end)` offset pair.
type offset_pair = {
  pair_start: nat;
  pair_end: nat;
}

/// Linear scan finding the first and last non-whitespace offsets in `xs`.
let rec scan_non_ws
  (idx: nat)
  (xs: list FStar.Char.char)
  (cur: opt offset_pair)
  : Tot (opt offset_pair) (decreases xs) =
  match xs with
  | [] -> cur
  | c :: rest ->
    if is_ws c then scan_non_ws (idx + 1) rest cur
    else
      let next =
        match cur with
        | ONone -> OSome { pair_start = idx; pair_end = idx + 1 }
        | OSome p -> OSome { pair_start = p.pair_start; pair_end = idx + 1 }
      in
      scan_non_ws (idx + 1) rest next

/// F#: `Chunking.tightenBounds`.
let tighten_bounds (cs: list FStar.Char.char) (s: nat) (e: nat) : opt offset_pair =
  if e <= s || e > length cs then ONone
  else scan_non_ws s (slice_chars cs s e) ONone

/// F#: `String.Trim()` over `.NET` UTF-16 whitespace.
let trim_ws (s: string) : string =
  let cs = FStar.String.list_of_string s in
  match tighten_bounds cs 0 (length cs) with
  | ONone -> ""
  | OSome p -> slice_string cs p.pair_start p.pair_end

/// One offset-carrying text unit `(Text, Start, End)` inside `source`.
type text_unit = {
  unit_text: string;
  unit_start: nat;
  unit_end: nat;
}

let is_word_sep (c: FStar.Char.char) : bool =
  c = ' ' || c = '\t' || c = '\r' || c = '\n'

/// Linear scan behind `wordsWithOffsets [| ' '; '\t'; '\r'; '\n' |]`.
let rec scan_words
  (cs: list FStar.Char.char)
  (idx: nat)
  (xs: list FStar.Char.char)
  (open_start: opt nat)
  : Tot (list text_unit) (decreases xs) =
  match xs with
  | [] ->
    (match open_start with
     | ONone -> []
     | OSome ws ->
       if ws < idx && idx <= length cs then
         [{ unit_text = slice_string cs ws idx; unit_start = ws; unit_end = idx }]
       else [])
  | c :: rest ->
    if is_word_sep c then
      (match open_start with
       | ONone -> scan_words cs (idx + 1) rest ONone
       | OSome ws ->
         if ws < idx && idx <= length cs then
           { unit_text = slice_string cs ws idx; unit_start = ws; unit_end = idx }
           :: scan_words cs (idx + 1) rest ONone
         else scan_words cs (idx + 1) rest ONone)
    else
      (match open_start with
       | ONone -> scan_words cs (idx + 1) rest (OSome idx)
       | OSome ws -> scan_words cs (idx + 1) rest (OSome ws))

/// F#: `wordsWithOffsets [| ' '; '\t'; '\r'; '\n' |] text fromIdx untilIdx`.
let words_with_offsets (cs: list FStar.Char.char) (from_idx: nat) (until_idx: nat) : list text_unit =
  if until_idx <= from_idx || until_idx > length cs then []
  else scan_words cs from_idx (slice_chars cs from_idx until_idx) ONone

let is_sent_term (c: FStar.Char.char) : bool =
  c = '.' || c = '!' || c = '?'

let is_sent_starter (c: FStar.Char.char) : bool =
  let n = FStar.Char.int_of_char c in
  (n >= 65 && n <= 90) || c = '"' || c = '\'' || c = '(' || c = '['

type ws_run_tail = {
  ws_next_idx: nat;
  ws_after: list FStar.Char.char;
}

let rec consume_ws_run (idx: nat) (xs: list FStar.Char.char)
  : Tot (r: ws_run_tail{length r.ws_after <= length xs}) (decreases xs) =
  match xs with
  | [] -> { ws_next_idx = idx; ws_after = [] }
  | c :: rest ->
    if is_ws c then consume_ws_run (idx + 1) rest
    else { ws_next_idx = idx; ws_after = xs }

/// Exact character-level equivalent of `Regex(@"(?<=[.!?])\s+(?=[A-Z""'\(\[])")`.
let rec scan_sentence_gaps
  (idx: nat)
  (prev_term: bool)
  (cursor: nat)
  (xs: list FStar.Char.char)
  : Tot (list offset_pair) (decreases (length xs)) =
  match xs with
  | [] -> [{ pair_start = cursor; pair_end = idx }]
  | c :: rest ->
    if prev_term && is_ws c then
      let run = consume_ws_run (idx + 1) rest in
      (match run.ws_after with
       | next_c :: _ ->
         if is_sent_starter next_c then
           { pair_start = cursor; pair_end = idx }
           :: scan_sentence_gaps run.ws_next_idx false run.ws_next_idx run.ws_after
         else
           scan_sentence_gaps run.ws_next_idx false cursor run.ws_after
       | [] ->
         scan_sentence_gaps run.ws_next_idx false cursor run.ws_after)
    else
      scan_sentence_gaps (idx + 1) (is_sent_term c) cursor rest

let rec gaps_to_units (cs: list FStar.Char.char) (gaps: list offset_pair)
  : Tot (list text_unit) (decreases gaps) =
  match gaps with
  | [] -> []
  | g :: rest ->
    if g.pair_end <= g.pair_start || g.pair_end > length cs then
      gaps_to_units cs rest
    else
      (match tighten_bounds cs g.pair_start g.pair_end with
       | ONone -> gaps_to_units cs rest
       | OSome p ->
         { unit_text = slice_string cs p.pair_start p.pair_end;
           unit_start = p.pair_start;
           unit_end = p.pair_end }
         :: gaps_to_units cs rest)

/// F#: `Chunking.splitBySentenceWithOffsets`.
let split_sentences_with_offsets (text: string) : list text_unit =
  if is_null_or_whitespace text then []
  else
    let cs = FStar.String.list_of_string text in
    gaps_to_units cs (scan_sentence_gaps 0 false 0 cs)

/// Pre-expand any unit exceeding `max_tokens` into whitespace-delimited words
/// so the windowing pass always operates over contiguous source-ordered units.
let rec expand_oversized_units
  (max_tokens: int)
  (count_tokens: string -> nat)
  (cs: list FStar.Char.char)
  (us: list text_unit)
  : Tot (list text_unit) (decreases us) =
  match us with
  | [] -> []
  | u :: rest ->
    if count_tokens u.unit_text > max_tokens then
      let ws = words_with_offsets cs u.unit_start u.unit_end in
      let pieces = if Nil? ws then [u] else ws in
      append pieces (expand_oversized_units max_tokens count_tokens cs rest)
    else
      u :: expand_oversized_units max_tokens count_tokens cs rest

let rec unit_texts (us: list text_unit) : Tot (list string) (decreases us) =
  match us with
  | [] -> []
  | u :: rest -> u.unit_text :: unit_texts rest

let rec min_unit_start (cur: nat) (us: list text_unit) : Tot nat (decreases us) =
  match us with
  | [] -> cur
  | u :: rest -> min_unit_start (if u.unit_start < cur then u.unit_start else cur) rest

let rec max_unit_end (cur: nat) (us: list text_unit) : Tot nat (decreases us) =
  match us with
  | [] -> cur
  | u :: rest -> max_unit_end (if u.unit_end > cur then u.unit_end else cur) rest

/// Build one `chunk_piece` from a non-empty list of units `u0 :: rest`.
let piece_of_nonempty_units
  (cs: list FStar.Char.char)
  (u0: text_unit)
  (rest: list text_unit)
  : chunk_piece =
  let s = min_unit_start u0.unit_start rest in
  let e = max_unit_end u0.unit_end rest in
  let body = trim_ws (join_strings " " (unit_texts (u0 :: rest))) in
  let sp =
    if s < e && e <= length cs then
      OSome {
        span_start = s;
        span_end = e;
        span_text = slice_string cs s e;
      }
    else ONone
  in
  { piece_text = body; piece_span = sp }

type overlap_seed = {
  seed_units: list text_unit;
  seed_tokens: nat;
}

/// Walk backwards from the end of the flushed chunk (`rev_cur`) until
/// `acc_tokens >= overlap_budget`.
let rec collect_seed_rev
  (overlap_budget: nat)
  (count_tokens: string -> nat)
  (rev_cur: list text_unit)
  (acc: list text_unit)
  (acc_tokens: nat)
  : Tot overlap_seed (decreases rev_cur) =
  if acc_tokens >= overlap_budget then
    { seed_units = acc; seed_tokens = acc_tokens }
  else
    match rev_cur with
    | [] -> { seed_units = acc; seed_tokens = acc_tokens }
    | u :: rest ->
      collect_seed_rev overlap_budget count_tokens rest (u :: acc) (acc_tokens + count_tokens u.unit_text)

/// Pure total span-windowing loop over `rem`. Terminates unconditionally by
/// `decreases rem` — every step consumes `u`, advancing the unconsumed-unit
/// index by 1 even when a non-empty overlap seed is carried forward.
let rec pack_units_loop
  (cfg: chunking_config)
  (count_tokens: string -> nat)
  (cs: list FStar.Char.char)
  (cur: list text_unit)
  (cur_tokens: nat)
  (rem: list text_unit)
  : Tot (list chunk_piece) (decreases rem) =
  match rem with
  | [] ->
    (match cur with
     | [] -> []
     | u0 :: crest -> [piece_of_nonempty_units cs u0 crest])
  | u :: rest ->
    let ut = count_tokens u.unit_text in
    (match cur with
     | [] ->
       pack_units_loop cfg count_tokens cs [u] ut rest
     | u0 :: crest ->
       if cur_tokens + ut > cfg.cfg_max_tokens then
         let emitted = piece_of_nonempty_units cs u0 crest in
         let seed =
           if cfg.cfg_overlap_tokens > 0 then
             collect_seed_rev cfg.cfg_overlap_tokens count_tokens (rev_list cur) [] 0
           else
             { seed_units = []; seed_tokens = 0 }
         in
         emitted
         :: pack_units_loop
              cfg
              count_tokens
              cs
              (append seed.seed_units [u])
              (seed.seed_tokens + ut)
              rest
       else
         pack_units_loop cfg count_tokens cs (append cur [u]) (cur_tokens + ut) rest)

/// Predicate retaining raw chunks meeting `min_tokens` (or the sole chunk when `n_raw = 1`).
let keep_raw_chunk (count_tokens: string -> nat) (min_tokens: int) (n_raw: nat) (c: chunk_piece) : bool =
  count_tokens c.piece_text >= min_tokens || n_raw = 1

/// F#: `Chunking.splitByTokensWithSpans` (`Chunking.fs`).
let split_by_tokens_with_spans
  (cfg: chunking_config)
  (count_tokens: string -> nat)
  (text: string)
  : list chunk_piece =
  if is_null_or_whitespace text then []
  else
    let total_tokens = count_tokens text in
    let cs = FStar.String.list_of_string text in
    if total_tokens < cfg.cfg_min_tokens then []
    else if total_tokens <= cfg.cfg_max_tokens then
      (match tighten_bounds cs 0 (length cs) with
       | ONone -> []
       | OSome p ->
         let s = slice_string cs p.pair_start p.pair_end in
         [{
           piece_text = s;
           piece_span =
             if p.pair_start < p.pair_end && p.pair_end <= length cs then
               OSome { span_start = p.pair_start; span_end = p.pair_end; span_text = s }
             else ONone;
         }])
    else
      let sentences = split_sentences_with_offsets text in
      let base_units =
        if Nil? sentences then words_with_offsets cs 0 (length cs) else sentences
      in
      let expanded = expand_oversized_units cfg.cfg_max_tokens count_tokens cs base_units in
      let raw_chunks = pack_units_loop cfg count_tokens cs [] 0 expanded in
      let n_raw = length raw_chunks in
      filter_list (keep_raw_chunk count_tokens cfg.cfg_min_tokens n_raw) raw_chunks

(* ───────────────────────────────────────────────────────────────────
   PART 2 — Phantom-free and idempotent `[i]` citation normaliser
   (`src/ToolUp.RAG.Server/Server/CitationNormaliser.fs`).
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `RagCitationPolicy`.
type citation_policy =
  | PolStrict : citation_policy
  | PolLenientNormalise : citation_policy
  | PolOff : citation_policy

/// F#: `CitationAction`.
type citation_action =
  | ActNormalisedToCanonical : source_index: pos -> citation_action
  | ActStrippedPhantom : citation_action
  | ActUnverifiedTagged : citation_action

/// F#: `CitationEvent`.
type citation_event = {
  evt_variant: string;
  evt_digit: nat;
  evt_action: citation_action;
}

/// F#: `NormaliseResult`.
type normalise_result = {
  norm_text: string;
  norm_events: list citation_event;
  norm_normalisations: nat;
  norm_strips: nat;
  norm_unverified_tags: nat;
}

let superscript_to_digit (c: FStar.Char.char) : opt pos =
  if c = '¹' then OSome 1
  else if c = '²' then OSome 2
  else if c = '³' then OSome 3
  else if c = '⁴' then OSome 4
  else if c = '⁵' then OSome 5
  else if c = '⁶' then OSome 6
  else if c = '⁷' then OSome 7
  else if c = '⁸' then OSome 8
  else if c = '⁹' then OSome 9
  else ONone

let digit_to_superscript (d: pos{d <= 9}) : FStar.Char.char =
  if d = 1 then '¹'
  else if d = 2 then '²'
  else if d = 3 then '³'
  else if d = 4 then '⁴'
  else if d = 5 then '⁵'
  else if d = 6 then '⁶'
  else if d = 7 then '⁷'
  else if d = 8 then '⁸'
  else '⁹'

let ascii_digit_val (c: FStar.Char.char) : opt nat =
  if c = '0' then OSome 0
  else if c = '1' then OSome 1
  else if c = '2' then OSome 2
  else if c = '3' then OSome 3
  else if c = '4' then OSome 4
  else if c = '5' then OSome 5
  else if c = '6' then OSome 6
  else if c = '7' then OSome 7
  else if c = '8' then OSome 8
  else if c = '9' then OSome 9
  else ONone

let digit_to_ascii_char (d: nat{d < 10}) : FStar.Char.char =
  if d = 0 then '0'
  else if d = 1 then '1'
  else if d = 2 then '2'
  else if d = 3 then '3'
  else if d = 4 then '4'
  else if d = 5 then '5'
  else if d = 6 then '6'
  else if d = 7 then '7'
  else if d = 8 then '8'
  else '9'

let is_ascii_digit_char (c: FStar.Char.char) : bool = OSome? (ascii_digit_val c)
let is_superscript_char (c: FStar.Char.char) : bool = OSome? (superscript_to_digit c)
let is_numeric_char (c: FStar.Char.char) : bool = is_ascii_digit_char c || is_superscript_char c

/// Word-boundary character class `[A-Za-z0-9_]`.
let is_ascii_word (c: FStar.Char.char) : bool =
  let n = FStar.Char.int_of_char c in
  (n >= 48 && n <= 57) || (n >= 65 && n <= 90) || (n >= 97 && n <= 122) || n = 95

/// Count of numeric characters (`0..9` and `¹..⁹`) — the potential measure
/// proving `PolLenientNormalise`'s deletion-coalescing loop terminates.
let rec count_numeric_chars (cs: list FStar.Char.char) : Tot nat (decreases cs) =
  match cs with
  | [] -> 0
  | c :: rest -> (if is_numeric_char c then 1 else 0) + count_numeric_chars rest

let rec pos_to_digits_acc (n: pos) (acc: list FStar.Char.char)
  : Tot (list FStar.Char.char) (decreases n) =
  let d = n % 10 in
  let q = n / 10 in
  let c = digit_to_ascii_char d in
  if q = 0 then c :: acc
  else pos_to_digits_acc q (c :: acc)

let pos_to_digits (n: pos) : list FStar.Char.char = pos_to_digits_acc n []

/// Canonical marker character sequence for a 1-based source index.
let canonical_marker_chars (idx: pos) : list FStar.Char.char =
  if idx <= 9 then ['['; digit_to_superscript idx; ']']
  else '[' :: append (pos_to_digits idx) [']']

/// F#: `CitationNormaliser.canonicalMarker`.
let canonical_marker (idx: int) : string =
  if idx >= 1 then FStar.String.string_of_list (canonical_marker_chars idx)
  else "[" ^ Prims.string_of_int idx ^ "]"

let unverified_tag_chars : list FStar.Char.char =
  ['['; 'u'; 'n'; 'v'; 'e'; 'r'; 'i'; 'f'; 'i'; 'e'; 'd'; ']']

type parsed_digits = {
  pd_chars: list FStar.Char.char;
  pd_val: nat;
  pd_rest: list FStar.Char.char;
}

let rec take_ascii_digits_acc
  (cs: list FStar.Char.char)
  (acc_chars: list FStar.Char.char)
  (acc_val: nat)
  : Tot (r: parsed_digits{length r.pd_rest <= length cs}) (decreases cs) =
  match cs with
  | [] -> { pd_chars = rev_list acc_chars; pd_val = acc_val; pd_rest = [] }
  | c :: rest ->
    (match ascii_digit_val c with
     | OSome d -> take_ascii_digits_acc rest (c :: acc_chars) (acc_val * 10 + d)
     | ONone -> { pd_chars = rev_list acc_chars; pd_val = acc_val; pd_rest = cs })

type matched_token = {
  tok_raw: list FStar.Char.char;
  tok_digit: nat;
  tok_already_canonical: bool;
  tok_rest: list FStar.Char.char;
}

let at_word_boundary (rem: list FStar.Char.char) : bool =
  match rem with
  | [] -> true
  | c :: _ -> not (is_ascii_word c)

let is_source_word
  (c1 c2 c3 c4 c5 c6: FStar.Char.char)
  : bool =
  (c1 = 'S' || c1 = 's')
  && (c2 = 'O' || c2 = 'o')
  && (c3 = 'U' || c3 = 'u')
  && (c4 = 'R' || c4 = 'r')
  && (c5 = 'C' || c5 = 'c')
  && (c6 = 'E' || c6 = 'e')

type ws_split = {
  wss_ws: list FStar.Char.char;
  wss_rest: list FStar.Char.char;
}

let rec take_ws_chars
  (cs: list FStar.Char.char)
  (acc: list FStar.Char.char)
  : Tot (r: ws_split{length r.wss_rest <= length cs}) (decreases cs) =
  match cs with
  | [] -> { wss_ws = rev_list acc; wss_rest = [] }
  | c :: rest ->
    if is_ws c then take_ws_chars rest (c :: acc)
    else { wss_ws = rev_list acc; wss_rest = cs }

/// Try matching one citation token (`Source <ws+> <num>\b`, `[<num>]`,
/// `(<num>)`, `^<num>\b`, or bare `¹..⁹`) at the head of `cs`.
/// Every successful match consumes at least 1 character (`length tok_rest < length cs`).
#push-options "--fuel 8 --ifuel 1"
let try_match_citation_token
  (prev_is_word: bool)
  (cs: list FStar.Char.char)
  : Tot (r: opt matched_token{match r with | ONone -> True | OSome t -> length t.tok_rest < length cs}) =
  match cs with
  | [] -> ONone
  | '[' :: c1 :: rest1 ->
    (match superscript_to_digit c1 with
     | OSome d ->
       (match rest1 with
        | ']' :: rem ->
          OSome {
            tok_raw = ['['; c1; ']'];
            tok_digit = d;
            tok_already_canonical = true;
            tok_rest = rem;
          }
        | _ -> ONone)
     | ONone ->
       (match ascii_digit_val c1 with
        | OSome d0 ->
          let pd = take_ascii_digits_acc rest1 [c1] d0 in
          (match pd.pd_rest with
           | ']' :: rem ->
             let raw = '[' :: append pd.pd_chars [']'] in
             let is_canon =
               pd.pd_val >= 10 && c1 <> '0' && chars_eq pd.pd_chars (pos_to_digits pd.pd_val)
             in
             OSome {
               tok_raw = raw;
               tok_digit = pd.pd_val;
               tok_already_canonical = is_canon;
               tok_rest = rem;
             }
           | _ -> ONone)
        | ONone -> ONone))
  | '(' :: c1 :: rest1 ->
    (match superscript_to_digit c1 with
     | OSome d ->
       (match rest1 with
        | ')' :: rem ->
          OSome {
            tok_raw = ['('; c1; ')'];
            tok_digit = d;
            tok_already_canonical = false;
            tok_rest = rem;
          }
        | _ -> ONone)
     | ONone ->
       (match ascii_digit_val c1 with
        | OSome d0 ->
          let pd = take_ascii_digits_acc rest1 [c1] d0 in
          (match pd.pd_rest with
           | ')' :: rem ->
             OSome {
               tok_raw = '(' :: append pd.pd_chars [')'];
               tok_digit = pd.pd_val;
               tok_already_canonical = false;
               tok_rest = rem;
             }
           | _ -> ONone)
        | ONone -> ONone))
  | '^' :: c1 :: rest1 ->
    (match superscript_to_digit c1 with
     | OSome d ->
       if at_word_boundary rest1 then
         OSome {
           tok_raw = ['^'; c1];
           tok_digit = d;
           tok_already_canonical = false;
           tok_rest = rest1;
         }
       else ONone
     | ONone ->
       (match ascii_digit_val c1 with
        | OSome d0 ->
          let pd = take_ascii_digits_acc rest1 [c1] d0 in
          if at_word_boundary pd.pd_rest then
            OSome {
              tok_raw = '^' :: pd.pd_chars;
              tok_digit = pd.pd_val;
              tok_already_canonical = false;
              tok_rest = pd.pd_rest;
            }
          else ONone
        | ONone -> ONone))
  | c1 :: c2 :: c3 :: c4 :: c5 :: c6 :: w0 :: rest_after_w0 ->
    if not prev_is_word && is_source_word c1 c2 c3 c4 c5 c6 && is_ws w0 then
      let ws_run = take_ws_chars rest_after_w0 [w0] in
      let prefix = [c1; c2; c3; c4; c5; c6] in
      (match ws_run.wss_rest with
       | n0 :: rest_n ->
         (match superscript_to_digit n0 with
          | OSome d ->
            if at_word_boundary rest_n then
              OSome {
                tok_raw = append prefix (append ws_run.wss_ws [n0]);
                tok_digit = d;
                tok_already_canonical = false;
                tok_rest = rest_n;
              }
            else ONone
          | ONone ->
            (match ascii_digit_val n0 with
             | OSome d0 ->
               let pd = take_ascii_digits_acc rest_n [n0] d0 in
               if at_word_boundary pd.pd_rest then
                 OSome {
                   tok_raw = append prefix (append ws_run.wss_ws pd.pd_chars);
                   tok_digit = pd.pd_val;
                   tok_already_canonical = false;
                   tok_rest = pd.pd_rest;
                 }
               else ONone
             | ONone -> ONone))
       | [] -> ONone)
    else
      (match superscript_to_digit c1 with
       | OSome d ->
         OSome {
           tok_raw = [c1];
           tok_digit = d;
           tok_already_canonical = false;
           tok_rest = c2 :: c3 :: c4 :: c5 :: c6 :: w0 :: rest_after_w0;
         }
       | ONone -> ONone)
  | c1 :: rest ->
    (match superscript_to_digit c1 with
     | OSome d ->
       OSome {
         tok_raw = [c1];
         tok_digit = d;
         tok_already_canonical = false;
         tok_rest = rest;
       }
     | ONone -> ONone)
#pop-options

type scan_pass_out = {
  spo_chars: list FStar.Char.char;
  spo_events: list citation_event;
  spo_stripped: bool;
}

/// Evaluate one matched token against `source_count` and active non-`Off` policy.
type token_disposition = {
  td_replacement: list FStar.Char.char;
  td_event: opt citation_event;
  td_stripped: bool;
}

let dispose_token
  (source_count: nat)
  (strict_mode: bool)
  (raw: list FStar.Char.char)
  (digit: nat)
  (already_canonical: bool)
  : token_disposition =
  if digit >= 1 && digit <= source_count then
    let canon = canonical_marker_chars digit in
    if already_canonical then
      { td_replacement = canon; td_event = ONone; td_stripped = false }
    else
      {
        td_replacement = canon;
        td_event =
          OSome {
            evt_variant = FStar.String.string_of_list raw;
            evt_digit = digit;
            evt_action = ActNormalisedToCanonical digit;
          };
        td_stripped = false;
      }
  else if strict_mode then
    {
      td_replacement = unverified_tag_chars;
      td_event =
        OSome {
          evt_variant = FStar.String.string_of_list raw;
          evt_digit = digit;
          evt_action = ActUnverifiedTagged;
        };
      td_stripped = false;
    }
  else
    {
      td_replacement = [];
      td_event =
        OSome {
          evt_variant = FStar.String.string_of_list raw;
          evt_digit = digit;
          evt_action = ActStrippedPhantom;
        };
      td_stripped = true;
    }

/// Left-to-right single pass over `cs`.
let rec scan_citations_once
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (cs: list FStar.Char.char)
  : Tot scan_pass_out (decreases (length cs)) =
  match cs with
  | [] -> { spo_chars = []; spo_events = []; spo_stripped = false }
  | c :: rest ->
    (match try_match_citation_token prev_is_word cs with
     | OSome tok ->
       let disp =
         dispose_token source_count strict_mode tok.tok_raw tok.tok_digit tok.tok_already_canonical
       in
       let next_prev_word =
         match rev_list tok.tok_raw with
         | last_c :: _ -> is_ascii_word last_c
         | [] -> false
       in
       let tail_out = scan_citations_once source_count strict_mode next_prev_word tok.tok_rest in
       let evts =
         match disp.td_event with
         | ONone -> tail_out.spo_events
         | OSome e -> e :: tail_out.spo_events
       in
       {
         spo_chars = append disp.td_replacement tail_out.spo_chars;
         spo_events = evts;
         spo_stripped = disp.td_stripped || tail_out.spo_stripped;
       }
     | ONone ->
       let tail_out = scan_citations_once source_count strict_mode (is_ascii_word c) rest in
       {
         spo_chars = c :: tail_out.spo_chars;
         spo_events = tail_out.spo_events;
         spo_stripped = tail_out.spo_stripped;
       })

/// Fixpoint iteration for `PolLenientNormalise` deletion-coalescing (e.g.
/// `"[4(5)]"` -> `"[4]"` -> `""`), bounded explicitly by `fuel` initialized
/// to `count_numeric_chars cs + 1` (each stripped pass strictly drops at least
/// one numeric character).
let rec scan_citations_fixpoint
  (source_count: nat)
  (strict_mode: bool)
  (fuel: nat)
  (cs: list FStar.Char.char)
  (acc_events: list citation_event)
  : Tot (list FStar.Char.char & list citation_event) (decreases fuel) =
  let pass = scan_citations_once source_count strict_mode false cs in
  let evts = append acc_events pass.spo_events in
  if not pass.spo_stripped || fuel = 0 then
    (pass.spo_chars, evts)
  else
    scan_citations_fixpoint source_count strict_mode (fuel - 1) pass.spo_chars evts

let rec sum_normalisations (evts: list citation_event) : Tot nat (decreases evts) =
  match evts with
  | [] -> 0
  | e :: rest ->
    (if ActNormalisedToCanonical? e.evt_action then 1 else 0) + sum_normalisations rest

let rec sum_unverified (evts: list citation_event) : Tot nat (decreases evts) =
  match evts with
  | [] -> 0
  | e :: rest ->
    (if ActUnverifiedTagged? e.evt_action then 1 else 0) + sum_unverified rest

let rec sum_strips (evts: list citation_event) : Tot nat (decreases evts) =
  match evts with
  | [] -> 0
  | e :: rest ->
    (match e.evt_action with
     | ActStrippedPhantom -> 1
     | ActUnverifiedTagged -> 1
     | ActNormalisedToCanonical _ -> 0) + sum_strips rest

/// F#: `CitationNormaliser.normalise` (taking `sourceCount = List.length sources`).
let normalise_citations
  (source_count: nat)
  (policy: citation_policy)
  (text: string)
  : normalise_result =
  if PolOff? policy then
    {
      norm_text = text;
      norm_events = [];
      norm_normalisations = 0;
      norm_strips = 0;
      norm_unverified_tags = 0;
    }
  else
    let strict_mode = PolStrict? policy in
    let cs = FStar.String.list_of_string text in
    let (out_chars, evts) =
      scan_citations_fixpoint source_count strict_mode (count_numeric_chars cs + 1) cs []
    in
    {
      norm_text = FStar.String.string_of_list out_chars;
      norm_events = evts;
      norm_normalisations = sum_normalisations evts;
      norm_strips = sum_strips evts;
      norm_unverified_tags = sum_unverified evts;
    }

(* ───────────────────────────────────────────────────────────────────
   PART 3 — Hash-pinned `knowledge:` citation resolution
   (`src/ToolUp.KnowledgeBase.Server/Server/KnowledgeCitableReference.fs`).
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `KnowledgeReference` (`collection/doc@v#loc`).
type knowledge_ref = {
  kref_collection_id: string;
  kref_document_id: string;
  kref_version: int;
  kref_locator: int;
}

/// F#: `PinnedKnowledgeReference` (`collection/doc@v~sha256#loc`).
type pinned_knowledge_ref = {
  pref_ref: knowledge_ref;
  pref_sha256: string;
}

/// F#: closed projection of `KnowledgeCollection` + declared file hashes.
type collection_decl = {
  col_id: string;
  col_has_files: bool;
  col_has_uploads: bool;
  col_declared_hashes: list string;
}

/// F#: closed projection of `KnowledgeDocument`.
type knowledge_doc = {
  kdoc_id: string;
  kdoc_file_name: string;
  kdoc_version: int;
  kdoc_chunk_count: int;
  kdoc_content_hash: opt string;
  kdoc_is_live: bool;
  kdoc_is_uploaded_file: bool;
  kdoc_has_collection_tag: bool;
}

/// F#: `CitableReferenceResolution`.
type citable_resolution =
  | ResCurrent : file_names: list string -> citable_resolution
  | ResSuperseded : successor_ref: opt string -> citable_resolution
  | ResWithheld : policy_id: string -> citable_resolution
  | ResUnresolved : citable_resolution

let collection_policy_of (collection_id: string) : string =
  "knowledge-collection:" ^ collection_id

let render_doc_version (collection_id: string) (doc: knowledge_doc) : string =
  "knowledge:" ^ collection_id ^ "/" ^ doc.kdoc_id ^ "@" ^ Prims.string_of_int doc.kdoc_version

let render_pinned_doc_version (collection_id: string) (doc: knowledge_doc) : opt string =
  match doc.kdoc_content_hash with
  | ONone -> ONone
  | OSome h -> OSome (render_doc_version collection_id doc ^ "~" ^ h)

let rec mem_string (x: string) (xs: list string) : Tot bool (decreases xs) =
  match xs with
  | [] -> false
  | y :: rest -> if y = x then true else mem_string x rest

let rec find_collection (collections: list collection_decl) (col_id: string)
  : Tot (opt collection_decl) (decreases collections) =
  match collections with
  | [] -> ONone
  | c :: rest -> if c.col_id = col_id then OSome c else find_collection rest col_id

/// F#: `KnowledgeCitation.uploaded`.
let is_citable_upload (col: collection_decl) (doc: knowledge_doc) : bool =
  col.col_has_uploads
  && doc.kdoc_is_live
  && OSome? doc.kdoc_content_hash
  && doc.kdoc_is_uploaded_file

let rec find_upload_doc (col: collection_decl) (uploads: list knowledge_doc) (doc_id: string)
  : Tot (opt knowledge_doc) (decreases uploads) =
  match uploads with
  | [] -> ONone
  | d :: rest ->
    if d.kdoc_id = doc_id && is_citable_upload col d then OSome d
    else find_upload_doc col rest doc_id

/// F#: `KnowledgeCitation.current` for declared collection files.
let is_declared_current (col: collection_decl) (doc: knowledge_doc) : bool =
  doc.kdoc_is_live
  && doc.kdoc_has_collection_tag
  && (match doc.kdoc_content_hash with
      | ONone -> false
      | OSome h -> mem_string h col.col_declared_hashes)

let rec find_declared_doc (docs: list knowledge_doc) (doc_id: string)
  : Tot (opt knowledge_doc) (decreases docs) =
  match docs with
  | [] -> ONone
  | d :: rest ->
    if d.kdoc_id = doc_id && d.kdoc_is_live && d.kdoc_has_collection_tag then OSome d
    else find_declared_doc rest doc_id

let rec filter_current_by_filename (col: collection_decl) (file_name: string) (docs: list knowledge_doc)
  : Tot (list knowledge_doc) (decreases docs) =
  match docs with
  | [] -> []
  | d :: rest ->
    if d.kdoc_file_name = file_name && is_declared_current col d then
      d :: filter_current_by_filename col file_name rest
    else
      filter_current_by_filename col file_name rest

/// F#: `KnowledgeCitation.resolve` over closed value types.
let resolve_declared_file
  (admits_reader: string -> bool)
  (collections: list collection_decl)
  (documents: list knowledge_doc)
  (parsed: opt knowledge_ref)
  : citable_resolution =
  match parsed with
  | ONone -> ResUnresolved
  | OSome r ->
    if r.kref_version < 1 || r.kref_locator < 0 then ResUnresolved
    else
      (match find_collection collections r.kref_collection_id with
       | ONone -> ResUnresolved
       | OSome col ->
         if not col.col_has_files then ResUnresolved
         else if not (admits_reader col.col_id) then ResWithheld (collection_policy_of col.col_id)
         else
           (match find_declared_doc documents r.kref_document_id with
            | ONone -> ResUnresolved
            | OSome doc ->
              let is_cur = is_declared_current col doc in
              if r.kref_version > doc.kdoc_version then ResUnresolved
              else if is_cur && r.kref_version = doc.kdoc_version then
                if r.kref_locator < doc.kdoc_chunk_count then
                  ResCurrent [doc.kdoc_file_name]
                else
                  ResUnresolved
              else
                let succ =
                  if is_cur then OSome doc
                  else
                    (match filter_current_by_filename col doc.kdoc_file_name documents with
                     | [only] -> OSome only
                     | _ -> ONone)
                in
                let succ_ref =
                  match succ with
                  | ONone -> ONone
                  | OSome s -> OSome (render_doc_version col.col_id s)
                in
                ResSuperseded succ_ref))

/// F#: `KnowledgeCitation.resolveUpload` over closed value types.
let resolve_pinned_upload
  (admits_reader: string -> bool)
  (collections: list collection_decl)
  (uploads: list knowledge_doc)
  (parsed: opt pinned_knowledge_ref)
  : citable_resolution =
  match parsed with
  | ONone -> ResUnresolved
  | OSome pinned ->
    let r = pinned.pref_ref in
    if r.kref_version < 1 || r.kref_locator < 0 || pinned.pref_sha256 = "" then
      ResUnresolved
    else
      (match find_collection collections r.kref_collection_id with
       | ONone -> ResUnresolved
       | OSome col ->
         if not col.col_has_uploads then ResUnresolved
         else if not (admits_reader col.col_id) then ResWithheld (collection_policy_of col.col_id)
         else
           (match find_upload_doc col uploads r.kref_document_id with
            | ONone -> ResUnresolved
            | OSome doc ->
              if r.kref_version < doc.kdoc_version then
                ResSuperseded (render_pinned_doc_version col.col_id doc)
              else if r.kref_version = doc.kdoc_version
                      && doc.kdoc_content_hash = OSome pinned.pref_sha256
                      && r.kref_locator < doc.kdoc_chunk_count then
                ResCurrent [doc.kdoc_file_name]
              else
                ResUnresolved))

(* ───────────────────────────────────────────────────────────────────
   THE THEOREMS

   Everything below is ghost (`noextract_to "FSharp"` on predicates,
   erased lemmas), so Custard extraction emits only the executable
   definitions above.
   ─────────────────────────────────────────────────────────────────── *)

// ═══════════════════════════════════════════════════════════════════
// Theorem 1: `chunker_terminates_and_slices_exact`
// ═══════════════════════════════════════════════════════════════════

#push-options "--fuel 2 --ifuel 1"

let rec length_drop_chars (n: nat) (cs: list FStar.Char.char)
  : Lemma
      (ensures length (drop_chars n cs) == (if n <= length cs then length cs - n else 0))
      (decreases cs) =
  match cs with
  | [] -> ()
  | _ :: rest -> if n = 0 then () else length_drop_chars (n - 1) rest

let rec length_take_chars (n: nat) (cs: list FStar.Char.char)
  : Lemma
      (ensures length (take_chars n cs) == (if n <= length cs then n else length cs))
      (decreases cs) =
  match cs with
  | [] -> ()
  | _ :: rest -> if n = 0 then () else length_take_chars (n - 1) rest

let length_slice_chars (cs: list FStar.Char.char) (s: nat) (e: nat)
  : Lemma
      (requires s <= e /\ e <= length cs)
      (ensures length (slice_chars cs s e) == e - s) =
  length_drop_chars s cs;
  length_take_chars (e - s) (drop_chars s cs)

/// Independent specification of an exact `SourceSpan` slice in `source`.
[@@ noextract_to "FSharp"]
let span_slices_exact (source: string) (sp: source_span) : prop =
  let cs = FStar.String.list_of_string source in
  0 <= sp.span_start /\
  sp.span_start < sp.span_end /\
  sp.span_end <= length cs /\
  str_len sp.span_text == sp.span_end - sp.span_start /\
  FStar.String.list_of_string sp.span_text == slice_chars cs sp.span_start sp.span_end /\
  sp.span_text == slice_string cs sp.span_start sp.span_end /\
  span_resolves_in source sp == true

/// Every emitted `chunk_piece` carries `OSome sp` (never `ONone`) and satisfies
/// `span_slices_exact source sp`.
[@@ noextract_to "FSharp"]
let rec all_pieces_slice_exact (source: string) (pieces: list chunk_piece)
  : Tot prop (decreases pieces) =
  match pieces with
  | [] -> True
  | p :: rest ->
    (match p.piece_span with
     | ONone -> False
     | OSome sp -> span_slices_exact source sp) /\
    all_pieces_slice_exact source rest

/// Emitted `SourceSpan` start offsets progress monotonically through `source`.
[@@ noextract_to "FSharp"]
let rec spans_monotone_from (floor: nat) (pieces: list chunk_piece)
  : Tot bool (decreases pieces) =
  match pieces with
  | [] -> true
  | p :: rest ->
    (match p.piece_span with
     | ONone -> false
     | OSome sp -> floor <= sp.span_start && spans_monotone_from sp.span_start rest)

[@@ noextract_to "FSharp"]
let unit_in_bounds (len: nat) (u: text_unit) : bool =
  u.unit_start < u.unit_end && u.unit_end <= len

[@@ noextract_to "FSharp"]
let rec all_units_in_bounds (len: nat) (us: list text_unit) : Tot bool (decreases us) =
  match us with
  | [] -> true
  | u :: rest -> unit_in_bounds len u && all_units_in_bounds len rest

[@@ noextract_to "FSharp"]
let rec units_start_ordered (floor: nat) (us: list text_unit) : Tot bool (decreases us) =
  match us with
  | [] -> true
  | u :: rest -> floor <= u.unit_start && units_start_ordered u.unit_end rest

private let rec scan_non_ws_bounds
  (lo: nat)
  (idx: nat)
  (xs: list FStar.Char.char)
  (cur: opt offset_pair)
  : Lemma
      (requires
        lo <= idx /\
        (match cur with
         | ONone -> True
         | OSome p -> lo <= p.pair_start /\ p.pair_start < p.pair_end /\ p.pair_end <= idx))
      (ensures
        (match scan_non_ws idx xs cur with
         | ONone -> True
         | OSome r -> lo <= r.pair_start /\ r.pair_start < r.pair_end /\ r.pair_end <= idx + length xs))
      (decreases xs) =
  match xs with
  | [] -> ()
  | c :: rest ->
    if is_ws c then scan_non_ws_bounds lo (idx + 1) rest cur
    else
      let next =
        match cur with
        | ONone -> OSome { pair_start = idx; pair_end = idx + 1 }
        | OSome p -> OSome { pair_start = p.pair_start; pair_end = idx + 1 }
      in
      scan_non_ws_bounds lo (idx + 1) rest next

let tighten_bounds_sound (cs: list FStar.Char.char) (s: nat) (e: nat)
  : Lemma
      (ensures
        (match tighten_bounds cs s e with
         | ONone -> True
         | OSome p -> s <= p.pair_start /\ p.pair_start < p.pair_end /\ p.pair_end <= e /\ e <= length cs)) =
  if e <= s || e > length cs then ()
  else (
    length_slice_chars cs s e;
    scan_non_ws_bounds s s (slice_chars cs s e) ONone
  )

private let rec scan_words_sound
  (cs: list FStar.Char.char)
  (floor: nat)
  (idx: nat)
  (xs: list FStar.Char.char)
  (open_start: opt nat)
  : Lemma
      (requires
        floor <= idx /\
        idx + length xs <= length cs /\
        (match open_start with
         | ONone -> True
         | OSome ws -> floor <= ws /\ ws < idx))
      (ensures
        all_units_in_bounds (length cs) (scan_words cs idx xs open_start) /\
        units_start_ordered floor (scan_words cs idx xs open_start))
      (decreases xs) =
  match xs with
  | [] ->
    assert_norm (all_units_in_bounds (length cs) [] == true);
    assert_norm (units_start_ordered floor [] == true);
    assert_norm (units_start_ordered idx [] == true)
  | c :: rest ->
    if is_word_sep c then
      (match open_start with
       | ONone -> scan_words_sound cs floor (idx + 1) rest ONone
       | OSome ws -> scan_words_sound cs idx (idx + 1) rest ONone)
    else
      (match open_start with
       | ONone -> scan_words_sound cs floor (idx + 1) rest (OSome idx)
       | OSome ws -> scan_words_sound cs floor (idx + 1) rest (OSome ws))

let words_with_offsets_sound (cs: list FStar.Char.char) (from_idx: nat) (until_idx: nat)
  : Lemma
      (ensures
        all_units_in_bounds (length cs) (words_with_offsets cs from_idx until_idx) /\
        (until_idx <= length cs ==>
          units_start_ordered from_idx (words_with_offsets cs from_idx until_idx))) =
  if until_idx <= from_idx || until_idx > length cs then ()
  else (
    length_slice_chars cs from_idx until_idx;
    scan_words_sound cs from_idx from_idx (slice_chars cs from_idx until_idx) ONone
  )

private let units_ordered_upper_bound (floor: nat) (hi: nat) (us: list text_unit)
  : Lemma
      (requires
        units_start_ordered floor us /\
        all_units_in_bounds hi us)
      (ensures floor <= hi \/ Nil? us) =
  match us with
  | [] -> ()
  | _ :: _ -> ()

private let rec scan_words_upper
  (cs: list FStar.Char.char)
  (until_idx: nat)
  (idx: nat)
  (xs: list FStar.Char.char)
  (open_start: opt nat)
  : Lemma
      (requires
        idx + length xs == until_idx /\
        until_idx <= length cs /\
        (match open_start with
         | ONone -> True
         | OSome ws -> ws < idx))
      (ensures all_units_in_bounds until_idx (scan_words cs idx xs open_start))
      (decreases xs) =
  match xs with
  | [] ->
    assert_norm (all_units_in_bounds until_idx [] == true)
  | c :: rest ->
    if is_word_sep c then scan_words_upper cs until_idx (idx + 1) rest ONone
    else
      (match open_start with
       | ONone -> scan_words_upper cs until_idx (idx + 1) rest (OSome idx)
       | OSome ws -> scan_words_upper cs until_idx (idx + 1) rest (OSome ws))

let words_with_offsets_within (cs: list FStar.Char.char) (from_idx: nat) (until_idx: nat)
  : Lemma
      (requires until_idx <= length cs)
      (ensures
        all_units_in_bounds until_idx (words_with_offsets cs from_idx until_idx) /\
        units_start_ordered from_idx (words_with_offsets cs from_idx until_idx)) =
  if until_idx <= from_idx then ()
  else (
    length_slice_chars cs from_idx until_idx;
    scan_words_sound cs from_idx from_idx (slice_chars cs from_idx until_idx) ONone;
    scan_words_upper cs until_idx from_idx (slice_chars cs from_idx until_idx) ONone
  )

private let rec consume_ws_run_idx (idx: nat) (xs: list FStar.Char.char)
  : Lemma
      (ensures
        idx <= (consume_ws_run idx xs).ws_next_idx /\
        (consume_ws_run idx xs).ws_next_idx + length (consume_ws_run idx xs).ws_after == idx + length xs)
      (decreases xs) =
  match xs with
  | [] -> ()
  | c :: rest -> if is_ws c then consume_ws_run_idx (idx + 1) rest else ()

[@@ noextract_to "FSharp"]
let rec gaps_ordered (floor: nat) (hi: nat) (gs: list offset_pair) : Tot bool (decreases gs) =
  match gs with
  | [] -> true
  | g :: rest -> floor <= g.pair_start && g.pair_start <= g.pair_end && g.pair_end <= hi && gaps_ordered g.pair_end hi rest

#push-options "--fuel 2 --ifuel 1"
private let rec scan_sentence_gaps_ordered
  (idx: nat)
  (prev_term: bool)
  (cursor: nat)
  (xs: list FStar.Char.char)
  : Lemma
      (requires cursor <= idx)
      (ensures gaps_ordered cursor (idx + length xs) (scan_sentence_gaps idx prev_term cursor xs))
      (decreases (length xs)) =
  match xs with
  | [] -> ()
  | c :: rest ->
    if prev_term && is_ws c then (
      consume_ws_run_idx (idx + 1) rest;
      let run = consume_ws_run (idx + 1) rest in
      match run.ws_after with
      | next_c :: _ ->
        if is_sent_starter next_c then
          scan_sentence_gaps_ordered run.ws_next_idx false run.ws_next_idx run.ws_after
        else
          scan_sentence_gaps_ordered run.ws_next_idx false cursor run.ws_after
      | [] ->
        scan_sentence_gaps_ordered run.ws_next_idx false cursor run.ws_after
    ) else
      scan_sentence_gaps_ordered (idx + 1) (is_sent_term c) cursor rest
#pop-options

private let units_start_ordered_weaken (f1 f2: nat) (us: list text_unit)
  : Lemma
      (requires f1 <= f2 /\ units_start_ordered f2 us)
      (ensures units_start_ordered f1 us) =
  match us with
  | [] -> ()
  | _ :: _ -> ()

private let rec gaps_to_units_sound
  (cs: list FStar.Char.char)
  (floor: nat)
  (gaps: list offset_pair)
  : Lemma
      (requires gaps_ordered floor (length cs) gaps)
      (ensures
        all_units_in_bounds (length cs) (gaps_to_units cs gaps) /\
        units_start_ordered floor (gaps_to_units cs gaps))
      (decreases gaps) =
  match gaps with
  | [] -> ()
  | g :: rest ->
    gaps_to_units_sound cs g.pair_end rest;
    if g.pair_end <= g.pair_start || g.pair_end > length cs then
      units_start_ordered_weaken floor g.pair_end (gaps_to_units cs rest)
    else (
      tighten_bounds_sound cs g.pair_start g.pair_end;
      match tighten_bounds cs g.pair_start g.pair_end with
      | ONone -> units_start_ordered_weaken floor g.pair_end (gaps_to_units cs rest)
      | OSome p -> units_start_ordered_weaken p.pair_end g.pair_end (gaps_to_units cs rest)
    )

let split_sentences_sound (text: string)
  : Lemma
      (ensures
        (let cs = FStar.String.list_of_string text in
         all_units_in_bounds (length cs) (split_sentences_with_offsets text) /\
         units_start_ordered 0 (split_sentences_with_offsets text))) =
  if is_null_or_whitespace text then ()
  else (
    let cs = FStar.String.list_of_string text in
    scan_sentence_gaps_ordered 0 false 0 cs;
    gaps_to_units_sound cs 0 (scan_sentence_gaps 0 false 0 cs)
  )

private let rec all_units_in_bounds_weaken (lo hi: nat) (us: list text_unit)
  : Lemma
      (requires lo <= hi /\ all_units_in_bounds lo us)
      (ensures all_units_in_bounds hi us)
      (decreases us) =
  match us with
  | [] -> ()
  | _ :: rest -> all_units_in_bounds_weaken lo hi rest

private let rec all_units_in_bounds_append (len: nat) (xs ys: list text_unit)
  : Lemma
      (requires all_units_in_bounds len xs /\ all_units_in_bounds len ys)
      (ensures all_units_in_bounds len (append xs ys))
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> all_units_in_bounds_append len rest ys

private let rec units_ordered_append (floor mid: nat) (xs ys: list text_unit)
  : Lemma
      (requires
        units_start_ordered floor xs /\
        all_units_in_bounds mid xs /\
        floor <= mid /\
        units_start_ordered mid ys)
      (ensures units_start_ordered floor (append xs ys))
      (decreases xs) =
  match xs with
  | [] -> units_start_ordered_weaken floor mid ys
  | u :: rest -> units_ordered_append u.unit_end mid rest ys

let rec expand_oversized_sound
  (max_tokens: int)
  (count_tokens: string -> nat)
  (cs: list FStar.Char.char)
  (floor: nat)
  (us: list text_unit)
  : Lemma
      (requires all_units_in_bounds (length cs) us /\ units_start_ordered floor us)
      (ensures
        all_units_in_bounds (length cs) (expand_oversized_units max_tokens count_tokens cs us) /\
        units_start_ordered floor (expand_oversized_units max_tokens count_tokens cs us))
      (decreases us) =
  match us with
  | [] -> ()
  | u :: rest ->
    expand_oversized_sound max_tokens count_tokens cs u.unit_end rest;
    let tail_exp = expand_oversized_units max_tokens count_tokens cs rest in
    if count_tokens u.unit_text > max_tokens then (
      words_with_offsets_within cs u.unit_start u.unit_end;
      let ws = words_with_offsets cs u.unit_start u.unit_end in
      if Nil? ws then ()
      else (
        all_units_in_bounds_weaken u.unit_end (length cs) ws;
        all_units_in_bounds_append (length cs) ws tail_exp;
        units_start_ordered_weaken floor u.unit_start ws;
        units_ordered_append floor u.unit_end ws tail_exp
      )
    ) else ()

private let rec min_unit_start_props (len floor cur: nat) (us: list text_unit)
  : Lemma
      (requires floor <= cur /\ units_start_ordered cur us /\ all_units_in_bounds len us)
      (ensures min_unit_start cur us == cur /\ floor <= min_unit_start cur us)
      (decreases us) =
  match us with
  | [] -> ()
  | u :: rest ->
    units_start_ordered_weaken cur u.unit_end rest;
    min_unit_start_props len floor cur rest

private let rec min_unit_start_le (cur: nat) (us: list text_unit)
  : Lemma (ensures min_unit_start cur us <= cur) (decreases us) =
  match us with
  | [] -> ()
  | u :: rest ->
    let next = if u.unit_start < cur then u.unit_start else cur in
    min_unit_start_le next rest

private let rec max_unit_end_bounds (len cur: nat) (us: list text_unit)
  : Lemma
      (requires cur <= len /\ all_units_in_bounds len us)
      (ensures cur <= max_unit_end cur us /\ max_unit_end cur us <= len)
      (decreases us) =
  match us with
  | [] -> ()
  | u :: rest ->
    let next = if u.unit_end > cur then u.unit_end else cur in
    max_unit_end_bounds len next rest

private let span_exact_at (source: string) (s: nat) (e: nat)
  : Lemma
      (requires
        s < e /\
        e <= length (FStar.String.list_of_string source))
      (ensures
        span_slices_exact
          source
          ({ span_start = s;
             span_end = e;
             span_text = slice_string (FStar.String.list_of_string source) s e })) =
  let cs = FStar.String.list_of_string source in
  let txt = slice_string cs s e in
  FStar.String.list_of_string_of_list (slice_chars cs s e);
  length_slice_chars cs s e

private let piece_of_nonempty_units_sound
  (source: string)
  (floor: nat)
  (u0: text_unit)
  (rest: list text_unit)
  : Lemma
      (requires
        (let len = length (FStar.String.list_of_string source) in
         unit_in_bounds len u0 /\
         all_units_in_bounds len rest /\
         floor <= u0.unit_start /\
         units_start_ordered u0.unit_end rest))
      (ensures
        (let cs = FStar.String.list_of_string source in
         let p = piece_of_nonempty_units cs u0 rest in
         match p.piece_span with
         | ONone -> False
         | OSome sp ->
           span_slices_exact source sp /\
           sp.span_start == u0.unit_start /\
           floor <= sp.span_start)) =
  let cs = FStar.String.list_of_string source in
  let len = length cs in
  units_start_ordered_weaken u0.unit_start u0.unit_end rest;
  min_unit_start_props len floor u0.unit_start rest;
  max_unit_end_bounds len u0.unit_end rest;
  let s = min_unit_start u0.unit_start rest in
  let e = max_unit_end u0.unit_end rest in
  span_exact_at source s e

/// Suffix relation: `ys` is a suffix of `xs` (`exists prefix. append prefix ys == xs`).
[@@ noextract_to "FSharp"]
let rec is_suffix (#a: Type0) (ys: list a) (xs: list a) : Tot prop (decreases xs) =
  ys == xs \/
  (match xs with
   | [] -> False
   | _ :: rest -> is_suffix ys rest)

private let is_suffix_cons_r (#a: Type0) (ys: list a) (x: a) (xs: list a)
  : Lemma (requires is_suffix ys xs) (ensures is_suffix ys (x :: xs)) = ()

private let rec rev_acc_InBounds (len: nat) (xs acc: list text_unit)
  : Lemma
      (requires all_units_in_bounds len xs /\ all_units_in_bounds len acc)
      (ensures all_units_in_bounds len (rev_acc xs acc))
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> rev_acc_InBounds len rest (Cons?.hd xs :: acc)

private let rec append_assoc (#a: Type0) (l1 l2 l3: list a)
  : Lemma (ensures append (append l1 l2) l3 == append l1 (append l2 l3)) (decreases l1) =
  match l1 with
  | [] -> ()
  | _ :: r -> append_assoc r l2 l3

private let rec append_nil_r (#a: Type0) (xs: list a)
  : Lemma (ensures append xs [] == xs) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: r -> append_nil_r r

private let append_singleton (#a: Type0) (x: a) (ys: list a)
  : Lemma (ensures append [x] ys == x :: ys) = ()

/// `rev_acc xs acc` paired with `collect_seed_rev`: any collected `acc`
/// starting from `rev_acc cur []` is a suffix of `cur`!
private let rec rev_acc_append (#a: Type0) (xs acc: list a)
  : Lemma (ensures rev_acc xs acc == append (rev_acc xs []) acc) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    rev_acc_append rest (x :: acc);
    rev_acc_append rest [x];
    append_assoc (rev_acc rest []) [x] acc

private let rec rev_snoc (#a: Type0) (ys: list a) (z: a)
  : Lemma (ensures rev_list (append ys [z]) == z :: rev_list ys) (decreases ys) =
  match ys with
  | [] -> ()
  | y :: yr ->
    rev_acc_append (append yr [z]) [y];
    rev_snoc yr z;
    rev_acc_append yr [y]

private let rec rev_rev (#a: Type0) (xs: list a)
  : Lemma (ensures rev_list (rev_list xs) == xs) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    rev_acc_append rest [x];
    rev_snoc (rev_list rest) x;
    rev_rev rest

private let rec suffix_of_append (#a: Type0) (p s: list a)
  : Lemma (ensures is_suffix s (append p s)) (decreases p) =
  match p with
  | [] -> ()
  | _ :: r -> suffix_of_append r s

private let rec collect_seed_rev_is_suffix
  (budget: nat)
  (count_tokens: string -> nat)
  (rev_cur: list text_unit)
  (acc: list text_unit)
  (acc_tokens: nat)
  : Lemma
      (ensures is_suffix (collect_seed_rev budget count_tokens rev_cur acc acc_tokens).seed_units (append (rev_list rev_cur) acc))
      (decreases rev_cur) =
  if acc_tokens >= budget then
    suffix_of_append (rev_list rev_cur) acc
  else
    match rev_cur with
    | [] -> ()
    | u :: rest ->
      rev_acc_append rest [u];
      append_assoc (rev_list rest) [u] acc;
      collect_seed_rev_is_suffix budget count_tokens rest (u :: acc) (acc_tokens + count_tokens u.unit_text)

private let seed_is_suffix_of_cur
  (budget: nat)
  (count_tokens: string -> nat)
  (cur: list text_unit)
  : Lemma
      (ensures is_suffix (collect_seed_rev budget count_tokens (rev_list cur) [] 0).seed_units cur) =
  collect_seed_rev_is_suffix budget count_tokens (rev_list cur) [] 0;
  rev_rev cur;
  append_nil_r cur

private let rec suffix_preserves_bounds_and_order
  (len: nat)
  (floor: nat)
  (ys xs: list text_unit)
  : Lemma
      (requires
        is_suffix ys xs /\
        all_units_in_bounds len xs /\
        units_start_ordered floor xs)
      (ensures
        all_units_in_bounds len ys /\
        units_start_ordered floor ys)
      (decreases xs) =
  if ys = xs then ()
  else
    match xs with
    | [] -> ()
    | x :: rest ->
      units_start_ordered_weaken floor x.unit_end rest;
      suffix_preserves_bounds_and_order len floor ys rest

[@@ noextract_to "FSharp"]
let rec units_all_end_le (bound: nat) (us: list text_unit) : Tot bool (decreases us) =
  match us with
  | [] -> true
  | u :: rest -> u.unit_end <= bound && units_all_end_le bound rest

private let rec units_ordered_end_le_next
  (len floor next_start: nat)
  (xs: list text_unit)
  (next_u: text_unit)
  (rest: list text_unit)
  : Lemma
      (requires
        all_units_in_bounds len (append xs (next_u :: rest)) /\
        units_start_ordered floor (append xs (next_u :: rest)) /\
        next_u.unit_start == next_start)
      (ensures
        units_start_ordered floor xs /\
        all_units_in_bounds next_start xs /\
        units_start_ordered next_start (next_u :: rest))
      (decreases xs) =
  match xs with
  | [] -> ()
  | x :: xr ->
    units_ordered_end_le_next len x.unit_end next_start xr next_u rest;
    let rec first_ge (f: nat) (ys: list text_unit)
      : Lemma
          (requires
            all_units_in_bounds len (append ys (next_u :: rest)) /\
            units_start_ordered f (append ys (next_u :: rest)))
          (ensures f <= next_u.unit_start)
          (decreases ys) =
      match ys with
      | [] -> ()
      | y :: yr -> first_ge y.unit_end yr
    in
    first_ge x.unit_end xr

private let rec suffix_preserves_in_bounds (bound: nat) (ys xs: list text_unit)
  : Lemma
      (requires is_suffix ys xs /\ all_units_in_bounds bound xs)
      (ensures all_units_in_bounds bound ys)
      (decreases xs) =
  if ys = xs then ()
  else
    match xs with
    | [] -> ()
    | _ :: rest -> suffix_preserves_in_bounds bound ys rest

private let rec split_in_bounds_append (len: nat) (xs ys: list text_unit)
  : Lemma
      (requires all_units_in_bounds len (append xs ys))
      (ensures all_units_in_bounds len xs /\ all_units_in_bounds len ys)
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: r -> split_in_bounds_append len r ys

#push-options "--fuel 2 --ifuel 1"
private let rec pack_units_loop_sound
  (cfg: chunking_config)
  (count_tokens: string -> nat)
  (source: string)
  (floor: nat)
  (cur: list text_unit)
  (cur_tokens: nat)
  (rem: list text_unit)
  : Lemma
      (requires
        (let len = length (FStar.String.list_of_string source) in
         all_units_in_bounds len (append cur rem) /\
         units_start_ordered floor (append cur rem)))
      (ensures
        (let cs = FStar.String.list_of_string source in
         let out = pack_units_loop cfg count_tokens cs cur cur_tokens rem in
         all_pieces_slice_exact source out /\
         spans_monotone_from floor out))
      (decreases rem) =
  let cs = FStar.String.list_of_string source in
  let len = length cs in
  match rem with
  | [] ->
    append_nil_r cur;
    (match cur with
     | [] -> ()
     | u0 :: crest -> piece_of_nonempty_units_sound source floor u0 crest)
  | u :: rest ->
    let ut = count_tokens u.unit_text in
    (match cur with
     | [] ->
       pack_units_loop_sound cfg count_tokens source floor [u] ut rest
     | u0 :: crest ->
       if cur_tokens + ut > cfg.cfg_max_tokens then (
         units_ordered_end_le_next len floor u.unit_start cur u rest;
         split_in_bounds_append len cur (u :: rest);
         piece_of_nonempty_units_sound source floor u0 crest;
         if cfg.cfg_overlap_tokens > 0 then (
           seed_is_suffix_of_cur cfg.cfg_overlap_tokens count_tokens cur;
           let sd = (collect_seed_rev cfg.cfg_overlap_tokens count_tokens (rev_list cur) [] 0).seed_units in
           suffix_preserves_bounds_and_order len u0.unit_start sd cur;
           suffix_preserves_in_bounds u.unit_start sd cur;
           units_ordered_append u0.unit_start u.unit_start sd (u :: rest);
           all_units_in_bounds_append len sd (u :: rest);
           append_assoc sd [u] rest;
           pack_units_loop_sound
             cfg
             count_tokens
             source
             u0.unit_start
             (append sd [u])
             ((collect_seed_rev cfg.cfg_overlap_tokens count_tokens (rev_list cur) [] 0).seed_tokens + ut)
             rest
         ) else (
           pack_units_loop_sound cfg count_tokens source u0.unit_start [u] ut rest
         )
       ) else (
         append_assoc cur [u] rest;
         pack_units_loop_sound cfg count_tokens source floor (append cur [u]) (cur_tokens + ut) rest
       ))
#pop-options

private let rec filter_preserves_exact_and_monotone
  (source: string)
  (pred: chunk_piece -> bool)
  (floor: nat)
  (pieces: list chunk_piece)
  : Lemma
      (requires all_pieces_slice_exact source pieces /\ spans_monotone_from floor pieces)
      (ensures
        all_pieces_slice_exact source (filter_list pred pieces) /\
        spans_monotone_from floor (filter_list pred pieces))
      (decreases pieces) =
  match pieces with
  | [] -> ()
  | p :: rest ->
    (match p.piece_span with
     | ONone -> ()
     | OSome sp ->
       filter_preserves_exact_and_monotone source pred sp.span_start rest;
       let monotone_weaken (f1 f2: nat) (ps: list chunk_piece)
         : Lemma (requires f1 <= f2 /\ spans_monotone_from f2 ps)
                 (ensures spans_monotone_from f1 ps) =
         match ps with | [] -> () | _ -> ()
       in
       if pred p then ()
       else monotone_weaken floor sp.span_start (filter_list pred rest))

///Strict overlap progress witness: whenever `valid_chunking_config cfg` holds
///(`0 <= OverlapTokens < MaxTokens`) and a flushed multi-unit window `u0 :: crest`
///has `sum_tokens crest >= cfg.cfg_overlap_tokens` (for instance, any full
///`MaxTokens` window whose first unit has `tokens <= MaxTokens - OverlapTokens`),
///`collect_seed_rev` drops `u0`, strictly advancing the next window's start offset.
[@@ noextract_to "FSharp"]
let rec sum_unit_tokens (count_tokens: string -> nat) (us: list text_unit) : Tot nat (decreases us) =
  match us with
  | [] -> 0
  | u :: rest -> count_tokens u.unit_text + sum_unit_tokens count_tokens rest

private let rec sum_tokens_rev_acc (count_tokens: string -> nat) (xs acc: list text_unit)
  : Lemma
      (ensures sum_unit_tokens count_tokens (rev_acc xs acc) == sum_unit_tokens count_tokens xs + sum_unit_tokens count_tokens acc)
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> sum_tokens_rev_acc count_tokens rest (Cons?.hd xs :: acc)

private let rec collect_seed_within_prefix
  (budget: nat)
  (count_tokens: string -> nat)
  (xs tail_rev acc: list text_unit)
  (acc_tokens: nat)
  : Lemma
      (requires acc_tokens + sum_unit_tokens count_tokens xs >= budget)
      (ensures
        collect_seed_rev budget count_tokens (append xs tail_rev) acc acc_tokens ==
        collect_seed_rev budget count_tokens xs acc acc_tokens)
      (decreases xs) =
  if acc_tokens >= budget then ()
  else
    match xs with
    | [] -> ()
    | u :: rest ->
      collect_seed_within_prefix budget count_tokens rest tail_rev (u :: acc) (acc_tokens + count_tokens u.unit_text)

let overlap_seed_drops_head_when_tail_covers
  (cfg: chunking_config)
  (count_tokens: string -> nat)
  (u0: text_unit)
  (crest: list text_unit)
  : Lemma
      (requires
        valid_chunking_config cfg /\
        sum_unit_tokens count_tokens crest >= cfg.cfg_overlap_tokens)
      (ensures
        is_suffix
          (collect_seed_rev cfg.cfg_overlap_tokens count_tokens (rev_list (u0 :: crest)) [] 0).seed_units
          crest) =
  rev_acc_append crest [u0];
  sum_tokens_rev_acc count_tokens crest [];
  collect_seed_within_prefix cfg.cfg_overlap_tokens count_tokens (rev_list crest) [u0] [] 0;
  seed_is_suffix_of_cur cfg.cfg_overlap_tokens count_tokens crest

/// **`chunker_terminates_and_slices_exact` (Headline Theorem 1).**
/// Under `valid_chunking_config cfg` (`1 <= MinTokens <= MaxTokens` and
/// `0 <= OverlapTokens < MaxTokens`), for any token counter and any input
/// string `source`, `split_by_tokens_with_spans` terminates totally and every
/// emitted `chunk_piece` carries `OSome sp` satisfying
/// `0 <= sp.span_start < sp.span_end <= str_len source`,
/// `slice_string (list_of_string source) sp.span_start sp.span_end == sp.span_text`,
/// `span_resolves_in source sp == true`, and monotone non-decreasing
/// `span_start` ordering across the document.
#push-options "--fuel 2 --ifuel 1"
let chunker_terminates_and_slices_exact
  (cfg: chunking_config)
  (count_tokens: string -> nat)
  (source: string)
  : Lemma
      (requires valid_chunking_config cfg)
      (ensures
        (let pieces = split_by_tokens_with_spans cfg count_tokens source in
         all_pieces_slice_exact source pieces /\
         spans_monotone_from 0 pieces /\
         (is_null_or_whitespace source ==> pieces == []) /\
         (count_tokens source < cfg.cfg_min_tokens ==> pieces == []))) =
  if is_null_or_whitespace source then ()
  else
    let total_tokens = count_tokens source in
    let cs = FStar.String.list_of_string source in
    if total_tokens < cfg.cfg_min_tokens then ()
    else if total_tokens <= cfg.cfg_max_tokens then (
      tighten_bounds_sound cs 0 (length cs);
      match tighten_bounds cs 0 (length cs) with
      | ONone -> ()
      | OSome p -> span_exact_at source p.pair_start p.pair_end
    ) else (
      split_sentences_sound source;
      words_with_offsets_sound cs 0 (length cs);
      let sentences = split_sentences_with_offsets source in
      let base_units = if Nil? sentences then words_with_offsets cs 0 (length cs) else sentences in
      expand_oversized_sound cfg.cfg_max_tokens count_tokens cs 0 base_units;
      let expanded = expand_oversized_units cfg.cfg_max_tokens count_tokens cs base_units in
      pack_units_loop_sound cfg count_tokens source 0 [] 0 expanded;
      let raw_chunks = pack_units_loop cfg count_tokens cs [] 0 expanded in
      let n_raw = length raw_chunks in
      filter_preserves_exact_and_monotone
        source
        (keep_raw_chunk count_tokens cfg.cfg_min_tokens n_raw)
        0
        raw_chunks
    )
#pop-options

/// Constructive go-red refutation witness 1: an off-by-one span end (`e + 1`)
/// at the end of `"alpha"` violates `span_resolves_in` and `span_slices_exact`.
let off_by_one_span_end_unsound_witness ()
  : Lemma
      (ensures
        (let src = "alpha" in
         let cs = FStar.String.list_of_string src in
         let len = length cs in
         let mutant_span : source_span =
           { span_start = 0; span_end = len + 1; span_text = src }
         in
         create_source_span src 0 (len + 1) == ONone /\
         span_resolves_in src mutant_span == false /\
         ~(span_slices_exact src mutant_span))) =
  assert_norm (length (FStar.String.list_of_string "alpha") = 5);
  assert_norm (create_source_span "alpha" 0 6 == ONone);
  assert_norm (span_resolves_in "alpha" ({ span_start = 0; span_end = 6; span_text = "alpha" }) == false)

#pop-options

// ═══════════════════════════════════════════════════════════════════
// Theorem 2: `normaliser_eliminates_phantoms`
// ═══════════════════════════════════════════════════════════════════

#push-options "--fuel 2 --ifuel 1"

/// Independent character-level phantom & stray-superscript detector:
/// defined WITHOUT calling `try_match_citation_token`, `scan_citations_once`,
/// or `normalise_citations`.
///
/// Checks two properties everywhere in `cs`:
///   1. Every bracketed marker `[¹]..[⁹]` or `[<ascii_digits>]` has an index
///      `1 <= i <= source_count` in canonical form (`1..9` as superscript,
///      `>= 10` as non-zero-prefixed canonical digits).
///   2. No Unicode superscript `¹..⁹` appears outside a valid in-range `[ⁱ]`
///      bracketed marker (so bare `⁴`, `(⁴)`, `^⁴`, `[⁴`, and out-of-range
///      `[⁴]` over 3 sources are all rejected).
[@@ noextract_to "FSharp"]
let rec mem_char (c: FStar.Char.char) (xs: list FStar.Char.char) : Tot bool (decreases xs) =
  match xs with
  | [] -> false
  | x :: r -> c = x || mem_char c r

#push-options "--fuel 3 --ifuel 1"
[@@ noextract_to "FSharp"]
let rec no_phantom_markers_in_chars (source_count: nat) (cs: list FStar.Char.char)
  : Tot bool (decreases (length cs)) =
  match cs with
  | [] -> true
  | '[' :: c1 :: rest1 ->
    (match superscript_to_digit c1 with
     | OSome d ->
       (match rest1 with
        | ']' :: rem -> d >= 1 && d <= source_count && no_phantom_markers_in_chars source_count rem
        | _ -> false)
     | ONone ->
       (match ascii_digit_val c1 with
        | OSome d0 ->
          let pd = take_ascii_digits_acc rest1 [c1] d0 in
          (match pd.pd_rest with
           | ']' :: rem ->
             pd.pd_val >= 10
             && pd.pd_val <= source_count
             && c1 <> '0'
             && chars_eq pd.pd_chars (pos_to_digits pd.pd_val)
             && no_phantom_markers_in_chars source_count rem
           | _ -> no_phantom_markers_in_chars source_count (c1 :: rest1))
        | ONone -> no_phantom_markers_in_chars source_count (c1 :: rest1)))
  | c :: rest ->
    not (is_superscript_char c) && no_phantom_markers_in_chars source_count rest
#pop-options

private let rec count_numeric_append (xs ys: list FStar.Char.char)
  : Lemma
      (ensures count_numeric_chars (append xs ys) == count_numeric_chars xs + count_numeric_chars ys)
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> count_numeric_append rest ys

private let rec rev_acc_count_numeric (xs acc: list FStar.Char.char)
  : Lemma
      (ensures count_numeric_chars (rev_acc xs acc) == count_numeric_chars xs + count_numeric_chars acc)
      (decreases xs) =
  match xs with
  | [] -> ()
  | c :: rest -> rev_acc_count_numeric rest (c :: acc)

private let digit_to_ascii_is_digit (d: nat{d < 10})
  : Lemma (ascii_digit_val (digit_to_ascii_char d) == OSome d /\ is_numeric_char (digit_to_ascii_char d)) = ()

private let digit_to_sup_roundtrip (d: pos{d <= 9})
  : Lemma (superscript_to_digit (digit_to_superscript d) == OSome d /\ is_numeric_char (digit_to_superscript d)) = ()

private let rec pow10 (k: nat) : Tot pos (decreases k) =
  if k = 0 then 1 else 10 * pow10 (k - 1)

private let rec pos_to_digits_acc_lower_bound (n: pos) (acc: list FStar.Char.char)
  : Lemma
      (ensures
        length (pos_to_digits_acc n acc) == length (pos_to_digits_acc n []) + length acc /\
        length (pos_to_digits_acc n []) >= 1 /\
        n >= pow10 (length (pos_to_digits_acc n []) - 1))
      (decreases n) =
  let d = n % 10 in
  let q = n / 10 in
  if q = 0 then ()
  else (
    assert (n >= 10 * q);
    pos_to_digits_acc_lower_bound q (digit_to_ascii_char d :: acc);
    pos_to_digits_acc_lower_bound q [digit_to_ascii_char d]
  )

private let rec pos_to_digits_acc_len (n: pos) (acc: list FStar.Char.char)
  : Lemma
      (ensures count_numeric_chars (pos_to_digits_acc n acc) == length (pos_to_digits_acc n []) + count_numeric_chars acc)
      (decreases n) =
  let d = n % 10 in
  let q = n / 10 in
  digit_to_ascii_is_digit d;
  if q = 0 then ()
  else (
    pos_to_digits_acc_lower_bound q [digit_to_ascii_char d];
    pos_to_digits_acc_len q (digit_to_ascii_char d :: acc);
    pos_to_digits_acc_len q [digit_to_ascii_char d]
  )

private let rec rev_acc_len (#a: Type0) (xs ys: list a)
  : Lemma (ensures length (rev_acc xs ys) == length xs + length ys) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: r -> rev_acc_len r (x :: ys)

private let rec take_ascii_digits_val_bound
  (cs: list FStar.Char.char)
  (acc_chars: list FStar.Char.char)
  (acc_val: nat)
  : Lemma
      (requires
        acc_val < pow10 (length acc_chars) /\
        count_numeric_chars acc_chars == length acc_chars)
      (ensures
        (let pd = take_ascii_digits_acc cs acc_chars acc_val in
         pd.pd_val < pow10 (length pd.pd_chars) /\
         count_numeric_chars pd.pd_chars == length pd.pd_chars /\
         length pd.pd_chars >= length acc_chars))
      (decreases cs) =
  match cs with
  | [] ->
    rev_acc_len acc_chars [];
    rev_acc_count_numeric acc_chars []
  | c :: rest ->
    (match ascii_digit_val c with
     | OSome d ->
       assert (is_numeric_char c);
       assert (pow10 (length (c :: acc_chars)) == 10 * pow10 (length acc_chars));
       take_ascii_digits_val_bound rest (c :: acc_chars) (acc_val * 10 + d)
     | ONone ->
       rev_acc_len acc_chars [];
       rev_acc_count_numeric acc_chars [])

private let rec pow10_monotone (a b: nat)
  : Lemma (requires a < b) (ensures pow10 a < pow10 b) (decreases (b - a)) =
  if a + 1 = b then ()
  else pow10_monotone (a + 1) b

private let digits_len_le_parsed (n: pos) (k: pos)
  : Lemma (requires n < pow10 k) (ensures length (pos_to_digits n) <= k) =
  pos_to_digits_acc_lower_bound n [];
  let m = length (pos_to_digits n) in
  if m - 1 >= k then pow10_monotone k (m - 1) else ()

#push-options "--fuel 4 --ifuel 1"
private let canonical_marker_numeric_count (idx: pos)
  : Lemma
      (ensures
        count_numeric_chars (canonical_marker_chars idx) ==
        (if idx <= 9 then 1 else length (pos_to_digits idx))) =
  if idx <= 9 then (
    digit_to_sup_roundtrip idx;
    assert_norm (not (is_numeric_char '['));
    assert_norm (not (is_numeric_char ']'))
  ) else (
    pos_to_digits_acc_len idx [];
    count_numeric_append (pos_to_digits idx) [']'];
    assert_norm (not (is_numeric_char '['));
    assert_norm (not (is_numeric_char ']'))
  )
#pop-options

#push-options "--fuel 7 --ifuel 1"
private let append_6_chars (x1 x2 x3 x4 x5 x6: FStar.Char.char) (ys: list FStar.Char.char)
  : Lemma (ensures append [x1; x2; x3; x4; x5; x6] ys == x1 :: x2 :: x3 :: x4 :: x5 :: x6 :: ys) = ()
#pop-options

private let rec take_digits_split (xs acc: list FStar.Char.char) (v: nat)
  : Lemma
      (ensures append (take_ascii_digits_acc xs acc v).pd_chars (take_ascii_digits_acc xs acc v).pd_rest == append (rev_list acc) xs)
      (decreases xs) =
  match xs with
  | [] -> append_nil_r (rev_list acc)
  | c :: rest ->
    (match ascii_digit_val c with
     | OSome d ->
       take_digits_split rest (c :: acc) (v * 10 + d);
       rev_acc_append acc [c];
       append_assoc (rev_list acc) [c] rest
     | ONone -> ())

private let rec take_ws_split (xs acc: list FStar.Char.char)
  : Lemma
      (ensures append (take_ws_chars xs acc).wss_ws (take_ws_chars xs acc).wss_rest == append (rev_list acc) xs)
      (decreases xs) =
  match xs with
  | [] -> append_nil_r (rev_list acc)
  | c :: rest ->
    if is_ws c then (
      take_ws_split rest (c :: acc);
      rev_acc_append acc [c];
      append_assoc (rev_list acc) [c] rest
    ) else ()

#push-options "--fuel 4 --ifuel 1"
private let try_match_token_numeric_bound
  (prev_is_word: bool)
  (cs: list FStar.Char.char)
  : Lemma
      (ensures
        (match try_match_citation_token prev_is_word cs with
         | ONone -> True
         | OSome tok ->
           append tok.tok_raw tok.tok_rest == cs /\
           count_numeric_chars tok.tok_raw >= 1 /\
           (tok.tok_digit >= 1 ==>
             count_numeric_chars (canonical_marker_chars tok.tok_digit) <= count_numeric_chars tok.tok_raw))) =
  assert_norm (not (is_numeric_char '[') && not (is_numeric_char ']') &&
               not (is_numeric_char '(') && not (is_numeric_char ')') &&
               not (is_numeric_char '^'));
  match try_match_citation_token prev_is_word cs with
  | ONone -> ()
  | OSome tok ->
    if tok.tok_digit >= 1 then canonical_marker_numeric_count tok.tok_digit else ();
    (match cs with
     | '[' :: c1 :: rest1 ->
       (match superscript_to_digit c1 with
        | OSome _ -> ()
        | ONone ->
          (match ascii_digit_val c1 with
           | OSome d0 ->
             take_digits_split rest1 [c1] d0;
             take_ascii_digits_val_bound rest1 [c1] d0;
             let pd = take_ascii_digits_acc rest1 [c1] d0 in
             count_numeric_append pd.pd_chars [']'];
             append_assoc pd.pd_chars [']'] (Cons?.tl pd.pd_rest);
             if pd.pd_val >= 10 then digits_len_le_parsed pd.pd_val (length pd.pd_chars) else ()
           | ONone -> ()))
     | '(' :: c1 :: rest1 ->
       (match superscript_to_digit c1 with
        | OSome _ -> ()
        | ONone ->
          (match ascii_digit_val c1 with
           | OSome d0 ->
             take_digits_split rest1 [c1] d0;
             take_ascii_digits_val_bound rest1 [c1] d0;
             let pd = take_ascii_digits_acc rest1 [c1] d0 in
             count_numeric_append pd.pd_chars [')'];
             append_assoc pd.pd_chars [')'] (Cons?.tl pd.pd_rest);
             if pd.pd_val >= 10 then digits_len_le_parsed pd.pd_val (length pd.pd_chars) else ()
           | ONone -> ()))
     | '^' :: c1 :: rest1 ->
       (match superscript_to_digit c1 with
        | OSome _ -> ()
        | ONone ->
          (match ascii_digit_val c1 with
           | OSome d0 ->
             take_digits_split rest1 [c1] d0;
             take_ascii_digits_val_bound rest1 [c1] d0;
             let pd = take_ascii_digits_acc rest1 [c1] d0 in
             if pd.pd_val >= 10 then digits_len_le_parsed pd.pd_val (length pd.pd_chars) else ()
           | ONone -> ()))
     | c1 :: c2 :: c3 :: c4 :: c5 :: c6 :: w0 :: rest_after_w0 ->
       if not prev_is_word && is_source_word c1 c2 c3 c4 c5 c6 && is_ws w0 then (
         take_ws_split rest_after_w0 [w0];
         let ws_run = take_ws_chars rest_after_w0 [w0] in
         let prefix = [c1; c2; c3; c4; c5; c6] in
         match ws_run.wss_rest with
         | n0 :: rest_n ->
           (match superscript_to_digit n0 with
            | OSome _ ->
              count_numeric_append prefix (append ws_run.wss_ws [n0]);
              count_numeric_append ws_run.wss_ws [n0];
              append_assoc prefix (append ws_run.wss_ws [n0]) rest_n;
              append_assoc ws_run.wss_ws [n0] rest_n;
              append_6_chars c1 c2 c3 c4 c5 c6 (w0 :: rest_after_w0)
            | ONone ->
              (match ascii_digit_val n0 with
               | OSome d0 ->
                 take_digits_split rest_n [n0] d0;
                 take_ascii_digits_val_bound rest_n [n0] d0;
                 let pd = take_ascii_digits_acc rest_n [n0] d0 in
                 count_numeric_append prefix (append ws_run.wss_ws pd.pd_chars);
                 count_numeric_append ws_run.wss_ws pd.pd_chars;
                 append_assoc prefix (append ws_run.wss_ws pd.pd_chars) pd.pd_rest;
                 append_assoc ws_run.wss_ws pd.pd_chars pd.pd_rest;
                 append_6_chars c1 c2 c3 c4 c5 c6 (w0 :: rest_after_w0);
                 if pd.pd_val >= 10 then digits_len_le_parsed pd.pd_val (length pd.pd_chars) else ()
               | ONone -> ()))
         | [] -> ()
       ) else ()
     | _ -> ())
#pop-options

private let unverified_tag_zero_numeric ()
  : Lemma (count_numeric_chars unverified_tag_chars == 0) =
  assert_norm (count_numeric_chars unverified_tag_chars = 0)

/// Key potential lemma: `scan_citations_once` never increases
/// `count_numeric_chars`, and whenever `spo_stripped == true`, it STRICTLY
/// decreases `count_numeric_chars` by at least 1!
private let rec scan_once_decreases_numeric
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (cs: list FStar.Char.char)
  : Lemma
      (ensures
        (let out = scan_citations_once source_count strict_mode prev_is_word cs in
         (strict_mode ==> out.spo_stripped == false) /\
         count_numeric_chars out.spo_chars <= count_numeric_chars cs /\
         (out.spo_stripped ==> count_numeric_chars out.spo_chars < count_numeric_chars cs)))
      (decreases (length cs)) =
  match cs with
  | [] -> ()
  | c :: rest ->
    try_match_token_numeric_bound prev_is_word cs;
    (match try_match_citation_token prev_is_word cs with
     | OSome tok ->
       count_numeric_append tok.tok_raw tok.tok_rest;
       let disp = dispose_token source_count strict_mode tok.tok_raw tok.tok_digit tok.tok_already_canonical in
       let next_prev_word =
         match rev_list tok.tok_raw with
         | last_c :: _ -> is_ascii_word last_c
         | [] -> false
       in
       scan_once_decreases_numeric source_count strict_mode next_prev_word tok.tok_rest;
       let tail_out = scan_citations_once source_count strict_mode next_prev_word tok.tok_rest in
       count_numeric_append disp.td_replacement tail_out.spo_chars;
       unverified_tag_zero_numeric ()
     | ONone ->
       scan_once_decreases_numeric source_count strict_mode (is_ascii_word c) rest)

// ─── Properties of `pos_to_digits` for canonical `[10]+` round-tripping ───

private let rec chars_eq_refl (xs: list FStar.Char.char)
  : Lemma (ensures chars_eq xs xs == true) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: r -> chars_eq_refl r

private let rec chars_eq_sound (xs ys: list FStar.Char.char)
  : Lemma (requires chars_eq xs ys) (ensures xs == ys) (decreases xs) =
  match xs, ys with
  | [], [] -> ()
  | _ :: xr, _ :: yr -> chars_eq_sound xr yr

private let rec all_digits_of_pos_acc (n: pos) (acc: list FStar.Char.char)
  : Lemma
      (requires (forall c. mem_char c acc ==> is_ascii_digit_char c))
      (ensures
        Cons? (pos_to_digits_acc n acc) /\
        Cons?.hd (pos_to_digits_acc n acc) <> '0' /\
        (forall c. mem_char c (pos_to_digits_acc n acc) ==> is_ascii_digit_char c))
      (decreases n) =
  let d = n % 10 in
  let q = n / 10 in
  digit_to_ascii_is_digit d;
  if q = 0 then (
    assert (d >= 1);
    assert_norm (ascii_digit_val '0' == OSome 0)
  ) else all_digits_of_pos_acc q (digit_to_ascii_char d :: acc)

private let ascii_digit_not_superscript (c: FStar.Char.char)
  : Lemma (requires is_ascii_digit_char c) (ensures superscript_to_digit c == ONone) = ()

private let rec take_digits_over_digits_and_bracket
  (ds: list FStar.Char.char)
  (rem: list FStar.Char.char)
  (acc_chars: list FStar.Char.char)
  (acc_val: nat)
  : Lemma
      (requires (forall c. mem_char c ds ==> is_ascii_digit_char c))
      (ensures
        (let pd = take_ascii_digits_acc (append ds (']' :: rem)) acc_chars acc_val in
         pd.pd_rest == ']' :: rem /\
         pd.pd_chars == append (rev_list acc_chars) ds))
      (decreases ds) =
  match ds with
  | [] ->
    assert_norm (ascii_digit_val ']' == ONone);
    append_nil_r (rev_list acc_chars)
  | c :: rest ->
    assert (mem_char c (c :: rest));
    (match ascii_digit_val c with
     | OSome d ->
       take_digits_over_digits_and_bracket rest rem (c :: acc_chars) (acc_val * 10 + d);
       rev_acc_append acc_chars [c];
       append_assoc (rev_list acc_chars) [c] rest
     | ONone -> ())

private let rec take_digits_val_indep_acc
  (xs a1 a2: list FStar.Char.char)
  (v: nat)
  : Lemma
      (ensures (take_ascii_digits_acc xs a1 v).pd_val == (take_ascii_digits_acc xs a2 v).pd_val)
      (decreases xs) =
  match xs with
  | [] -> ()
  | c :: r ->
    (match ascii_digit_val c with
     | OSome dv -> take_digits_val_indep_acc r (c :: a1) (c :: a2) (v * 10 + dv)
     | ONone -> ())

private let rec eval_digits_before_bracket
  (ds: list FStar.Char.char)
  (rem: list FStar.Char.char)
  (acc_c: list FStar.Char.char)
  (v: nat)
  : Lemma
      (requires (forall c. mem_char c ds ==> is_ascii_digit_char c))
      (ensures
        (take_ascii_digits_acc (append ds (']' :: rem)) acc_c v).pd_val ==
        (take_ascii_digits_acc ds acc_c v).pd_val)
      (decreases ds) =
  match ds with
  | [] -> assert_norm (ascii_digit_val ']' == ONone)
  | c :: r ->
    assert (mem_char c (c :: r));
    let OSome dv = ascii_digit_val c in
    eval_digits_before_bracket r rem (c :: acc_c) (v * 10 + dv)

private let rec eval_pos_to_digits_acc (m: pos) (tail_ds: list FStar.Char.char)
  : Lemma
      (requires (forall c. mem_char c tail_ds ==> is_ascii_digit_char c))
      (ensures
        (match pos_to_digits_acc m tail_ds with
         | [] -> False
         | h :: t ->
           (match ascii_digit_val h with
            | ONone -> False
            | OSome hv ->
              (take_ascii_digits_acc t [h] hv).pd_val ==
              (match tail_ds with
               | [] -> m
               | th :: tt ->
                 (match ascii_digit_val th with
                  | ONone -> 0
                  | OSome thv -> (take_ascii_digits_acc tt [th] (m * 10 + thv)).pd_val)))))
      (decreases m) =
  all_digits_of_pos_acc m tail_ds;
  let d = m % 10 in
  let q = m / 10 in
  digit_to_ascii_is_digit d;
  let dc = digit_to_ascii_char d in
  if q = 0 then (
    match tail_ds with
    | [] -> ()
    | th :: tt ->
      assert (mem_char th (th :: tt));
      let OSome thv = ascii_digit_val th in
      take_digits_val_indep_acc tt [th; dc] [th] (m * 10 + thv)
  ) else (
    assert (forall c. mem_char c (dc :: tail_ds) ==> (c == dc \/ mem_char c tail_ds));
    eval_pos_to_digits_acc q (dc :: tail_ds);
    match tail_ds with
    | [] -> ()
    | th :: tt ->
      assert (mem_char th (th :: tt));
      let OSome thv = ascii_digit_val th in
      take_digits_val_indep_acc tt [th; dc] [th] (m * 10 + thv)
  )

private let parse_pos_to_digits_acc
  (n: pos)
  (acc: list FStar.Char.char)
  (rem: list FStar.Char.char)
  : Lemma
      (requires (forall c. mem_char c acc ==> is_ascii_digit_char c))
      (ensures
        (match pos_to_digits_acc n acc with
         | [] -> False
         | c0 :: rest_ds ->
           (match ascii_digit_val c0 with
            | OSome d0 ->
              let pd = take_ascii_digits_acc (append rest_ds (']' :: rem)) [c0] d0 in
              pd.pd_rest == ']' :: rem /\
              pd.pd_chars == pos_to_digits_acc n acc /\
              (acc == [] ==> pd.pd_val == n)
            | ONone -> False))) =
  all_digits_of_pos_acc n acc;
  let c0 :: rest_ds = pos_to_digits_acc n acc in
  assert (mem_char c0 (c0 :: rest_ds));
  let OSome d0 = ascii_digit_val c0 in
  take_digits_over_digits_and_bracket rest_ds rem [c0] d0;
  eval_digits_before_bracket rest_ds rem [c0] d0;
  if acc = [] then eval_pos_to_digits_acc n [] else ()

#push-options "--fuel 4 --ifuel 1"
private let canonical_marker_roundtrips_small
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (idx: pos{idx <= 9})
  (rem: list FStar.Char.char)
  : Lemma
      (requires idx <= source_count)
      (ensures
        (let cm = append (canonical_marker_chars idx) rem in
         no_phantom_markers_in_chars source_count rem ==>
           no_phantom_markers_in_chars source_count cm) /\
        (let cm = append (canonical_marker_chars idx) rem in
         let out = scan_citations_once source_count strict_mode prev_is_word cm in
         let tail_out = scan_citations_once source_count strict_mode false rem in
         out.spo_chars == append (canonical_marker_chars idx) tail_out.spo_chars /\
         out.spo_events == tail_out.spo_events /\
         out.spo_stripped == tail_out.spo_stripped)) =
  digit_to_sup_roundtrip idx;
  assert_norm (not (is_ascii_word ']'))
#pop-options

#push-options "--fuel 1 --ifuel 1"
private let canonical_marker_roundtrips_large
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (idx: pos{idx >= 10})
  (rem: list FStar.Char.char)
  : Lemma
      (requires idx <= source_count)
      (ensures
        (let cm = append (canonical_marker_chars idx) rem in
         no_phantom_markers_in_chars source_count rem ==>
           no_phantom_markers_in_chars source_count cm) /\
        (let cm = append (canonical_marker_chars idx) rem in
         let out = scan_citations_once source_count strict_mode prev_is_word cm in
         let tail_out = scan_citations_once source_count strict_mode false rem in
         out.spo_chars == append (canonical_marker_chars idx) tail_out.spo_chars /\
         out.spo_events == tail_out.spo_events /\
         out.spo_stripped == tail_out.spo_stripped)) =
  all_digits_of_pos_acc idx [];
  parse_pos_to_digits_acc idx [] rem;
  chars_eq_refl (pos_to_digits idx);
  let c0 :: rest_ds = pos_to_digits idx in
  assert (mem_char c0 (c0 :: rest_ds));
  ascii_digit_not_superscript c0;
  append_assoc (pos_to_digits idx) [']'] rem;
  append_singleton ']' rem;
  rev_snoc ('[' :: pos_to_digits idx) ']';
  assert_norm (not (is_ascii_word ']'))
#pop-options

private let canonical_marker_roundtrips
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (idx: pos)
  (rem: list FStar.Char.char)
  : Lemma
      (requires idx <= source_count)
      (ensures
        (let cm = append (canonical_marker_chars idx) rem in
         no_phantom_markers_in_chars source_count rem ==>
           no_phantom_markers_in_chars source_count cm) /\
        (let cm = append (canonical_marker_chars idx) rem in
         let out = scan_citations_once source_count strict_mode prev_is_word cm in
         let tail_out = scan_citations_once source_count strict_mode false rem in
         out.spo_chars == append (canonical_marker_chars idx) tail_out.spo_chars /\
         out.spo_events == tail_out.spo_events /\
         out.spo_stripped == tail_out.spo_stripped)) =
  if idx <= 9 then
    canonical_marker_roundtrips_small source_count strict_mode prev_is_word idx rem
  else
    canonical_marker_roundtrips_large source_count strict_mode prev_is_word idx rem

private let no_token_at_plain_char
  (prev_is_word: bool)
  (c: FStar.Char.char)
  (rest: list FStar.Char.char)
  : Lemma
      (requires
        c <> '[' /\ c <> '(' /\ c <> '^' /\ c <> 'S' /\ c <> 's' /\
        not (is_superscript_char c))
      (ensures try_match_citation_token prev_is_word (c :: rest) == ONone) =
  match rest with
  | _ :: _ :: _ :: _ :: _ :: _ :: _ -> ()
  | _ -> ()

private let superscript_always_matches_token
  (prev_is_word: bool)
  (c1: FStar.Char.char)
  (rest1: list FStar.Char.char)
  : Lemma
      (requires is_superscript_char c1)
      (ensures OSome? (try_match_citation_token prev_is_word (c1 :: rest1))) =
  assert (c1 <> '[' && c1 <> '(' && c1 <> '^' && c1 <> 'S' && c1 <> 's');
  match rest1 with
  | _ :: _ :: _ :: _ :: _ :: _ :: _ -> ()
  | _ -> ()

private let rec rev_last_eq (#a: Type0) (xs: list a) (x0: a)
  : Lemma
      (requires Cons? xs)
      (ensures Cons? (rev_list xs) /\ Cons? (rev_list (x0 :: xs)) /\ Cons?.hd (rev_list (x0 :: xs)) == Cons?.hd (rev_list xs))
      (decreases xs) =
  let h :: t = xs in
  rev_acc_append xs [x0];
  match t with
  | [] -> ()
  | _ :: _ -> rev_last_eq t h

[@@ noextract_to "FSharp"]
let is_plain_nontoken_char (c: FStar.Char.char) : bool =
  c <> '[' && c <> '(' && c <> '^' && c <> 'S' && c <> 's' && not (is_superscript_char c)

[@@ noextract_to "FSharp"]
let rec all_plain_nontoken_chars (cs: list FStar.Char.char) : Tot bool (decreases cs) =
  match cs with
  | [] -> true
  | c :: r -> is_plain_nontoken_char c && all_plain_nontoken_chars r

[@@ noextract_to "FSharp"]
let unverified_plain_tail : list FStar.Char.char =
  ['u'; 'n'; 'v'; 'e'; 'r'; 'i'; 'f'; 'i'; 'e'; 'd'; ']']

private let rec scan_passes_plain_chars_through
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (ps: list FStar.Char.char)
  (rem: list FStar.Char.char)
  : Lemma
      (requires Cons? ps /\ all_plain_nontoken_chars ps)
      (ensures
        (no_phantom_markers_in_chars source_count rem ==>
          no_phantom_markers_in_chars source_count (append ps rem)) /\
        (match rev_list ps with
         | [] -> False
         | last_c :: _ ->
           let out = scan_citations_once source_count strict_mode prev_is_word (append ps rem) in
           let tail_out = scan_citations_once source_count strict_mode (is_ascii_word last_c) rem in
           out.spo_chars == append ps tail_out.spo_chars /\
           out.spo_events == tail_out.spo_events /\
           out.spo_stripped == tail_out.spo_stripped))
      (decreases ps) =
  let p0 :: pr = ps in
  no_token_at_plain_char prev_is_word p0 (append pr rem);
  match pr with
  | [] -> ()
  | _ :: _ ->
    scan_passes_plain_chars_through source_count strict_mode (is_ascii_word p0) pr rem;
    rev_last_eq pr p0

private let unverified_tag_roundtrips
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (rem: list FStar.Char.char)
  : Lemma
      (ensures
        (let um = append unverified_tag_chars rem in
         no_phantom_markers_in_chars source_count rem ==>
           no_phantom_markers_in_chars source_count um) /\
        (let um = append unverified_tag_chars rem in
         let out = scan_citations_once source_count strict_mode prev_is_word um in
         let tail_out = scan_citations_once source_count strict_mode false rem in
         out.spo_chars == append unverified_tag_chars tail_out.spo_chars /\
         out.spo_events == tail_out.spo_events /\
         out.spo_stripped == tail_out.spo_stripped)) =
  assert_norm (unverified_tag_chars == '[' :: unverified_plain_tail);
  assert_norm (all_plain_nontoken_chars unverified_plain_tail == true);
  assert_norm (rev_list unverified_plain_tail == [']'; 'd'; 'e'; 'i'; 'f'; 'i'; 'r'; 'e'; 'v'; 'n'; 'u']);
  assert_norm (not (is_ascii_word '[') && not (is_ascii_word ']'));
  assert_norm (superscript_to_digit 'u' == ONone && ascii_digit_val 'u' == ONone);
  assert (append unverified_tag_chars rem == '[' :: append unverified_plain_tail rem);
  assert (Cons? (append unverified_plain_tail rem) && Cons?.hd (append unverified_plain_tail rem) == 'u');
  scan_passes_plain_chars_through source_count strict_mode false unverified_plain_tail rem

/// When `cs` starts with a non-word char (or is empty), `prev_is_word` has no effect!
private let scan_prev_word_irrelevant_on_nonword
  (source_count: nat)
  (strict_mode: bool)
  (cs: list FStar.Char.char)
  : Lemma
      (requires (match cs with | [] -> True | c :: _ -> not (is_ascii_word c)))
      (ensures
        scan_citations_once source_count strict_mode true cs ==
        scan_citations_once source_count strict_mode false cs) =
  match cs with
  | [] -> ()
  | c :: rest ->
    assert ((c = 'S' || c = 's') ==> is_ascii_word c);
    (match rest with
     | _ :: _ :: _ :: _ :: _ :: _ :: _ -> ()
     | _ -> ());
    assert (try_match_citation_token true cs == try_match_citation_token false cs)

/// Every non-stripping replacement starts with `'['`, so the head character of
/// `scan_citations_once` output (when `spo_stripped == false` and `cs` is
/// non-empty) is either `hd cs` (when `try_match_citation_token` returned `ONone`)
/// or `'['` (when a token matched).
private let scan_non_strip_head_shape
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (cs: list FStar.Char.char)
  : Lemma
      (requires
        Cons? cs /\
        (scan_citations_once source_count strict_mode prev_is_word cs).spo_stripped == false)
      (ensures
        (let out = (scan_citations_once source_count strict_mode prev_is_word cs).spo_chars in
         Cons? out /\
         (match try_match_citation_token prev_is_word cs with
          | ONone -> Cons?.hd out == Cons?.hd cs
          | OSome _ -> Cons?.hd out == '['))) =
  let c :: _ = cs in
  match try_match_citation_token prev_is_word cs with
  | ONone -> ()
  | OSome tok ->
    let disp = dispose_token source_count strict_mode tok.tok_raw tok.tok_digit tok.tok_already_canonical in
    if tok.tok_digit >= 1 && tok.tok_digit <= source_count then ()
    else if strict_mode then ()
    else ()

/// When `cs` starts with an ASCII word char and `prev_is_word == true`,
/// NO citation token can match at `cs`!
private let no_token_at_word_after_word (cs: list FStar.Char.char)
  : Lemma
      (requires Cons? cs /\ is_ascii_word (Cons?.hd cs))
      (ensures try_match_citation_token true cs == ONone) =
  let c :: rest = cs in
  assert_norm (not (is_ascii_word '['));
  assert_norm (not (is_ascii_word '('));
  assert_norm (not (is_ascii_word '^'));
  assert (is_superscript_char c ==> not (is_ascii_word c));
  match rest with
  | _ :: _ :: _ :: _ :: _ :: _ :: _ -> ()
  | _ -> ()

private let scan_step_word_after_word
  (source_count: nat)
  (strict_mode: bool)
  (w: FStar.Char.char)
  (tl: list FStar.Char.char)
  : Lemma
      (requires is_ascii_word w)
      (ensures
        (let out = scan_citations_once source_count strict_mode true (w :: tl) in
         let tout = scan_citations_once source_count strict_mode true tl in
         out.spo_chars == w :: tout.spo_chars /\
         out.spo_events == tout.spo_events /\
         out.spo_stripped == tout.spo_stripped)) =
  no_token_at_word_after_word (w :: tl)

private let rec shift_take_digits
  (d0: FStar.Char.char)
  (xs: list FStar.Char.char)
  (a1 a2: list FStar.Char.char)
  (val1 val2: nat)
  : Lemma
      (requires a1 == append a2 [d0])
      (ensures
        (take_ascii_digits_acc xs a1 val1).pd_rest == (take_ascii_digits_acc xs a2 val2).pd_rest /\
        (take_ascii_digits_acc xs a1 val1).pd_chars ==
        d0 :: (take_ascii_digits_acc xs a2 val2).pd_chars)
      (decreases xs) =
  match xs with
  | [] -> rev_snoc a2 d0
  | c :: r ->
    (match ascii_digit_val c with
     | OSome dv ->
       shift_take_digits d0 r (c :: a1) (c :: a2) (val1 * 10 + dv) (val2 * 10 + dv)
     | ONone -> rev_snoc a2 d0)

/// An ASCII-digit prefix `ds` where `tail` does not start with an ASCII digit
/// passes straight through `scan_citations_once` verbatim!
private let rec scan_passes_ascii_digits_through
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (ds: list FStar.Char.char)
  (tail: list FStar.Char.char)
  (acc_c: list FStar.Char.char)
  (acc_v: nat)
  : Lemma
      (requires
        Cons? ds /\
        (forall c. mem_char c ds ==> is_ascii_digit_char c) /\
        (match tail with | [] -> True | tc :: _ -> not (is_ascii_digit_char tc)) /\
        (scan_citations_once source_count strict_mode prev_is_word (append ds tail)).spo_stripped == false)
      (ensures
        (let out = scan_citations_once source_count strict_mode prev_is_word (append ds tail) in
         let tout = scan_citations_once source_count strict_mode true tail in
         out.spo_chars == append ds tout.spo_chars /\
         out.spo_events == tout.spo_events /\
         out.spo_stripped == false /\
         tout.spo_stripped == false /\
         (match tout.spo_chars with
          | [] -> Nil? tail
          | tc' :: _ ->
            not (is_ascii_digit_char tc') /\
            (Cons? tail /\ Cons?.hd tail <> ']' ==> tc' <> ']') /\
            (Cons? tail /\ Cons?.hd tail <> ')' ==> tc' <> ')') /\
            (Cons? tail /\ is_ascii_word (Cons?.hd tail) ==> tc' == Cons?.hd tail)) /\
         (match ds with
          | [] -> False
          | d0 :: dr ->
            (match ascii_digit_val d0 with
             | ONone -> False
             | OSome v0 ->
               (take_ascii_digits_acc (append dr tout.spo_chars) [d0] v0).pd_chars == ds /\
               (take_ascii_digits_acc (append dr tout.spo_chars) [d0] v0).pd_rest == tout.spo_chars))))
      (decreases ds) =
  let d0 :: dr = ds in
  assert (mem_char d0 (d0 :: dr));
  assert (is_ascii_word d0);
  assert (not (is_superscript_char d0));
  assert (d0 <> '[' && d0 <> '(' && d0 <> '^' && d0 <> 'S' && d0 <> 's');
  no_token_at_plain_char prev_is_word d0 (append dr tail);
  match dr with
  | [] ->
    (match tail with
     | [] -> ()
     | tc :: _ ->
       scan_non_strip_head_shape source_count strict_mode true tail;
       if is_ascii_word tc then no_token_at_word_after_word tail else ();
       assert_norm ('[' <> ']' && '[' <> ')' && not (is_ascii_digit_char '[')))
  | d1 :: dr2 ->
    assert (mem_char d1 dr);
    let OSome v0 = ascii_digit_val d0 in
    let OSome v1 = ascii_digit_val d1 in
    scan_passes_ascii_digits_through source_count strict_mode true dr tail [d0] v0;
    let tout = scan_citations_once source_count strict_mode true tail in
    shift_take_digits d0 (append dr2 tout.spo_chars) [d1; d0] [d1] (v0 * 10 + v1) v1

private let rec rev_acc_preserves_char_pred
  (pred: FStar.Char.char -> bool)
  (l a: list FStar.Char.char)
  : Lemma
      (requires (forall c. mem_char c l ==> pred c) /\
                (forall c. mem_char c a ==> pred c))
      (ensures Cons? a ==> (Cons? (rev_acc l a) /\ (forall c. mem_char c (rev_acc l a) ==> pred c)))
      (decreases l) =
  match l with
  | [] -> ()
  | x :: r ->
    assert (mem_char x (x :: r));
    assert (forall c. mem_char c (x :: a) ==> (c == x \/ mem_char c a));
    rev_acc_preserves_char_pred pred r (x :: a)

private let rec take_digits_props
  (xs acc: list FStar.Char.char)
  (v: nat)
  : Lemma
      (requires Cons? acc /\ (forall c. mem_char c acc ==> is_ascii_digit_char c))
      (ensures
        (let pd = take_ascii_digits_acc xs acc v in
         Cons? pd.pd_chars /\
         append pd.pd_chars pd.pd_rest == append (rev_list acc) xs /\
         (forall x0. acc == [x0] ==> (Cons?.hd pd.pd_chars == x0 /\ append pd.pd_chars pd.pd_rest == x0 :: xs)) /\
         (forall c. mem_char c pd.pd_chars ==> is_ascii_digit_char c) /\
         (match pd.pd_rest with | [] -> True | rc :: _ -> not (is_ascii_digit_char rc))))
      (decreases xs) =
  match xs with
  | [] ->
    rev_acc_preserves_char_pred is_ascii_digit_char (Cons?.tl acc) [Cons?.hd acc];
    rev_acc_append (Cons?.tl acc) [Cons?.hd acc];
    append_nil_r (rev_list acc)
  | c :: rest ->
    (match ascii_digit_val c with
     | OSome d ->
       assert (forall z. mem_char z (c :: acc) ==> (z == c \/ mem_char z acc));
       take_digits_props rest (c :: acc) (v * 10 + d);
       rev_acc_append acc [c];
       append_assoc (rev_list acc) [c] rest
     | ONone ->
       rev_acc_preserves_char_pred is_ascii_digit_char (Cons?.tl acc) [Cons?.hd acc];
       rev_acc_append (Cons?.tl acc) [Cons?.hd acc])

private let take_digits_props_1 (c1: FStar.Char.char) (rest1: list FStar.Char.char) (d0: nat)
  : Lemma
      (requires ascii_digit_val c1 == OSome d0)
      (ensures
        (let pd = take_ascii_digits_acc rest1 [c1] d0 in
         Cons? pd.pd_chars /\
         Cons?.hd pd.pd_chars == c1 /\
         append pd.pd_chars pd.pd_rest == c1 :: rest1 /\
         (forall c. mem_char c pd.pd_chars ==> is_ascii_digit_char c) /\
         (match pd.pd_rest with | [] -> True | rc :: _ -> not (is_ascii_digit_char rc)))) =
  take_digits_props rest1 [c1] d0

private let rec shift_take_ws
  (w0: FStar.Char.char)
  (xs a1 a2: list FStar.Char.char)
  : Lemma
      (requires a1 == append a2 [w0])
      (ensures
        (take_ws_chars xs a1).wss_rest == (take_ws_chars xs a2).wss_rest /\
        (take_ws_chars xs a1).wss_ws == w0 :: (take_ws_chars xs a2).wss_ws)
      (decreases xs) =
  match xs with
  | [] -> rev_snoc a2 w0
  | c :: r ->
    if is_ws c then shift_take_ws w0 r (c :: a1) (c :: a2)
    else rev_snoc a2 w0

/// Whitespace run after `"Source"` passes straight through `scan_citations_once`
/// verbatim because whitespace characters start no token and set `prev_is_word = false`.
private let rec scan_passes_ws_through
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (ws: list FStar.Char.char)
  (tail: list FStar.Char.char)
  : Lemma
      (requires
        Cons? ws /\
        (forall c. mem_char c ws ==> is_ws c) /\
        (match tail with | [] -> True | tc :: _ -> not (is_ws tc)) /\
        (scan_citations_once source_count strict_mode prev_is_word (append ws tail)).spo_stripped == false)
      (ensures
        (let out = scan_citations_once source_count strict_mode prev_is_word (append ws tail) in
         let tout = scan_citations_once source_count strict_mode false tail in
         out.spo_chars == append ws tout.spo_chars /\
         out.spo_events == tout.spo_events /\
         out.spo_stripped == false /\
         tout.spo_stripped == false /\
         (match tout.spo_chars with
          | [] -> Nil? tail
          | tc' :: _ -> not (is_ws tc')) /\
         (match ws with
          | [] -> False
          | w0 :: wr ->
            (take_ws_chars (append wr tout.spo_chars) [w0]).wss_ws == ws /\
            (take_ws_chars (append wr tout.spo_chars) [w0]).wss_rest == tout.spo_chars)))
      (decreases ws) =
  let w0 :: wr = ws in
  assert (mem_char w0 (w0 :: wr));
  assert (is_ws w0 ==> (not (is_ascii_word w0) && not (is_superscript_char w0) && w0 <> '[' && w0 <> '(' && w0 <> '^'));
  no_token_at_plain_char prev_is_word w0 (append wr tail);
  match wr with
  | [] ->
    (match tail with
     | [] -> ()
     | _ :: _ ->
       scan_non_strip_head_shape source_count strict_mode false tail;
       assert_norm (not (is_ws '[')))
  | w1 :: wr2 ->
    assert (mem_char w1 wr);
    scan_passes_ws_through source_count strict_mode false wr tail;
    let tout = scan_citations_once source_count strict_mode false tail in
    shift_take_ws w0 (append wr2 tout.spo_chars) [w1; w0] [w1]

private let rec take_ws_props (xs acc: list FStar.Char.char)
  : Lemma
      (requires Cons? acc /\ (forall c. mem_char c acc ==> is_ws c))
      (ensures
        (let r = take_ws_chars xs acc in
         Cons? r.wss_ws /\
         append r.wss_ws r.wss_rest == append (rev_list acc) xs /\
         (forall x0. acc == [x0] ==> (Cons?.hd r.wss_ws == x0 /\ append r.wss_ws r.wss_rest == x0 :: xs)) /\
         (forall c. mem_char c r.wss_ws ==> is_ws c) /\
         (match r.wss_rest with | [] -> True | rc :: _ -> not (is_ws rc))))
      (decreases xs) =
  match xs with
  | [] ->
    rev_acc_preserves_char_pred is_ws (Cons?.tl acc) [Cons?.hd acc];
    rev_acc_append (Cons?.tl acc) [Cons?.hd acc];
    append_nil_r (rev_list acc)
  | c :: rest ->
    if is_ws c then (
      assert (forall z. mem_char z (c :: acc) ==> (z == c \/ mem_char z acc));
      take_ws_props rest (c :: acc);
      rev_acc_append acc [c];
      append_assoc (rev_list acc) [c] rest
    ) else (
      rev_acc_preserves_char_pred is_ws (Cons?.tl acc) [Cons?.hd acc];
      rev_acc_append (Cons?.tl acc) [Cons?.hd acc]
    )

private let take_ws_props_1 (w0: FStar.Char.char) (rest_after_w0: list FStar.Char.char)
  : Lemma
      (requires is_ws w0)
      (ensures
        (let r = take_ws_chars rest_after_w0 [w0] in
         Cons? r.wss_ws /\
         Cons?.hd r.wss_ws == w0 /\
         append r.wss_ws r.wss_rest == w0 :: rest_after_w0 /\
         (forall c. mem_char c r.wss_ws ==> is_ws c) /\
         (match r.wss_rest with | [] -> True | rc :: _ -> not (is_ws rc)))) =
  take_ws_props rest_after_w0 [w0]

#push-options "--fuel 4 --ifuel 1"
private let last_char_of_matched_token_boundary
  (prev_is_word: bool)
  (cs: list FStar.Char.char)
  : Lemma
      (ensures
        (match try_match_citation_token prev_is_word cs with
         | ONone -> True
         | OSome tok ->
           (let next_prev =
              match rev_list tok.tok_raw with
              | lc :: _ -> is_ascii_word lc
              | [] -> false
            in
            next_prev == true ==>
              (match tok.tok_rest with
               | [] -> True
               | rc :: _ -> not (is_ascii_word rc))))) =
  match try_match_citation_token prev_is_word cs with
  | ONone -> ()
  | OSome _ ->
    (match cs with
     | '[' :: c1 :: rest1 ->
       (match superscript_to_digit c1 with
        | OSome _ -> assert_norm (not (is_ascii_word ']'))
        | ONone ->
          (match ascii_digit_val c1 with
           | OSome d0 ->
             let pd = take_ascii_digits_acc rest1 [c1] d0 in
             assert_norm (not (is_ascii_word ']'));
             rev_snoc ('[' :: pd.pd_chars) ']'
           | ONone -> ()))
     | '(' :: c1 :: rest1 ->
       (match superscript_to_digit c1 with
        | OSome _ -> assert_norm (not (is_ascii_word ')'))
        | ONone ->
          (match ascii_digit_val c1 with
           | OSome d0 ->
             let pd = take_ascii_digits_acc rest1 [c1] d0 in
             assert_norm (not (is_ascii_word ')'));
             rev_snoc ('(' :: pd.pd_chars) ')'
           | ONone -> ()))
     | '^' :: c1 :: _ ->
       (match superscript_to_digit c1 with
        | OSome _ -> assert (not (is_ascii_word c1))
        | ONone -> ())
     | c1 :: c2 :: c3 :: c4 :: c5 :: c6 :: w0 :: _ ->
       if not prev_is_word && is_source_word c1 c2 c3 c4 c5 c6 && is_ws w0 then ()
       else assert (is_superscript_char c1 ==> not (is_ascii_word c1))
     | c1 :: _ ->
       assert (is_superscript_char c1 ==> not (is_ascii_word c1))
     | [] -> ())
#pop-options

#push-options "--fuel 1 --ifuel 1"

private let non_strip_none_open_bracket
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (rest: list FStar.Char.char)
  : Lemma
      (requires
        try_match_citation_token prev_is_word ('[' :: rest) == ONone /\
        (scan_citations_once source_count strict_mode false rest).spo_stripped == false /\
        no_phantom_markers_in_chars source_count (scan_citations_once source_count strict_mode false rest).spo_chars == true)
      (ensures
        (let tail_chars = (scan_citations_once source_count strict_mode false rest).spo_chars in
         try_match_citation_token prev_is_word ('[' :: tail_chars) == ONone /\
         no_phantom_markers_in_chars source_count ('[' :: tail_chars) == true)) =
  assert_norm (not (is_superscript_char '[') && superscript_to_digit '[' == ONone && ascii_digit_val '[' == ONone);
  match rest with
  | [] -> ()
  | c1 :: rest1 ->
    scan_non_strip_head_shape source_count strict_mode false rest;
    (match superscript_to_digit c1 with
     | OSome _ ->
       superscript_always_matches_token false c1 rest1
     | ONone ->
       (match ascii_digit_val c1 with
        | OSome d0 ->
          take_digits_props_1 c1 rest1 d0;
          let pd = take_ascii_digits_acc rest1 [c1] d0 in
          scan_passes_ascii_digits_through source_count strict_mode false pd.pd_chars pd.pd_rest [c1] d0
        | ONone -> ()))

private let non_strip_none_open_paren
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (rest: list FStar.Char.char)
  : Lemma
      (requires
        try_match_citation_token prev_is_word ('(' :: rest) == ONone /\
        (scan_citations_once source_count strict_mode false rest).spo_stripped == false)
      (ensures
        try_match_citation_token prev_is_word ('(' :: (scan_citations_once source_count strict_mode false rest).spo_chars) == ONone) =
  assert_norm (superscript_to_digit '[' == ONone && ascii_digit_val '[' == ONone);
  match rest with
  | [] -> ()
  | c1 :: rest1 ->
    scan_non_strip_head_shape source_count strict_mode false rest;
    (match superscript_to_digit c1 with
     | OSome _ ->
       superscript_always_matches_token false c1 rest1
     | ONone ->
       (match ascii_digit_val c1 with
        | OSome d0 ->
          take_digits_props_1 c1 rest1 d0;
          let pd = take_ascii_digits_acc rest1 [c1] d0 in
          scan_passes_ascii_digits_through source_count strict_mode false pd.pd_chars pd.pd_rest [c1] d0
        | ONone -> ()))

private let non_strip_none_caret
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (rest: list FStar.Char.char)
  : Lemma
      (requires
        try_match_citation_token prev_is_word ('^' :: rest) == ONone /\
        (scan_citations_once source_count strict_mode false rest).spo_stripped == false)
      (ensures
        try_match_citation_token prev_is_word ('^' :: (scan_citations_once source_count strict_mode false rest).spo_chars) == ONone) =
  assert_norm (superscript_to_digit '[' == ONone && ascii_digit_val '[' == ONone);
  match rest with
  | [] -> ()
  | c1 :: rest1 ->
    scan_non_strip_head_shape source_count strict_mode false rest;
    (match superscript_to_digit c1 with
     | OSome _ ->
       superscript_always_matches_token false c1 rest1
     | ONone ->
       (match ascii_digit_val c1 with
        | OSome d0 ->
          take_digits_props_1 c1 rest1 d0;
          let pd = take_ascii_digits_acc rest1 [c1] d0 in
          scan_passes_ascii_digits_through source_count strict_mode false pd.pd_chars pd.pd_rest [c1] d0
        | ONone -> ()))

private let non_strip_none_source_letter
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (c: FStar.Char.char)
  (rest: list FStar.Char.char)
  : Lemma
      (requires
        (c = 'S' \/ c = 's') /\
        try_match_citation_token prev_is_word (c :: rest) == ONone /\
        (scan_citations_once source_count strict_mode true rest).spo_stripped == false)
      (ensures
        try_match_citation_token prev_is_word (c :: (scan_citations_once source_count strict_mode true rest).spo_chars) == ONone) =
  assert_norm (not (is_superscript_char 'S') && not (is_superscript_char 's') && is_ascii_word 'S' && is_ascii_word 's');
  let tail_chars = (scan_citations_once source_count strict_mode true rest).spo_chars in
  if prev_is_word then
    no_token_at_word_after_word (c :: tail_chars)
  else (
    (match rest with
     | c2 :: c3 :: c4 :: c5 :: c6 :: w0 :: rest_after_w0 ->
       if is_source_word c c2 c3 c4 c5 c6 then (
         assert (is_ascii_word c2 && is_ascii_word c3 && is_ascii_word c4 && is_ascii_word c5 && is_ascii_word c6);
         scan_step_word_after_word source_count strict_mode c2 (c3 :: c4 :: c5 :: c6 :: w0 :: rest_after_w0);
         scan_step_word_after_word source_count strict_mode c3 (c4 :: c5 :: c6 :: w0 :: rest_after_w0);
         scan_step_word_after_word source_count strict_mode c4 (c5 :: c6 :: w0 :: rest_after_w0);
         scan_step_word_after_word source_count strict_mode c5 (c6 :: w0 :: rest_after_w0);
         scan_step_word_after_word source_count strict_mode c6 (w0 :: rest_after_w0);
         if is_ws w0 then (
           take_ws_props_1 w0 rest_after_w0;
           let ws_run = take_ws_chars rest_after_w0 [w0] in
           scan_passes_ws_through source_count strict_mode true ws_run.wss_ws ws_run.wss_rest;
           let after_ws_out = scan_citations_once source_count strict_mode false ws_run.wss_rest in
           (match ws_run.wss_rest with
            | [] -> ()
            | n0 :: rest_n ->
              scan_non_strip_head_shape source_count strict_mode false ws_run.wss_rest;
              (match superscript_to_digit n0 with
               | OSome _ ->
                 superscript_always_matches_token false n0 rest_n;
                 assert (Cons?.hd after_ws_out.spo_chars == '[');
                 assert_norm (superscript_to_digit '[' == ONone && ascii_digit_val '[' == ONone)
               | ONone ->
                 (match ascii_digit_val n0 with
                  | OSome d0 ->
                    take_digits_props_1 n0 rest_n d0;
                    let pd = take_ascii_digits_acc rest_n [n0] d0 in
                    scan_passes_ascii_digits_through source_count strict_mode false pd.pd_chars pd.pd_rest [n0] d0
                  | ONone ->
                    assert_norm (superscript_to_digit '[' == ONone && ascii_digit_val '[' == ONone))))
         ) else (
           scan_non_strip_head_shape source_count strict_mode true (w0 :: rest_after_w0);
           assert_norm (not (is_ws '['))
         )
       ) else (
         assert_norm (not (is_ascii_word '['));
         if not (c2 = 'O' || c2 = 'o') then
           scan_non_strip_head_shape source_count strict_mode true rest
         else (
           scan_step_word_after_word source_count strict_mode c2 (c3 :: c4 :: c5 :: c6 :: w0 :: rest_after_w0);
           if not (c3 = 'U' || c3 = 'u') then
             scan_non_strip_head_shape source_count strict_mode true (c3 :: c4 :: c5 :: c6 :: w0 :: rest_after_w0)
           else (
             scan_step_word_after_word source_count strict_mode c3 (c4 :: c5 :: c6 :: w0 :: rest_after_w0);
             if not (c4 = 'R' || c4 = 'r') then
               scan_non_strip_head_shape source_count strict_mode true (c4 :: c5 :: c6 :: w0 :: rest_after_w0)
             else (
               scan_step_word_after_word source_count strict_mode c4 (c5 :: c6 :: w0 :: rest_after_w0);
               if not (c5 = 'C' || c5 = 'c') then
                 scan_non_strip_head_shape source_count strict_mode true (c5 :: c6 :: w0 :: rest_after_w0)
               else (
                 scan_step_word_after_word source_count strict_mode c5 (c6 :: w0 :: rest_after_w0);
                 scan_non_strip_head_shape source_count strict_mode true (c6 :: w0 :: rest_after_w0)
               )
             )
           )
         )
       )
     | _ ->
       assert_norm (not (is_ascii_word '[') && not (is_ws '['));
       (match rest with
        | [] -> ()
        | c2 :: r2 ->
          if not (c2 = 'O' || c2 = 'o') then
            scan_non_strip_head_shape source_count strict_mode true rest
          else (
            scan_step_word_after_word source_count strict_mode c2 r2;
            match r2 with
            | [] -> ()
            | c3 :: r3 ->
              if not (c3 = 'U' || c3 = 'u') then
                scan_non_strip_head_shape source_count strict_mode true r2
              else (
                scan_step_word_after_word source_count strict_mode c3 r3;
                match r3 with
                | [] -> ()
                | c4 :: r4 ->
                  if not (c4 = 'R' || c4 = 'r') then
                    scan_non_strip_head_shape source_count strict_mode true r3
                  else (
                    scan_step_word_after_word source_count strict_mode c4 r4;
                    match r4 with
                    | [] -> ()
                    | c5 :: r5 ->
                      if not (c5 = 'C' || c5 = 'c') then
                        scan_non_strip_head_shape source_count strict_mode true r4
                      else (
                        scan_step_word_after_word source_count strict_mode c5 r5;
                        match r5 with
                        | [] -> ()
                        | [c6] ->
                          if not (c6 = 'E' || c6 = 'e') then
                            scan_non_strip_head_shape source_count strict_mode true r5
                          else
                            scan_step_word_after_word source_count strict_mode c6 []
                      )
                  )
              )
          )));
    match tail_chars with
    | _ :: _ :: _ :: _ :: _ :: _ :: _ -> ()
    | _ -> ()
  )

/// Core structural theorem for any non-stripping pass (`spo_stripped == false`):
///   1. `no_phantom_markers_in_chars source_count out.spo_chars == true`, and
///   2. running `scan_citations_once` a second time on `out.spo_chars` returns
///      `out.spo_chars` unchanged with ZERO events and `spo_stripped == false`!
private let rec non_stripping_pass_sound_and_idempotent
  (source_count: nat)
  (strict_mode: bool)
  (prev_is_word: bool)
  (cs: list FStar.Char.char)
  : Lemma
      (requires (scan_citations_once source_count strict_mode prev_is_word cs).spo_stripped == false)
      (ensures
        (let out = scan_citations_once source_count strict_mode prev_is_word cs in
         no_phantom_markers_in_chars source_count out.spo_chars == true /\
         (let pass2 = scan_citations_once source_count strict_mode prev_is_word out.spo_chars in
          pass2.spo_chars == out.spo_chars /\
          pass2.spo_events == [] /\
          pass2.spo_stripped == false)))
      (decreases (length cs)) =
  match cs with
  | [] -> ()
  | c :: rest ->
    (match try_match_citation_token prev_is_word cs with
     | OSome tok ->
       let next_prev =
         match rev_list tok.tok_raw with
         | lc :: _ -> is_ascii_word lc
         | [] -> false
       in
       last_char_of_matched_token_boundary prev_is_word cs;
       non_stripping_pass_sound_and_idempotent source_count strict_mode next_prev tok.tok_rest;
       let tail_out = scan_citations_once source_count strict_mode next_prev tok.tok_rest in
       (if next_prev then (
          (match tok.tok_rest with
           | [] -> ()
           | _ :: _ ->
             scan_non_strip_head_shape source_count strict_mode true tok.tok_rest;
             assert_norm (not (is_ascii_word '[')));
          scan_prev_word_irrelevant_on_nonword source_count strict_mode tail_out.spo_chars
        ) else ());
       if tok.tok_digit >= 1 && tok.tok_digit <= source_count then
         canonical_marker_roundtrips source_count strict_mode prev_is_word tok.tok_digit tail_out.spo_chars
       else
         unverified_tag_roundtrips source_count strict_mode prev_is_word tail_out.spo_chars
     | ONone ->
       assert (not (is_superscript_char c));
       non_stripping_pass_sound_and_idempotent source_count strict_mode (is_ascii_word c) rest;
       let tail_out = scan_citations_once source_count strict_mode (is_ascii_word c) rest in
       if c = '[' then (
         assert_norm (not (is_ascii_word '['));
         non_strip_none_open_bracket source_count strict_mode prev_is_word rest
       ) else if c = '(' then (
         assert_norm (not (is_ascii_word '('));
         non_strip_none_open_paren source_count strict_mode prev_is_word rest
       ) else if c = '^' then (
         assert_norm (not (is_ascii_word '^'));
         non_strip_none_caret source_count strict_mode prev_is_word rest
       ) else if c = 'S' || c = 's' then (
         assert_norm (is_ascii_word 'S' && is_ascii_word 's');
         non_strip_none_source_letter source_count strict_mode prev_is_word c rest
       ) else
         no_token_at_plain_char prev_is_word c tail_out.spo_chars
    )

#pop-options

/// Because each stripped pass strictly drops `count_numeric_chars` by >= 1,
/// starting with `fuel > count_numeric_chars cs` guarantees
/// `scan_citations_fixpoint` always halts on a pass with `spo_stripped == false`,
/// where `non_stripping_pass_sound_and_idempotent` holds directly!
private let rec fixpoint_sound_and_idempotent
  (source_count: nat)
  (strict_mode: bool)
  (fuel: nat)
  (cs: list FStar.Char.char)
  (acc_events: list citation_event)
  : Lemma
      (requires fuel > count_numeric_chars cs)
      (ensures
        (let (final_cs, _) = scan_citations_fixpoint source_count strict_mode fuel cs acc_events in
         no_phantom_markers_in_chars source_count final_cs == true /\
         (let p2 = scan_citations_once source_count strict_mode false final_cs in
          p2.spo_chars == final_cs /\ p2.spo_events == [] /\ p2.spo_stripped == false)))
      (decreases fuel) =
  scan_once_decreases_numeric source_count strict_mode false cs;
  let pass = scan_citations_once source_count strict_mode false cs in
  let evts = append acc_events pass.spo_events in
  if not pass.spo_stripped then
    non_stripping_pass_sound_and_idempotent source_count strict_mode false cs
  else
    fixpoint_sound_and_idempotent source_count strict_mode (fuel - 1) pass.spo_chars evts

/// **`normaliser_eliminates_phantoms` (Headline Theorem 2).**
/// Under `PolStrict` or `PolLenientNormalise`, for any `source_count: nat`
/// and any input string `text`:
///   1. Zero phantom or unnormalised bracketed/superscript markers remain in
///      `r1.norm_text` (`no_phantom_markers_in_chars source_count (list_of_string r1.norm_text) == true`),
///      meaning every surviving `[i]` / `[ⁱ]` satisfies `1 <= i <= source_count`.
///   2. A second pass `normalise_citations source_count policy r1.norm_text`
///      is strictly idempotent on `norm_text` and emits zero events
///      (`norm_events == []`, `norm_normalisations == 0`, `norm_strips == 0`,
///      `norm_unverified_tags == 0`).
///   3. Under `PolOff`, `normalise_citations` is the exact identity.
let normaliser_eliminates_phantoms
  (source_count: nat)
  (policy: citation_policy)
  (text: string)
  : Lemma
      (ensures
        (PolOff? policy ==>
          (let r = normalise_citations source_count policy text in
           r.norm_text == text /\ r.norm_events == [])) /\
        ((PolStrict? policy \/ PolLenientNormalise? policy) ==>
          (let r1 = normalise_citations source_count policy text in
           let r2 = normalise_citations source_count policy r1.norm_text in
           no_phantom_markers_in_chars source_count (FStar.String.list_of_string r1.norm_text) == true /\
           r2.norm_text == r1.norm_text /\
           r2.norm_events == [] /\
           r2.norm_normalisations == 0 /\
           r2.norm_strips == 0 /\
           r2.norm_unverified_tags == 0))) =
  if PolOff? policy then ()
  else (
    let strict_mode = PolStrict? policy in
    let cs = FStar.String.list_of_string text in
    let fuel = count_numeric_chars cs + 1 in
    fixpoint_sound_and_idempotent source_count strict_mode fuel cs [];
    let (final_cs, _) = scan_citations_fixpoint source_count strict_mode fuel cs [] in
    FStar.String.list_of_string_of_list final_cs
  )

[@@ noextract_to "FSharp"]
let witness_buggy_text : string = "[¹][⁴]"

#push-options "--fuel 0 --ifuel 1"
/// Constructive go-red refutation witness 2: over `source_count = 3`, input
/// carrying `[⁴]` fails `no_phantom_markers_in_chars 3`, whereas
/// `normalise_citations 3 PolStrict` rewrites `[⁴]` to `[unverified]` and
/// `normalise_citations 3 PolLenientNormalise` strips `[⁴]` completely.
let unstripped_superscript_phantom_witness ()
  : Lemma
      (ensures
        no_phantom_markers_in_chars 3 (FStar.String.list_of_string witness_buggy_text) == false /\
        (normalise_citations 3 PolStrict witness_buggy_text).norm_text == "[¹][unverified]" /\
        (normalise_citations 3 PolStrict witness_buggy_text).norm_unverified_tags == 1 /\
        (normalise_citations 3 PolLenientNormalise witness_buggy_text).norm_text == "[¹]" /\
        (normalise_citations 3 PolLenientNormalise witness_buggy_text).norm_strips == 1 /\
        no_phantom_markers_in_chars 3 (FStar.String.list_of_string (normalise_citations 3 PolStrict witness_buggy_text).norm_text) == true /\
        no_phantom_markers_in_chars 3 (FStar.String.list_of_string (normalise_citations 3 PolLenientNormalise witness_buggy_text).norm_text) == true) =
  assert_norm (no_phantom_markers_in_chars 3 (FStar.String.list_of_string witness_buggy_text) == false);
  assert_norm ((normalise_citations 3 PolStrict witness_buggy_text).norm_text == "[¹][unverified]");
  assert_norm ((normalise_citations 3 PolStrict witness_buggy_text).norm_unverified_tags == 1);
  assert_norm ((normalise_citations 3 PolLenientNormalise witness_buggy_text).norm_text == "[¹]");
  assert_norm ((normalise_citations 3 PolLenientNormalise witness_buggy_text).norm_strips == 1);
  normaliser_eliminates_phantoms 3 PolStrict witness_buggy_text;
  normaliser_eliminates_phantoms 3 PolLenientNormalise witness_buggy_text
#pop-options

#pop-options

// ═══════════════════════════════════════════════════════════════════
// Theorem 3: `pinned_knowledge_citation_sound`
// ═══════════════════════════════════════════════════════════════════

#push-options "--fuel 1 --ifuel 1"

/// Independent declarative specification of when `collection/doc@v~sha256#loc`
/// is `Current` for `admits_reader` against `collections` and `uploads`.
[@@ noextract_to "FSharp"]
let pinned_upload_current_spec
  (admits_reader: string -> bool)
  (collections: list collection_decl)
  (uploads: list knowledge_doc)
  (pinned: pinned_knowledge_ref)
  : prop =
  let r = pinned.pref_ref in
  r.kref_version >= 1 /\
  r.kref_locator >= 0 /\
  pinned.pref_sha256 <> "" /\
  (match find_collection collections r.kref_collection_id with
   | ONone -> False
   | OSome col ->
     col.col_has_uploads == true /\
     admits_reader col.col_id == true /\
     (match find_upload_doc col uploads r.kref_document_id with
      | ONone -> False
      | OSome doc ->
        doc.kdoc_is_live == true /\
        doc.kdoc_is_uploaded_file == true /\
        doc.kdoc_version == r.kref_version /\
        doc.kdoc_content_hash == OSome pinned.pref_sha256 /\
        r.kref_locator < doc.kdoc_chunk_count))

private let rec find_upload_doc_is_citable (col: collection_decl) (uploads: list knowledge_doc) (doc_id: string)
  : Lemma
      (ensures
        (match find_upload_doc col uploads doc_id with
         | ONone -> True
         | OSome doc ->
           doc.kdoc_id == doc_id /\
           col.col_has_uploads == true /\
           doc.kdoc_is_live == true /\
           OSome? doc.kdoc_content_hash /\
           doc.kdoc_is_uploaded_file == true))
      (decreases uploads) =
  match uploads with
  | [] -> ()
  | d :: rest ->
    if d.kdoc_id = doc_id && is_citable_upload col d then ()
    else find_upload_doc_is_citable col rest doc_id

/// Relational withholding noninterference: when the reader is not admitted to
/// `col`, `resolve_pinned_upload` returns `ResWithheld` independently of
/// whatever documents, versions, filenames, or hashes `uploads` contains.
let withheld_upload_blind_to_documents
  (admits_reader: string -> bool)
  (collections: list collection_decl)
  (uploads1 uploads2: list knowledge_doc)
  (pinned: pinned_knowledge_ref)
  : Lemma
      (requires
        pinned.pref_ref.kref_version >= 1 /\
        pinned.pref_ref.kref_locator >= 0 /\
        pinned.pref_sha256 <> "" /\
        (match find_collection collections pinned.pref_ref.kref_collection_id with
         | ONone -> False
         | OSome col -> col.col_has_uploads == true /\ admits_reader col.col_id == false))
      (ensures
        resolve_pinned_upload admits_reader collections uploads1 (OSome pinned) ==
        resolve_pinned_upload admits_reader collections uploads2 (OSome pinned) /\
        ResWithheld? (resolve_pinned_upload admits_reader collections uploads1 (OSome pinned))) = ()

/// **`pinned_knowledge_citation_sound` (Headline Theorem 3).**
/// Complete characterisation of `resolve_pinned_upload` over
/// `collection/doc@v~sha256#loc`:
///   1. `ResCurrent` holds **iff** `pinned_upload_current_spec` holds
///      (caller admitted to upload collection, live uploaded document at
///      `Version = v`, `ContentHash = Some sha256`, and `0 <= loc < ChunkCount`).
///   2. Byte/hash mutation at unchanged `Version = v` (`doc.kdoc_content_hash <> OSome sha256`)
///      yields `ResUnresolved` (never `ResCurrent` and never `ResSuperseded`).
///   3. A newer live upload (`doc.kdoc_version > v` with `v >= 1`, `loc >= 0`,
///      non-empty `sha256`) for an admitted reader yields `ResSuperseded`
///      carrying `OSome ("knowledge:" ^ col.col_id ^ "/" ^ doc.kdoc_id ^ "@" ^ v' ^ "~" ^ sha256')`.
///   4. An unadmitted reader on a well-formed upload-collection reference
///      always receives `ResWithheld ("knowledge-collection:" ^ col.col_id)`.
let pinned_knowledge_citation_sound
  (admits_reader: string -> bool)
  (collections: list collection_decl)
  (uploads: list knowledge_doc)
  (pinned: pinned_knowledge_ref)
  : Lemma
      (ensures
        (let res = resolve_pinned_upload admits_reader collections uploads (OSome pinned) in
         let r = pinned.pref_ref in
         (ResCurrent? res <==> pinned_upload_current_spec admits_reader collections uploads pinned) /\
         (match find_collection collections r.kref_collection_id with
          | ONone -> res == ResUnresolved
          | OSome col ->
            (not col.col_has_uploads ==> res == ResUnresolved) /\
            ((r.kref_version >= 1 /\ r.kref_locator >= 0 /\ pinned.pref_sha256 <> "" /\
              col.col_has_uploads /\ not (admits_reader col.col_id)) ==>
              res == ResWithheld (collection_policy_of col.col_id)) /\
            ((r.kref_version >= 1 /\ r.kref_locator >= 0 /\ pinned.pref_sha256 <> "" /\
              col.col_has_uploads /\ admits_reader col.col_id) ==>
              (match find_upload_doc col uploads r.kref_document_id with
               | ONone -> res == ResUnresolved
               | OSome doc ->
                 (doc.kdoc_version > r.kref_version ==>
                   (res == ResSuperseded (render_pinned_doc_version col.col_id doc) /\
                    OSome? (render_pinned_doc_version col.col_id doc))) /\
                 ((doc.kdoc_version == r.kref_version /\ doc.kdoc_content_hash <> OSome pinned.pref_sha256) ==>
                   res == ResUnresolved) /\
                 ((doc.kdoc_version == r.kref_version /\ r.kref_locator >= doc.kdoc_chunk_count) ==>
                   res == ResUnresolved) /\
                 (doc.kdoc_version < r.kref_version ==>
                   res == ResUnresolved)))))) =
  let r = pinned.pref_ref in
  match find_collection collections r.kref_collection_id with
  | ONone -> ()
  | OSome col -> find_upload_doc_is_citable col uploads r.kref_document_id

[@@ noextract_to "FSharp"]
let allow_all_collections (_: string) : bool = true

#push-options "--fuel 2 --ifuel 1"
/// Constructive go-red refutation witness 3: a version-only upload check that
/// ignores `~sha256` falsely reports `ResCurrent` when document bytes mutate
/// at unchanged `Version = 1`, whereas `resolve_pinned_upload` returns
/// `ResUnresolved`.
let version_only_upload_check_unsound_witness ()
  : Lemma
      (ensures
        (let sha_orig = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" in
         let sha_mut  = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" in
         let col : collection_decl =
           { col_id = "team-docs"; col_has_files = false; col_has_uploads = true; col_declared_hashes = [] }
         in
         let mutated_doc : knowledge_doc =
           {
             kdoc_id = "doc-1";
             kdoc_file_name = "policy.pdf";
             kdoc_version = 1;
             kdoc_chunk_count = 4;
             kdoc_content_hash = OSome sha_mut;
             kdoc_is_live = true;
             kdoc_is_uploaded_file = true;
             kdoc_has_collection_tag = false;
           }
         in
         let pinned : pinned_knowledge_ref =
           {
             pref_ref = { kref_collection_id = "team-docs"; kref_document_id = "doc-1"; kref_version = 1; kref_locator = 0 };
             pref_sha256 = sha_orig;
           }
         in
         let version_only_mutant =
           if mutated_doc.kdoc_version = pinned.pref_ref.kref_version
              && pinned.pref_ref.kref_locator < mutated_doc.kdoc_chunk_count
           then ResCurrent [mutated_doc.kdoc_file_name]
           else ResUnresolved
         in
         let sound = resolve_pinned_upload allow_all_collections [col] [mutated_doc] (OSome pinned) in
         version_only_mutant == ResCurrent ["policy.pdf"] /\
         sound == ResUnresolved /\
         sound <> version_only_mutant)) = ()
#pop-options

#pop-options
