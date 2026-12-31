// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform

open System

// ─── Model-execution submitter wire surface ─────────────────
//
// Fable-safe wire records for the out-of-process submitter face of the
// model-execution envelope (fit submission, outcome retrieval, dataset
// resolution, scoring, registry query) plus the closed typed-refusal DU.
// Mirrors the in-process server types **as data** (strings + records —
// the `DatasetTypes.fs` precedent) without leaking server-only
// dependencies into the client assembly: the SHA-addressed server types
// (`FitCompositeKey`, `ModelArtifact`) stay server-side; this file
// carries their value projections.
//
// **SpecHash is submitter-minted and opaque (interface-plan D4).** The
// submission carries the submitter's own `SpecHash` alongside the opaque
// payload; forge stores and keys exactly the hash it was handed — it
// never re-derives, normalises, or validates it against the payload
// (the opacity posture). Handlers MUST NOT re-hash.
//
// **Scope is never wire-supplied.** Every method executes under the
// caller's resolved scope (GP 4) — a submission cannot name another
// team's scope; the handler overwrites any ambient scope assumption the
// caller makes (the `JobApi` anti-impersonation precedent).
//
// ─── Closing the certified carry gaps ───────────────────────
//
// The conformance harness that certifies this face against the external
// model-execution corpus records its carry gaps as an explicit residue
// per family, so what this face cannot express is inventoried rather than
// implied. This phase closes five of them, and the *shape* of each fix is
// chosen so the gap cannot silently reopen:
//
//   * **Identity that is not ours to shape (the opaque handle).** A
//     submission receipt's job handle is now a `string`. Every `Guid` is a valid
//     handle; not every handle is a `Guid`, so typing the field as one
//     made the losing direction *inbound* — a conformant executor whose
//     handles are ULIDs, or opaque cursors, or anything else, could not be
//     represented on this face at all.
//   * **Denials a program can branch on.** An enqueue failure is now a
//     typed refusal rather than a diagnostic string, and the refusal DU
//     carries the four classes it was missing. A consumer that has to
//     string-match a denial cannot branch on it, which is the whole reason
//     the vocabulary is closed and enumerable.
//   * **Absence that is distinguishable from emptiness.** The outcome's
//     artifact reference is optional, so "no retained artifact" (a refused
//     or failed run, recorded because a failure is still evidence) is no
//     longer the same value as "an artifact with empty identifiers".
//   * **Facts that were simply not carried.** Timing, cost, and the spec
//     hash's minting rule.

/// One requested diagnostic gate, direction as its stable case-name
/// string (`"AtLeast"` / `"AtMost"` — `GateDirection.name`).
type ModelExecutionGate = {
    Name: string
    Threshold: float
    /// The unit `Threshold` is stated in, as unit text (the
    /// specification's canonical text of an admitted unit), or `None` where
    /// the gate states none. Compared with the unit the provider reports for
    /// the diagnostic by TEXT, never converted: a gate is evaluated only where
    /// the two are the same text or both absent, and is otherwise refused as
    /// `GateUnitMismatch`.
    Unit: string option
    Direction: string
}

/// A gate verdict as data (the fit envelope's `GateVerdict` projection).
type ModelExecutionGateVerdict = {
    Name: string
    Threshold: float
    /// The unit both `Threshold` and `Observed` are in: the
    /// gate's unit, for a verdict exists only where it equals the
    /// diagnostic's.
    Unit: string option
    Direction: string
    Observed: float
    Passed: bool
}

/// A single fit submission: which vintage of which dataset (in the
/// caller's scope), the opaque provider spec + the submitter-minted spec
/// hash, the provider kind, the reproducibility seed, and the gates to
/// evaluate.
type ModelExecutionFitSubmission = {
    DatasetId: string
    DatasetVersion: int
    /// Opaque provider payload — forge stores it, never inspects it (GP 1).
    SpecPayload: string
    /// Submitter-minted content hash of the payload under the submitter's
    /// own canonicalisation rule. Opaque to forge (never re-derived).
    SpecHash: string
    /// The identifier of the minting rule the submitter used to produce
    /// `SpecHash`.
    ///
    /// **Stored verbatim; never validated, and the opacity posture is
    /// unchanged by carrying it.** Forge does not re-derive the hash under
    /// the named rule, does not check the name against any registry, and
    /// does not refuse an unrecognised one — a submitter whose rendering is
    /// outside a registered rule's domain names its own identifier, and
    /// interop is then bounded by agreement between submitters rather than
    /// by forge. The field exists because a receiver that stores a hash
    /// opaquely still needs a rotation to be *visible*: without it, two
    /// hashes minted under different rules are indistinguishable on this
    /// face, and the day a submitter changes rule is the day its whole
    /// history silently stops joining anything. Empty means the submitter
    /// stated no rule, which is exactly as conformant as naming one.
    SpecHashAlgorithm: string
    ProviderKind: string
    Seed: int64
    Gates: ModelExecutionGate list
    /// Who asked for this fit (interface-plan decision D5).
    /// Declared by the submitter and used only by compute-budget policy,
    /// which can gate agent-driven exploration harder than interactive
    /// use. Forge never infers it and never acts on it beyond the budget
    /// check, so a deployment with no budget composed is unaffected by
    /// what it says.
    SubmitterClass: SubmitterClass
}

