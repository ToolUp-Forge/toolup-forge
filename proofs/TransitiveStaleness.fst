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

/// Seven-kind `CitationRef` DAG bitemporal transitive staleness and
/// shape-preserving selective disclosure redaction, modelled in F* and proved.
///
/// # What this module is
///
/// A hand-written, zero-parameter, closed-type model of the pure narrative
/// citation extraction, seven-kind bitemporal DAG staleness evaluation, and
/// selective disclosure redaction kernels in:
///
///   1. `ToolUp.Platform.Narrative.NarrativeFacts`
///      (`src/ToolUp.Platform.Core/Shared/NarrativeFacts.fs`) —
///      `CitationRef` (all seven cases: `Fact`, `Calc`, `Forecast`,
///      `ModelledFact`, `View`, `Knowledge`, `Session`), `CitationRef.render`,
///      `CitationRef.tryParse`, `componentReferences`, `factRefsInSpan`,
///      `factRefsInElement`, `factRefs`, `notDisclosableMarker`, `redactSpan`,
///      `redactElement`, `redactDeniedFacts`, `CitationStaleness`
///      (`citationsInDocument`, `reachableFactIds`, `resolveEffectiveHead`,
///      `evaluateCitations`, `isStaleAt`, `evaluateDocument`), and its closed
///      `internal module TransitiveStalenessKernel`.
///   2. `ToolUp.Platform.Compose.NarrativeSupersession`
///      (`src/ToolUp.Platform.Server/Server/NarrativeSupersession.fs`) —
///      `restatementsIn` (`withheld`-filtered bitemporal document restatement
///      evaluation) and `TransitiveStalenessBridge`.
///
/// # Model parameters
///
/// Zero opaque function or type parameters: every datatype is a closed `Type0`
/// record or inductive union (covering all 8 `InlineSpan` constructors, all 18
/// `NarrativeElement` constructors with `CardSpec` fields folded directly onto
/// `ElCard` so Custard emits zero mutual `and` type blocks, all 7 `CitationRef`
/// constructors, and all 4 `RestatementNotice` constructors).
///
/// # The two formally verified headline theorems
///
///   * `staleness_iff_transitive_superseder` — at any optional transaction-time
///     cutoff `as_of_ticks` (`ONone` = current head, `OSome t` = historical
///     `AsOf = t`), a citation list or full `NarrativeDocument` is flagged
///     stale (`is_stale_at` / non-empty `evaluate_document`) **iff** the
///     independent seven-kind DAG specification `stale_at_spec` /
///     `document_stale_at_spec` holds: at least one `Fact` reachable directly
///     (`Fact`, including `Component` `"factRefs"`) or transitively (`Calc`,
///     `Forecast`, `ModelledFact`, `View`, `Session` via `DerivedInputs`) has
///     an active non-self superseding step at `as_of_ticks`, or a cited
///     `Calc` / `Forecast` / `ModelledFact` / `View` / `Session` watermark
///     moved at `<= t`, or a cited `Knowledge` passage was superseded at `<= t`.
///     Paired with multi-hop active chain soundness
///     (`effective_head_is_active_reachable_terminal`), historical replay
///     noninterference under future restatements (`AsOf > t`)
///     (`future_restatement_replay_invariant`), withheld-head non-disclosive
///     count conservation and noninterference (`withheld_head_noninterference`),
///     and constructive Defect F1 counterexample witness
///     `omitted_component_misses_staleness_witness`.
///   * `redaction_complete_and_shape_preserving` — `redact_denied_facts`
///     eliminates every denied reference from `unmasked_refs_in_document` and
///     `component_refs_in_document` (zero denied references survive in
///     `extract_active_citations` or any `Component` `"factRefs"`), masks every
///     denied `InlineSpan.Metric` value to `not_disclosable_marker policy_ref`
///     while preserving its `label` and opaque `OSome r` reference ID verbatim,
///     preserves the entire 18-case `NarrativeElement` / 8-case `InlineSpan` /
///     section / card / accordion / tab / table / list / component-prop
///     skeleton (`same_doc_shape`), is the exact identity when zero cited
///     references are denied, and is strictly idempotent on a second pass.
///     Paired with constructive Defect F1 counterexample witness
///     `omitted_component_leaks_denied_binding_witness`.

module TransitiveStaleness