/// An ordered batch of fit submissions under one caller-supplied
/// correlation id (the batch shape on the wire).
type ModelExecutionBatchSubmission = {
    BatchId: string
    Items: ModelExecutionFitSubmission list
}

/// A scoring refusal, mirroring the server's `ScoreError` cases as wire
/// data so a client enumerates the refusal class without string-matching.
[<RequireQualifiedAccess>]
type ModelExecutionScoreRefusal =
    | ProviderNotFound of kind: string
    | NotApproved of status: string
    | InputSchemaMismatch of reason: string
    | InputUnavailable of reason: string
    /// The provider did not answer: it raised, timed out or was
    /// unreachable, and the same request may succeed later. A provider that
    /// answered no is not this case — it is `ModelExecutionRefusal.ProviderRefused`.
    | ProviderFailed of kind: string * message: string
    | StorageFailure of reason: string

/// A provider's stated refusal: it understood the work and declined it.
/// Terminal — the identical request gets the identical answer, so it is
/// not retried unchanged. Distinct from a failure, which is the absence of
/// an answer and may be retried.
type ModelExecutionProviderRefusal = {
    /// The provider's stable identifier for why, under the common lexical
    /// rule (lowercase letters, digits and interior hyphens). The member a
    /// program branches on.
    Reason: string
    /// Diagnostic text. Its wording is not stable and is never matched on.
    Detail: string
}

module ModelExecutionProviderRefusal =
    /// The reason carried for a provider that stated its refusal in prose
    /// and named no identifier for it — the only statement an in-process
    /// provider can make today. Stable and lexically valid, so a program can
    /// branch on "refused, reason not stated" without reading the prose.
    [<Literal>]
    let Unstated = "unstated"

    /// A refusal a provider stated only in prose: the prose is the detail.
    let ofStatement (detail: string) : ModelExecutionProviderRefusal = { Reason = Unstated; Detail = detail }

/// The closed typed-refusal DU for the submitter surface (interface-plan
/// D6): every denial an endpoint can produce is one of these cases — a
/// client enumerates what was refused and why without string-matching,
/// and no endpoint returns a bare exception (`Unexpected` is the proven
/// catch-all mapping).
///
/// **The vocabulary is closed for interpretation and open for addition.**
/// A case may be added; a case is never removed and
/// never has its meaning changed, because removing one turns a handled
/// condition into an unhandled one at every consumer that was branching
/// on it.
[<RequireQualifiedAccess>]
type ModelExecutionRefusal =
    /// The named substrate is not composed in this deployment (model
    /// fitting / job scheduler / registry / datasets / scorer).
    | SubstrateDisabled of surface: string
    /// The caller has no persistent scope (anonymous without a session
    /// scope) — model execution requires one (GP 4).
    | ScopeUnavailable
    /// The caller's role does not permit the operation (Owner/Admin write
    /// gate in team modes).
    | Forbidden of reason: string
    /// No fit provider is registered for the submission's kind.
    | UnknownProvider of kind: string
    /// The submission failed validation (empty batch, missing batch id,
    /// malformed gate direction, …). Denied before any work.
    | InvalidSubmission of reason: string
    /// No outcome / artifact / dataset with the given key in the caller's
    /// scope.
    | NotFound of what: string
    /// A malformed query (non-positive limit, unknown status tag).
    | InvalidQuery of reason: string
    /// The scoring envelope refused, with the typed scoring reason.
    | ScoreRefused of ModelExecutionScoreRefusal
    /// The caller's scope has no compute budget left for this
    /// submission, or the submission exceeds a per-class ceiling. Denied
    /// before any work is enqueued; the payload names which ceiling, what
    /// the quota is, and what has been spent, so a submitter (very often an
    /// agent deciding whether to narrow its search) can act on the refusal
    /// rather than merely observe it.
    ///
    /// This is a *budget* refusal and not a `PolicyRefused` one, and the
    /// distinction is load-bearing rather than taxonomic: a budget denial
    /// carries the quota and the spend, so the recipient can compute what
    /// would fit, whereas a policy refusal carries a rule identifier and
    /// nothing to arithmetic against. Collapsing the two would throw away
    /// the only numbers that make the refusal actionable.
    | BudgetDenied of BudgetDenial
    /// The peer declared a profile version this deployment does
    /// not read. Carries what arrived and the versions that are accepted,
    /// so the caller can re-aim without a second round trip.
    | EnvelopeVersionMismatch of received: int * accepted: int list
    /// The caller named a document shape / operation this
    /// participant does not implement. `known` is the set it does, for the
    /// same reason `UnknownProvider` carries one.
    | UnknownDocumentKind of kind: string * known: string list
    /// Work completed but did not clear the gates its submitter
    /// declared, and this deployment's policy is to refuse rather than hand
    /// the artifact on. Carries the verdicts, so the caller need not
    /// re-query to learn which gate failed and by how much.
    ///
    /// Note what this case does **not** mean: forge still *registers* a
    /// gate-failed fit (a failed gate is a typed verdict, not an error —
    /// the standing acceptance), because a failure is evidence and
    /// deleting it would make the evidence base a survivorship sample. This
    /// refusal governs what a submitter is handed downstream of that, and
    /// only where a deployment opted in (`ModelExecutionPolicy`).
    | GateFailed of verdicts: ModelExecutionGateVerdict list
    /// A named policy refused the request. The rule's
    /// identifier is stable and is the thing to branch on; any wording that
    /// accompanies it is diagnostic.
    | PolicyRefused of rule: string
    /// Underlying storage failure (diagnostic, not stable).
    | StorageFailure of reason: string
    /// An unmapped server-side exception, surfaced as data — the
    /// contract-proven "no bare exception on the wire" backstop.
    | Unexpected of message: string
    /// A gate's unit is not the unit the provider reports the
    /// diagnostic it reads in, so the gate was not evaluated: a comparison is
    /// never made across units, and neither value is converted. `unit` is the
    /// gate's and `reported` the diagnostic's; either is `None` where that side
    /// states no unit — a gate stating none against a diagnostic that has one
    /// is refused too, because a threshold read in a unit nobody stated can
    /// silently pass.
    ///
    /// Declared after the cases that predate it so they keep their positions
    /// on the positional wire.
    | GateUnitMismatch of name: string * unit: string option * reported: string option
    /// The provider declined the work and said why. An answer, not a
    /// failure: it is terminal, and a scoring provider that did not answer
    /// is `ScoreRefused` with `ProviderFailed` instead. Declared last for the
    /// same positional reason as the case before it.
    | ProviderRefused of ModelExecutionProviderRefusal