(* ───────────────────────────────────────────────────────────────────
   PART 0 — Small closed `Type0` helpers and UTF-16 character scanning
   (Custard-clean: zero extra `FStar.*` ulib `.fs` extraction files).
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `'a option`.
type opt (a: Type0) =
  | ONone : opt a
  | OSome : item: a -> opt a

/// F#: `'a * 'b` (used inside recursive inductive lists to avoid mutual `and`
/// type blocks, which trigger `FS0010` in F# strict indentation).
type pair (a: Type0) (b: Type0) =
  | Pair : first: a -> second: b -> pair a b

/// F#: `List.length`.
let rec length (#a: Type0) (xs: list a) : Tot nat (decreases xs) =
  match xs with
  | [] -> 0
  | _ :: rest -> 1 + length rest

/// F#: `List.append` (`@`).
let rec append (#a: Type0) (xs: list a) (ys: list a) : Tot (list a) (decreases xs) =
  match xs with
  | [] -> ys
  | x :: rest -> x :: append rest ys

/// F#: `List.map`.
let rec map_list (#a #b: Type0) (f: a -> b) (xs: list a) : Tot (list b) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest -> f x :: map_list f rest

/// F#: `List.collect`.
let rec collect_list (#a #b: Type0) (f: a -> list b) (xs: list a) : Tot (list b) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest -> append (f x) (collect_list f rest)

/// F#: `List.filter`.
let rec filter_list (#a: Type0) (pred: a -> bool) (xs: list a) : Tot (list a) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest -> if pred x then x :: filter_list pred rest else filter_list pred rest

/// F#: `List.choose`.
let rec choose_list (#a #b: Type0) (f: a -> opt b) (xs: list a) : Tot (list b) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest ->
    (match f x with
     | OSome y -> y :: choose_list f rest
     | ONone -> choose_list f rest)

/// F#: `List.exists`.
let rec exists_list (#a: Type0) (pred: a -> bool) (xs: list a) : Tot bool (decreases xs) =
  match xs with
  | [] -> false
  | x :: rest -> pred x || exists_list pred rest

/// F#: `List.forall`.
let rec forall_list (#a: Type0) (pred: a -> bool) (xs: list a) : Tot bool (decreases xs) =
  match xs with
  | [] -> true
  | x :: rest -> pred x && forall_list pred rest

/// F#: `List.contains` on `string`.
let rec mem_str (s: string) (xs: list string) : Tot bool (decreases xs) =
  match xs with
  | [] -> false
  | x :: rest -> x = s || mem_str s rest

/// First-seen deduplication on `list string` (F#: `List.distinct`).
let rec dedup_strings_acc (seen: list string) (xs: list string) : Tot (list string) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest ->
    if mem_str x seen then dedup_strings_acc seen rest
    else x :: dedup_strings_acc (x :: seen) rest

let dedup_strings (xs: list string) : list string = dedup_strings_acc [] xs

/// F#: `String.concat sep parts`.
let rec join_strings (sep: string) (parts: list string) : Tot string (decreases parts) =
  match parts with
  | [] -> ""
  | [p] -> p
  | p :: rest -> p ^ sep ^ join_strings sep rest

/// Exact `.NET` `System.Char.IsWhiteSpace` across all 65,536 UTF-16 BMP code units.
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

/// F#: `System.String.IsNullOrWhiteSpace`.
let is_null_or_whitespace (s: string) : bool =
  all_ws_chars (FStar.String.list_of_string s)

/// Exact 6-character delimiter predicate of `NarrativeFacts.componentReferences`
/// (`','`, `' '`, `';'`, `'\n'`, `'\r'`, `'\t'`).
let is_comp_sep (c: FStar.Char.char) : bool =
  let n = FStar.Char.int_of_char c in
  n = 44 || n = 32 || n = 59 || n = 10 || n = 13 || n = 9

let rec take_non_sep (cs: list FStar.Char.char) : Tot (list FStar.Char.char) (decreases cs) =
  match cs with
  | [] -> []
  | c :: rest -> if is_comp_sep c then [] else c :: take_non_sep rest

let rec drop_non_sep (cs: list FStar.Char.char) : Tot (list FStar.Char.char) (decreases cs) =
  match cs with
  | [] -> []
  | c :: rest -> if is_comp_sep c then c :: rest else drop_non_sep rest

private let rec drop_non_sep_len (cs: list FStar.Char.char)
  : Lemma (ensures length (drop_non_sep cs) <= length cs) (decreases cs) =
  match cs with
  | [] -> ()
  | c :: rest -> if is_comp_sep c then () else drop_non_sep_len rest

let rec split_comp_chars (cs: list FStar.Char.char) : Tot (list string) (decreases (length cs)) =
  match cs with
  | [] -> []
  | c :: rest ->
    if is_comp_sep c then split_comp_chars rest
    else (
      drop_non_sep_len rest;
      FStar.String.string_of_list (c :: take_non_sep rest) :: split_comp_chars (drop_non_sep rest)
    )

/// F#: `NarrativeFacts.componentReferences`.
let component_references (value: string) : list string =
  split_comp_chars (FStar.String.list_of_string value)

(* ───────────────────────────────────────────────────────────────────
   PART 1 — Seven-kind `CitationRef` algebra (`NarrativeFacts.CitationRef`).
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `NarrativeFacts.CitationRef` (closed 7-kind union).
type citation_ref =
  | CRFact : fact_id: string -> citation_ref
  | CRCalc : id: string -> citation_ref
  | CRForecast : id: string -> citation_ref
  | CRModelledFact : id: string -> citation_ref
  | CRView : id: string -> citation_ref
  | CRKnowledge : id: string -> citation_ref
  | CRSession : session_id: string -> commitment: string -> citation_ref

/// F#: `List.contains` on `citation_ref`.
let rec mem_citation (c: citation_ref) (cs: list citation_ref) : Tot bool (decreases cs) =
  match cs with
  | [] -> false
  | x :: rest -> x = c || mem_citation c rest

/// First-seen deduplication on `list citation_ref` (F#: `List.distinct`).
let rec dedup_citations_acc (seen: list citation_ref) (cs: list citation_ref)
  : Tot (list citation_ref) (decreases cs) =
  match cs with
  | [] -> []
  | c :: rest ->
    if mem_citation c seen then dedup_citations_acc seen rest
    else c :: dedup_citations_acc (c :: seen) rest

let dedup_citations (cs: list citation_ref) : list citation_ref = dedup_citations_acc [] cs

/// F#: `NarrativeFacts.CitationRef.kind`.
let citation_ref_kind (c: citation_ref) : string =
  match c with
  | CRFact _ -> "fact"
  | CRCalc _ -> "calc"
  | CRForecast _ -> "fcst"
  | CRModelledFact _ -> "mfact"
  | CRView _ -> "view"
  | CRKnowledge _ -> "knowledge"
  | CRSession _ _ -> "session"

/// F#: `NarrativeFacts.CitationRef.render`.
let render_citation_ref (c: citation_ref) : string =
  match c with
  | CRFact id -> id
  | CRSession session_id commitment -> "session:" ^ (session_id ^ (":" ^ commitment))
  | CRCalc id -> "calc:" ^ id
  | CRForecast id -> "fcst:" ^ id
  | CRModelledFact id -> "mfact:" ^ id
  | CRView id -> "view:" ^ id
  | CRKnowledge id -> "knowledge:" ^ id

/// Split `cs` at the first `':'`, returning `ONone` when absent.
let rec split_first_colon (cs: list FStar.Char.char)
  : Tot (opt (pair (list FStar.Char.char) (list FStar.Char.char))) (decreases cs) =
  match cs with
  | [] -> ONone
  | c :: rest ->
    if c = ':' then OSome (Pair [] rest)
    else (
      match split_first_colon rest with
      | ONone -> ONone
      | OSome (Pair prefix suffix) -> OSome (Pair (c :: prefix) suffix)
    )

/// F#: `NarrativeFacts.CitationRef.tryParse`.
let try_parse_citation_ref (reference: string) : opt citation_ref =
  let cs = FStar.String.list_of_string reference in
  if all_ws_chars cs then ONone
  else (
    match split_first_colon cs with
    | ONone -> OSome (CRFact reference)
    | OSome (Pair prefix suffix) ->
      if Nil? prefix || Nil? suffix then ONone
      else (
        let kind_str = FStar.String.string_of_list prefix in
        let id_str = FStar.String.string_of_list suffix in
        if kind_str = "calc" then OSome (CRCalc id_str)
        else if kind_str = "fcst" then OSome (CRForecast id_str)
        else if kind_str = "mfact" then OSome (CRModelledFact id_str)
        else if kind_str = "view" then OSome (CRView id_str)
        else if kind_str = "knowledge" then OSome (CRKnowledge id_str)
        else if kind_str = "session" then (
          match split_first_colon suffix with
          | OSome (Pair sess_cs comm_cs) ->
            if Nil? sess_cs || Nil? comm_cs then ONone
            else OSome (CRSession (FStar.String.string_of_list sess_cs) (FStar.String.string_of_list comm_cs))
          | ONone -> ONone
        )
        else ONone
      )
  )

let rec no_colon_chars (cs: list FStar.Char.char) : Tot bool (decreases cs) =
  match cs with
  | [] -> true
  | c :: rest -> c <> ':' && no_colon_chars rest

/// Syntactic well-formedness of a `citation_ref` value produced by `tryParse`.
let valid_citation_ref (c: citation_ref) : bool =
  match c with
  | CRFact fid ->
    let cs = FStar.String.list_of_string fid in
    not (all_ws_chars cs) && no_colon_chars cs
  | CRCalc id
  | CRForecast id
  | CRModelledFact id
  | CRView id
  | CRKnowledge id -> Cons? (FStar.String.list_of_string id)
  | CRSession sess comm ->
    let scs = FStar.String.list_of_string sess in
    let ccs = FStar.String.list_of_string comm in
    Cons? scs && no_colon_chars scs && Cons? ccs

(* ───────────────────────────────────────────────────────────────────
   PART 2 — `NarrativeDocument` AST (all 8 `InlineSpan` cases and all 18
   `NarrativeElement` cases) and key-value property lists.
   ─────────────────────────────────────────────────────────────────── *)

/// Closed key-value entry standing for `Map<string, string>` entries on
/// `Component` props, `denied` policy maps, and `SettingsDisplay`.
type prop_entry = {
  prop_key: string;
  prop_val: string;
}

let rec assoc_lookup (key: string) (entries: list prop_entry) : Tot (opt string) (decreases entries) =
  match entries with
  | [] -> ONone
  | e :: rest -> if e.prop_key = key then OSome e.prop_val else assoc_lookup key rest

let rec assoc_remove (key: string) (entries: list prop_entry) : Tot (list prop_entry) (decreases entries) =
  match entries with
  | [] -> []
  | e :: rest ->
    if e.prop_key = key then assoc_remove key rest
    else e :: assoc_remove key rest

let rec assoc_upsert (key: string) (value: string) (entries: list prop_entry)
  : Tot (list prop_entry) (decreases entries) =
  match entries with
  | [] -> [{ prop_key = key; prop_val = value }]
  | e :: rest ->
    if e.prop_key = key then { prop_key = key; prop_val = value } :: assoc_remove key rest
    else e :: assoc_upsert key value rest

/// F#: `ToolUp.Platform.Narrative.Severity`.
type severity =
  | SevInfo : severity
  | SevNotice : severity
  | SevWarning : severity
  | SevCritical : severity

/// F#: `ToolUp.Platform.Narrative.TableAlignment`.
type table_alignment =
  | AlignLeft : table_alignment
  | AlignRight : table_alignment
  | AlignCenter : table_alignment

/// F#: `ToolUp.Platform.Narrative.MediaSource`.
type media_source = {
  msrc_src: string;
  msrc_type: opt string;
}

/// F#: `ToolUp.Platform.Narrative.MediaTrack`.
type media_track = {
  mtrk_src: string;
  mtrk_kind: string;
  mtrk_label: string;
  mtrk_srclang: opt string;
  mtrk_is_default: bool;
}

/// F#: `ToolUp.Platform.Narrative.VideoSpec`.
type video_spec = {
  vspec_sources: list media_source;
  vspec_poster: opt string;
  vspec_tracks: list media_track;
  vspec_caption: opt string;
}

/// F#: `ToolUp.Platform.Narrative.AudioSpec`.
type audio_spec = {
  aspec_sources: list media_source;
  aspec_tracks: list media_track;
  aspec_caption: opt string;
}

/// F#: `ToolUp.Platform.Narrative.ImageSpec`.
type image_spec = {
  ispec_src: string;
  ispec_alt: string;
  ispec_caption: opt string;
  ispec_href: opt string;
}

/// F#: `ToolUp.Platform.Narrative.EmbedSpec`.
type embed_spec = {
  espec_url: string;
  espec_title: string;
  espec_aspect_ratio: opt string;
}

/// F#: `ToolUp.Platform.Narrative.InlineSpan` (all 8 constructors, recursive
/// on `SpLink`).
type inline_span =
  | SpText : text: string -> inline_span
  | SpEmphasis : text: string -> inline_span
  | SpStrong : text: string -> inline_span
  | SpMetric : label: string -> value: string -> fact_ref: opt string -> inline_span
  | SpCode : text: string -> inline_span
  | SpLink : href: string -> spans: list inline_span -> inline_span
  | SpImage : src: string -> alt: string -> title: opt string -> inline_span
  | SpBr : inline_span

/// F#: `ToolUp.Platform.Narrative.NarrativeElement` (all 18 constructors;
/// `CardSpec` fields folded directly onto `ElCard` and `Accordion` / `Tabs`
/// panels carried via `pair` so Custard emits a single inductive union).
type narrative_element =
  | ElParagraph : spans: list inline_span -> narrative_element
  | ElHeading : level: int -> spans: list inline_span -> narrative_element
  | ElBulletList : items: list (list inline_span) -> narrative_element
  | ElOrderedList : items: list (list inline_span) -> narrative_element
  | ElKeyValueGrid : pairs: list (pair string (list inline_span)) -> narrative_element
  | ElTable :
      columns: list (pair string table_alignment) ->
      rows: list (list (list inline_span)) ->
      narrative_element
  | ElCallout : sev: severity -> spans: list inline_span -> narrative_element
  | ElCodeBlock : language: opt string -> content: string -> narrative_element
  | ElBlockquote : citation: opt string -> spans: list inline_span -> narrative_element
  | ElDivider : narrative_element
  | ElVideo : spec: video_spec -> narrative_element
  | ElAudio : spec: audio_spec -> narrative_element
  | ElImageGallery : images: list image_spec -> narrative_element
  | ElEmbed : spec: embed_spec -> narrative_element
  | ElCard :
      heading: opt string ->
      image: opt image_spec ->
      body: list narrative_element ->
      narrative_element
  | ElAccordion : panels: list (pair string (list narrative_element)) -> narrative_element
  | ElTabs : panels: list (pair string (list narrative_element)) -> narrative_element
  | ElComponent : name: string -> props: list prop_entry -> narrative_element

/// F#: `ToolUp.Platform.Narrative.NarrativeProvenance`.
type narrative_provenance = {
  nprov_module_id: string;
  nprov_page_route: opt string;
  nprov_generated_at_ticks: int;
  nprov_settings_key: string;
  nprov_settings_display: list prop_entry;
}

/// F#: `ToolUp.Platform.Narrative.NarrativeSection`.
type narrative_section = {
  nsec_id: string;
  nsec_heading: string;
  nsec_subheading: opt string;
  nsec_elements: list narrative_element;
}

/// F#: `ToolUp.Platform.Narrative.NarrativeDocument`.
type narrative_document = {
  ndoc_title: string;
  ndoc_subtitle: opt string;
  ndoc_sections: list narrative_section;
  ndoc_provenance: opt narrative_provenance;
  ndoc_lang: opt string;
  ndoc_canonical_url: opt string;
}

(* ───────────────────────────────────────────────────────────────────
   PART 3 — Tree reference extraction and selective disclosure redaction
   (`NarrativeFacts.factRefs*`, `redactDeniedFacts`).
   ─────────────────────────────────────────────────────────────────── *)

let fact_refs_prop : string = "factRefs"
let withheld_prop : string = "withheld"

/// F#: `NarrativeFacts.describingProps`, as a predicate on a prop's key.
let is_describing_key (key: string) : bool =
  key = "chart.kind" || key = "chart.title"

let is_describing_prop (e: prop_entry) : bool = is_describing_key e.prop_key

/// F#: `NarrativeFacts.notDisclosableMarker`.
let not_disclosable_marker (policy_ref: string) : string =
  "[not disclosable under policy " ^ policy_ref ^ "]"

/// F#: `NarrativeFacts.factRefsInSpan`.
let rec fact_refs_in_span (sp: inline_span) : Tot (list string) (decreases sp) =
  match sp with
  | SpMetric _ _ (OSome r) -> [r]
  | SpMetric _ _ ONone -> []
  | SpLink _ spans -> fact_refs_in_spans spans
  | SpText _
  | SpEmphasis _
  | SpStrong _
  | SpCode _
  | SpImage _ _ _
  | SpBr -> []

and fact_refs_in_spans (sps: list inline_span) : Tot (list string) (decreases sps) =
  match sps with
  | [] -> []
  | sp :: rest -> append (fact_refs_in_span sp) (fact_refs_in_spans rest)

let rec fact_refs_in_span_rows (items: list (list inline_span)) : Tot (list string) (decreases items) =
  match items with
  | [] -> []
  | row :: rest -> append (fact_refs_in_spans row) (fact_refs_in_span_rows rest)

let rec fact_refs_in_kv_pairs (pairs: list (pair string (list inline_span)))
  : Tot (list string) (decreases pairs) =
  match pairs with
  | [] -> []
  | Pair _ sps :: rest -> append (fact_refs_in_spans sps) (fact_refs_in_kv_pairs rest)

let rec fact_refs_in_table_rows (rows: list (list (list inline_span)))
  : Tot (list string) (decreases rows) =
  match rows with
  | [] -> []
  | r :: rest -> append (fact_refs_in_span_rows r) (fact_refs_in_table_rows rest)

/// F#: `NarrativeFacts.factRefsInElement`.
let rec fact_refs_in_element (el: narrative_element) : Tot (list string) (decreases el) =
  match el with
  | ElParagraph sps -> fact_refs_in_spans sps
  | ElHeading _ sps -> fact_refs_in_spans sps
  | ElBulletList items -> fact_refs_in_span_rows items
  | ElOrderedList items -> fact_refs_in_span_rows items
  | ElKeyValueGrid pairs -> fact_refs_in_kv_pairs pairs
  | ElTable _ rows -> fact_refs_in_table_rows rows
  | ElCallout _ sps -> fact_refs_in_spans sps
  | ElBlockquote _ sps -> fact_refs_in_spans sps
  | ElCard _ _ body -> fact_refs_in_elements body
  | ElAccordion panels -> fact_refs_in_panels panels
  | ElTabs panels -> fact_refs_in_panels panels
  | ElCodeBlock _ _
  | ElDivider
  | ElVideo _
  | ElAudio _
  | ElImageGallery _
  | ElEmbed _ -> []
  | ElComponent _ props ->
    (match assoc_lookup fact_refs_prop props with
     | OSome v -> component_references v
     | ONone -> [])

and fact_refs_in_elements (els: list narrative_element) : Tot (list string) (decreases els) =
  match els with
  | [] -> []
  | el :: rest -> append (fact_refs_in_element el) (fact_refs_in_elements rest)

and fact_refs_in_panels (panels: list (pair string (list narrative_element)))
  : Tot (list string) (decreases panels) =
  match panels with
  | [] -> []
  | Pair _ body :: rest -> append (fact_refs_in_elements body) (fact_refs_in_panels rest)

let rec fact_refs_in_sections (secs: list narrative_section) : Tot (list string) (decreases secs) =
  match secs with
  | [] -> []
  | s :: rest -> append (fact_refs_in_elements s.nsec_elements) (fact_refs_in_sections rest)

/// F#: raw ordered reference list backing `NarrativeFacts.factRefs`.
let fact_refs_in_document (doc: narrative_document) : list string =
  fact_refs_in_sections doc.ndoc_sections

/// References bound inside `Component` `"factRefs"` props anywhere in `doc`.
let rec component_refs_in_element (el: narrative_element) : Tot (list string) (decreases el) =
  match el with
  | ElCard _ _ body -> component_refs_in_elements body
  | ElAccordion panels -> component_refs_in_panels panels
  | ElTabs panels -> component_refs_in_panels panels
  | ElComponent _ props ->
    (match assoc_lookup fact_refs_prop props with
     | OSome v -> component_references v
     | ONone -> [])
  | ElParagraph _
  | ElHeading _ _
  | ElBulletList _
  | ElOrderedList _
  | ElKeyValueGrid _
  | ElTable _ _
  | ElCallout _ _
  | ElCodeBlock _ _
  | ElBlockquote _ _
  | ElDivider
  | ElVideo _
  | ElAudio _
  | ElImageGallery _
  | ElEmbed _ -> []

and component_refs_in_elements (els: list narrative_element) : Tot (list string) (decreases els) =
  match els with
  | [] -> []
  | el :: rest -> append (component_refs_in_element el) (component_refs_in_elements rest)

and component_refs_in_panels (panels: list (pair string (list narrative_element)))
  : Tot (list string) (decreases panels) =
  match panels with
  | [] -> []
  | Pair _ body :: rest -> append (component_refs_in_elements body) (component_refs_in_panels rest)

let rec component_refs_in_sections (secs: list narrative_section) : Tot (list string) (decreases secs) =
  match secs with
  | [] -> []
  | s :: rest -> append (component_refs_in_elements s.nsec_elements) (component_refs_in_sections rest)

let component_refs_in_document (doc: narrative_document) : list string =
  component_refs_in_sections doc.ndoc_sections

/// Whether `SpMetric(_, value, OSome fact_ref)` has already been masked to its
/// denied policy marker under `denied`.
let is_masked_for (denied: list prop_entry) (fact_ref: string) (value: string) : bool =
  match assoc_lookup fact_ref denied with
  | OSome policy_ref -> value = not_disclosable_marker policy_ref
  | ONone -> false

/// Active (unmasked) disclosed references in spans and elements: any `SpMetric`
/// whose value is NOT masked to `not_disclosable_marker policy_ref` plus every
/// surviving `Component` `"factRefs"` binding.
let rec unmasked_refs_in_span (denied: list prop_entry) (sp: inline_span)
  : Tot (list string) (decreases sp) =
  match sp with
  | SpMetric _ value (OSome r) -> if is_masked_for denied r value then [] else [r]
  | SpMetric _ _ ONone -> []
  | SpLink _ spans -> unmasked_refs_in_spans denied spans
  | SpText _
  | SpEmphasis _
  | SpStrong _
  | SpCode _
  | SpImage _ _ _
  | SpBr -> []

and unmasked_refs_in_spans (denied: list prop_entry) (sps: list inline_span)
  : Tot (list string) (decreases sps) =
  match sps with
  | [] -> []
  | sp :: rest -> append (unmasked_refs_in_span denied sp) (unmasked_refs_in_spans denied rest)

let rec unmasked_refs_in_span_rows (denied: list prop_entry) (items: list (list inline_span))
  : Tot (list string) (decreases items) =
  match items with
  | [] -> []
  | row :: rest -> append (unmasked_refs_in_spans denied row) (unmasked_refs_in_span_rows denied rest)

let rec unmasked_refs_in_kv_pairs (denied: list prop_entry) (pairs: list (pair string (list inline_span)))
  : Tot (list string) (decreases pairs) =
  match pairs with
  | [] -> []
  | Pair _ sps :: rest -> append (unmasked_refs_in_spans denied sps) (unmasked_refs_in_kv_pairs denied rest)

let rec unmasked_refs_in_table_rows (denied: list prop_entry) (rows: list (list (list inline_span)))
  : Tot (list string) (decreases rows) =
  match rows with
  | [] -> []
  | r :: rest -> append (unmasked_refs_in_span_rows denied r) (unmasked_refs_in_table_rows denied rest)

let rec unmasked_refs_in_element (denied: list prop_entry) (el: narrative_element)
  : Tot (list string) (decreases el) =
  match el with
  | ElParagraph sps -> unmasked_refs_in_spans denied sps
  | ElHeading _ sps -> unmasked_refs_in_spans denied sps
  | ElBulletList items -> unmasked_refs_in_span_rows denied items
  | ElOrderedList items -> unmasked_refs_in_span_rows denied items
  | ElKeyValueGrid pairs -> unmasked_refs_in_kv_pairs denied pairs
  | ElTable _ rows -> unmasked_refs_in_table_rows denied rows
  | ElCallout _ sps -> unmasked_refs_in_spans denied sps
  | ElBlockquote _ sps -> unmasked_refs_in_spans denied sps
  | ElCard _ _ body -> unmasked_refs_in_elements denied body
  | ElAccordion panels -> unmasked_refs_in_panels denied panels
  | ElTabs panels -> unmasked_refs_in_panels denied panels
  | ElCodeBlock _ _
  | ElDivider
  | ElVideo _
  | ElAudio _
  | ElImageGallery _
  | ElEmbed _ -> []
  | ElComponent _ props ->
    (match assoc_lookup fact_refs_prop props with
     | OSome v -> component_references v
     | ONone -> [])

and unmasked_refs_in_elements (denied: list prop_entry) (els: list narrative_element)
  : Tot (list string) (decreases els) =
  match els with
  | [] -> []
  | el :: rest -> append (unmasked_refs_in_element denied el) (unmasked_refs_in_elements denied rest)

and unmasked_refs_in_panels (denied: list prop_entry) (panels: list (pair string (list narrative_element)))
  : Tot (list string) (decreases panels) =
  match panels with
  | [] -> []
  | Pair _ body :: rest -> append (unmasked_refs_in_elements denied body) (unmasked_refs_in_panels denied rest)

let rec unmasked_refs_in_sections (denied: list prop_entry) (secs: list narrative_section)
  : Tot (list string) (decreases secs) =
  match secs with
  | [] -> []
  | s :: rest -> append (unmasked_refs_in_elements denied s.nsec_elements) (unmasked_refs_in_sections denied rest)

let unmasked_refs_in_document (denied: list prop_entry) (doc: narrative_document) : list string =
  unmasked_refs_in_sections denied doc.ndoc_sections

/// Active disclosed `citation_ref`s surviving in `doc`.
let extract_active_citations (denied: list prop_entry) (doc: narrative_document) : list citation_ref =
  dedup_citations (choose_list try_parse_citation_ref (unmasked_refs_in_document denied doc))

/// F#: `NarrativeFacts.redactSpan`.
let rec redact_span (denied: list prop_entry) (sp: inline_span)
  : Tot inline_span (decreases sp) =
  match sp with
  | SpMetric label _ (OSome r) ->
    (match assoc_lookup r denied with
     | OSome policy_ref -> SpMetric label (not_disclosable_marker policy_ref) (OSome r)
     | ONone -> sp)
  | SpLink href spans -> SpLink href (redact_spans denied spans)
  | SpMetric _ _ ONone
  | SpText _
  | SpEmphasis _
  | SpStrong _
  | SpCode _
  | SpImage _ _ _
  | SpBr -> sp

and redact_spans (denied: list prop_entry) (sps: list inline_span)
  : Tot (list inline_span) (decreases sps) =
  match sps with
  | [] -> []
  | sp :: rest -> redact_span denied sp :: redact_spans denied rest

let rec redact_span_rows (denied: list prop_entry) (items: list (list inline_span))
  : Tot (list (list inline_span)) (decreases items) =
  match items with
  | [] -> []
  | row :: rest -> redact_spans denied row :: redact_span_rows denied rest

let rec redact_kv_pairs (denied: list prop_entry) (pairs: list (pair string (list inline_span)))
  : Tot (list (pair string (list inline_span))) (decreases pairs) =
  match pairs with
  | [] -> []
  | Pair k sps :: rest -> Pair k (redact_spans denied sps) :: redact_kv_pairs denied rest

let rec redact_table_rows (denied: list prop_entry) (rows: list (list (list inline_span)))
  : Tot (list (list (list inline_span))) (decreases rows) =
  match rows with
  | [] -> []
  | r :: rest -> redact_span_rows denied r :: redact_table_rows denied rest

let lookup_denied_policy (denied: list prop_entry) (r: string) : opt string =
  assoc_lookup r denied

let is_not_denied (denied: list prop_entry) (r: string) : bool =
  ONone? (assoc_lookup r denied)

/// F#: `NarrativeFacts.redactElement`.
let rec redact_element (denied: list prop_entry) (el: narrative_element)
  : Tot narrative_element (decreases el) =
  match el with
  | ElParagraph sps -> ElParagraph (redact_spans denied sps)
  | ElHeading lvl sps -> ElHeading lvl (redact_spans denied sps)
  | ElBulletList items -> ElBulletList (redact_span_rows denied items)
  | ElOrderedList items -> ElOrderedList (redact_span_rows denied items)
  | ElKeyValueGrid pairs -> ElKeyValueGrid (redact_kv_pairs denied pairs)
  | ElTable cols rows -> ElTable cols (redact_table_rows denied rows)
  | ElCallout sev sps -> ElCallout sev (redact_spans denied sps)
  | ElBlockquote cite sps -> ElBlockquote cite (redact_spans denied sps)
  | ElCard heading img body -> ElCard heading img (redact_elements denied body)
  | ElAccordion panels -> ElAccordion (redact_panels denied panels)
  | ElTabs panels -> ElTabs (redact_panels denied panels)
  | ElCodeBlock _ _
  | ElDivider
  | ElVideo _
  | ElAudio _
  | ElImageGallery _
  | ElEmbed _ -> el
  | ElComponent name props ->
    (match assoc_lookup fact_refs_prop props with
     | ONone -> el
     | OSome raw_val ->
       let bound = component_references raw_val in
       let refused = dedup_strings (choose_list (lookup_denied_policy denied) bound) in
       if Nil? refused then el
       else (
         let kept = filter_list (is_not_denied denied) bound in
         let described = filter_list is_describing_prop props in
         let props1 =
           if Nil? kept then described
           else assoc_upsert fact_refs_prop (join_strings "," kept) described
         in
         let withheld_val = join_strings " " (map_list not_disclosable_marker refused) in
         ElComponent name (assoc_upsert withheld_prop withheld_val props1)
       ))

and redact_elements (denied: list prop_entry) (els: list narrative_element)
  : Tot (list narrative_element) (decreases els) =
  match els with
  | [] -> []
  | el :: rest -> redact_element denied el :: redact_elements denied rest

and redact_panels (denied: list prop_entry) (panels: list (pair string (list narrative_element)))
  : Tot (list (pair string (list narrative_element))) (decreases panels) =
  match panels with
  | [] -> []
  | Pair t body :: rest -> Pair t (redact_elements denied body) :: redact_panels denied rest

let rec redact_sections (denied: list prop_entry) (secs: list narrative_section)
  : Tot (list narrative_section) (decreases secs) =
  match secs with
  | [] -> []
  | s :: rest ->
    { s with nsec_elements = redact_elements denied s.nsec_elements } :: redact_sections denied rest

/// F#: `NarrativeFacts.redactDeniedFacts`.
let redact_denied_facts (denied: list prop_entry) (doc: narrative_document) : narrative_document =
  if Nil? denied then doc
  else { doc with ndoc_sections = redact_sections denied doc.ndoc_sections }

(* ───────────────────────────────────────────────────────────────────
   PART 4 — Seven-kind bitemporal DAG staleness evaluator
   (`NarrativeFacts.CitationStaleness` & `NarrativeSupersession.restatementsIn`).
   ─────────────────────────────────────────────────────────────────── *)

/// F#: `NarrativeFacts.BitemporalFactNode`.
type bitemporal_fact_node = {
  bfn_fact_id: string;
  bfn_as_of_ticks: int;
  bfn_superseded_by: opt string;
  bfn_rendering: opt string;
  bfn_disclosable: bool;
}

/// F#: `NarrativeFacts.BitemporalMovedSource`.
type bitemporal_moved_source = {
  bms_moved_at_ticks: int;
  bms_detail: opt string;
}

type derived_input_entry = {
  die_citation: citation_ref;
  die_fact_ids: list string;
}

type moved_source_entry = {
  mse_reference: string;
  mse_moved: bitemporal_moved_source;
}

/// F#: `NarrativeFacts.CitationStalenessSnapshot`.
type citation_staleness_snapshot = {
  snap_facts: list bitemporal_fact_node;
  snap_derived_inputs: list derived_input_entry;
  snap_moved_views: list moved_source_entry;
  snap_superseded_knowledge: list moved_source_entry;
}

/// F#: `NarrativeFacts.RestatementNotice`.
type restatement_notice =
  | RNFactSuperseded :
      superseded_fact_id: string ->
      current_head_fact_id: string ->
      current_rendering: opt string ->
      restatement_notice
  | RNFactRestatementWithheld : count: int -> restatement_notice
  | RNViewMoved : reference: string -> detail: opt string -> restatement_notice
  | RNKnowledgeSuperseded : cited_reference: string -> current_reference: opt string -> restatement_notice

/// F#: `NarrativeFacts.CitationStaleness.citationsInDocument`.
let citations_in_document (doc: narrative_document) : list citation_ref =
  dedup_citations (choose_list try_parse_citation_ref (fact_refs_in_document doc))

let rec lookup_derived_inputs (c: citation_ref) (entries: list derived_input_entry)
  : Tot (list string) (decreases entries) =
  match entries with
  | [] -> []
  | e :: rest -> if e.die_citation = c then e.die_fact_ids else lookup_derived_inputs c rest

/// Underlying `FactId` targets of a single `citation_ref` across all 7 kinds.
let citation_fact_targets (derived_inputs: list derived_input_entry) (c: citation_ref) : list string =
  match c with
  | CRFact fid -> [fid]
  | CRCalc _
  | CRForecast _
  | CRModelledFact _
  | CRView _
  | CRSession _ _ -> lookup_derived_inputs c derived_inputs
  | CRKnowledge _ -> []

/// F#: `NarrativeFacts.CitationStaleness.reachableFactIds`.
let reachable_fact_ids (derived_inputs: list derived_input_entry) (citations: list citation_ref)
  : list string =
  dedup_strings (collect_list (citation_fact_targets derived_inputs) citations)

let rec find_fact (fact_id: string) (facts: list bitemporal_fact_node)
  : Tot (opt bitemporal_fact_node) (decreases facts) =
  match facts with
  | [] -> ONone
  | n :: rest -> if n.bfn_fact_id = fact_id then OSome n else find_fact fact_id rest

/// Ghost pigeonhole measure counting how many entries in `facts` have a
/// `bfn_fact_id` not yet present in `visited`.
[@@ noextract_to "FSharp"]
let rec count_unvisited (facts: list bitemporal_fact_node) (visited: list string)
  : Tot nat (decreases facts) =
  match facts with
  | [] -> 0
  | n :: rest ->
    (if mem_str n.bfn_fact_id visited then 0 else 1) + count_unvisited rest visited

private let rec count_unvisited_monotone
  (facts: list bitemporal_fact_node)
  (visited: list string)
  (next_id: string)
  : Lemma
      (ensures count_unvisited facts (next_id :: visited) <= count_unvisited facts visited)
      (decreases facts) =
  match facts with
  | [] -> ()
  | _ :: rest -> count_unvisited_monotone rest visited next_id

private let rec count_unvisited_decreases
  (facts: list bitemporal_fact_node)
  (visited: list string)
  (next_id: string)
  : Lemma
      (requires OSome? (find_fact next_id facts) /\ not (mem_str next_id visited))
      (ensures count_unvisited facts (next_id :: visited) < count_unvisited facts visited)
      (decreases facts) =
  match facts with
  | [] -> ()
  | n :: rest ->
    if n.bfn_fact_id = next_id then count_unvisited_monotone rest visited next_id
    else count_unvisited_decreases rest visited next_id

let node_active_at (as_of_ticks: opt int) (node: bitemporal_fact_node) : bool =
  match as_of_ticks with
  | ONone -> true
  | OSome cutoff -> node.bfn_as_of_ticks <= cutoff

let rec resolve_head_loop
  (facts: list bitemporal_fact_node)
  (as_of_ticks: opt int)
  (visited: list string)
  (current: bitemporal_fact_node)
  : Tot bitemporal_fact_node (decreases (count_unvisited facts visited)) =
  match current.bfn_superseded_by with
  | ONone -> current
  | OSome next_id ->
    if mem_str next_id visited then current
    else (
      match find_fact next_id facts with
      | OSome next_node ->
        if node_active_at as_of_ticks next_node then (
          count_unvisited_decreases facts visited next_id;
          resolve_head_loop facts as_of_ticks (next_id :: visited) next_node
        )
        else current
      | ONone ->
        (match as_of_ticks with
         | ONone ->
           {
             bfn_fact_id = next_id;
             bfn_as_of_ticks = current.bfn_as_of_ticks;
             bfn_superseded_by = ONone;
             bfn_rendering = ONone;
             bfn_disclosable = false;
           }
         | OSome _ -> current)
    )

/// F#: `NarrativeFacts.CitationStaleness.resolveEffectiveHead`.
let resolve_effective_head
  (as_of_ticks: opt int)
  (facts: list bitemporal_fact_node)
  (start_fact_id: string)
  : opt bitemporal_fact_node =
  match find_fact start_fact_id facts with
  | ONone -> ONone
  | OSome start_node -> OSome (resolve_head_loop facts as_of_ticks [start_fact_id] start_node)

let rec find_moved_source (reference: string) (entries: list moved_source_entry)
  : Tot (opt bitemporal_moved_source) (decreases entries) =
  match entries with
  | [] -> ONone
  | e :: rest -> if e.mse_reference = reference then OSome e.mse_moved else find_moved_source reference rest

let moved_active_at (as_of_ticks: opt int) (m: bitemporal_moved_source) : bool =
  match as_of_ticks with
  | ONone -> true
  | OSome cutoff -> m.bms_moved_at_ticks <= cutoff

let is_view_movable_kind (c: citation_ref) : bool =
  match c with
  | CRCalc _
  | CRForecast _
  | CRModelledFact _
  | CRView _
  | CRSession _ _ -> true
  | CRFact _
  | CRKnowledge _ -> false

let rec partition_fact_notices
  (as_of_ticks: opt int)
  (facts: list bitemporal_fact_node)
  (reachable_facts: list string)
  : Tot (pair (list restatement_notice) nat) (decreases reachable_facts) =
  match reachable_facts with
  | [] -> Pair [] 0
  | fid :: rest ->
    let Pair rest_notices rest_withheld = partition_fact_notices as_of_ticks facts rest in
    (match resolve_effective_head as_of_ticks facts fid with
     | OSome head ->
       if head.bfn_fact_id <> fid then (
         if head.bfn_disclosable then
           Pair (RNFactSuperseded fid head.bfn_fact_id head.bfn_rendering :: rest_notices) rest_withheld
         else
           Pair rest_notices (rest_withheld + 1)
       )
       else Pair rest_notices rest_withheld
     | ONone -> Pair rest_notices rest_withheld)

let try_view_notice
  (as_of_ticks: opt int)
  (moved_views: list moved_source_entry)
  (c: citation_ref)
  : opt restatement_notice =
  if is_view_movable_kind c then (
    let rendered = render_citation_ref c in
    match find_moved_source rendered moved_views with
    | OSome moved ->
      if moved_active_at as_of_ticks moved then OSome (RNViewMoved rendered moved.bms_detail)
      else ONone
    | ONone -> ONone
  )
  else ONone

let try_knowledge_notice
  (as_of_ticks: opt int)
  (superseded_knowledge: list moved_source_entry)
  (c: citation_ref)
  : opt restatement_notice =
  match c with
  | CRKnowledge _ ->
    let rendered = render_citation_ref c in
    (match find_moved_source rendered superseded_knowledge with
     | OSome sup ->
       if moved_active_at as_of_ticks sup then OSome (RNKnowledgeSuperseded rendered sup.bms_detail)
       else ONone
     | ONone -> ONone)
  | CRFact _
  | CRCalc _
  | CRForecast _
  | CRModelledFact _
  | CRView _
  | CRSession _ _ -> ONone

/// F#: `NarrativeFacts.CitationStaleness.evaluateCitations`.
let evaluate_citations
  (as_of_ticks: opt int)
  (snap: citation_staleness_snapshot)
  (citations: list citation_ref)
  : list restatement_notice =
  let distinct_citations = dedup_citations citations in
  let reachable_facts = reachable_fact_ids snap.snap_derived_inputs distinct_citations in
  let Pair disclosed_notices withheld_count =
    partition_fact_notices as_of_ticks snap.snap_facts reachable_facts
  in
  let withheld_notices =
    if withheld_count > 0 then [RNFactRestatementWithheld withheld_count] else []
  in
  let view_notices = choose_list (try_view_notice as_of_ticks snap.snap_moved_views) distinct_citations in
  let knowledge_notices =
    choose_list (try_knowledge_notice as_of_ticks snap.snap_superseded_knowledge) distinct_citations
  in
  append disclosed_notices (append withheld_notices (append view_notices knowledge_notices))

/// F#: `NarrativeFacts.CitationStaleness.isStaleAt`.
let is_stale_at
  (as_of_ticks: opt int)
  (snap: citation_staleness_snapshot)
  (citations: list citation_ref)
  : bool =
  not (Nil? (evaluate_citations as_of_ticks snap citations))

/// F#: `NarrativeFacts.CitationStaleness.evaluateDocument`.
let evaluate_document
  (as_of_ticks: opt int)
  (snap: citation_staleness_snapshot)
  (doc: narrative_document)
  : list restatement_notice =
  evaluate_citations as_of_ticks snap (citations_in_document doc)

/// F#: `NarrativeSupersession.restatementsIn` (`withheld`-filtered evaluation).
let restatements_in_document
  (withheld: list string)
  (as_of_ticks: opt int)
  (snap: citation_staleness_snapshot)
  (doc: narrative_document)
  : list restatement_notice =
  let keep_unwithheld (c: citation_ref) : bool = not (mem_str (render_citation_ref c) withheld) in
  let citations = filter_list keep_unwithheld (citations_in_document doc) in
  if Nil? citations then []
  else evaluate_citations as_of_ticks snap citations

(* ───────────────────────────────────────────────────────────────────
   PART 5 — Independent specifications & Defect F1 mutant models.
   ─────────────────────────────────────────────────────────────────── *)

/// Independent declarative check of whether `fid` has an active non-self
/// superseding step in `facts` at `as_of_ticks`.
let fact_actively_superseded_spec
  (as_of_ticks: opt int)
  (facts: list bitemporal_fact_node)
  (fid: string)
  : bool =
  match find_fact fid facts with
  | ONone -> false
  | OSome node ->
    (match node.bfn_superseded_by with
     | ONone -> false
     | OSome next_id ->
       next_id <> fid &&
       (match find_fact next_id facts, as_of_ticks with
        | OSome next_node, ONone -> true
        | OSome next_node, OSome cutoff -> next_node.bfn_as_of_ticks <= cutoff
        | ONone, ONone -> true
        | ONone, OSome _ -> false))

/// Independent declarative check of whether rendered source `reference` has
/// moved at or before `as_of_ticks` in `entries`.
let source_actively_moved_spec
  (as_of_ticks: opt int)
  (entries: list moved_source_entry)
  (reference: string)
  : bool =
  match find_moved_source reference entries with
  | ONone -> false
  | OSome m -> moved_active_at as_of_ticks m

/// Independent seven-kind DAG staleness predicate for a single `citation_ref`.
let citation_stale_at_spec
  (as_of_ticks: opt int)
  (snap: citation_staleness_snapshot)
  (c: citation_ref)
  : bool =
  exists_list (fact_actively_superseded_spec as_of_ticks snap.snap_facts)
    (citation_fact_targets snap.snap_derived_inputs c)
  || (is_view_movable_kind c &&
      source_actively_moved_spec as_of_ticks snap.snap_moved_views (render_citation_ref c))
  || (CRKnowledge? c &&
      source_actively_moved_spec as_of_ticks snap.snap_superseded_knowledge (render_citation_ref c))

/// Independent seven-kind DAG staleness specification over `citations`.
let stale_at_spec
  (as_of_ticks: opt int)
  (snap: citation_staleness_snapshot)
  (citations: list citation_ref)
  : bool =
  exists_list (citation_stale_at_spec as_of_ticks snap) citations

/// Independent seven-kind DAG staleness specification over a `NarrativeDocument`.
let document_stale_at_spec
  (as_of_ticks: opt int)
  (snap: citation_staleness_snapshot)
  (doc: narrative_document)
  : bool =
  stale_at_spec as_of_ticks snap (citations_in_document doc)

/// Independent inductive active multi-hop supersession path specification from
/// `current` (with `visited` already walked) to terminal effective `head`.
[@@ noextract_to "FSharp"]
let rec active_terminal_head_spec
  (as_of_ticks: opt int)
  (facts: list bitemporal_fact_node)
  (visited: list string)
  (current: bitemporal_fact_node)
  (head: bitemporal_fact_node)
  : Tot prop (decreases (count_unvisited facts visited)) =
  match current.bfn_superseded_by with
  | ONone -> head == current
  | OSome next_id ->
    if mem_str next_id visited then head == current
    else (
      match find_fact next_id facts with
      | OSome next_node ->
        if node_active_at as_of_ticks next_node then (
          count_unvisited_decreases facts visited next_id;
          next_node.bfn_fact_id == next_id /\
          active_terminal_head_spec as_of_ticks facts (next_id :: visited) next_node head
        )
        else head == current
      | ONone ->
        (match as_of_ticks with
         | ONone ->
           head.bfn_fact_id == next_id /\
           head.bfn_superseded_by == ONone /\
           head.bfn_rendering == ONone /\
           head.bfn_disclosable == false
         | OSome _ -> head == current)
    )

/// Decidable check that every `SpMetric` citing a denied ref carries the exact
/// policy marker while keeping its `label` and `OSome r`.
let rec all_denied_metrics_masked_span (denied: list prop_entry) (sp: inline_span)
  : Tot bool (decreases sp) =
  match sp with
  | SpMetric _ value (OSome r) ->
    (match assoc_lookup r denied with
     | OSome pol -> value = not_disclosable_marker pol
     | ONone -> true)
  | SpLink _ spans -> all_denied_metrics_masked_spans denied spans
  | SpMetric _ _ ONone
  | SpText _
  | SpEmphasis _
  | SpStrong _
  | SpCode _
  | SpImage _ _ _
  | SpBr -> true

and all_denied_metrics_masked_spans (denied: list prop_entry) (sps: list inline_span)
  : Tot bool (decreases sps) =
  match sps with
  | [] -> true
  | sp :: rest -> all_denied_metrics_masked_span denied sp && all_denied_metrics_masked_spans denied rest

let rec all_denied_metrics_masked_rows (denied: list prop_entry) (items: list (list inline_span))
  : Tot bool (decreases items) =
  match items with
  | [] -> true
  | row :: rest -> all_denied_metrics_masked_spans denied row && all_denied_metrics_masked_rows denied rest

let rec all_denied_metrics_masked_kv (denied: list prop_entry) (pairs: list (pair string (list inline_span)))
  : Tot bool (decreases pairs) =
  match pairs with
  | [] -> true
  | Pair _ sps :: rest -> all_denied_metrics_masked_spans denied sps && all_denied_metrics_masked_kv denied rest

let rec all_denied_metrics_masked_table (denied: list prop_entry) (rows: list (list (list inline_span)))
  : Tot bool (decreases rows) =
  match rows with
  | [] -> true
  | r :: rest -> all_denied_metrics_masked_rows denied r && all_denied_metrics_masked_table denied rest

let rec all_denied_metrics_masked_element (denied: list prop_entry) (el: narrative_element)
  : Tot bool (decreases el) =
  match el with
  | ElParagraph sps -> all_denied_metrics_masked_spans denied sps
  | ElHeading _ sps -> all_denied_metrics_masked_spans denied sps
  | ElBulletList items -> all_denied_metrics_masked_rows denied items
  | ElOrderedList items -> all_denied_metrics_masked_rows denied items
  | ElKeyValueGrid pairs -> all_denied_metrics_masked_kv denied pairs
  | ElTable _ rows -> all_denied_metrics_masked_table denied rows
  | ElCallout _ sps -> all_denied_metrics_masked_spans denied sps
  | ElBlockquote _ sps -> all_denied_metrics_masked_spans denied sps
  | ElCard _ _ body -> all_denied_metrics_masked_elements denied body
  | ElAccordion panels -> all_denied_metrics_masked_panels denied panels
  | ElTabs panels -> all_denied_metrics_masked_panels denied panels
  | ElCodeBlock _ _
  | ElDivider
  | ElVideo _
  | ElAudio _
  | ElImageGallery _
  | ElEmbed _
  | ElComponent _ _ -> true

and all_denied_metrics_masked_elements (denied: list prop_entry) (els: list narrative_element)
  : Tot bool (decreases els) =
  match els with
  | [] -> true
  | el :: rest -> all_denied_metrics_masked_element denied el && all_denied_metrics_masked_elements denied rest

and all_denied_metrics_masked_panels (denied: list prop_entry) (panels: list (pair string (list narrative_element)))
  : Tot bool (decreases panels) =
  match panels with
  | [] -> true
  | Pair _ body :: rest ->
    all_denied_metrics_masked_elements denied body && all_denied_metrics_masked_panels denied rest

let rec all_denied_metrics_masked_sections (denied: list prop_entry) (secs: list narrative_section)
  : Tot bool (decreases secs) =
  match secs with
  | [] -> true
  | s :: rest ->
    all_denied_metrics_masked_elements denied s.nsec_elements && all_denied_metrics_masked_sections denied rest

let all_denied_metrics_masked (denied: list prop_entry) (doc: narrative_document) : bool =
  all_denied_metrics_masked_sections denied doc.ndoc_sections

/// Check that every describing prop key in `keys_from` maps to the exact same
/// value in `orig` and `red`.
let rec describing_keys_agree (keys_from orig red: list prop_entry)
  : Tot bool (decreases keys_from) =
  match keys_from with
  | [] -> true
  | e :: rest ->
    (if is_describing_prop e then assoc_lookup e.prop_key red = assoc_lookup e.prop_key orig
     else true)
    && describing_keys_agree rest orig red

/// The only props a `Component` bound to a denied reference may still carry:
/// the describing ones, its cleared `"factRefs"` and `"withheld"`.
let is_withheld_component_prop (e: prop_entry) : bool =
  is_describing_prop e || e.prop_key = fact_refs_prop || e.prop_key = withheld_prop

/// What redaction leaves of a `Component`'s props. With no denied reference
/// among its bindings they are unchanged. With one, nothing outside
/// `is_withheld_component_prop` survives, so no prop that could hold a plotted
/// value does; the describing props keep their values, `"factRefs"` holds
/// exactly the cleared references and `"withheld"` names each policy.
let component_props_redacted (denied orig_props red_props: list prop_entry) : bool =
  match assoc_lookup fact_refs_prop orig_props with
  | ONone -> red_props = orig_props
  | OSome raw_val ->
    let bound = component_references raw_val in
    let refused = dedup_strings (choose_list (lookup_denied_policy denied) bound) in
    if Nil? refused then red_props = orig_props
    else (
      let kept = filter_list (is_not_denied denied) bound in
      let expected_withheld = join_strings " " (map_list not_disclosable_marker refused) in
      forall_list is_withheld_component_prop red_props &&
      describing_keys_agree orig_props orig_props red_props &&
      describing_keys_agree red_props orig_props red_props &&
      assoc_lookup withheld_prop red_props = OSome expected_withheld &&
      (if Nil? kept then assoc_lookup fact_refs_prop red_props = ONone
       else assoc_lookup fact_refs_prop red_props = OSome (join_strings "," kept))
    )

/// Exact structural shape correspondence across all 8 `InlineSpan` cases and
/// all 18 `NarrativeElement` cases.
let rec same_span_shape (denied: list prop_entry) (orig red: inline_span)
  : Tot bool (decreases orig) =
  match orig, red with
  | SpText a, SpText b -> a = b
  | SpEmphasis a, SpEmphasis b -> a = b
  | SpStrong a, SpStrong b -> a = b
  | SpCode a, SpCode b -> a = b
  | SpImage s1 a1 t1, SpImage s2 a2 t2 -> s1 = s2 && a1 = a2 && t1 = t2
  | SpBr, SpBr -> true
  | SpMetric l1 v1 ONone, SpMetric l2 v2 ONone -> l1 = l2 && v1 = v2
  | SpMetric l1 v1 (OSome r1), SpMetric l2 v2 (OSome r2) ->
    l1 = l2 && r1 = r2 &&
    (match assoc_lookup r1 denied with
     | OSome pol -> v2 = not_disclosable_marker pol
     | ONone -> v2 = v1)
  | SpLink h1 s1, SpLink h2 s2 -> h1 = h2 && same_spans_shape denied s1 s2
  | _, _ -> false

and same_spans_shape (denied: list prop_entry) (orig red: list inline_span)
  : Tot bool (decreases orig) =
  match orig, red with
  | [], [] -> true
  | a :: ar, b :: br -> same_span_shape denied a b && same_spans_shape denied ar br
  | _, _ -> false

let rec same_span_rows_shape (denied: list prop_entry) (orig red: list (list inline_span))
  : Tot bool (decreases orig) =
  match orig, red with
  | [], [] -> true
  | a :: ar, b :: br -> same_spans_shape denied a b && same_span_rows_shape denied ar br
  | _, _ -> false

let rec same_kv_pairs_shape
  (denied: list prop_entry)
  (orig red: list (pair string (list inline_span)))
  : Tot bool (decreases orig) =
  match orig, red with
  | [], [] -> true
  | Pair k1 s1 :: ar, Pair k2 s2 :: br ->
    k1 = k2 && same_spans_shape denied s1 s2 && same_kv_pairs_shape denied ar br
  | _, _ -> false

let rec same_table_rows_shape
  (denied: list prop_entry)
  (orig red: list (list (list inline_span)))
  : Tot bool (decreases orig) =
  match orig, red with
  | [], [] -> true
  | a :: ar, b :: br -> same_span_rows_shape denied a b && same_table_rows_shape denied ar br
  | _, _ -> false

let rec same_element_shape (denied: list prop_entry) (orig red: narrative_element)
  : Tot bool (decreases orig) =
  match orig, red with
  | ElParagraph s1, ElParagraph s2 -> same_spans_shape denied s1 s2
  | ElHeading l1 s1, ElHeading l2 s2 -> l1 = l2 && same_spans_shape denied s1 s2
  | ElBulletList i1, ElBulletList i2 -> same_span_rows_shape denied i1 i2
  | ElOrderedList i1, ElOrderedList i2 -> same_span_rows_shape denied i1 i2
  | ElKeyValueGrid p1, ElKeyValueGrid p2 -> same_kv_pairs_shape denied p1 p2
  | ElTable c1 r1, ElTable c2 r2 -> c1 = c2 && same_table_rows_shape denied r1 r2
  | ElCallout sv1 s1, ElCallout sv2 s2 -> sv1 = sv2 && same_spans_shape denied s1 s2
  | ElCodeBlock lg1 ct1, ElCodeBlock lg2 ct2 -> lg1 = lg2 && ct1 = ct2
  | ElBlockquote c1 s1, ElBlockquote c2 s2 -> c1 = c2 && same_spans_shape denied s1 s2
  | ElDivider, ElDivider -> true
  | ElVideo v1, ElVideo v2 -> v1 = v2
  | ElAudio a1, ElAudio a2 -> a1 = a2
  | ElImageGallery g1, ElImageGallery g2 -> g1 = g2
  | ElEmbed e1, ElEmbed e2 -> e1 = e2
  | ElCard h1 im1 b1, ElCard h2 im2 b2 -> h1 = h2 && im1 = im2 && same_elements_shape denied b1 b2
  | ElAccordion p1, ElAccordion p2 -> same_panels_shape denied p1 p2
  | ElTabs p1, ElTabs p2 -> same_panels_shape denied p1 p2
  | ElComponent n1 pr1, ElComponent n2 pr2 -> n1 = n2 && component_props_redacted denied pr1 pr2
  | _, _ -> false

and same_elements_shape (denied: list prop_entry) (orig red: list narrative_element)
  : Tot bool (decreases orig) =
  match orig, red with
  | [], [] -> true
  | a :: ar, b :: br -> same_element_shape denied a b && same_elements_shape denied ar br
  | _, _ -> false

and same_panels_shape
  (denied: list prop_entry)
  (orig red: list (pair string (list narrative_element)))
  : Tot bool (decreases orig) =
  match orig, red with
  | [], [] -> true
  | Pair t1 b1 :: ar, Pair t2 b2 :: br ->
    t1 = t2 && same_elements_shape denied b1 b2 && same_panels_shape denied ar br
  | _, _ -> false

let rec same_sections_shape (denied: list prop_entry) (orig red: list narrative_section)
  : Tot bool (decreases orig) =
  match orig, red with
  | [], [] -> true
  | s1 :: ar, s2 :: br ->
    s1.nsec_id = s2.nsec_id &&
    s1.nsec_heading = s2.nsec_heading &&
    s1.nsec_subheading = s2.nsec_subheading &&
    same_elements_shape denied s1.nsec_elements s2.nsec_elements &&
    same_sections_shape denied ar br
  | _, _ -> false

let same_doc_shape (denied: list prop_entry) (orig red: narrative_document) : bool =
  orig.ndoc_title = red.ndoc_title &&
  orig.ndoc_subtitle = red.ndoc_subtitle &&
  orig.ndoc_provenance = red.ndoc_provenance &&
  orig.ndoc_lang = red.ndoc_lang &&
  orig.ndoc_canonical_url = red.ndoc_canonical_url &&
  same_sections_shape denied orig.ndoc_sections red.ndoc_sections

/// Defect F1 mutant 1: recursive citation walk omitting the `ElComponent` arm.
let rec fact_refs_in_element_omitting_component (el: narrative_element)
  : Tot (list string) (decreases el) =
  match el with
  | ElParagraph sps -> fact_refs_in_spans sps
  | ElHeading _ sps -> fact_refs_in_spans sps
  | ElBulletList items -> fact_refs_in_span_rows items
  | ElOrderedList items -> fact_refs_in_span_rows items
  | ElKeyValueGrid pairs -> fact_refs_in_kv_pairs pairs
  | ElTable _ rows -> fact_refs_in_table_rows rows
  | ElCallout _ sps -> fact_refs_in_spans sps
  | ElBlockquote _ sps -> fact_refs_in_spans sps
  | ElCard _ _ body -> fact_refs_in_elements_omitting_component body
  | ElAccordion panels -> fact_refs_in_panels_omitting_component panels
  | ElTabs panels -> fact_refs_in_panels_omitting_component panels
  | ElCodeBlock _ _
  | ElDivider
  | ElVideo _
  | ElAudio _
  | ElImageGallery _
  | ElEmbed _
  | ElComponent _ _ -> []

and fact_refs_in_elements_omitting_component (els: list narrative_element)
  : Tot (list string) (decreases els) =
  match els with
  | [] -> []
  | el :: rest ->
    append (fact_refs_in_element_omitting_component el) (fact_refs_in_elements_omitting_component rest)

and fact_refs_in_panels_omitting_component (panels: list (pair string (list narrative_element)))
  : Tot (list string) (decreases panels) =
  match panels with
  | [] -> []
  | Pair _ body :: rest ->
    append (fact_refs_in_elements_omitting_component body) (fact_refs_in_panels_omitting_component rest)

let rec fact_refs_in_sections_omitting_component (secs: list narrative_section)
  : Tot (list string) (decreases secs) =
  match secs with
  | [] -> []
  | s :: rest ->
    append (fact_refs_in_elements_omitting_component s.nsec_elements)
      (fact_refs_in_sections_omitting_component rest)

let evaluate_document_omitting_component
  (as_of_ticks: opt int)
  (snap: citation_staleness_snapshot)
  (doc: narrative_document)
  : list restatement_notice =
  let mutant_citations =
    dedup_citations (choose_list try_parse_citation_ref (fact_refs_in_sections_omitting_component doc.ndoc_sections))
  in
  evaluate_citations as_of_ticks snap mutant_citations

/// Defect F1 mutant 2: recursive redaction walk omitting the `ElComponent` arm.
let rec redact_element_omitting_component (denied: list prop_entry) (el: narrative_element)
  : Tot narrative_element (decreases el) =
  match el with
  | ElParagraph sps -> ElParagraph (redact_spans denied sps)
  | ElHeading lvl sps -> ElHeading lvl (redact_spans denied sps)
  | ElBulletList items -> ElBulletList (redact_span_rows denied items)
  | ElOrderedList items -> ElOrderedList (redact_span_rows denied items)
  | ElKeyValueGrid pairs -> ElKeyValueGrid (redact_kv_pairs denied pairs)
  | ElTable cols rows -> ElTable cols (redact_table_rows denied rows)
  | ElCallout sev sps -> ElCallout sev (redact_spans denied sps)
  | ElBlockquote cite sps -> ElBlockquote cite (redact_spans denied sps)
  | ElCard heading img body -> ElCard heading img (redact_elements_omitting_component denied body)
  | ElAccordion panels -> ElAccordion (redact_panels_omitting_component denied panels)
  | ElTabs panels -> ElTabs (redact_panels_omitting_component denied panels)
  | ElCodeBlock _ _
  | ElDivider
  | ElVideo _
  | ElAudio _
  | ElImageGallery _
  | ElEmbed _
  | ElComponent _ _ -> el

and redact_elements_omitting_component (denied: list prop_entry) (els: list narrative_element)
  : Tot (list narrative_element) (decreases els) =
  match els with
  | [] -> []
  | el :: rest -> redact_element_omitting_component denied el :: redact_elements_omitting_component denied rest

and redact_panels_omitting_component
  (denied: list prop_entry)
  (panels: list (pair string (list narrative_element)))
  : Tot (list (pair string (list narrative_element))) (decreases panels) =
  match panels with
  | [] -> []
  | Pair t body :: rest ->
    Pair t (redact_elements_omitting_component denied body) :: redact_panels_omitting_component denied rest

let rec redact_sections_omitting_component (denied: list prop_entry) (secs: list narrative_section)
  : Tot (list narrative_section) (decreases secs) =
  match secs with
  | [] -> []
  | s :: rest ->
    { s with nsec_elements = redact_elements_omitting_component denied s.nsec_elements }
    :: redact_sections_omitting_component denied rest

let redact_denied_facts_omitting_component (denied: list prop_entry) (doc: narrative_document)
  : narrative_document =
  if Nil? denied then doc
  else { doc with ndoc_sections = redact_sections_omitting_component denied doc.ndoc_sections }

(* ───────────────────────────────────────────────────────────────────
   PART 6 — Supporting lemmas and Headline Theorem 1:
   `staleness_iff_transitive_superseder`.
   ─────────────────────────────────────────────────────────────────── *)

#push-options "--fuel 1 --ifuel 1"

private let nil_append (#a: Type0) (xs ys: list a)
  : Lemma (ensures Nil? (append xs ys) == (Nil? xs && Nil? ys)) =
  match xs with
  | [] -> ()
  | _ :: _ -> ()

private let rec mem_str_append (s: string) (xs ys: list string)
  : Lemma (ensures mem_str s (append xs ys) == (mem_str s xs || mem_str s ys)) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> mem_str_append s rest ys

private let rec mem_str_dedup_acc (s: string) (seen xs: list string)
  : Lemma
      (ensures mem_str s (dedup_strings_acc seen xs) == (not (mem_str s seen) && mem_str s xs))
      (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    if mem_str x seen then mem_str_dedup_acc s seen rest
    else mem_str_dedup_acc s (x :: seen) rest

private let mem_str_dedup (s: string) (xs: list string)
  : Lemma (ensures mem_str s (dedup_strings xs) == mem_str s xs) =
  mem_str_dedup_acc s [] xs

private let rec mem_citation_dedup_acc (c: citation_ref) (seen cs: list citation_ref)
  : Lemma
      (ensures mem_citation c (dedup_citations_acc seen cs) == (not (mem_citation c seen) && mem_citation c cs))
      (decreases cs) =
  match cs with
  | [] -> ()
  | x :: rest ->
    if mem_citation x seen then mem_citation_dedup_acc c seen rest
    else mem_citation_dedup_acc c (x :: seen) rest

private let mem_citation_dedup (c: citation_ref) (cs: list citation_ref)
  : Lemma (ensures mem_citation c (dedup_citations cs) == mem_citation c cs) =
  mem_citation_dedup_acc c [] cs

[@@ noextract_to "FSharp"]
let citation_targets_contain_fact
  (derived_inputs: list derived_input_entry)
  (fid: string)
  (c: citation_ref)
  : bool =
  mem_str fid (citation_fact_targets derived_inputs c)

private let rec mem_collect_targets
  (derived_inputs: list derived_input_entry)
  (fid: string)
  (citations: list citation_ref)
  : Lemma
      (ensures
        mem_str fid (collect_list (citation_fact_targets derived_inputs) citations) ==
        exists_list (citation_targets_contain_fact derived_inputs fid) citations)
      (decreases citations) =
  match citations with
  | [] -> ()
  | c :: rest ->
    mem_str_append fid (citation_fact_targets derived_inputs c)
      (collect_list (citation_fact_targets derived_inputs) rest);
    mem_collect_targets derived_inputs fid rest

private let rec exists_list_ext
  (#a: Type0)
  (p q: a -> bool)
  (xs: list a)
  (h: (x: a) -> Lemma (p x == q x))
  : Lemma (ensures exists_list p xs == exists_list q xs) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    h x;
    exists_list_ext p q rest h

private let rec exists_citation_mem_witness
  (pred: citation_ref -> bool)
  (cs: list citation_ref)
  (c: citation_ref)
  : Lemma
      (requires mem_citation c cs /\ pred c)
      (ensures exists_list pred cs == true)
      (decreases cs) =
  match cs with
  | [] -> ()
  | x :: rest -> if x = c then () else exists_citation_mem_witness pred rest c

private let rec exists_citation_subset
  (pred: citation_ref -> bool)
  (xs ys: list citation_ref)
  (h: (c: citation_ref) -> Lemma (requires mem_citation c xs) (ensures mem_citation c ys))
  : Lemma
      (requires exists_list pred xs == true)
      (ensures exists_list pred ys == true)
      (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    if pred x then (
      h x;
      exists_citation_mem_witness pred ys x
    )
    else exists_citation_subset pred rest ys (fun c -> h c)

private let exists_citation_dedup_eq (pred: citation_ref -> bool) (cs: list citation_ref)
  : Lemma (ensures exists_list pred (dedup_citations cs) == exists_list pred cs) =
  if exists_list pred (dedup_citations cs) then
    exists_citation_subset pred (dedup_citations cs) cs (fun c -> mem_citation_dedup c cs)
  else if exists_list pred cs then
    exists_citation_subset pred cs (dedup_citations cs) (fun c -> mem_citation_dedup c cs)
  else ()

private let rec exists_str_mem_witness (pred: string -> bool) (xs: list string) (s: string)
  : Lemma
      (requires mem_str s xs /\ pred s)
      (ensures exists_list pred xs == true)
      (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> if x = s then () else exists_str_mem_witness pred rest s

private let rec find_fact_id_eq (fid: string) (facts: list bitemporal_fact_node)
  : Lemma
      (ensures
        (match find_fact fid facts with
         | ONone -> True
         | OSome node -> node.bfn_fact_id == fid))
      (decreases facts) =
  match facts with
  | [] -> ()
  | n :: rest -> if n.bfn_fact_id = fid then () else find_fact_id_eq fid rest

private let rec resolve_head_loop_never_returns_visited_other
  (facts: list bitemporal_fact_node)
  (as_of_ticks: opt int)
  (visited: list string)
  (current: bitemporal_fact_node)
  (target_id: string)
  : Lemma
      (requires mem_str target_id visited == true /\ current.bfn_fact_id <> target_id)
      (ensures (resolve_head_loop facts as_of_ticks visited current).bfn_fact_id <> target_id)
      (decreases (count_unvisited facts visited)) =
  match current.bfn_superseded_by with
  | ONone -> ()
  | OSome next_id ->
    if mem_str next_id visited then ()
    else (
      match find_fact next_id facts with
      | OSome next_node ->
        find_fact_id_eq next_id facts;
        if node_active_at as_of_ticks next_node then (
          count_unvisited_decreases facts visited next_id;
          resolve_head_loop_never_returns_visited_other
            facts as_of_ticks (next_id :: visited) next_node target_id
        )
        else ()
      | ONone -> ()
    )

let is_superseded_head (fid: string) (res: opt bitemporal_fact_node) : bool =
  match res with
  | OSome head -> head.bfn_fact_id <> fid
  | ONone -> false

#push-options "--fuel 2 --ifuel 1"
/// Exact equivalence between `resolve_effective_head` moving past `fid` and
/// `fact_actively_superseded_spec`.
let resolve_effective_head_differs_iff
  (as_of_ticks: opt int)
  (facts: list bitemporal_fact_node)
  (fid: string)
  : Lemma
      (ensures
        is_superseded_head fid (resolve_effective_head as_of_ticks facts fid) ==
        fact_actively_superseded_spec as_of_ticks facts fid) =
  find_fact_id_eq fid facts;
  match find_fact fid facts with
  | ONone -> ()
  | OSome start_node ->
    (match start_node.bfn_superseded_by with
     | ONone -> ()
     | OSome next_id ->
       if next_id = fid then ()
       else (
         match find_fact next_id facts with
         | OSome next_node ->
           find_fact_id_eq next_id facts;
           if node_active_at as_of_ticks next_node then (
             count_unvisited_decreases facts [fid] next_id;
             resolve_head_loop_never_returns_visited_other
               facts as_of_ticks (next_id :: [fid]) next_node fid
           )
           else ()
         | ONone -> ()
       ))

private let rec resolve_head_loop_satisfies_terminal_spec
  (facts: list bitemporal_fact_node)
  (as_of_ticks: opt int)
  (visited: list string)
  (current: bitemporal_fact_node)
  : Lemma
      (ensures
        active_terminal_head_spec as_of_ticks facts visited current
          (resolve_head_loop facts as_of_ticks visited current))
      (decreases (count_unvisited facts visited)) =
  match current.bfn_superseded_by with
  | ONone -> ()
  | OSome next_id ->
    if mem_str next_id visited then ()
    else (
      match find_fact next_id facts with
      | OSome next_node ->
        find_fact_id_eq next_id facts;
        if node_active_at as_of_ticks next_node then (
          count_unvisited_decreases facts visited next_id;
          resolve_head_loop_satisfies_terminal_spec
            facts as_of_ticks (next_id :: visited) next_node
        )
        else ()
      | ONone -> ()
    )

/// Multi-hop active chain soundness: whenever `fid` is in `facts`,
/// `resolve_effective_head` returns `OSome head` satisfying the inductive
/// active multi-hop terminal specification `active_terminal_head_spec`.
let effective_head_is_active_reachable_terminal
  (as_of_ticks: opt int)
  (facts: list bitemporal_fact_node)
  (fid: string)
  : Lemma
      (ensures
        (match find_fact fid facts, resolve_effective_head as_of_ticks facts fid with
         | ONone, ONone -> True
         | OSome start_node, OSome head ->
           start_node.bfn_fact_id == fid /\
           active_terminal_head_spec as_of_ticks facts [fid] start_node head
         | _, _ -> False)) =
  find_fact_id_eq fid facts;
  match find_fact fid facts with
  | ONone -> ()
  | OSome start_node ->
    resolve_head_loop_satisfies_terminal_spec facts as_of_ticks [fid] start_node
#pop-options

private let rec partition_fact_notices_nonempty_iff
  (as_of_ticks: opt int)
  (facts: list bitemporal_fact_node)
  (reachable_facts: list string)
  : Lemma
      (ensures
        (let Pair disclosed withheld_cnt = partition_fact_notices as_of_ticks facts reachable_facts in
         (not (Nil? disclosed) || withheld_cnt > 0) ==
         exists_list (fact_actively_superseded_spec as_of_ticks facts) reachable_facts))
      (decreases reachable_facts) =
  match reachable_facts with
  | [] -> ()
  | fid :: rest ->
    resolve_effective_head_differs_iff as_of_ticks facts fid;
    partition_fact_notices_nonempty_iff as_of_ticks facts rest

let notice_names_disclosable_head
  (as_of_ticks: opt int)
  (facts: list bitemporal_fact_node)
  (n: restatement_notice)
  : bool =
  match n with
  | RNFactSuperseded old_id head_id rend ->
    (match resolve_effective_head as_of_ticks facts old_id with
     | OSome h ->
       h.bfn_disclosable && h.bfn_fact_id = head_id && head_id <> old_id && h.bfn_rendering = rend
     | ONone -> false)
  | RNFactRestatementWithheld _
  | RNViewMoved _ _
  | RNKnowledgeSuperseded _ _ -> false

private let rec partition_disclosed_notices_all_disclosable
  (as_of_ticks: opt int)
  (facts: list bitemporal_fact_node)
  (reachable_facts: list string)
  : Lemma
      (ensures
        (let Pair disclosed _ = partition_fact_notices as_of_ticks facts reachable_facts in
         forall_list (notice_names_disclosable_head as_of_ticks facts) disclosed == true))
      (decreases reachable_facts) =
  match reachable_facts with
  | [] -> ()
  | _ :: rest -> partition_disclosed_notices_all_disclosable as_of_ticks facts rest

[@@ noextract_to "FSharp"]
let is_some_of (#a #b: Type0) (f: a -> opt b) (x: a) : bool =
  OSome? (f x)

private let rec choose_nonempty_iff
  (#a #b: Type0)
  (f: a -> opt b)
  (xs: list a)
  : Lemma
      (ensures not (Nil? (choose_list f xs)) == exists_list (is_some_of f) xs)
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> choose_nonempty_iff f rest

[@@ noextract_to "FSharp"]
let citation_has_superseded_target
  (as_of_ticks: opt int)
  (facts: list bitemporal_fact_node)
  (derived_inputs: list derived_input_entry)
  (c: citation_ref)
  : bool =
  exists_list (fact_actively_superseded_spec as_of_ticks facts)
    (citation_fact_targets derived_inputs c)

private let exists_superseded_in_targets_iff
  (as_of_ticks: opt int)
  (facts: list bitemporal_fact_node)
  (derived_inputs: list derived_input_entry)
  (citations: list citation_ref)
  : Lemma
      (ensures
        exists_list (fact_actively_superseded_spec as_of_ticks facts)
          (reachable_fact_ids derived_inputs citations) ==
        exists_list (citation_has_superseded_target as_of_ticks facts derived_inputs) citations) =
  let p = fact_actively_superseded_spec as_of_ticks facts in
  let rfacts = reachable_fact_ids derived_inputs citations in
  let q = citation_has_superseded_target as_of_ticks facts derived_inputs in
  let rec forward (xs: list string)
    : Lemma
        (requires
          exists_list p xs == true /\
          (forall (s: string). mem_str s xs ==> mem_str s rfacts))
        (ensures exists_list q citations == true)
        (decreases xs) =
    match xs with
    | [] -> ()
    | s :: rest ->
      if p s then (
        mem_str_dedup s (collect_list (citation_fact_targets derived_inputs) citations);
        mem_collect_targets derived_inputs s citations;
        let rec find_c (cs: list citation_ref)
          : Lemma
              (requires exists_list (citation_targets_contain_fact derived_inputs s) cs == true)
              (ensures exists_list q cs == true)
              (decreases cs) =
          match cs with
          | [] -> ()
          | c :: cr ->
            if citation_targets_contain_fact derived_inputs s c then (
              exists_str_mem_witness p (citation_fact_targets derived_inputs c) s
            )
            else find_c cr
        in
        find_c citations
      )
      else forward rest
  in
  let rec backward (cs: list citation_ref)
    : Lemma
        (requires
          exists_list q cs == true /\
          (forall (c: citation_ref). mem_citation c cs ==> mem_citation c citations))
        (ensures exists_list p rfacts == true)
        (decreases cs) =
    match cs with
    | [] -> ()
    | c :: cr ->
      if q c then (
        let ts = citation_fact_targets derived_inputs c in
        let rec pick_s (ys: list string)
          : Lemma
              (requires
                exists_list p ys == true /\
                (forall (s: string). mem_str s ys ==> mem_str s ts))
              (ensures exists_list p rfacts == true)
              (decreases ys) =
          match ys with
          | [] -> ()
          | s :: yr ->
            if p s then (
              exists_citation_mem_witness
                (citation_targets_contain_fact derived_inputs s)
                citations c;
              mem_collect_targets derived_inputs s citations;
              mem_str_dedup s (collect_list (citation_fact_targets derived_inputs) citations);
              exists_str_mem_witness p rfacts s
            )
            else pick_s yr
        in
        pick_s ts
      )
      else backward cr
  in
  if exists_list p rfacts then forward rfacts
  else if exists_list q citations then backward citations
  else ()

[@@ noextract_to "FSharp"]
let or3_pred (#a: Type0) (p1 p2 p3: a -> bool) (x: a) : bool =
  p1 x || p2 x || p3 x

private let rec exists_or_split
  (#a: Type0)
  (p1 p2 p3: a -> bool)
  (xs: list a)
  : Lemma
      (ensures
        exists_list (or3_pred p1 p2 p3) xs ==
        (exists_list p1 xs || exists_list p2 xs || exists_list p3 xs))
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> exists_or_split p1 p2 p3 rest

[@@ noextract_to "FSharp"]
let citation_has_moved_view (as_of_ticks: opt int) (moved_views: list moved_source_entry) (c: citation_ref)
  : bool =
  is_view_movable_kind c &&
  source_actively_moved_spec as_of_ticks moved_views (render_citation_ref c)

[@@ noextract_to "FSharp"]
let citation_has_superseded_knowledge
  (as_of_ticks: opt int)
  (superseded_knowledge: list moved_source_entry)
  (c: citation_ref)
  : bool =
  CRKnowledge? c &&
  source_actively_moved_spec as_of_ticks superseded_knowledge (render_citation_ref c)

/// **`staleness_iff_transitive_superseder` (Headline Theorem 1).**
/// At any optional transaction time `as_of_ticks` (`ONone` = head, `OSome t` =
/// historical `AsOf = t`), both chunk/citation-list evaluation (`is_stale_at`)
/// and full `NarrativeDocument` tree evaluation (`evaluate_document`) flag
/// staleness **iff** the independent seven-kind `CitationRef` DAG specification
/// (`stale_at_spec` / `document_stale_at_spec`) holds — and every emitted
/// `RNFactSuperseded` notice names an actively superseded reachable `Fact` whose
/// effective head is disclosable (`bfn_disclosable == true`).
let staleness_iff_transitive_superseder
  (as_of_ticks: opt int)
  (snap: citation_staleness_snapshot)
  (citations: list citation_ref)
  (doc: narrative_document)
  : Lemma
      (ensures
        is_stale_at as_of_ticks snap citations == stale_at_spec as_of_ticks snap citations /\
        (not (Nil? (evaluate_citations as_of_ticks snap citations)) <==>
         stale_at_spec as_of_ticks snap citations == true) /\
        (not (Nil? (evaluate_document as_of_ticks snap doc)) <==>
         document_stale_at_spec as_of_ticks snap doc == true) /\
        (let Pair disclosed _ =
           partition_fact_notices as_of_ticks snap.snap_facts
             (reachable_fact_ids snap.snap_derived_inputs (dedup_citations citations))
         in
         forall_list (notice_names_disclosable_head as_of_ticks snap.snap_facts) disclosed == true)) =
  let prove_for (cs: list citation_ref)
    : Lemma (is_stale_at as_of_ticks snap cs == stale_at_spec as_of_ticks snap cs) =
    let dc = dedup_citations cs in
    let rf = reachable_fact_ids snap.snap_derived_inputs dc in
    let Pair disclosed withheld_cnt = partition_fact_notices as_of_ticks snap.snap_facts rf in
    let withheld_notices =
      if withheld_cnt > 0 then [RNFactRestatementWithheld withheld_cnt] else []
    in
    let view_notices = choose_list (try_view_notice as_of_ticks snap.snap_moved_views) dc in
    let know_notices = choose_list (try_knowledge_notice as_of_ticks snap.snap_superseded_knowledge) dc in
    nil_append view_notices know_notices;
    nil_append withheld_notices (append view_notices know_notices);
    nil_append disclosed (append withheld_notices (append view_notices know_notices));
    partition_fact_notices_nonempty_iff as_of_ticks snap.snap_facts rf;
    exists_superseded_in_targets_iff as_of_ticks snap.snap_facts snap.snap_derived_inputs dc;
    choose_nonempty_iff (try_view_notice as_of_ticks snap.snap_moved_views) dc;
    choose_nonempty_iff (try_knowledge_notice as_of_ticks snap.snap_superseded_knowledge) dc;
    let p1 = citation_has_superseded_target as_of_ticks snap.snap_facts snap.snap_derived_inputs in
    let p2 = citation_has_moved_view as_of_ticks snap.snap_moved_views in
    let p3 = citation_has_superseded_knowledge as_of_ticks snap.snap_superseded_knowledge in
    exists_list_ext
      (is_some_of (try_view_notice as_of_ticks snap.snap_moved_views))
      p2 dc (fun _ -> ());
    exists_list_ext
      (is_some_of (try_knowledge_notice as_of_ticks snap.snap_superseded_knowledge))
      p3 dc (fun c -> match c with | CRKnowledge _ -> () | _ -> ());
    exists_or_split p1 p2 p3 dc;
    exists_list_ext (or3_pred p1 p2 p3) (citation_stale_at_spec as_of_ticks snap) dc (fun _ -> ());
    exists_citation_dedup_eq (citation_stale_at_spec as_of_ticks snap) cs
  in
  prove_for citations;
  prove_for (citations_in_document doc);
  partition_disclosed_notices_all_disclosable as_of_ticks snap.snap_facts
    (reachable_fact_ids snap.snap_derived_inputs (dedup_citations citations))

/// Relational historical `AsOf = t` replay noninterference:
/// if two snapshots `snap1` and `snap2` share `DerivedInputs`, have identical
/// active moved-source lookups at `OSome t`, and agree at `OSome t` on all
/// fact nodes (`bfn_as_of_ticks <= t`, allowing `ONone` in `snap1` to gain a
/// future superseder `OSome next_id` with `bfn_as_of_ticks > t` in `snap2`),
/// then `evaluate_citations (OSome t)` and `evaluate_document (OSome t)` are
/// identical across `snap1` and `snap2`.
[@@ noextract_to "FSharp"]
let agree_at_cutoff (t: int) (snap1 snap2: citation_staleness_snapshot) : prop =
  snap1.snap_derived_inputs == snap2.snap_derived_inputs /\
  (forall (c: citation_ref).
    try_view_notice (OSome t) snap1.snap_moved_views c ==
    try_view_notice (OSome t) snap2.snap_moved_views c /\
    try_knowledge_notice (OSome t) snap1.snap_superseded_knowledge c ==
    try_knowledge_notice (OSome t) snap2.snap_superseded_knowledge c) /\
  (forall (fid: string).
    resolve_effective_head (OSome t) snap1.snap_facts fid ==
    resolve_effective_head (OSome t) snap2.snap_facts fid)

private let rec choose_ext
  (#a #b: Type0)
  (f g: a -> opt b)
  (xs: list a)
  (h: (x: a) -> Lemma (f x == g x))
  : Lemma (ensures choose_list f xs == choose_list g xs) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    h x;
    choose_ext f g rest h

private let rec partition_fact_notices_ext
  (t: int)
  (facts1 facts2: list bitemporal_fact_node)
  (rf: list string)
  : Lemma
      (requires
        forall (fid: string).
          resolve_effective_head (OSome t) facts1 fid ==
          resolve_effective_head (OSome t) facts2 fid)
      (ensures
        partition_fact_notices (OSome t) facts1 rf ==
        partition_fact_notices (OSome t) facts2 rf)
      (decreases rf) =
  match rf with
  | [] -> ()
  | _ :: rest -> partition_fact_notices_ext t facts1 facts2 rest

#push-options "--fuel 3 --ifuel 1"
/// Concrete single-chain lemma justifying `agree_at_cutoff`: mutating a terminal
/// node `n` (`n.bfn_superseded_by == ONone`) to point to a future restatement
/// `future_id` whose `bfn_as_of_ticks > t` leaves `resolve_effective_head (OSome t)`
/// identical at `n.bfn_fact_id`.
let future_restatement_edge_invisible_at_cutoff
  (t: int)
  (n future_node: bitemporal_fact_node)
  : Lemma
      (requires
        n.bfn_fact_id <> future_node.bfn_fact_id /\
        n.bfn_superseded_by == ONone /\
        future_node.bfn_as_of_ticks > t)
      (ensures
        (let n_linked = { n with bfn_superseded_by = OSome future_node.bfn_fact_id } in
         resolve_effective_head (OSome t) [n] n.bfn_fact_id == OSome n /\
         resolve_effective_head (OSome t) [n_linked; future_node] n.bfn_fact_id == OSome n_linked /\
         is_superseded_head n.bfn_fact_id (resolve_effective_head (OSome t) [n_linked; future_node] n.bfn_fact_id) == false)) =
  ()
#pop-options

let future_restatement_replay_invariant
  (t: int)
  (snap1 snap2: citation_staleness_snapshot)
  (citations: list citation_ref)
  (doc: narrative_document)
  : Lemma
      (requires agree_at_cutoff t snap1 snap2)
      (ensures
        evaluate_citations (OSome t) snap1 citations == evaluate_citations (OSome t) snap2 citations /\
        evaluate_document (OSome t) snap1 doc == evaluate_document (OSome t) snap2 doc) =
  let prove_cs (cs: list citation_ref)
    : Lemma (evaluate_citations (OSome t) snap1 cs == evaluate_citations (OSome t) snap2 cs) =
    let dc = dedup_citations cs in
    let rf = reachable_fact_ids snap1.snap_derived_inputs dc in
    partition_fact_notices_ext t snap1.snap_facts snap2.snap_facts rf;
    choose_ext
      (try_view_notice (OSome t) snap1.snap_moved_views)
      (try_view_notice (OSome t) snap2.snap_moved_views)
      dc (fun _ -> ());
    choose_ext
      (try_knowledge_notice (OSome t) snap1.snap_superseded_knowledge)
      (try_knowledge_notice (OSome t) snap2.snap_superseded_knowledge)
      dc (fun _ -> ())
  in
  prove_cs citations;
  prove_cs (citations_in_document doc)

/// Relational withheld-head noninterference: two snapshots whose effective
/// heads agree on `bfn_disclosable` and on disclosable heads, while differing
/// arbitrarily in the secret `bfn_rendering` (or secret `bfn_fact_id`!) of
/// non-disclosable superseded heads, emit **identical** `RestatementNotice` lists!
[@@ noextract_to "FSharp"]
let heads_agree_for_caller
  (as_of_ticks: opt int)
  (facts1 facts2: list bitemporal_fact_node)
  : prop =
  forall (fid: string).
    match resolve_effective_head as_of_ticks facts1 fid,
          resolve_effective_head as_of_ticks facts2 fid with
    | ONone, ONone -> True
    | OSome h1, OSome h2 ->
      (h1.bfn_fact_id = fid) == (h2.bfn_fact_id = fid) /\
      (h1.bfn_fact_id <> fid ==>
        (h1.bfn_disclosable == h2.bfn_disclosable /\
         (h1.bfn_disclosable ==> (h1.bfn_fact_id == h2.bfn_fact_id /\ h1.bfn_rendering == h2.bfn_rendering))))
    | _, _ -> False

private let rec partition_withheld_noninterferes
  (as_of_ticks: opt int)
  (facts1 facts2: list bitemporal_fact_node)
  (rf: list string)
  : Lemma
      (requires heads_agree_for_caller as_of_ticks facts1 facts2)
      (ensures
        partition_fact_notices as_of_ticks facts1 rf ==
        partition_fact_notices as_of_ticks facts2 rf)
      (decreases rf) =
  match rf with
  | [] -> ()
  | _ :: rest -> partition_withheld_noninterferes as_of_ticks facts1 facts2 rest

let withheld_head_noninterference
  (as_of_ticks: opt int)
  (snap1 snap2: citation_staleness_snapshot)
  (citations: list citation_ref)
  : Lemma
      (requires
        snap1.snap_derived_inputs == snap2.snap_derived_inputs /\
        snap1.snap_moved_views == snap2.snap_moved_views /\
        snap1.snap_superseded_knowledge == snap2.snap_superseded_knowledge /\
        heads_agree_for_caller as_of_ticks snap1.snap_facts snap2.snap_facts)
      (ensures
        evaluate_citations as_of_ticks snap1 citations ==
        evaluate_citations as_of_ticks snap2 citations) =
  let dc = dedup_citations citations in
  let rf = reachable_fact_ids snap1.snap_derived_inputs dc in
  partition_withheld_noninterferes as_of_ticks snap1.snap_facts snap2.snap_facts rf

[@@ noextract_to "FSharp"]
let witness_f1_doc : narrative_document =
  {
    ndoc_title = "Regional Performance";
    ndoc_subtitle = ONone;
    ndoc_sections =
      [
        {
          nsec_id = "sec-charts";
          nsec_heading = "Charts";
          nsec_subheading = ONone;
          nsec_elements =
            [
              ElCard (OSome "Summary Card") ONone
                [
                  ElTabs
                    [
                      Pair "Overview"
                        [
                          ElComponent "bar-chart"
                            [
                              { prop_key = "factRefs"; prop_val = "f-chart-1" };
                              { prop_key = "title"; prop_val = "Quarterly Trend" };
                            ]
                        ]
                    ]
                ]
            ];
        }
      ];
    ndoc_provenance = ONone;
    ndoc_lang = ONone;
    ndoc_canonical_url = ONone;
  }

[@@ noextract_to "FSharp"]
let witness_f1_snap : citation_staleness_snapshot =
  {
    snap_facts =
      [
        {
          bfn_fact_id = "f-chart-1";
          bfn_as_of_ticks = 100;
          bfn_superseded_by = OSome "f-chart-2";
          bfn_rendering = OSome "500";
          bfn_disclosable = true;
        };
        {
          bfn_fact_id = "f-chart-2";
          bfn_as_of_ticks = 200;
          bfn_superseded_by = ONone;
          bfn_rendering = OSome "625";
          bfn_disclosable = true;
        };
      ];
    snap_derived_inputs = [];
    snap_moved_views = [];
    snap_superseded_knowledge = [];
  }

#push-options "--fuel 0 --ifuel 1"
/// Constructive Defect F1 refutation witness 1 (staleness): omitting the
/// `ElComponent` arm (`evaluate_document_omitting_component`) falsely returns
/// `[]` (not stale) when a nested `Card` -> `Tabs` -> `Component` `"factRefs"`
/// binding was superseded at `AsOf = 200 <= 250`, whereas `evaluate_document`
/// emits `[RNFactSuperseded "f-chart-1" "f-chart-2" (OSome "625")]`.
let omitted_component_misses_staleness_witness ()
  : Lemma
      (ensures
        evaluate_document_omitting_component (OSome 250) witness_f1_snap witness_f1_doc == [] /\
        evaluate_document (OSome 250) witness_f1_snap witness_f1_doc ==
          [RNFactSuperseded "f-chart-1" "f-chart-2" (OSome "625")] /\
        document_stale_at_spec (OSome 250) witness_f1_snap witness_f1_doc == true) =
  assert_norm (evaluate_document_omitting_component (OSome 250) witness_f1_snap witness_f1_doc == []);
  assert_norm (
    evaluate_document (OSome 250) witness_f1_snap witness_f1_doc ==
      [RNFactSuperseded "f-chart-1" "f-chart-2" (OSome "625")]
  );
  assert_norm (document_stale_at_spec (OSome 250) witness_f1_snap witness_f1_doc == true)
#pop-options

#pop-options

(* ───────────────────────────────────────────────────────────────────
   PART 7 — Supporting lemmas and Headline Theorem 2:
   `redaction_complete_and_shape_preserving`.
   ─────────────────────────────────────────────────────────────────── *)

#push-options "--fuel 1 --ifuel 1"

[@@ noextract_to "FSharp"]
let rec no_comp_sep_chars (cs: list FStar.Char.char) : Tot bool (decreases cs) =
  match cs with
  | [] -> true
  | c :: rest -> not (is_comp_sep c) && no_comp_sep_chars rest

[@@ noextract_to "FSharp"]
let clean_comp_token (s: string) : bool =
  let cs = FStar.String.list_of_string s in
  Cons? cs && no_comp_sep_chars cs

[@@ noextract_to "FSharp"]
let rec all_clean_comp_tokens (xs: list string) : Tot bool (decreases xs) =
  match xs with
  | [] -> true
  | x :: rest -> clean_comp_token x && all_clean_comp_tokens rest

private let rec take_non_sep_clean (cs: list FStar.Char.char)
  : Lemma (ensures no_comp_sep_chars (take_non_sep cs) == true) (decreases cs) =
  match cs with
  | [] -> ()
  | c :: rest -> if is_comp_sep c then () else take_non_sep_clean rest

private let rec split_comp_chars_all_clean (cs: list FStar.Char.char)
  : Lemma (ensures all_clean_comp_tokens (split_comp_chars cs) == true) (decreases (length cs)) =
  match cs with
  | [] -> ()
  | c :: rest ->
    if is_comp_sep c then split_comp_chars_all_clean rest
    else (
      drop_non_sep_len rest;
      take_non_sep_clean rest;
      FStar.String.list_of_string_of_list (c :: take_non_sep rest);
      split_comp_chars_all_clean (drop_non_sep rest)
    )

private let rec filter_preserves_clean (pred: string -> bool) (xs: list string)
  : Lemma
      (requires all_clean_comp_tokens xs == true)
      (ensures all_clean_comp_tokens (filter_list pred xs) == true)
      (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> filter_preserves_clean pred rest

private let rec take_drop_non_sep_append (tok_cs tail: list FStar.Char.char)
  : Lemma
      (requires
        no_comp_sep_chars tok_cs == true /\
        (Nil? tail || is_comp_sep (Cons?.hd tail)))
      (ensures
        take_non_sep (append tok_cs tail) == tok_cs /\
        drop_non_sep (append tok_cs tail) == tail)
      (decreases tok_cs) =
  match tok_cs with
  | [] -> ()
  | _ :: rest -> take_drop_non_sep_append rest tail

private let rec append_eq_at (#a: Type0) (xs ys: list a)
  : Lemma (ensures FStar.List.Tot.Base.append xs ys == append xs ys) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> append_eq_at rest ys

private let comma_list_is_sep ()
  : Lemma
      (ensures
        (let ccs = FStar.String.list_of_string "," in
         Cons? ccs /\ Nil? (Cons?.tl ccs) /\ is_comp_sep (Cons?.hd ccs) == true)) =
  assert_norm (
    let ccs = FStar.String.list_of_string "," in
    Cons? ccs && Nil? (Cons?.tl ccs) && is_comp_sep (Cons?.hd ccs)
  )

#push-options "--fuel 2 --ifuel 1"
private let rec component_references_join_roundtrip (kept: list string)
  : Lemma
      (requires Cons? kept /\ all_clean_comp_tokens kept == true)
      (ensures component_references (join_strings "," kept) == kept)
      (decreases kept) =
  match kept with
  | [k] ->
    let k_cs = FStar.String.list_of_string k in
    let c = Cons?.hd k_cs in
    let cs = Cons?.tl k_cs in
    take_drop_non_sep_append cs [];
    let rec append_nil_char (xs: list FStar.Char.char)
      : Lemma (ensures append xs [] == xs) (decreases xs) =
      match xs with
      | [] -> ()
      | _ :: r -> append_nil_char r
    in
    append_nil_char cs;
    FStar.String.string_of_list_of_string k
  | k :: rest ->
    let tail_str = join_strings "," rest in
    let comma_tail = "," ^ tail_str in
    FStar.String.list_of_concat k comma_tail;
    FStar.String.list_of_concat "," tail_str;
    let k_cs = FStar.String.list_of_string k in
    let comma_cs = FStar.String.list_of_string "," in
    let tail_cs = FStar.String.list_of_string tail_str in
    append_eq_at comma_cs tail_cs;
    append_eq_at k_cs (append comma_cs tail_cs);
    comma_list_is_sep ();
    let sep_char = Cons?.hd comma_cs in
    let c = Cons?.hd k_cs in
    let cs = Cons?.tl k_cs in
    take_drop_non_sep_append cs (sep_char :: tail_cs);
    FStar.String.string_of_list_of_string k;
    component_references_join_roundtrip rest
#pop-options

private let rec assoc_lookup_remove_other (k1 k2: string) (entries: list prop_entry)
  : Lemma
      (requires k1 <> k2)
      (ensures assoc_lookup k1 (assoc_remove k2 entries) == assoc_lookup k1 entries)
      (decreases entries) =
  match entries with
  | [] -> ()
  | e :: rest -> assoc_lookup_remove_other k1 k2 rest

private let rec assoc_lookup_upsert_same (k v: string) (entries: list prop_entry)
  : Lemma (ensures assoc_lookup k (assoc_upsert k v entries) == OSome v) (decreases entries) =
  match entries with
  | [] -> ()
  | e :: rest -> if e.prop_key = k then () else assoc_lookup_upsert_same k v rest

private let rec assoc_lookup_upsert_other (k1 k2 v2: string) (entries: list prop_entry)
  : Lemma
      (requires k1 <> k2)
      (ensures assoc_lookup k1 (assoc_upsert k2 v2 entries) == assoc_lookup k1 entries)
      (decreases entries) =
  match entries with
  | [] -> ()
  | e :: rest ->
    if e.prop_key = k2 then assoc_lookup_remove_other k1 k2 rest
    else assoc_lookup_upsert_other k1 k2 v2 rest

private let rec forall_append (#a: Type0) (pred: a -> bool) (xs ys: list a)
  : Lemma
      (ensures forall_list pred (append xs ys) == (forall_list pred xs && forall_list pred ys))
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> forall_append pred rest ys

private let rec forall_filter (#a: Type0) (pred: a -> bool) (xs: list a)
  : Lemma (ensures forall_list pred (filter_list pred xs) == true) (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> forall_filter pred rest

private let rec choose_denied_nil_implies_all_not_denied (denied: list prop_entry) (xs: list string)
  : Lemma
      (requires Nil? (choose_list (lookup_denied_policy denied) xs))
      (ensures forall_list (is_not_denied denied) xs == true /\ filter_list (is_not_denied denied) xs == xs)
      (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    (match lookup_denied_policy denied x with
     | OSome _ -> ()
     | ONone -> choose_denied_nil_implies_all_not_denied denied rest)

private let dedup_nil_implies_input_nil (seen xs: list string)
  : Lemma
      (requires Nil? (dedup_strings_acc seen xs) /\ (forall (s: string). mem_str s seen == false))
      (ensures Nil? xs) =
  match xs with
  | [] -> ()
  | _ :: _ -> ()

private let rec unmasked_nil_when_denied_empty (denied: list prop_entry) (xs: list string)
  : Lemma
      (requires Nil? denied)
      (ensures forall_list (is_not_denied denied) xs == true)
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> unmasked_nil_when_denied_empty denied rest

private let rec filter_all_true (#a: Type0) (pred: a -> bool) (xs: list a)
  : Lemma
      (requires forall_list pred xs == true)
      (ensures filter_list pred xs == xs)
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> filter_all_true pred rest

private let filter_empty_denied (denied: list prop_entry) (xs: list string)
  : Lemma
      (requires Nil? denied)
      (ensures filter_list (is_not_denied denied) xs == xs) =
  unmasked_nil_when_denied_empty denied xs;
  filter_all_true (is_not_denied denied) xs

#push-options "--fuel 2 --ifuel 1"
private let rec redact_span_properties (denied: list prop_entry) (sp: inline_span)
  : Lemma
      (ensures
        forall_list (is_not_denied denied) (unmasked_refs_in_span denied (redact_span denied sp)) == true /\
        all_denied_metrics_masked_span denied (redact_span denied sp) == true /\
        fact_refs_in_span (redact_span denied sp) == fact_refs_in_span sp /\
        same_span_shape denied sp (redact_span denied sp) == true /\
        redact_span denied (redact_span denied sp) == redact_span denied sp /\
        (forall_list (is_not_denied denied) (fact_refs_in_span sp) == true ==>
          redact_span denied sp == sp))
      (decreases sp) =
  match sp with
  | SpMetric label value (OSome r) -> ()
  | SpLink href spans -> redact_spans_properties denied spans
  | SpMetric _ _ ONone
  | SpText _
  | SpEmphasis _
  | SpStrong _
  | SpCode _
  | SpImage _ _ _
  | SpBr -> ()

and redact_spans_properties (denied: list prop_entry) (sps: list inline_span)
  : Lemma
      (ensures
        forall_list (is_not_denied denied) (unmasked_refs_in_spans denied (redact_spans denied sps)) == true /\
        all_denied_metrics_masked_spans denied (redact_spans denied sps) == true /\
        fact_refs_in_spans (redact_spans denied sps) == fact_refs_in_spans sps /\
        same_spans_shape denied sps (redact_spans denied sps) == true /\
        redact_spans denied (redact_spans denied sps) == redact_spans denied sps /\
        (forall_list (is_not_denied denied) (fact_refs_in_spans sps) == true ==>
          redact_spans denied sps == sps))
      (decreases sps) =
  match sps with
  | [] -> ()
  | sp :: rest ->
    redact_span_properties denied sp;
    redact_spans_properties denied rest;
    forall_append (is_not_denied denied)
      (unmasked_refs_in_span denied (redact_span denied sp))
      (unmasked_refs_in_spans denied (redact_spans denied rest));
    forall_append (is_not_denied denied) (fact_refs_in_span sp) (fact_refs_in_spans rest)
#pop-options

private let rec redact_span_rows_properties (denied: list prop_entry) (items: list (list inline_span))
  : Lemma
      (ensures
        forall_list (is_not_denied denied) (unmasked_refs_in_span_rows denied (redact_span_rows denied items)) == true /\
        all_denied_metrics_masked_rows denied (redact_span_rows denied items) == true /\
        fact_refs_in_span_rows (redact_span_rows denied items) == fact_refs_in_span_rows items /\
        same_span_rows_shape denied items (redact_span_rows denied items) == true /\
        redact_span_rows denied (redact_span_rows denied items) == redact_span_rows denied items /\
        (forall_list (is_not_denied denied) (fact_refs_in_span_rows items) == true ==>
          redact_span_rows denied items == items))
      (decreases items) =
  match items with
  | [] -> ()
  | row :: rest ->
    redact_spans_properties denied row;
    redact_span_rows_properties denied rest;
    forall_append (is_not_denied denied)
      (unmasked_refs_in_spans denied (redact_spans denied row))
      (unmasked_refs_in_span_rows denied (redact_span_rows denied rest));
    forall_append (is_not_denied denied) (fact_refs_in_spans row) (fact_refs_in_span_rows rest)

private let rec redact_kv_pairs_properties
  (denied: list prop_entry)
  (pairs: list (pair string (list inline_span)))
  : Lemma
      (ensures
        forall_list (is_not_denied denied) (unmasked_refs_in_kv_pairs denied (redact_kv_pairs denied pairs)) == true /\
        all_denied_metrics_masked_kv denied (redact_kv_pairs denied pairs) == true /\
        fact_refs_in_kv_pairs (redact_kv_pairs denied pairs) == fact_refs_in_kv_pairs pairs /\
        same_kv_pairs_shape denied pairs (redact_kv_pairs denied pairs) == true /\
        redact_kv_pairs denied (redact_kv_pairs denied pairs) == redact_kv_pairs denied pairs /\
        (forall_list (is_not_denied denied) (fact_refs_in_kv_pairs pairs) == true ==>
          redact_kv_pairs denied pairs == pairs))
      (decreases pairs) =
  match pairs with
  | [] -> ()
  | Pair _ sps :: rest ->
    redact_spans_properties denied sps;
    redact_kv_pairs_properties denied rest;
    forall_append (is_not_denied denied)
      (unmasked_refs_in_spans denied (redact_spans denied sps))
      (unmasked_refs_in_kv_pairs denied (redact_kv_pairs denied rest));
    forall_append (is_not_denied denied) (fact_refs_in_spans sps) (fact_refs_in_kv_pairs rest)

private let rec redact_table_rows_properties
  (denied: list prop_entry)
  (rows: list (list (list inline_span)))
  : Lemma
      (ensures
        forall_list (is_not_denied denied) (unmasked_refs_in_table_rows denied (redact_table_rows denied rows)) == true /\
        all_denied_metrics_masked_table denied (redact_table_rows denied rows) == true /\
        fact_refs_in_table_rows (redact_table_rows denied rows) == fact_refs_in_table_rows rows /\
        same_table_rows_shape denied rows (redact_table_rows denied rows) == true /\
        redact_table_rows denied (redact_table_rows denied rows) == redact_table_rows denied rows /\
        (forall_list (is_not_denied denied) (fact_refs_in_table_rows rows) == true ==>
          redact_table_rows denied rows == rows))
      (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    redact_span_rows_properties denied r;
    redact_table_rows_properties denied rest;
    forall_append (is_not_denied denied)
      (unmasked_refs_in_span_rows denied (redact_span_rows denied r))
      (unmasked_refs_in_table_rows denied (redact_table_rows denied rest));
    forall_append (is_not_denied denied) (fact_refs_in_span_rows r) (fact_refs_in_table_rows rest)

private let rec prove_describing_keys_agree
  (keys_from orig red: list prop_entry)
  (h: (k: string) ->
      Lemma
        (requires is_describing_key k == true)
        (ensures assoc_lookup k red == assoc_lookup k orig))
  : Lemma
      (ensures describing_keys_agree keys_from orig red == true)
      (decreases keys_from) =
  match keys_from with
  | [] -> ()
  | e :: rest ->
    if is_describing_prop e then h e.prop_key else ();
    prove_describing_keys_agree rest orig red h

private let rec lookup_in_described (k: string) (entries: list prop_entry)
  : Lemma
      (ensures
        assoc_lookup k (filter_list is_describing_prop entries) ==
          (if is_describing_key k then assoc_lookup k entries else ONone))
      (decreases entries) =
  match entries with
  | [] -> ()
  | _ :: rest -> lookup_in_described k rest

private let rec described_props_are_withheld_component_props (entries: list prop_entry)
  : Lemma
      (ensures
        forall_list is_withheld_component_prop (filter_list is_describing_prop entries) == true)
      (decreases entries) =
  match entries with
  | [] -> ()
  | _ :: rest -> described_props_are_withheld_component_props rest

private let rec remove_keeps_withheld_component_props (k: string) (entries: list prop_entry)
  : Lemma
      (requires forall_list is_withheld_component_prop entries == true)
      (ensures forall_list is_withheld_component_prop (assoc_remove k entries) == true)
      (decreases entries) =
  match entries with
  | [] -> ()
  | _ :: rest -> remove_keeps_withheld_component_props k rest

private let rec upsert_keeps_withheld_component_props (k v: string) (entries: list prop_entry)
  : Lemma
      (requires
        (k = fact_refs_prop || k = withheld_prop) /\
        forall_list is_withheld_component_prop entries == true)
      (ensures forall_list is_withheld_component_prop (assoc_upsert k v entries) == true)
      (decreases entries) =
  match entries with
  | [] -> ()
  | e :: rest ->
    if e.prop_key = k then remove_keeps_withheld_component_props k rest
    else upsert_keeps_withheld_component_props k v rest

private let rec filter_append (#a: Type0) (pred: a -> bool) (xs ys: list a)
  : Lemma
      (ensures filter_list pred (append xs ys) == append (filter_list pred xs) (filter_list pred ys))
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> filter_append pred rest ys

private let rec choose_denied_nil_of_all_not_denied (denied: list prop_entry) (xs: list string)
  : Lemma
      (requires forall_list (is_not_denied denied) xs == true)
      (ensures choose_list (lookup_denied_policy denied) xs == [])
      (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> choose_denied_nil_of_all_not_denied denied rest

#push-options "--fuel 2 --ifuel 1"
private let redact_component_properties
  (denied: list prop_entry)
  (name: string)
  (props: list prop_entry)
  : Lemma
      (ensures
        (let el = ElComponent name props in
         let red = redact_element denied el in
         forall_list (is_not_denied denied) (unmasked_refs_in_element denied red) == true /\
         all_denied_metrics_masked_element denied red == true /\
         component_refs_in_element red == filter_list (is_not_denied denied) (component_refs_in_element el) /\
         same_element_shape denied el red == true /\
         redact_element denied red == red /\
         (forall_list (is_not_denied denied) (fact_refs_in_element el) == true ==> red == el))) =
  let el = ElComponent name props in
  match assoc_lookup fact_refs_prop props with
  | ONone -> ()
  | OSome raw_val ->
    let bound = component_references raw_val in
    let refused = dedup_strings (choose_list (lookup_denied_policy denied) bound) in
    if Nil? refused then (
      dedup_nil_implies_input_nil [] (choose_list (lookup_denied_policy denied) bound);
      choose_denied_nil_implies_all_not_denied denied bound
    )
    else (
      if forall_list (is_not_denied denied) bound then
        choose_denied_nil_of_all_not_denied denied bound
      else ();
      let kept = filter_list (is_not_denied denied) bound in
      let described = filter_list is_describing_prop props in
      let props1 =
        if Nil? kept then described
        else assoc_upsert fact_refs_prop (join_strings "," kept) described
      in
      let withheld_val = join_strings " " (map_list not_disclosable_marker refused) in
      let red_props = assoc_upsert withheld_prop withheld_val props1 in
      assert_norm (fact_refs_prop <> withheld_prop);
      assert_norm (is_describing_key fact_refs_prop == false);
      assert_norm (is_describing_key withheld_prop == false);
      described_props_are_withheld_component_props props;
      if Nil? kept then ()
      else upsert_keeps_withheld_component_props fact_refs_prop (join_strings "," kept) described;
      upsert_keeps_withheld_component_props withheld_prop withheld_val props1;
      assoc_lookup_upsert_same withheld_prop withheld_val props1;
      assoc_lookup_upsert_other fact_refs_prop withheld_prop withheld_val props1;
      let preserve_describing (k: string)
        : Lemma
            (requires is_describing_key k == true)
            (ensures assoc_lookup k red_props == assoc_lookup k props) =
        lookup_in_described k props;
        assoc_lookup_upsert_other k withheld_prop withheld_val props1;
        if Nil? kept then ()
        else assoc_lookup_upsert_other k fact_refs_prop (join_strings "," kept) described
      in
      prove_describing_keys_agree props props red_props preserve_describing;
      prove_describing_keys_agree red_props props red_props preserve_describing;
      if Nil? kept then (
        lookup_in_described fact_refs_prop props
      )
      else (
        assoc_lookup_upsert_same fact_refs_prop (join_strings "," kept) described;
        split_comp_chars_all_clean (FStar.String.list_of_string raw_val);
        filter_preserves_clean (is_not_denied denied) bound;
        component_references_join_roundtrip kept;
        forall_filter (is_not_denied denied) bound;
        choose_denied_nil_of_all_not_denied denied kept
      )
    )
#pop-options

#push-options "--fuel 2 --ifuel 2"
private let rec redact_element_properties (denied: list prop_entry) (el: narrative_element)
  : Lemma
      (ensures
        forall_list (is_not_denied denied) (unmasked_refs_in_element denied (redact_element denied el)) == true /\
        all_denied_metrics_masked_element denied (redact_element denied el) == true /\
        component_refs_in_element (redact_element denied el) ==
          filter_list (is_not_denied denied) (component_refs_in_element el) /\
        same_element_shape denied el (redact_element denied el) == true /\
        redact_element denied (redact_element denied el) == redact_element denied el /\
        (forall_list (is_not_denied denied) (fact_refs_in_element el) == true ==>
          redact_element denied el == el))
      (decreases el) =
  match el with
  | ElParagraph sps -> redact_spans_properties denied sps
  | ElHeading _ sps -> redact_spans_properties denied sps
  | ElBulletList items -> redact_span_rows_properties denied items
  | ElOrderedList items -> redact_span_rows_properties denied items
  | ElKeyValueGrid pairs -> redact_kv_pairs_properties denied pairs
  | ElTable _ rows -> redact_table_rows_properties denied rows
  | ElCallout _ sps -> redact_spans_properties denied sps
  | ElBlockquote _ sps -> redact_spans_properties denied sps
  | ElCard _ _ body -> redact_elements_properties denied body
  | ElAccordion panels -> redact_panels_properties denied panels
  | ElTabs panels -> redact_panels_properties denied panels
  | ElCodeBlock _ _
  | ElDivider
  | ElVideo _
  | ElAudio _
  | ElImageGallery _
  | ElEmbed _ -> ()
  | ElComponent name props -> redact_component_properties denied name props

and redact_elements_properties (denied: list prop_entry) (els: list narrative_element)
  : Lemma
      (ensures
        forall_list (is_not_denied denied) (unmasked_refs_in_elements denied (redact_elements denied els)) == true /\
        all_denied_metrics_masked_elements denied (redact_elements denied els) == true /\
        component_refs_in_elements (redact_elements denied els) ==
          filter_list (is_not_denied denied) (component_refs_in_elements els) /\
        same_elements_shape denied els (redact_elements denied els) == true /\
        redact_elements denied (redact_elements denied els) == redact_elements denied els /\
        (forall_list (is_not_denied denied) (fact_refs_in_elements els) == true ==>
          redact_elements denied els == els))
      (decreases els) =
  match els with
  | [] -> ()
  | el :: rest ->
    redact_element_properties denied el;
    redact_elements_properties denied rest;
    forall_append (is_not_denied denied)
      (unmasked_refs_in_element denied (redact_element denied el))
      (unmasked_refs_in_elements denied (redact_elements denied rest));
    filter_append (is_not_denied denied)
      (component_refs_in_element el)
      (component_refs_in_elements rest);
    forall_append (is_not_denied denied)
      (fact_refs_in_element el)
      (fact_refs_in_elements rest)

and redact_panels_properties
  (denied: list prop_entry)
  (panels: list (pair string (list narrative_element)))
  : Lemma
      (ensures
        forall_list (is_not_denied denied) (unmasked_refs_in_panels denied (redact_panels denied panels)) == true /\
        all_denied_metrics_masked_panels denied (redact_panels denied panels) == true /\
        component_refs_in_panels (redact_panels denied panels) ==
          filter_list (is_not_denied denied) (component_refs_in_panels panels) /\
        same_panels_shape denied panels (redact_panels denied panels) == true /\
        redact_panels denied (redact_panels denied panels) == redact_panels denied panels /\
        (forall_list (is_not_denied denied) (fact_refs_in_panels panels) == true ==>
          redact_panels denied panels == panels))
      (decreases panels) =
  match panels with
  | [] -> ()
  | p :: rest ->
    (match p with
     | Pair _ body ->
       redact_elements_properties denied body;
       redact_panels_properties denied rest;
       forall_append (is_not_denied denied)
         (unmasked_refs_in_elements denied (redact_elements denied body))
         (unmasked_refs_in_panels denied (redact_panels denied rest));
       filter_append (is_not_denied denied)
         (component_refs_in_elements body)
         (component_refs_in_panels rest);
       forall_append (is_not_denied denied)
         (fact_refs_in_elements body)
         (fact_refs_in_panels rest))
#pop-options

private let rec redact_sections_properties (denied: list prop_entry) (secs: list narrative_section)
  : Lemma
      (ensures
        forall_list (is_not_denied denied) (unmasked_refs_in_sections denied (redact_sections denied secs)) == true /\
        all_denied_metrics_masked_sections denied (redact_sections denied secs) == true /\
        component_refs_in_sections (redact_sections denied secs) ==
          filter_list (is_not_denied denied) (component_refs_in_sections secs) /\
        same_sections_shape denied secs (redact_sections denied secs) == true /\
        redact_sections denied (redact_sections denied secs) == redact_sections denied secs /\
        (forall_list (is_not_denied denied) (fact_refs_in_sections secs) == true ==>
          redact_sections denied secs == secs))
      (decreases secs) =
  match secs with
  | [] -> ()
  | s :: rest ->
    redact_elements_properties denied s.nsec_elements;
    redact_sections_properties denied rest;
    forall_append (is_not_denied denied)
      (unmasked_refs_in_elements denied (redact_elements denied s.nsec_elements))
      (unmasked_refs_in_sections denied (redact_sections denied rest));
    filter_append (is_not_denied denied)
      (component_refs_in_elements s.nsec_elements)
      (component_refs_in_sections rest);
    forall_append (is_not_denied denied)
      (fact_refs_in_elements s.nsec_elements)
      (fact_refs_in_sections rest)

private let rec same_sections_refl (denied: list prop_entry) (secs: list narrative_section)
  : Lemma
      (requires Nil? denied)
      (ensures
        same_sections_shape denied secs secs == true /\
        all_denied_metrics_masked_sections denied secs == true)
      (decreases secs) =
  match secs with
  | [] -> ()
  | s :: rest ->
    unmasked_nil_when_denied_empty denied (fact_refs_in_elements s.nsec_elements);
    redact_elements_properties denied s.nsec_elements;
    same_sections_refl denied rest

#push-options "--fuel 2 --ifuel 1"
private let rec split_first_colon_sound (cs: list FStar.Char.char)
  : Lemma
      (ensures
        (match split_first_colon cs with
         | ONone -> no_colon_chars cs == true
         | OSome (Pair prefix suffix) ->
           no_colon_chars prefix == true /\
           cs == append prefix (':' :: suffix)))
      (decreases cs) =
  match cs with
  | [] -> ()
  | c :: rest ->
    if c = ':' then ()
    else (
      split_first_colon_sound rest;
      match split_first_colon rest with
      | ONone -> ()
      | OSome (Pair _ _) -> ()
    )

private let rec split_first_colon_append (prefix suffix: list FStar.Char.char)
  : Lemma
      (requires no_colon_chars prefix == true)
      (ensures
        split_first_colon (append prefix (':' :: suffix)) ==
        OSome (Pair prefix suffix))
      (decreases prefix) =
  match prefix with
  | [] -> ()
  | _ :: rest -> split_first_colon_append rest suffix

private let subst_eq (#a #b: Type) (f: a -> b) (x y: a)
  : Lemma (requires x == y) (ensures f x == f y) = ()

private let rec split_first_colon_none (cs: list FStar.Char.char)
  : Lemma
      (requires no_colon_chars cs == true)
      (ensures split_first_colon cs == ONone)
      (decreases cs) =
  match cs with
  | [] -> ()
  | _ :: rest -> split_first_colon_none rest

private let rec append_assoc_char (a b c: list FStar.Char.char)
  : Lemma (ensures append (append a b) c == append a (append b c)) (decreases a) =
  match a with
  | [] -> ()
  | _ :: rest -> append_assoc_char rest b c

private let rec not_all_ws_with_colon (a b: list FStar.Char.char)
  : Lemma
      (requires not (is_ws ':'))
      (ensures all_ws_chars (append a (':' :: b)) == false)
      (decreases a) =
  match a with
  | [] -> ()
  | _ :: r -> not_all_ws_with_colon r b

private let prefixed_parse_sound
  (reference kind_str id_str target_colon: string)
  (cs prefix suffix: list FStar.Char.char)
  : Lemma
      (requires
        cs == FStar.String.list_of_string reference /\
        cs == append prefix (':' :: suffix) /\
        FStar.String.list_of_string kind_str == prefix /\
        FStar.String.list_of_string id_str == suffix /\
        (kind_str ^ ":") == target_colon)
      (ensures (target_colon ^ id_str) == reference) =
  FStar.String.list_of_concat kind_str ":";
  FStar.String.list_of_concat target_colon id_str;
  append_eq_at prefix [':'];
  append_eq_at (append prefix [':']) suffix;
  append_assoc_char prefix [':'] suffix;
  FStar.String.string_of_list_of_string (target_colon ^ id_str);
  FStar.String.string_of_list_of_string reference

private let try_parse_citation_ref_sound (reference: string)
  : Lemma
      (ensures
        (match try_parse_citation_ref reference with
         | ONone -> True
         | OSome parsed ->
           render_citation_ref parsed == reference /\
           valid_citation_ref parsed == true)) =
  let cs = FStar.String.list_of_string reference in
  if all_ws_chars cs then ()
  else (
    split_first_colon_sound cs;
    match split_first_colon cs with
    | ONone -> ()
    | OSome (Pair prefix suffix) ->
      if Nil? prefix || Nil? suffix then ()
      else (
        FStar.String.list_of_string_of_list prefix;
        FStar.String.list_of_string_of_list suffix;
        let kind_str = FStar.String.string_of_list prefix in
        let id_str = FStar.String.string_of_list suffix in
        if kind_str = "calc" then (
          subst_eq (fun s -> s ^ ":") kind_str "calc";
          prefixed_parse_sound reference kind_str id_str "calc:" cs prefix suffix
        )
        else if kind_str = "fcst" then (
          subst_eq (fun s -> s ^ ":") kind_str "fcst";
          prefixed_parse_sound reference kind_str id_str "fcst:" cs prefix suffix
        )
        else if kind_str = "mfact" then (
          subst_eq (fun s -> s ^ ":") kind_str "mfact";
          prefixed_parse_sound reference kind_str id_str "mfact:" cs prefix suffix
        )
        else if kind_str = "view" then (
          subst_eq (fun s -> s ^ ":") kind_str "view";
          prefixed_parse_sound reference kind_str id_str "view:" cs prefix suffix
        )
        else if kind_str = "knowledge" then (
          subst_eq (fun s -> s ^ ":") kind_str "knowledge";
          prefixed_parse_sound reference kind_str id_str "knowledge:" cs prefix suffix
        )
        else if kind_str = "session" then (
          split_first_colon_sound suffix;
          match split_first_colon suffix with
          | ONone -> ()
          | OSome (Pair sess_cs comm_cs) ->
            if Nil? sess_cs || Nil? comm_cs then ()
            else (
              FStar.String.list_of_string_of_list sess_cs;
              FStar.String.list_of_string_of_list comm_cs;
              let s_str = FStar.String.string_of_list sess_cs in
              let m_str = FStar.String.string_of_list comm_cs in
              let tail_str = s_str ^ (":" ^ m_str) in
              FStar.String.list_of_concat ":" m_str;
              FStar.String.list_of_concat s_str (":" ^ m_str);
              append_eq_at [':'] comm_cs;
              append_eq_at sess_cs (':' :: comm_cs);
              subst_eq (fun s -> s ^ ":") kind_str "session";
              prefixed_parse_sound reference kind_str tail_str "session:" cs prefix suffix
            )
        )
        else ()
      )
  )

private let prefixed_render_parse_helper
  (pfx_colon kind_expected id: string)
  (pfx_chars: list FStar.Char.char)
  : Lemma
      (requires
        FStar.String.list_of_string pfx_colon == append pfx_chars [':'] /\
        no_colon_chars pfx_chars == true /\
        Cons? pfx_chars == true /\
        not (is_ws ':') /\
        FStar.String.string_of_list pfx_chars == kind_expected /\
        Cons? (FStar.String.list_of_string id) == true)
      (ensures
        (let rendered = pfx_colon ^ id in
         let cs = FStar.String.list_of_string rendered in
         all_ws_chars cs == false /\
         split_first_colon cs == OSome (Pair pfx_chars (FStar.String.list_of_string id)) /\
         (match split_first_colon cs with
          | OSome (Pair prefix suffix) ->
            not (Nil? prefix) /\
            not (Nil? suffix) /\
            FStar.String.string_of_list prefix == kind_expected /\
            FStar.String.string_of_list suffix == id
          | ONone -> False))) =
  let id_cs = FStar.String.list_of_string id in
  FStar.String.list_of_concat pfx_colon id;
  append_eq_at (append pfx_chars [':']) id_cs;
  append_assoc_char pfx_chars [':'] id_cs;
  not_all_ws_with_colon pfx_chars id_cs;
  split_first_colon_append pfx_chars id_cs;
  FStar.String.string_of_list_of_string id

private let render_try_parse_citation_ref_roundtrip (c: citation_ref)
  : Lemma
      (requires valid_citation_ref c == true)
      (ensures try_parse_citation_ref (render_citation_ref c) == OSome c) =
  assert_norm (
    not (is_ws ':') /\
    no_colon_chars ['c'; 'a'; 'l'; 'c'] == true /\
    no_colon_chars ['f'; 'c'; 's'; 't'] == true /\
    no_colon_chars ['m'; 'f'; 'a'; 'c'; 't'] == true /\
    no_colon_chars ['v'; 'i'; 'e'; 'w'] == true /\
    no_colon_chars ['k'; 'n'; 'o'; 'w'; 'l'; 'e'; 'd'; 'g'; 'e'] == true /\
    no_colon_chars ['s'; 'e'; 's'; 's'; 'i'; 'o'; 'n'] == true /\
    append ['c'; 'a'; 'l'; 'c'] [':'] == ['c'; 'a'; 'l'; 'c'; ':'] /\
    append ['f'; 'c'; 's'; 't'] [':'] == ['f'; 'c'; 's'; 't'; ':'] /\
    append ['m'; 'f'; 'a'; 'c'; 't'] [':'] == ['m'; 'f'; 'a'; 'c'; 't'; ':'] /\
    append ['v'; 'i'; 'e'; 'w'] [':'] == ['v'; 'i'; 'e'; 'w'; ':'] /\
    append ['k'; 'n'; 'o'; 'w'; 'l'; 'e'; 'd'; 'g'; 'e'] [':'] ==
      ['k'; 'n'; 'o'; 'w'; 'l'; 'e'; 'd'; 'g'; 'e'; ':'] /\
    append ['s'; 'e'; 's'; 's'; 'i'; 'o'; 'n'] [':'] ==
      ['s'; 'e'; 's'; 's'; 'i'; 'o'; 'n'; ':']
  );
  match c with
  | CRFact fid ->
    split_first_colon_none (FStar.String.list_of_string fid)
  | CRCalc id ->
    prefixed_render_parse_helper "calc:" "calc" id ['c'; 'a'; 'l'; 'c']
  | CRForecast id ->
    prefixed_render_parse_helper "fcst:" "fcst" id ['f'; 'c'; 's'; 't']
  | CRModelledFact id ->
    prefixed_render_parse_helper "mfact:" "mfact" id ['m'; 'f'; 'a'; 'c'; 't']
  | CRView id ->
    prefixed_render_parse_helper "view:" "view" id ['v'; 'i'; 'e'; 'w']
  | CRKnowledge id ->
    prefixed_render_parse_helper "knowledge:" "knowledge" id
      ['k'; 'n'; 'o'; 'w'; 'l'; 'e'; 'd'; 'g'; 'e']
  | CRSession sess comm ->
    let s_cs = FStar.String.list_of_string sess in
    let m_cs = FStar.String.list_of_string comm in
    let tail_str = sess ^ (":" ^ comm) in
    FStar.String.list_of_concat ":" comm;
    FStar.String.list_of_concat sess (":" ^ comm);
    append_eq_at [':'] m_cs;
    append_eq_at s_cs (':' :: m_cs);
    split_first_colon_append s_cs m_cs;
    FStar.String.string_of_list_of_string sess;
    FStar.String.string_of_list_of_string comm;
    prefixed_render_parse_helper "session:" "session" tail_str
      ['s'; 'e'; 's'; 's'; 'i'; 'o'; 'n']

/// Exact parser/renderer round-trip across all seven `citation_ref` kinds.
let citation_ref_parse_render_roundtrip (reference: string) (c: citation_ref)
  : Lemma
      (ensures
        (match try_parse_citation_ref reference with
         | ONone -> True
         | OSome parsed ->
           render_citation_ref parsed == reference /\
           valid_citation_ref parsed == true) /\
        (valid_citation_ref c == true ==>
         try_parse_citation_ref (render_citation_ref c) == OSome c)) =
  try_parse_citation_ref_sound reference;
  if valid_citation_ref c then render_try_parse_citation_ref_roundtrip c else ()
#pop-options

let citation_is_not_denied (denied: list prop_entry) (c: citation_ref) : bool =
  is_not_denied denied (render_citation_ref c)

private let rec active_citations_all_not_denied
  (denied: list prop_entry)
  (refs: list string)
  : Lemma
      (requires forall_list (is_not_denied denied) refs == true)
      (ensures
        forall_list (citation_is_not_denied denied)
          (choose_list try_parse_citation_ref refs) == true)
      (decreases refs) =
  match refs with
  | [] -> ()
  | r :: rest ->
    citation_ref_parse_render_roundtrip r (CRFact "x");
    active_citations_all_not_denied denied rest

private let rec dedup_citations_preserves_forall
  (pred: citation_ref -> bool)
  (seen cs: list citation_ref)
  : Lemma
      (requires forall_list pred cs == true)
      (ensures forall_list pred (dedup_citations_acc seen cs) == true)
      (decreases cs) =
  match cs with
  | [] -> ()
  | c :: rest ->
    if mem_citation c seen then dedup_citations_preserves_forall pred seen rest
    else dedup_citations_preserves_forall pred (c :: seen) rest

/// **`redaction_complete_and_shape_preserving` (Headline Theorem 2).**
/// For any `denied` policy map and any `NarrativeDocument` tree `doc` (spanning
/// all 18 `NarrativeElement` constructors and all 8 `InlineSpan` constructors):
///   1. Zero denied references survive in `unmasked_refs_in_document` or in
///      `extract_active_citations` after `redact_denied_facts`.
///   2. Zero denied bindings survive in any `Component` `"factRefs"`, and all
///      non-denied `Component` bindings survive in exact order
///      (`component_refs_in_document red == filter_list (is_not_denied denied) (component_refs_in_document doc)`).
///   3. Every `InlineSpan.Metric` citing a denied reference is masked to
///      `not_disclosable_marker policy_ref` while preserving its `label` and
///      opaque `OSome r` reference ID (`all_denied_metrics_masked denied red == true`).
///   4. Document metadata, sections, cards, accordions, tabs, tables, lists,
///      callouts, blockquotes, media leaves, and the props of every `Component`
///      bound to no denied reference are preserved verbatim. A `Component`
///      bound to one keeps its describing props, its cleared bindings and a
///      `"withheld"` marker, and no other prop, so whatever values its props
///      carried are gone (`same_doc_shape denied doc red == true`).
///   5. When zero cited references in `doc` are denied, `redact_denied_facts`
///      is the exact identity (`red == doc`).
///   6. A second redaction pass is strictly idempotent
///      (`redact_denied_facts denied red == red`).
let redaction_complete_and_shape_preserving
  (denied: list prop_entry)
  (doc: narrative_document)
  : Lemma
      (ensures
        (let red = redact_denied_facts denied doc in
         forall_list (is_not_denied denied) (unmasked_refs_in_document denied red) == true /\
         forall_list (citation_is_not_denied denied)
           (extract_active_citations denied red) == true /\
         component_refs_in_document red ==
           filter_list (is_not_denied denied) (component_refs_in_document doc) /\
         forall_list (is_not_denied denied) (component_refs_in_document red) == true /\
         all_denied_metrics_masked denied red == true /\
         same_doc_shape denied doc red == true /\
         (forall_list (is_not_denied denied) (fact_refs_in_document doc) == true ==> red == doc) /\
         redact_denied_facts denied red == red)) =
  let red = redact_denied_facts denied doc in
  if Nil? denied then (
    unmasked_nil_when_denied_empty denied (unmasked_refs_in_document denied doc);
    filter_empty_denied denied (component_refs_in_document doc);
    unmasked_nil_when_denied_empty denied (component_refs_in_document doc);
    same_sections_refl denied doc.ndoc_sections;
    active_citations_all_not_denied denied (unmasked_refs_in_document denied doc);
    dedup_citations_preserves_forall
      (citation_is_not_denied denied)
      [] (choose_list try_parse_citation_ref (unmasked_refs_in_document denied doc))
  )
  else (
    redact_sections_properties denied doc.ndoc_sections;
    forall_filter (is_not_denied denied) (component_refs_in_document doc);
    active_citations_all_not_denied denied (unmasked_refs_in_document denied red);
    dedup_citations_preserves_forall
      (citation_is_not_denied denied)
      [] (choose_list try_parse_citation_ref (unmasked_refs_in_document denied red))
  )

[@@ noextract_to "FSharp"]
let witness_f1_redact_doc : narrative_document =
  {
    ndoc_title = "Executive Margin Brief";
    ndoc_subtitle = OSome "Q2";
    ndoc_sections =
      [
        {
          nsec_id = "sec-margin";
          nsec_heading = "Margin Breakdown";
          nsec_subheading = ONone;
          nsec_elements =
            [
              ElParagraph
                [
                  SpText "Headline margin: ";
                  SpMetric "Margin" "42.7%" (OSome "f-secret");
                ];
              ElCard (OSome "Region Card") ONone
                [
                  ElTabs
                    [
                      Pair "Breakdown"
                        [
                          ElComponent "bar-chart"
                            [
                              { prop_key = "factRefs"; prop_val = "f-open,f-secret" };
                              { prop_key = "chart.title"; prop_val = "Margin by Region" };
                              { prop_key = "chart.points"; prop_val = "North=42.7" };
                            ]
                        ]
                    ]
                ];
            ];
        }
      ];
    ndoc_provenance = ONone;
    ndoc_lang = OSome "en-GB";
    ndoc_canonical_url = ONone;
  }

[@@ noextract_to "FSharp"]
let witness_f1_denied : list prop_entry =
  [{ prop_key = "f-secret"; prop_val = "Internal" }]

#push-options "--fuel 0 --ifuel 1"
/// Constructive Defect F1 refutation witness 2 (redaction): omitting the
/// `ElComponent` arm (`redact_denied_facts_omitting_component`) masks the inline
/// `SpMetric` value `"42.7%"` yet leaks `"f-secret"` inside `component_refs_in_document`
/// and `unmasked_refs_in_document`, whereas `redact_denied_facts` removes
/// `"f-secret"` from the nested chart's `"factRefs"` and drops its
/// `"chart.points"`, retains `"f-open"` and `"chart.title"`, records
/// `"withheld"`, and preserves the `Card` -> `Tabs` layout.
let omitted_component_leaks_denied_binding_witness ()
  : Lemma
      (ensures
        mem_str "f-secret"
          (component_refs_in_document
            (redact_denied_facts_omitting_component witness_f1_denied witness_f1_redact_doc)) == true /\
        mem_str "f-secret"
          (unmasked_refs_in_document witness_f1_denied
            (redact_denied_facts_omitting_component witness_f1_denied witness_f1_redact_doc)) == true /\
        component_refs_in_document
          (redact_denied_facts witness_f1_denied witness_f1_redact_doc) == ["f-open"] /\
        unmasked_refs_in_document witness_f1_denied
          (redact_denied_facts witness_f1_denied witness_f1_redact_doc) == ["f-open"] /\
        mem_str "f-secret"
          (unmasked_refs_in_document witness_f1_denied
            (redact_denied_facts witness_f1_denied witness_f1_redact_doc)) == false /\
        same_doc_shape witness_f1_denied witness_f1_redact_doc
          (redact_denied_facts witness_f1_denied witness_f1_redact_doc) == true) =
  assert_norm (
    mem_str "f-secret"
      (component_refs_in_document
        (redact_denied_facts_omitting_component witness_f1_denied witness_f1_redact_doc)) == true /\
    mem_str "f-secret"
      (unmasked_refs_in_document witness_f1_denied
        (redact_denied_facts_omitting_component witness_f1_denied witness_f1_redact_doc)) == true /\
    component_refs_in_document
      (redact_denied_facts witness_f1_denied witness_f1_redact_doc) == ["f-open"] /\
    unmasked_refs_in_document witness_f1_denied
      (redact_denied_facts witness_f1_denied witness_f1_redact_doc) == ["f-open"] /\
    mem_str "f-secret"
      (unmasked_refs_in_document witness_f1_denied
        (redact_denied_facts witness_f1_denied witness_f1_redact_doc)) == false
  );
  redaction_complete_and_shape_preserving witness_f1_denied witness_f1_redact_doc
#pop-options

#pop-options