/// The reader of unit text: the specification's grammar and vocabulary, and
/// the one canonical text of the unit a text names.
///
/// A text arrives from outside the platform, so the reader holds its open
/// groups in a list and never recurses into them: nesting costs memory in
/// proportion to the text, and no text can exhaust the stack.
module private ModelExecutionUnitReader =

    /// The largest magnitude an exponent may be written with.
    [<Literal>]
    let private MaxExponent = 2147483647L

    /// Whether an admitted atom takes a prefix, or `None` where the token is
    /// not one.
    let private namedAtom (token: string) : bool option =
        match token with
        | "m"
        | "g"
        | "s"
        | "A"
        | "K"
        | "mol"
        | "cd"
        | "rad"
        | "sr"
        | "Hz"
        | "N"
        | "Pa"
        | "J"
        | "W"
        | "C"
        | "V"
        | "F"
        | "Ohm"
        | "S"
        | "Wb"
        | "T"
        | "H"
        | "lm"
        | "lx"
        | "Bq"
        | "Gy"
        | "Sv"
        | "kat"
        | "L"
        | "t"
        | "bar" -> Some true
        | "min"
        | "h"
        | "d"
        | "wk"
        | "a"
        | "%"
        | "[ppm]"
        | "[ppb]"
        | "[in_i]"
        | "[ft_i]"
        | "[yd_i]"
        | "[mi_i]"
        | "[lb_av]"
        | "[oz_av]" -> Some false
        | _ -> None

    /// `da` ahead of `d`, so the longer prefix is tried first.
    let private prefixes = [
        "da"
        "Y"
        "Z"
        "E"
        "P"
        "T"
        "G"
        "M"
        "k"
        "h"
        "d"
        "c"
        "m"
        "u"
        "n"
        "p"
        "f"
        "a"
        "z"
        "y"
    ]

    /// An ISO 4217 alphabetic code in brackets. The shape is checked, not
    /// membership of the current list, and the arbitrary units that share the
    /// shape are not currencies.
    let private isCurrency (token: string) =
        let isCapital (c: char) = c >= 'A' && c <= 'Z'

        token.Length = 5
        && token[0] = '['
        && isCapital token[1]
        && isCapital token[2]
        && isCapital token[3]
        && token[4] = ']'
        && (match token with
            | "[CFU]"
            | "[PFU]"
            | "[FFU]"
            | "[BAU]"
            | "[PNU]"
            | "[FEU]"
            | "[ELU]" -> false
            | _ -> true)

    let private atom (token: string) : bool option =
        if isCurrency token then Some true else namedAtom token

    let private alias (token: string) = if token = "l" then "L" else token

    /// A token as `(atom, prefix)`: a whole atom first, and prefix and atom
    /// only when it is not one. The first prefix that leaves an atom decides,
    /// so a prefix on an atom that takes none is not admitted.
    let private factorOf (token: string) : (string * string) option =
        let whole = alias token

        if (atom whole).IsSome then
            Some(whole, "")
        else
            prefixes
            |> List.tryPick (fun prefix ->
                if token.Length > prefix.Length && token.Substring(0, prefix.Length) = prefix then
                    let rest = alias (token.Substring prefix.Length)
                    atom rest |> Option.map (fun takesPrefix -> takesPrefix, (rest, prefix))
                else
                    None)
            |> Option.bind (fun (takesPrefix, factor) -> if takesPrefix then Some factor else None)

    let private isDigit (c: char) = c >= '0' && c <= '9'

    let private isLetter (c: char) =
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')

    /// Where the run of characters `keep` admits, from `pos`, ends.
    let rec private runEnd (keep: char -> bool) (text: string) (pos: int) : int =
        if pos < text.Length && keep text[pos] then
            runEnd keep text (pos + 1)
        else
            pos

    /// Where the token at `pos` ends, or `None` where a bracket is not closed.
    let rec private tokenEnd (text: string) (pos: int) : int option =
        if pos >= text.Length then
            Some pos
        elif text[pos] = '[' then
            match text.IndexOf("]", pos) with
            | -1 -> None
            | close -> tokenEnd text (close + 1)
        elif isLetter text[pos] || text[pos] = '%' then
            tokenEnd text (pos + 1)
        else
            Some pos

    /// The exponent written at `pos` and where it ends; 1 where none is.
    let private exponentAt (text: string) (pos: int) : Result<int64 * int, string> =
        let negative = pos < text.Length && text[pos] = '-'
        let signed = negative || (pos < text.Length && text[pos] = '+')
        let first = if signed then pos + 1 else pos
        let last = runEnd isDigit text first

        if last = first then
            if signed then
                Error $"a sign with no exponent at {pos}"
            else
                Ok(1L, pos)
        else
            let mutable magnitude = 0L

            for i in first .. last - 1 do
                // Held just past the limit, so no run of digits overflows it.
                magnitude <- min (magnitude * 10L + int64 (int text[i] - int '0')) (MaxExponent + 1L)

            if magnitude > MaxExponent then
                Error $"exponent out of range at {pos}"
            else
                Ok((if negative then -magnitude else magnitude), last)

    /// The component at `pos` that is not a group, and where it ends: a
    /// factor and its exponent, or `None` for the factor `1`.
    let private componentAt (text: string) (pos: int) : Result<((string * string) * int64) option * int, string> =
        if pos < text.Length && isDigit text[pos] then
            // `10*3` and `1000` are consumed whole so they are refused whole.
            let last = runEnd (fun c -> isDigit c || c = '*' || c = '^') text pos

            if text.Substring(pos, last - pos) = "1" then
                Ok(None, last)
            else
                Error $"a numeric factor at {pos}"
        else
            match tokenEnd text pos with
            | None -> Error $"unclosed '[' at {pos}"
            | Some last when last = pos -> Error $"expected a unit at {pos}"
            | Some last ->
                let token = text.Substring(pos, last - pos)

                match factorOf token with
                | None -> Error $"'{token}' is not an admitted unit"
                | Some factor -> exponentAt text last |> Result.map (fun (e, next) -> Some(factor, e), next)

    /// The unit's factors, `(atom, prefix) -> exponent`, merged. `.` and `/`
    /// are left-associative with equal precedence, so a sign applies to the
    /// one component that follows it.
    let private read (text: string) : Result<Map<string * string, int64>, string> =
        let mutable factors = Map.empty
        let mutable error = None
        let mutable finished = false
        let mutable pos = 0
        // The sign of each open group, innermost first, above the text's own.
        let mutable groups = [ 1L ]
        let mutable sign = 1L
        let mutable expecting = true
        // At the start of a unit, where a leading `/` may stand.
        let mutable opening = true

        while error.IsNone && not finished do
            let group = List.head groups
            let nested = not (List.isEmpty (List.tail groups))
            let next = if pos < text.Length then Some text[pos] else None

            match next with
            | Some '/' when opening || not expecting ->
                sign <- -group
                expecting <- true
                opening <- false
                pos <- pos + 1
            | Some '(' when expecting ->
                groups <- sign :: groups
                opening <- true
                pos <- pos + 1
            | _ when expecting ->
                match componentAt text pos with
                | Error why -> error <- Some why
                | Ok(read, after) ->
                    match read with
                    | Some(factor, e) ->
                        let already = factors |> Map.tryFind factor |> Option.defaultValue 0L
                        factors <- factors |> Map.add factor (already + sign * e)
                    | None -> ()

                    expecting <- false
                    opening <- false
                    pos <- after
            | Some '.' ->
                sign <- group
                expecting <- true
                pos <- pos + 1
            | Some ')' when nested ->
                groups <- List.tail groups
                pos <- pos + 1
            | Some c -> error <- Some $"unexpected '{c}' at {pos}"
            | None when nested -> error <- Some $"unclosed '(' at {pos}"
            | None -> finished <- true

        match error with
        | Some why -> Error why
        | None -> Ok factors

    /// The one text of a unit's factors. The map's own order is the
    /// specification's: by atom, then by prefix, ordinally.
    let private render (factors: Map<string * string, int64>) : string =
        let token ((atom, prefix), e: int64) =
            let magnitude = abs e
            prefix + atom + (if magnitude = 1L then "" else string magnitude)

        let present = factors |> Map.toList |> List.filter (fun (_, e) -> e <> 0L)
        let up = present |> List.filter (fun (_, e) -> e > 0L) |> List.map token
        let down = present |> List.filter (fun (_, e) -> e < 0L) |> List.map token

        if List.isEmpty present then
            "1"
        else
            String.concat "." up + (down |> List.map (fun t -> "/" + t) |> String.concat "")

    /// The canonical text of the unit `text` names, or why it names none.
    let canonicalOf (text: string) : Result<string, string> =
        if String.IsNullOrEmpty text then
            Error "it is empty"
        else
            read text |> Result.map render

/// The rules every path that carries a unit applies: what unit text is, and
/// when a gate may be evaluated.
module ModelExecutionUnits =
    /// Why a text is not unit text, or `None` when it is. Unit text is the
    /// canonical text of an admitted unit, so a text that names a unit in
    /// another spelling is refused too, naming the text it should have been:
    /// units are compared by text, and one unit with two texts would compare
    /// unequal to itself.
    let violation (text: string) : string option =
        match ModelExecutionUnitReader.canonicalOf text with
        | Error why -> Some $"'{text}' is not a unit: {why}"
        | Ok canonical when canonical = text -> None
        | Ok canonical -> Some $"'{text}' is not canonical unit text; the unit is written '{canonical}'"

    /// Why a gate's unit is refused, led by the specification's reject class
    /// and naming the gate and the text; `None` where the gate states no unit
    /// or states unit text.
    let gateRefusal (gate: string) (unit: string option) : string option =
        unit
        |> Option.bind violation
        |> Option.map (fun why -> $"submission-gate-unit-invalid: the unit of gate '{gate}': {why}")

    /// Why the units an outcome states for its diagnostics are refused, led by
    /// the specification's reject class and naming the diagnostic and the
    /// text; `None` where every one is unit text for a diagnostic the outcome
    /// reports.
    let diagnosticRefusal (diagnostics: Map<string, float>) (units: Map<string, string>) : string option =
        let invalid =
            units
            |> Map.tryPick (fun name unit ->
                violation unit
                |> Option.map (fun why -> $"outcome-diagnostic-unit-invalid: the unit of diagnostic '{name}': {why}"))

        match invalid with
        | Some _ -> invalid
        | None ->
            units
            |> Map.tryPick (fun name unit ->
                if diagnostics.ContainsKey name then
                    None
                else
                    Some
                        $"outcome-diagnostic-unit-orphan: the unit '{unit}' is stated for '{name}', which is not a member of the diagnostics")

    /// A gate may be evaluated only where its unit and the unit reported for
    /// its diagnostic are the same text, or both absent. Text equality is the
    /// whole comparison: two texts name one unit exactly when they are
    /// byte-identical, and nothing is converted.
    let comparable (gateUnit: string option) (reported: string option) : bool = gateUnit = reported

    /// A unit for a human-readable message: the text, or `no unit`.
    let describe (unit: string option) : string =
        match unit with
        | Some text -> $"'{text}'"
        | None -> "no unit"

module ModelExecutionRefusal =
    /// Bound rather than inlined: F# interpolation holes cannot contain a
    /// double-quoted literal.
    let private separator = ", "

    /// Human-readable one-line description (logs + client display; the
    /// case, not this string, is the contract).
    let describe =
        function
        | ModelExecutionRefusal.SubstrateDisabled s -> $"substrate not composed in this deployment: {s}"
        | ModelExecutionRefusal.ScopeUnavailable ->
            "model execution requires a persistent scope (sign in or join a team)"
        | ModelExecutionRefusal.Forbidden r -> $"forbidden: {r}"
        | ModelExecutionRefusal.UnknownProvider k -> $"no model-fit provider registered for kind '{k}'"
        | ModelExecutionRefusal.InvalidSubmission r -> $"invalid submission: {r}"
        | ModelExecutionRefusal.NotFound w -> $"not found: {w}"
        | ModelExecutionRefusal.InvalidQuery r -> $"invalid query: {r}"
        | ModelExecutionRefusal.ScoreRefused _ -> "scoring refused (see typed reason)"
        | ModelExecutionRefusal.BudgetDenied d -> ComputeBudgetPolicy.describe d
        | ModelExecutionRefusal.EnvelopeVersionMismatch(received, accepted) ->
            let acceptedText = accepted |> List.map string |> String.concat separator

            $"envelope version {received} is not read here (accepted: {acceptedText})"
        | ModelExecutionRefusal.UnknownDocumentKind(kind, known) ->
            let knownText = known |> String.concat separator

            $"document kind '{kind}' is not implemented here (known: {knownText})"
        | ModelExecutionRefusal.GateFailed verdicts ->
            let failedText =
                verdicts
                |> List.filter (fun v -> not v.Passed)
                |> List.map _.Name
                |> String.concat separator

            $"gates did not pass: {failedText}"
        | ModelExecutionRefusal.PolicyRefused rule -> $"refused by policy rule '{rule}'"
        | ModelExecutionRefusal.StorageFailure r -> $"storage failure: {r}"
        | ModelExecutionRefusal.Unexpected m -> $"unexpected server failure: {m}"
        | ModelExecutionRefusal.GateUnitMismatch(name, unit, reported) ->
            $"gate '{name}' is stated in {ModelExecutionUnits.describe unit} but its diagnostic is reported in {ModelExecutionUnits.describe reported}"
        | ModelExecutionRefusal.ProviderRefused refusal -> $"the provider refused ({refusal.Reason}): {refusal.Detail}"

/// One enqueued item's job reference — the poll handle for its fit run.
///
/// **`JobId` is an opaque string, and deliberately not the `Guid` the
/// in-process scheduler happens to mint.** A handle is an identity this
/// face relays, not one it owns: every `Guid` renders as a valid handle,
/// but a conformant executor whose handles are not `Guid`s cannot be
/// represented at all if the field is typed as one — so the direction that
/// lost was inbound, which is the one that matters for a wire surface.
/// Callers treat it as bytes: compare it, echo it, poll with it, never
/// parse it.
type ModelExecutionJobRef = { Index: int; JobId: string }

/// The receipt of an accepted submission: which items were enqueued
/// (with job refs) and which failed to enqueue, as data. Long fits
/// follow submit → receipt → poll (`QueryOutcomes` / `GetOutcome`) — no
/// long-held connections.
type ModelExecutionReceipt = {
    BatchId: string
    ItemCount: int
    Jobs: ModelExecutionJobRef list
    /// `(index, refusal)` per item whose enqueue failed — partial
    /// acceptance is data, never an exception, and the reason is the same
    /// typed vocabulary every other denial on this face uses. It was a
    /// diagnostic string once, which meant the one refusal a
    /// caller most needs to act on programmatically (which items of my wave
    /// did not start?) was the one it had to string-match.
    EnqueueFailures: (int * ModelExecutionRefusal) list
}

/// A reference to the stored artifact a fit produced (the
/// `ArtifactRef` projection). Optional on an outcome — see
/// `ModelExecutionOutcome.Artifact`.
type ModelExecutionArtifactRef = {
    ArtifactId: string
    ContentHash: string
    /// A registered format identifier where the executor declares one.
    /// `None` is conformant: a format is a label on a reference, and a
    /// party relaying a reference it does not itself open has nothing to
    /// declare.
    Format: string option
}

/// When a fit run passed through its lifecycle. Every member may be
/// absent on an outcome that never ran; `SubmittedAt` is the one point
/// that always exists, because an outcome exists only because something
/// was submitted.
type ModelExecutionTiming = {
    SubmittedAt: DateTimeOffset
    StartedAt: DateTimeOffset option
    CompletedAt: DateTimeOffset option
    DurationMs: int64 option
}

/// What a fit run cost, in the executor's own accounting unit. The unit
/// is uninterpreted here — forge stores and relays it, and assigns it no
/// meaning (GP 1).
type ModelExecutionCost = { Unit: string; Amount: float }

/// One registered fit outcome (the registry artifact's wire projection).
/// `CompositeKeyHash` is the addressable id for `GetOutcome`.
type ModelExecutionOutcome = {
    CompositeKeyHash: string
    SpecHash: string
    /// `{scopeId}/{datasetId}@v{version}` key of the vintage the fit read.
    DatasetVersion: string
    Seed: int64
    ProviderId: string
    ProviderVersion: string
    /// The fitted artifact, or `None` when the run produced no retained
    /// artifact — a refused or failed run, recorded because a failure is
    /// still evidence. Before, these were two non-optional
    /// strings, so "nothing was retained" and "something was retained under
    /// empty identifiers" were the same value, and no consumer could tell
    /// an absent artifact from a malformed one.
    Artifact: ModelExecutionArtifactRef option
    Diagnostics: Map<string, float>
    /// The unit each diagnostic is stated in, as unit text,
    /// keyed by the diagnostic's name. A diagnostic with no entry states no
    /// unit, so an outcome whose provider states none carries the empty map.
    /// Beside `Diagnostics` rather than inside it: the values keep their type,
    /// and stating a unit interprets nothing.
    DiagnosticUnits: Map<string, string>
    GateVerdicts: ModelExecutionGateVerdict list
    /// Lifecycle status as its stable case-name string
    /// (`ModelArtifactStatus.name`).
    Status: string
    Timing: ModelExecutionTiming
    /// `None` where the executor does not account for cost.
    Cost: ModelExecutionCost option
    Annotations: Map<string, string>
    RegisteredAt: DateTimeOffset
    /// The provider's refusal, carried when, and only when, the fit was
    /// refused: the provider declined it and said why, which is an answer
    /// and is terminal, where a failed fit is the absence of one. `None` on
    /// every other outcome. Declared last so the members before it keep
    /// their positions on the positional wire.
    Refusal: ModelExecutionProviderRefusal option
}

/// Multi-key outcome filter (conjunctive; empty list / `None` = any) —
/// the `ModelRegistryQuery` on the wire. Statuses are stable
/// case-name strings.
type ModelExecutionOutcomeQuery = {
    SpecHashes: string list
    DatasetVersions: string list
    Statuses: string list
    BatchId: string option
}

/// One page of a cursor-paginated outcome read (deterministic ordering —
/// composite-key hash, ordinal ascending).
type ModelExecutionOutcomePage = {
    Outcomes: ModelExecutionOutcome list
    NextCursor: string option
}

/// A scoring request: a registered artifact (by composite-key hash)
/// against an input vintage, predictions landing under `OutputDatasetId`
/// in the caller's scope.
type ModelExecutionScoreRequest = {
    ArtifactKeyHash: string
    InputDatasetId: string
    InputVersion: int
    OutputDatasetId: string
}

/// A dataset version's resolution info — enough for a submitter to pin a
/// vintage and for a worker to fetch the content blob (format-honest
/// handoff, the `DatasetContentRef` projection).
type ModelExecutionDatasetVersion = {
    DatasetId: string
    Version: int
    RowCount: int64
    Format: string
    ContentHash: string
    CreatedAt: DateTimeOffset
}

/// Opt-in executor policy for the submitter face.
///
/// Resolved from DI per request like every other substrate this face uses,
/// so a deployment that registers nothing gets the permissive value and is
/// byte-for-byte unchanged (GP 11 + GP 13). It is a record rather than a
/// callback for the usual reason (GP 12 rule 3): the same value can be
/// logged, shown on an admin surface, and compared between deployments.
type ModelExecutionPolicy = {
    /// When `true`, a score request naming an artifact whose recorded gate
    /// verdicts contain a failure is refused with `GateFailed` rather than
    /// scored.
    ///
    /// Default `false` — and the default is not timidity. Forge's standing
    /// position is that a gate is a *verdict*, not a judgement of model
    /// quality, so refusing to act on a failed one is a governance choice a
    /// deployment makes, not a correctness property forge asserts. A
    /// deployment that promotes a gate-failed artifact to `Approved` has
    /// said something, and forge does not overrule it uninvited.
    RefuseGateFailedArtifacts: bool
}

module ModelExecutionPolicy =
    /// The value an unconfigured deployment gets: nothing is refused that
    /// was not refused before this policy existed.
    let permissive: ModelExecutionPolicy = { RefuseGateFailedArtifacts = false }

    /// Gate-governed: a score request against an artifact that failed its
    /// declared gates is refused.
    let refuseGateFailures: ModelExecutionPolicy = { RefuseGateFailedArtifacts = true }

/// The authenticated remoting surface for out-of-process submitters
/// Every method is team-scoped through the caller's
/// resolved `AccessContext` (GP 4) and audited with the submitter
/// identity (GP 6); mutating methods carry the Owner/Admin write gate in
/// team modes. Dispatcher-anonymous like `JobApi` — the handler enforces
/// scope + role server-side, and single-user modes own their scope.
type ModelExecutionApi = {
    /// Submit one fit (the degenerate batch — same semantics as a
    /// batch of one).
    [<AllowAnonymous>]
    SubmitFit: ModelExecutionFitSubmission -> Async<Result<ModelExecutionReceipt, ModelExecutionRefusal>>

    /// Submit an ordered batch of fits under one correlation id.
    [<AllowAnonymous>]
    SubmitFitBatch: ModelExecutionBatchSubmission -> Async<Result<ModelExecutionReceipt, ModelExecutionRefusal>>

    /// Fetch one registered outcome by composite-key hash.
    [<AllowAnonymous>]
    GetOutcome: string -> Async<Result<ModelExecutionOutcome, ModelExecutionRefusal>>

    /// Cursor-paginated multi-key outcome read (poll a whole wave in one
    /// call). Arguments: query, cursor (from a previous page), limit.
    [<AllowAnonymous>]
    QueryOutcomes:
        ModelExecutionOutcomeQuery * string option * int
            -> Async<Result<ModelExecutionOutcomePage, ModelExecutionRefusal>>

    /// Resolve a dataset's latest version in the caller's scope (pin a
    /// vintage before submitting).
    [<AllowAnonymous>]
    ResolveLatestDatasetVersion: string -> Async<Result<ModelExecutionDatasetVersion, ModelExecutionRefusal>>

    /// Resolve one specific dataset version in the caller's scope.
    [<AllowAnonymous>]
    ResolveDatasetVersion: string * int -> Async<Result<ModelExecutionDatasetVersion, ModelExecutionRefusal>>

    /// Score a registered artifact against an input vintage; predictions
    /// land as a new dataset version in the caller's scope. Synchronous
    /// small-frame path (the job-shaped path is the scorer's own batch
    /// handler).
    [<AllowAnonymous>]
    RequestScore: ModelExecutionScoreRequest -> Async<Result<ModelExecutionDatasetVersion, ModelExecutionRefusal>>
}