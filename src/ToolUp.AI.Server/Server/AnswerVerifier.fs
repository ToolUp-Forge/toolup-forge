// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AI.AnswerVerifier

open System
open System.Globalization
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading.Tasks
open ToolUp.Platform
open ToolUp.AI.AIAuditEvents
open ToolUp.Platform.Metrics
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.AI
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose

// ─── Numeric-fidelity answer gate ────────────────────────
//
// A post-response stage that makes "no unverified numbers" mechanical. It
// extracts every numeric token from an assistant answer, canonicalises it
// under the metric registry's display rules (rounding / format / percent /
// unit-scaling aware — values are compared, never surface strings), and
// checks each against the facts in the turn's retrieved set (the
// `ChunkOrigin.Fact` sources). This is the regex-grade check with the
// audit-grade consequence: mismatches flag inline via an SSE verification
// event, ride the persisted `ConversationMessage`, emit one audit record
// per unmatched token (GP 6), and feed verified/unmatched metric counters
// the eval harness consumes.
//
// The seam (`IAnswerVerifier`) is what the future LLM-judge qualitative
// tier implements — same shape, a smarter body. This default is the
// deterministic numeric tier.
//
// **Opt-in; `Off` is byte-identical (GP 11 / GP 13).** The gate runs only
// when a deployment composes `AICompose.withNumericFidelityGate` in a
// non-`Off` mode; absent, `runVerificationStage` short-circuits to the
// answer verbatim with no verdict, no SSE event, no audit, no metric.

// ─── Gate mode ───────────────────────────────────────────────────────

/// Escalation level of the answer gate. Server-only config
/// carried through DI from `withNumericFidelityGate`.
///
///  * `AnswerGateOff` — the default. No verification; the answer path is
///    byte-for-byte the path with no gate composed (GP 13).
///  * `AnswerGateAnnotate` — verify + surface the verdict (SSE event +
///    `ConversationMessage.Verification` + audit + metrics) and append a
///    non-destructive footnote listing any unverified figures. The answer
///    body is otherwise untouched.
///  * `AnswerGateStrict` — as `Annotate`, and additionally *withhold* each
///    sentence carrying an unverified number behind an explicit inline flag
///    (never a silent rewrite — the flag names why the figure was removed).
type AnswerGateMode =
    | AnswerGateOff
    | AnswerGateAnnotate
    | AnswerGateStrict

module AnswerGateMode =
    let toString (mode: AnswerGateMode) : string =
        match mode with
        | AnswerGateOff -> "Off"
        | AnswerGateAnnotate -> "Annotate"
        | AnswerGateStrict -> "Strict"

    /// The mode a configured string names: `off`, `annotate` or `strict`, in
    /// any letter case and with surrounding space ignored. Anything else is an
    /// error naming the value and the three tokens, `null` and a blank string
    /// included: what an absent setting means is the caller's decision, and
    /// reading it as `off` here would leave a deployment ungated unannounced.
    let tryParse (raw: string) : Result<AnswerGateMode, string> =
        match (raw |> Option.ofObj |> Option.defaultValue "").Trim().ToLowerInvariant() with
        | "off" -> Ok AnswerGateOff
        | "annotate" -> Ok AnswerGateAnnotate
        | "strict" -> Ok AnswerGateStrict
        | _ -> Error $"answer gate mode '%s{raw}' is not one of 'off', 'annotate' or 'strict'"

    /// The mode a configured string names, with every string that names none
    /// (a misspelt `strict`, `null` and `""` included) read as `AnswerGateOff`,
    /// so a mistake in the setting turns the gate off and nothing says so.
    [<Obsolete("Use AnswerGateMode.tryParse instead. Removed in a future major.")>]
    let parse (raw: string) : AnswerGateMode =
        match (raw |> Option.ofObj |> Option.defaultValue "").Trim().ToLowerInvariant() with
        | "annotate" -> AnswerGateAnnotate
        | "strict" -> AnswerGateStrict
        | _ -> AnswerGateOff

/// Gate mode string recorded when a `StrictFactOnly` verifier runs under
/// `AnswerGateStrict`: even validly cited `Document` or `Note` prose numerals
/// are withheld unless backed by a `Fact` or another non-document class.
[<Literal>]
let StrictFactOnlyMode = "StrictFactOnly"

// ─── Metric registrations ──────────────────────────────

/// Counter of numeric tokens a declared class admitted (a grounded value, a
/// derived total, a comparison, a date, …).
[<Literal>]
let VerifiedTotal = "toolup.ai.answer.verified"

/// Counter of numeric tokens no declared class admitted
/// while facts WERE in scope — the anti-hallucination signal the eval
/// harness charts.
[<Literal>]
let UnmatchedTotal = "toolup.ai.answer.unmatched"

/// SDK-owned answer-gate registrations. Wired by
/// `AICompose.withNumericFidelityGate` into `ServerApp.MetricRegistrations`
/// so `PrometheusMetricsSink` / `OtelMetricsSink` pre-allocate the series
/// at compose time and emissions flow rather than silently drop. Same
/// pattern as `AILatencyMetrics.registrations`.
let registrations: MetricRegistration list = [
    {
        Module = None
        Definition = {
            Name = VerifiedTotal
            Kind = Counter
            Description = "Numeric answer tokens a declared class admitted (tags: provider + model + mode)"
            Unit = "1"
            Tags = [ "provider"; "model"; "mode" ]
        }
    }
    {
        Module = None
        Definition = {
            Name = UnmatchedTotal
            Kind = Counter
            Description =
                "Numeric answer tokens with no matching retrieved fact while facts were in scope "
                + "(tags: provider + model + mode)"
            Unit = "1"
            Tags = [ "provider"; "model"; "mode" ]
        }
    }
]

// ─── Audit ─────────────────────────────────────────────

/// Reserved `IEventStore` source-module for the numeric-fidelity audit
/// trail. Filter `IEventStore.ReadBySource scope AnswerVerifier.AuditSourceModule`
/// for unverified-number events in isolation (GP 6).
[<Literal>]
let AuditSourceModule = "_platform.ai.answer_verification"

[<Literal>]
let AuditEventType = "UnverifiedNumber"

/// Payload of an `UnverifiedNumber` audit event (JSON into
/// `ModuleEvent.Payload`). PII-free — the numeric token + its canonical
/// value + the turn identifiers only.
type UnverifiedNumberAudit = {
    TaskId: Guid
    ConversationId: Guid
    /// The numeric token exactly as it appeared in the answer.
    Token: string
    /// The canonical decimal value it normalised to (invariant string).
    Canonical: string
    Mode: string
    /// How many facts were in scope this turn (0 ⇒ nothing to check against,
    /// but such tokens are `NoFactsInScope`, never audited as unmatched).
    FactsInScope: int
    ProviderName: string
    ProviderModel: string
}

// ─── Canonicalisation ──────────────────────────────────
//
// Registry display format → canonical comparison value. The rules:
//  * Unicode minus / en-dash / figure-dash are folded to ASCII `-`, so
//    `−1.3` and `-1.3` are the same number.
//  * Currency glyphs (`£ $ €`), thousands separators, and surrounding
//    whitespace are stripped, so `£21,800` and `21800` are the same.
//  * A parenthesised value `(1,234)` is a negative (accountancy form).
//  * A trailing `%` folds the value to its fraction (`-134%` → `-1.34`),
//    so a fraction quote and a percent quote of the same quantity agree.
//  * The token's *apparent precision* (decimal places, +2 for a percent)
//    is what the match rounds to — a number quoted to fewer decimals is a
//    faithful rounding, a genuinely different number is not.

module Canonical =

    /// Fold the several Unicode minus / dash code points to ASCII `-`.
    let private normaliseSign (s: string) =
        s.Replace('−', '-').Replace('–', '-').Replace('—', '-').Replace('‒', '-')

    /// Decimal-place precision a metric's display format declares, in
    /// *fraction* space — so a percent format with one fraction digit (one
    /// decimal on the ×100 value) is three fraction decimals. `None` for the
    /// verbatim format, which names no precision. The verifier itself reads a
    /// fact's precision off its rendering, so this is the declared precision
    /// a caller can read without rendering.
    let formatPrecision (fmt: Fuaran.Facts.DisplayFormat) : int option =
        match fmt.Style with
        | Fuaran.Facts.DisplayStyle.Verbatim -> None
        | Fuaran.Facts.DisplayStyle.Percent -> fmt.FractionDigits |> Option.map ((+) 2) // percent renders the ×100 value
        | Fuaran.Facts.DisplayStyle.Number
        | Fuaran.Facts.DisplayStyle.Currency -> fmt.FractionDigits

    /// Parse a raw numeric token to `(fractionValue, apparentPrecision)`.
    /// `apparentPrecision` is the decimal places in *fraction* space
    /// (percent adds 2). `None` when the token carries no numeric core.
    /// Never throws.
    let parse (raw: string) : (decimal * int) option =
        if String.IsNullOrWhiteSpace raw then
            None
        else
            let trimmed = (normaliseSign raw).Trim()

            let paren = trimmed.StartsWith "(" && trimmed.EndsWith ")"

            let body =
                if paren then
                    trimmed.Substring(1, trimmed.Length - 2)
                else
                    trimmed

            let isPercent = body.Contains "%"

            // Keep only digits, a single leading sign, and the decimal point;
            // this discards currency glyphs, thousands separators, and the
            // percent sign in one pass.
            let core =
                body.ToCharArray()
                |> Array.filter (fun c -> Char.IsDigit c || c = '-' || c = '.')
                |> System.String

            match Decimal.TryParse(core, NumberStyles.Number, CultureInfo.InvariantCulture) with
            | true, v ->
                let signed = if paren then -(abs v) else v
                let value = if isPercent then signed / 100m else signed

                // Precision from the raw numeral, not the divided decimal —
                // so `-134%` reports 2 fraction places (0 percent decimals + 2)
                // rather than whatever `134/100m` happens to store.
                let numeralDecimals =
                    match core.IndexOf '.' with
                    | -1 -> 0
                    | i -> core.Length - i - 1

                let precision = numeralDecimals + (if isPercent then 2 else 0)
                Some(value, precision)
            | _ -> None

    /// Round `value` to `places` (clamped to a sane decimal range), rounding
    /// halves away from zero to match display rendering.
    let round (places: int) (value: decimal) : decimal =
        Math.Round(value, min 28 (max 0 places), MidpointRounding.AwayFromZero)

    /// Whether an answer token matches a fact value. The comparison rounds
    /// BOTH to the token's apparent precision — the coarser precision the
    /// answer author chose — so `-1.3`, `-1.34`, and `-134%` all verify
    /// against a stored `-1.34`, while a genuinely different number does not.
    let valuesMatch (tokenPrecision: int) (tokenValue: decimal) (factValue: decimal) : bool =
        round tokenPrecision tokenValue = round tokenPrecision factValue

// ─── Token extraction ──────────────────────────────────

/// A numeric token located in an answer, with its position (for Strict-mode
/// sentence withholding).
type NumericToken = {
    Text: string
    Index: int
    Length: int
}

// Signed (incl. Unicode minus), optionally currency-prefixed, grouped,
// optionally-decimal, optionally-percent number. Non-overlapping,
// left-to-right — `£21,800` matches whole rather than as `21` + `800`.
let private numberRegex =
    Regex(@"[-−–]?[$£€]?\d[\d,]*(?:\.\d+)?%?", RegexOptions.Compiled)

/// Extract every numeric token from `answer`, in reading order. Trailing
/// grouping punctuation captured from surrounding prose is trimmed off the
/// reported token; a lone 1–2 ASCII-digit integer wrapped in `[n]` (a citation
/// marker) is skipped so citation digits are not mistaken for quantities.
let extractTokens (answer: string) : NumericToken list =
    if String.IsNullOrEmpty answer then
        []
    else
        [
            for m in numberRegex.Matches answer do
                // Trim a trailing separator the greedy class swallowed from
                // prose (`£21,800,` → `£21,800`).
                let trimmed = m.Value.TrimEnd(',', '.')
                let length = trimmed.Length

                if length > 0 then
                    let before = if m.Index > 0 then Some answer.[m.Index - 1] else None

                    let after =
                        if m.Index + length < answer.Length then
                            Some answer.[m.Index + length]
                        else
                            None

                    let isCitationMarker =
                        before = Some '['
                        && after = Some ']'
                        && trimmed.Length <= 2
                        && trimmed |> Seq.forall (fun c -> c >= '0' && c <= '9')

                    if not isCitationMarker then
                        {
                            Text = trimmed
                            Index = m.Index
                            Length = length
                        }
        ]

// A figure in accounting form: a bracket that holds an unsigned number and
// nothing else but its currency, written as a symbol (`£`, `CA$`) or as a code
// and a space (`CHF 1,299`). A bracket joined to a word or a number is not one.
let private accountingRegex =
    Regex(
        @"(?<![\p{L}\p{N}])\((?:[A-Z]{0,2}\p{Sc}|[A-Z]{3}[ \u00A0])?\d[\d,]*(?:\.\d+)?%?\)",
        RegexOptions.Compiled ||| RegexOptions.CultureInvariant
    )

/// Every bracket in `answer` that is written as an accounting negative. Its
/// place alone does not say it is one: "a new high (12%)" sets a positive
/// figure in brackets.
let private accountingForms (answer: string) : NumericToken list =
    if String.IsNullOrEmpty answer then
        []
    else
        [
            for m in accountingRegex.Matches answer do
                {
                    Text = m.Value
                    Index = m.Index
                    Length = m.Length
                }
        ]

// ─── Facts in scope ──────────────────────────────────────────────────

/// A retrieved fact a turn can verify against — projected
/// from the `ChunkOrigin.Fact` retrieved sources so the verifier takes no
/// dependency on the retrieval wire record beyond the fields it reads.
type ScopedFact = {
    FactId: string
    /// The canonical display rendering (produced under the metric registry's
    /// `DisplayFormat` upstream in fact-first retrieval).
    Rendering: string
    /// Registered metric id, when known: what two Facts are compared by, and
    /// what a derived total's tolerance is read from. Empty when the source
    /// did not carry it (a source persisted before retrieval carried a
    /// metric); such a Fact still verifies its own value.
    Metric: string
    /// Empty for a fact. For a DERIVED value — a total a fact tool computed
    /// by declared arithmetic — the ids of the facts it was computed from,
    /// with `FactId` empty. A derived value verifies a number only when
    /// every input is itself a fact in the same scope, and only within the
    /// metric's declared additive tolerance.
    Inputs: string list
}

/// Project the fact-origin retrieved sources onto `ScopedFact`s, each with the
/// metric retrieval resolved it for. Non-fact sources (documents, notes,
/// narratives) are dropped — the numeric gate verifies against the exact fact
/// tier, not similarity prose.
let scopedFacts (sources: RetrievedSource list) : ScopedFact list =
    sources
    |> List.choose (fun s ->
        match s.Origin, s.FactRendering with
        | Fact, Some rendering ->
            Some {
                FactId = s.FactId |> Option.defaultValue ""
                Rendering = rendering
                Metric = s.FactMetric |> Option.defaultValue ""
                Inputs = []
            }
        | _ -> None)

/// Read a tool result exactly as the model was shown it: every object and
/// array in it, at any depth and in document order (an element before what
/// it holds), handed to `pick`. A result that is not JSON contributes nothing.
let private readToolResult (pick: JsonElement -> 'a list) (content: string) : 'a list =
    let rec walk (element: JsonElement) : 'a list =
        match element.ValueKind with
        | JsonValueKind.Array -> pick element @ (element.EnumerateArray() |> List.ofSeq |> List.collect walk)
        | JsonValueKind.Object ->
            pick element
            @ (element.EnumerateObject() |> List.ofSeq |> List.collect (fun p -> walk p.Value))
        | _ -> []

    try
        use document = JsonDocument.Parse content
        walk document.RootElement
    with :? JsonException -> []

/// An object's string property `name`.
let private stringProperty (element: JsonElement) (name: string) : string option =
    if element.ValueKind <> JsonValueKind.Object then
        None
    else
        match element.TryGetProperty name with
        | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
        | _ -> None

/// The facts a fact tool's result put in front of the model. Two shapes are
/// read, at any depth: a FACT, an object carrying a string `factId` and a
/// string `rendering` (and, optionally, a string `metric`); and a DERIVED
/// value, an object carrying a string `rendering`, a string `metric` and an
/// `inputFactIds` array of strings. A withheld fact is never one of these:
/// the disclosure gate decides whether a tool prints a rendering at all, so
/// a fact the gate refused is in the result as an id and a policy, which
/// neither shape matches. A result that is not JSON contributes nothing.
///
/// The caller decides which results are fact-tool results; this reads
/// whatever it is handed.
let toolResultFacts (content: string) : ScopedFact list =
    let ids (element: JsonElement) (name: string) =
        match element.TryGetProperty name with
        | true, v when v.ValueKind = JsonValueKind.Array ->
            let items = v.EnumerateArray() |> List.ofSeq

            if items |> List.forall (fun i -> i.ValueKind = JsonValueKind.String) then
                Some(items |> List.map _.GetString())
            else
                None
        | _ -> None

    let fact (element: JsonElement) : ScopedFact list =
        if element.ValueKind <> JsonValueKind.Object then
            []
        else
            let text = stringProperty element

            match text "factId", text "rendering", ids element "inputFactIds" with
            | Some factId, Some rendering, None when factId <> "" -> [
                {
                    FactId = factId
                    Rendering = rendering
                    Metric = text "metric" |> Option.defaultValue ""
                    Inputs = []
                }
              ]
            | None, Some rendering, Some(_ :: _ as inputs) ->
                match text "metric" with
                | Some metric -> [
                    {
                        FactId = ""
                        Rendering = rendering
                        Metric = metric
                        Inputs = inputs
                    }
                  ]
                | None -> []
            | _ -> []

    readToolResult fact content

/// The subject each fact a tool result carries is about, as the tool printed
/// it: an object carrying a string `factId` and a string `subject`.
let toolResultSubjects (content: string) : (string * string) list =
    content
    |> readToolResult (fun element ->
        match stringProperty element "factId", stringProperty element "subject" with
        | Some factId, Some subject when factId <> "" && subject <> "" -> [ factId, subject ]
        | _ -> [])

/// The start of the period each fact a tool result carries is about, as the
/// tool printed it: an object carrying a string `factId` and a string
/// `periodFrom` holding an ISO-8601 instant, read as UTC. An instant that
/// does not parse contributes nothing.
let toolResultPeriodStarts (content: string) : (string * DateTime) list =
    content
    |> readToolResult (fun element ->
        match stringProperty element "factId", stringProperty element "periodFrom" with
        | Some factId, Some from when factId <> "" ->
            match
                DateTime.TryParse(
                    from,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal
                )
            with
            | true, start -> [ factId, start ]
            | _ -> []
        | _ -> [])

/// The references a tool result names: each string `reference` property
/// written `<kind>:<id>`, the form a grounded narrative cites a registered
/// citable reference by. Whether the kind is registered, and what the
/// reference resolves to, is `resolveReferences`'s to say.
let toolResultReferences (content: string) : string list =
    content
    |> readToolResult (fun element ->
        match stringProperty element "reference" with
        | Some reference when reference.IndexOf ':' > 0 -> [ reference ]
        | _ -> [])

/// The rows of each table a tool result holds: the length of every non-empty
/// array whose items are all objects.
let toolResultCounts (content: string) : int list =
    content
    |> readToolResult (fun element ->
        if element.ValueKind <> JsonValueKind.Array then
            []
        else
            let items = element.EnumerateArray() |> List.ofSeq

            if
                not (List.isEmpty items)
                && items |> List.forall (fun i -> i.ValueKind = JsonValueKind.Object)
            then
                [ List.length items ]
            else
                [])

/// The counts a tool result states in its own words: each whole number in its
/// text with the noun it counts ("7 point(s) read" reads 7 points). A number
/// marked as a figure (a percentage, a currency amount, a decimal, a grouped
/// or signed number) or one counting no noun is not a count.
let toolResultStatedCounts (content: string) : GroundingGrammar.NumberMention list =
    GroundingGrammar.mentions GroundingGrammar.englishNumberWords content
    |> List.filter (fun m -> m.Whole.IsSome && not (List.isEmpty m.Following))

/// A citable reference a tool returned in the turn, as the kind the
/// deployment registered resolved it: current, with the forms it may be
/// stated as (its canonical rendering first), its value when it has one, and
/// the model run-mode code (`"promoted"`, `"frozen"`, `"extendedPreview"` or
/// `"refitPreview"`) when it resolved from a published model output (`mfact:`).
type ScopedReference = {
    Reference: string
    Renderings: string list
    Value: decimal option
    RunMode: string option
}

/// Resolve `references` through `kinds`, asking each registered kind by `ask`.
let private resolveThrough
    (ask: ICitableReferenceKind -> string -> Async<CitableReferenceResolution * string option>)
    (kinds: ICitableReferenceKind list)
    (references: string list)
    : Async<ScopedReference list> =
    async {
        let byKind = kinds |> List.map (fun k -> k.Kind, k) |> Map.ofList

        let resolve (reference: string) = async {
            let i = reference.IndexOf ':'
            let kind = reference.Substring(0, i)

            match byKind.TryFind kind with
            | Some registered when kind <> ToolUp.Platform.Narrative.NarrativeCitation.KnowledgeKind ->
                try
                    match! ask registered (reference.Substring(i + 1)) with
                    | CitableReferenceCurrent(renderings, value), runMode ->
                        return
                            Some {
                                Reference = reference
                                Renderings = renderings
                                Value = value
                                RunMode = runMode
                            }
                    | _ -> return None
                with _ ->
                    return None
            | _ -> return None
        }

        let! resolved =
            references
            |> List.filter (fun r -> r.IndexOf ':' > 0)
            |> List.distinct
            |> List.map resolve
            |> Async.Sequential

        return resolved |> Array.choose id |> List.ofArray
    }

/// Resolve the references a turn's tools returned through the kinds the
/// deployment registered (`ICitableReferenceKind`, the registry the narrative
/// grounding gate reads), keeping each that resolved current: the terms the
/// narrative gate admits a reference on. A kind nobody registered resolves
/// nothing, a kind that fails to answer resolves nothing, and a `knowledge:`
/// passage names a document and never a figure, so it is never kept.
let resolveReferences
    (kinds: ICitableReferenceKind list)
    (scopeId: string)
    (principal: string)
    (references: string list)
    : Async<ScopedReference list> =
    resolveThrough
        (fun kind id -> async {
            let! resolution = kind.Resolve(scopeId, principal, id)
            return resolution, None
        })
        kinds
        references

/// `resolveReferences` for a turn whose resolved scope is in hand: a kind read
/// only under a resolved scope (`IScopedCitableReferenceKind`, a published
/// model output's `mfact:`) is asked in `scope`, judged at the tool-result
/// surface the turn's tools disclosed its figures on (recording the run mode
/// when the kind also implements `IModelledCitableReferenceKind`); every other
/// kind is asked by `scopeId`, exactly as `resolveReferences` asks it. A
/// withheld or unapproved-run-mode reference resolves nothing, so it admits no
/// figure and puts no rendering in the turn.
let resolveReferencesIn
    (kinds: ICitableReferenceKind list)
    (scopeId: string)
    (scope: ResolvedScope)
    (principal: string)
    (references: string list)
    : Async<ScopedReference list> =
    resolveThrough
        (fun kind id ->
            match kind with
            | :? IModelledCitableReferenceKind as modelled ->
                modelled.ResolveWithRunModeIn(scope, principal, FactToolResult, id)
            | :? IScopedCitableReferenceKind as scoped -> async {
                let! resolution = scoped.ResolveIn(scope, principal, FactToolResult, id)
                return resolution, None
              }
            | plain -> async {
                let! resolution = plain.Resolve(scopeId, principal, id)
                return resolution, None
              })
        kinds
        references

/// Everything the answer gate admits a number against in one chat turn.
type AnswerTurn = {
    /// The Facts in scope: the turn's retrieved Facts and those its fact
    /// tools returned.
    Facts: ScopedFact list
    /// The subject each Fact in scope is about, by fact id, where a tool
    /// printed one.
    Subjects: Map<string, string>
    /// The start of the period each Fact in scope is about, by fact id, where
    /// a tool printed one: what orders two Facts of one subject in time.
    PeriodStarts: Map<string, DateTime>
    /// The registered citable references the turn's tools returned that
    /// resolved current.
    References: ScopedReference list
    /// The user's message for the turn: the wording the instruction echo
    /// reads. Empty when there is none.
    Question: string
    /// The rows of each table in the turn's tool results.
    ResultCounts: int list
    /// The counts the turn's fact tools stated in their results, each with
    /// the noun it counts (`toolResultStatedCounts`).
    StatedCounts: GroundingGrammar.NumberMention list
}

[<RequireQualifiedAccess>]
module AnswerTurn =
    /// A turn of Facts alone: no question, no references, no results to count.
    let ofFacts (facts: ScopedFact list) : AnswerTurn = {
        Facts = facts
        Subjects = Map.empty
        PeriodStarts = Map.empty
        References = []
        Question = ""
        ResultCounts = []
        StatedCounts = []
    }

/// A `ModelInput.Chunk` paired with its `RetrievedSource.Origin` (when known),
/// kept in exact prompt order so 1-based canonical citation markers (`[¹]`..`[⁹]`,
/// `[10]`..`[99]`, or ASCII `[1]`..`[9]`) resolve to the exact chunk the model
/// was shown.
type AdmittedChunk = {
    /// The chunk's stable identity.
    ChunkId: string
    /// The full passage text carried on `ModelInput.Chunk`.
    Text: string
    /// The chunk's origin from `RetrievedSource`, or `None` when absent or
    /// conflicting (fail closed: never admitted for document attribution).
    Origin: ChunkOrigin option
    /// Whether `ModelInput.Chunk.GateResult` was `GatePassed`.
    GatePassed: bool
}

/// Join the turn's `ModelInput.Chunks` with their `RetrievedSource.Origin`
/// metadata by `ChunkId`, preserving exact chunk order so positional citation
/// markers never shift when a chunk is ineligible for document attribution.
let admittedChunks (chunks: Chunk list) (sources: RetrievedSource list) : AdmittedChunk list =
    let originByChunkId =
        sources
        |> List.fold
            (fun (acc: Map<string, ChunkOrigin option>) s ->
                match s.ChunkId with
                | Some id when not (String.IsNullOrEmpty id) ->
                    match acc.TryFind id with
                    | None -> acc.Add(id, Some s.Origin)
                    | Some(Some existing) when existing = s.Origin -> acc
                    | Some _ -> acc.Add(id, None)
                | _ -> acc)
            Map.empty

    chunks
    |> List.map (fun c -> {
        ChunkId = c.ChunkId
        Text = c.Text
        Origin =
            if String.IsNullOrEmpty c.ChunkId then
                None
            else
                originByChunkId |> Map.tryFind c.ChunkId |> Option.flatten
        GatePassed = (c.GateResult = GatePassed)
    })

// ─── The seam ──────────────────────────────────────────

/// Pluggable answer-verification seam. The default `NumericFidelityVerifier`
/// is the deterministic numeric tier; the future LLM-judge qualitative tier
/// implements the SAME interface (a smarter body over the same inputs).
///
/// **GP 12.** Stateless per call — every input arrives as a parameter and
/// nothing is retained between calls. The interface is a pure, synchronous
/// in-memory computation, so it carries no retry obligation of its own; an
/// I/O-backed implementation (the qualitative judge) owns its own retry
/// policy as data internally, exactly as `IAIProvider` does. Implementations
/// MUST NOT throw — an unparseable token is a verdict, never an exception.
type IAnswerVerifier =
    abstract Verify:
        answer: string * facts: ScopedFact list * registry: Grounding.IMetricRegistry option * mode: string ->
            AnswerVerification

/// The answer gate's seam with the whole turn in hand: its Facts, and what the
/// classes beyond a Fact read (the user's message, the references and the
/// results the turn's tools returned). The stage asks a verifier for this
/// face and falls back to `IAnswerVerifier.Verify` over the turn's Facts on
/// one that does not offer it. The same GP 12 terms as `IAnswerVerifier`.
type IAnswerTurnVerifier =
    inherit IAnswerVerifier

    abstract VerifyTurn:
        answer: string * turn: AnswerTurn * registry: Grounding.IMetricRegistry option * mode: string ->
            AnswerVerification

/// The answer gate's seam with the turn and its `PassageVerdict`-admitted
/// chunks in hand. The stage asks a verifier for this face first, then
/// `IAnswerTurnVerifier`, then `IAnswerVerifier`. Same GP 12 terms.
type IAnswerPassageVerifier =
    inherit IAnswerTurnVerifier

    abstract VerifyTurnWithPassages:
        answer: string *
        turn: AnswerTurn *
        passages: AdmittedChunk list *
        registry: Grounding.IMetricRegistry option *
        mode: string ->
            AnswerVerification

/// Marker interface for verifiers that forbid `DocumentAttributed` prose
/// numerals even when validly cited from an admitted `Document` or `Note`
/// chunk. When composed under `AnswerGateStrict`, the verification stage
/// evaluates and records the verdict under `StrictFactOnlyMode`.
type IStrictFactOnlyVerifier = interface end

// ─── Tokens that are not a quantity claim ─────────────────────────────
//
// A number a reader never takes for a figure: part of a calendar date or a
// time of day, part of a period label the calendar recognises, a year a
// temporal word introduces with no noun counted after it, an ordinal, a list
// item's marker or a heading's or a section's number. Each rule reads the
// token's place in the answer, never its value, and each reads ASCII digits
// only: a number in other digits is always a figure.

module private NonQuantity =

    let private months =
        "January|February|March|April|May|June|July|August|September|October|November|December|"
        + "Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec"

    let private day = @"(?:0?[1-9]|[12][0-9]|3[01])"
    let private month = @"(?:0?[1-9]|1[0-2])"
    let private year = @"(?:19|20|21)[0-9]{2}"

    /// Calendar dates, with or without a year: `16 November 2026`,
    /// `November 16, 2026`, `16th Nov`, `2026-11-16`, `16/11/2026`.
    /// Month names are matched as written, capitalised.
    let private datePatterns: Regex list =
        [
            sprintf @"\b%s(?:st|nd|rd|th)?\s+(?:%s)\b\.?(?:,?\s+%s\b)?" day months year
            sprintf @"\b(?:%s)\.?\s+%s(?:st|nd|rd|th)?\b(?:,?\s+%s\b)?" months day year
            sprintf @"\b%s-(?:0[1-9]|1[0-2])-(?:0[1-9]|[12][0-9]|3[01])\b" year
            sprintf @"\b%s/%s/(?:%s|[0-9]{2})\b" day month year
            sprintf @"\b%s/%s/(?:%s|[0-9]{2})\b" month day year
        ]
        |> List.map (fun p -> Regex(p, RegexOptions.CultureInvariant))

    /// Times of day: `09:30`, `14:05:10`, `3 pm`, `11am`.
    let private timePatterns: Regex list =
        [
            @"\b(?:[01]?[0-9]|2[0-3]):[0-5][0-9](?::[0-5][0-9])?(?:\s?(?:am|pm|AM|PM))?\b"
            @"\b(?:1[0-2]|0?[1-9])\s?(?:am|pm|AM|PM)\b"
        ]
        |> List.map (fun p -> Regex(p, RegexOptions.CultureInvariant))

    /// The words that introduce a year as a time: "in 2025", "since 2019".
    let private temporalWords =
        set [
            "in"
            "during"
            "since"
            "until"
            "till"
            "by"
            "from"
            "to"
            "before"
            "after"
            "through"
            "throughout"
            "between"
            "and"
            "of"
            "for"
            "early"
            "late"
            "mid"
        ]

    /// The pronouns that open a clause after a year: "in 2025 we grew".
    let private clauseOpeners =
        set [
            "i"
            "we"
            "you"
            "he"
            "she"
            "it"
            "they"
            "our"
            "my"
            "your"
            "his"
            "her"
            "there"
        ]

    /// The words a section's number follows: "section 3", "step 2".
    let private sectionWords =
        set [ "section"; "chapter"; "part"; "step"; "appendix"; "clause"; "paragraph" ]

    /// Period labels in fiscal forms, each matched against the whole of a
    /// label as the calendar's are: a fiscal year (`FY2027`, `FY27`,
    /// `FY2026/27`, `fiscal year 2027`), a numbered fiscal period, month,
    /// week or quarter (`fiscal period 3`, `fiscal week 12`), and a part of a
    /// fiscal year (`Q3 FY27`, `FY2027 P3`, `H1 FY2027`). A number out of its
    /// period's range (`fiscal period 47`) is no label, and neither is a bare
    /// `period 3`, which counts as often as it names.
    let private fiscalPatterns: Regex list =
        let fiscalYear = @"(?:(?:19|20|21)[0-9]{2}|[0-9]{2})"
        let fy = sprintf @"FY ?%s(?:[/-]%s)?" fiscalYear fiscalYear
        let fiscal = @"(?:fiscal|financial)"
        let periodNumber = @"(?:0?[1-9]|1[0-3])"
        let monthNumber = @"(?:0?[1-9]|1[0-2])"
        let weekNumber = @"(?:0?[1-9]|[1-4][0-9]|5[0-3])"

        let part =
            sprintf @"(?:(?:P ?|period )%s|month %s|(?:W|Wk|week) ?%s|Q[1-4]|H[12])" periodNumber monthNumber weekNumber

        [
            fy
            sprintf @"%s year (?:19|20|21)[0-9]{2}(?:[/-]%s)?" fiscal fiscalYear
            sprintf @"%s (?:period|P) ?%s" fiscal periodNumber
            sprintf @"%s month %s" fiscal monthNumber
            sprintf @"%s (?:week|wk|W) ?%s" fiscal weekNumber
            sprintf @"%s (?:quarter|Q) ?[1-4]" fiscal
            sprintf @"%s %s" fy part
            sprintf @"%s %s" part fy
        ]
        |> List.map GroundingGrammar.periodPattern

    let private wordPattern = Regex(@"\S+", RegexOptions.CultureInvariant)
    let private heading = Regex(@"^\s*#{1,6}\s+$", RegexOptions.CultureInvariant)

    let private sectionNumber =
        Regex(@"^[0-9]+(?:\.[0-9]+)*$", RegexOptions.CultureInvariant)

    let private clean (word: string) =
        word.TrimStart('(', '"', '\'', '“', '‘').TrimEnd(',', '.', ';', ':', '!', '?', ')', '"', '\'', '”', '’')

    let private isWhole (text: string) =
        text <> "" && text |> Seq.forall (fun c -> c >= '0' && c <= '9')

    /// Whether `text` is written as a year is: four digits, 1900 to 2199.
    let isYear (text: string) =
        isWhole text && text.Length = 4 && (let y = int text in y >= 1900 && y <= 2199)

    /// The answer read once: where its dates and times sit, its words, and the
    /// numbers the grammar reads in it, by where each starts.
    type Reading = {
        Answer: string
        Spans: (NonQuantityForm * int * int) list
        Words: (int * int * string) array
        Mentions: Map<int, GroundingGrammar.NumberMention>
    }

    let read (answer: string) : Reading =
        let spans form (patterns: Regex list) =
            patterns
            |> List.collect (fun r ->
                r.Matches answer
                |> Seq.map (fun m -> form, m.Index, m.Index + m.Length)
                |> List.ofSeq)

        {
            Answer = answer
            Spans =
                spans NonQuantityForm.CalendarDate datePatterns
                @ spans NonQuantityForm.TimeOfDay timePatterns
            Words =
                wordPattern.Matches answer
                |> Seq.map (fun m -> m.Index, m.Index + m.Length, clean m.Value)
                |> Array.ofSeq
            Mentions =
                GroundingGrammar.mentionsAt GroundingGrammar.englishNumberWords answer
                |> Map.ofList
        }

    /// The form that makes `token` no quantity claim, if one does. The rules
    /// are tried in a fixed order and the first that holds is the form.
    let formOf (reading: Reading) (token: NumericToken) : NonQuantityForm option =
        let answer = reading.Answer
        let start = token.Index
        let finish = token.Index + token.Length

        let charAt i =
            if i >= 0 && i < answer.Length then Some answer[i] else None

        let inSpan () =
            reading.Spans
            |> List.tryFind (fun (_, s, e) -> start >= s && finish <= e)
            |> Option.map (fun (form, _, _) -> form)

        let wordIndex =
            reading.Words |> Array.tryFindIndex (fun (s, e, _) -> start >= s && start < e)

        let previousWord () =
            match wordIndex with
            | Some i when i > 0 ->
                let _, _, w = reading.Words[i - 1]
                Some(w.ToLowerInvariant())
            | _ -> None

        // A period label: the token's word alone, or with up to two words
        // either side, is the whole of a label the calendar grammar reads, in
        // a calendar or a fiscal form. A bare number is never a label on its
        // own, however it reads.
        let periodLabel () =
            match wordIndex with
            | None -> false
            | Some k ->
                let n = reading.Words.Length

                [ k, k; k - 1, k; k, k + 1; k - 2, k; k - 1, k + 1; k, k + 2 ]
                |> List.filter (fun (a, b) -> a >= 0 && b < n)
                |> List.exists (fun (a, b) ->
                    let window =
                        reading.Words[a..b] |> Array.map (fun (_, _, w) -> w) |> String.concat " "

                    not (isWhole (window.Replace(" ", "")))
                    && GroundingGrammar.isPeriodLabel fiscalPatterns window)

        // A year a temporal word introduces, counting nothing after it: no
        // noun follows it, or a pronoun opens the clause after it.
        let yearReference () =
            let nextWord =
                match wordIndex with
                | Some i when i + 1 < reading.Words.Length ->
                    let _, _, w = reading.Words[i + 1]
                    Some(w.ToLowerInvariant())
                | _ -> None

            isYear token.Text
            && previousWord () |> Option.exists temporalWords.Contains
            && (nextWord |> Option.exists clauseOpeners.Contains
                || reading.Mentions
                   |> Map.tryFind start
                   |> Option.exists (fun m -> List.isEmpty m.Following))

        let ordinal () =
            isWhole token.Text
            && finish + 2 <= answer.Length
            && (let suffix = answer.Substring(finish, 2).ToLowerInvariant()
                suffix = "st" || suffix = "nd" || suffix = "rd" || suffix = "th")
            && not (charAt (finish + 2) |> Option.exists Char.IsLetter)

        let lineStart = answer.LastIndexOf('\n', max 0 (start - 1)) + 1

        let linePrefix =
            if start > 0 then
                answer.Substring(lineStart, start - lineStart)
            else
                ""

        let listMarker () =
            isWhole token.Text
            && String.IsNullOrWhiteSpace linePrefix
            && (charAt finish = Some '.' || charAt finish = Some ')')
            && (match charAt (finish + 1) with
                | None -> true
                | Some c -> Char.IsWhiteSpace c)

        let section () =
            sectionNumber.IsMatch token.Text
            && (heading.IsMatch linePrefix
                || previousWord () |> Option.exists sectionWords.Contains
                || linePrefix.TrimEnd().EndsWith "§")

        match inSpan () with
        | Some form -> Some form
        | None ->
            if periodLabel () then
                Some NonQuantityForm.PeriodLabel
            elif yearReference () then
                Some NonQuantityForm.YearReference
            elif ordinal () then
                Some NonQuantityForm.Ordinal
            elif listMarker () then
                Some NonQuantityForm.ListMarker
            elif section () then
                Some NonQuantityForm.SectionNumber
            else
                None

    /// The items of each list, and the rows of each table, the answer itself
    /// holds: a run of lines each starting with a bullet or a number marker,
    /// and a run of lines each starting with `|` (less its header and rule
    /// when it has a rule).
    let answerCounts (answer: string) : int list =
        let item = Regex(@"^\s*(?:[-*+]|[0-9]+[.)])\s+\S", RegexOptions.CultureInvariant)
        let rule = Regex(@"^\s*\|?\s*:?-{3,}", RegexOptions.CultureInvariant)

        let kindOf (line: string) =
            if line.TrimStart().StartsWith "|" then Some '|'
            elif item.IsMatch line then Some '-'
            else None

        answer.Split '\n'
        |> Array.fold
            (fun (runs: (char * string list) list) line ->
                match kindOf line, runs with
                | Some k, (current, lines) :: rest when current = k -> (current, line :: lines) :: rest
                | Some k, _ -> (k, [ line ]) :: runs
                | None, _ -> ('\000', []) :: runs)
            []
        |> List.choose (fun (kind, lines) ->
            match kind with
            | '-' -> Some(List.length lines)
            | '|' when lines |> List.exists rule.IsMatch -> Some(List.length lines - 2)
            | '|' -> Some(List.length lines)
            | _ -> None)
        |> List.filter (fun n -> n > 0)

// ─── Sentence bounds and document-citation helpers ──────────────────

let private isDigitAt (text: string) (i: int) =
    i >= 0 && i < text.Length && Char.IsDigit text.[i]

let private isSentenceTerminator (text: string) (i: int) =
    match text.[i] with
    | '!'
    | '?'
    | '\n' -> true
    | '.' -> not (isDigitAt text (i - 1) && isDigitAt text (i + 1))
    | _ -> false

let private sentenceBounds (text: string) (index: int) : int * int =
    let mutable start = index - 1

    while start >= 0 && not (isSentenceTerminator text start) do
        start <- start - 1

    // Keep the whitespace separating this sentence from the previous one so
    // an inline flag does not run into the sentence before it.
    start <- start + 1

    while start < text.Length && Char.IsWhiteSpace text.[start] do
        start <- start + 1

    let mutable stop = index

    while stop < text.Length && not (isSentenceTerminator text stop) do
        stop <- stop + 1

    // Include the terminator so it is removed with the sentence.
    start, (if stop < text.Length then stop + 1 else stop)

let private isStrictFactOnlyMode (mode: string) : bool =
    let norm =
        (mode |> Option.ofObj |> Option.defaultValue "").Trim().ToLowerInvariant()

    norm = "strictfactonly" || norm = "strict-fact-only"

// Canonical superscript markers emitted by `CitationNormaliser` /
// `RAGPromptBuilder` (`[¹]`..`[⁹]`) plus 1–2 ASCII-digit bracketed markers
// (`[1]`..`[99]`). ASCII digits only, matching `extractTokens`.
let private canonicalCitationMarker =
    Regex(@"\[([¹²³⁴⁵⁶⁷⁸⁹]|[0-9]{1,2})\]", RegexOptions.Compiled ||| RegexOptions.CultureInvariant)

let private parseCitationIndex (markerBody: string) : int option =
    if markerBody.Length = 1 then
        match markerBody.[0] with
        | '¹' -> Some 1
        | '²' -> Some 2
        | '³' -> Some 3
        | '⁴' -> Some 4
        | '⁵' -> Some 5
        | '⁶' -> Some 6
        | '⁷' -> Some 7
        | '⁸' -> Some 8
        | '⁹' -> Some 9
        | c when c >= '1' && c <= '9' -> Some(int (c - '0'))
        | _ -> None
    elif markerBody.Length = 2 && markerBody.[0] <> '0' then
        match Int32.TryParse(markerBody, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, idx when idx >= 1 -> Some idx
        | _ -> None
    else
        None

let private unwrapPassageBody (text: string) : string =
    if String.IsNullOrEmpty text then
        ""
    else
        let openPrefix = PassageFraming.OpenMarker + "\n"
        let closeSuffix = "\n" + PassageFraming.CloseMarker

        if text.StartsWith openPrefix && text.EndsWith closeSuffix then
            let innerLen = text.Length - openPrefix.Length - closeSuffix.Length

            if innerLen >= 0 then
                text.Substring(openPrefix.Length, innerLen)
            else
                ""
        else
            text

let private currencyGlyph (raw: string) : char option =
    raw |> Seq.tryFind (fun c -> c = '£' || c = '$' || c = '€')

/// Canonical numerals inside a passage body: exact decimal value (no
/// rounding, so `45.7` never admits `45` or `46`), percentage flag, and
/// currency glyph when present.
let private chunkNumerals (chunk: AdmittedChunk) : (decimal * bool * char option) list =
    unwrapPassageBody chunk.Text
    |> extractTokens
    |> List.choose (fun tok ->
        Canonical.parse tok.Text
        |> Option.map (fun (v, _) -> v, tok.Text.Contains "%", currencyGlyph tok.Text))

let private isDocumentOrNote (chunk: AdmittedChunk) : bool =
    chunk.GatePassed
    && not (String.IsNullOrEmpty chunk.ChunkId)
    && match chunk.Origin with
       | Some Document
       | Some Note -> true
       | _ -> false

let private numeralMatchesChunk
    (tok: NumericToken)
    (tokValue: decimal)
    (chunkValues: (decimal * bool * char option) list)
    : bool =
    let tokIsPercent = tok.Text.Contains "%"
    let tokCurrency = currencyGlyph tok.Text

    chunkValues
    |> List.exists (fun (cv, chunkIsPercent, chunkCurrency) ->
        cv = tokValue
        && chunkIsPercent = tokIsPercent
        && match tokCurrency, chunkCurrency with
           | Some a, Some b -> a = b
           | _ -> true)

module NumericFidelity =

    /// One value a token may state: the text that states it, the value, and
    /// the precision it is stated to.
    type private Reading = {
        Text: string
        Value: decimal
        Precision: int
    }

    let private readingOf (text: string) : Reading option =
        Canonical.parse text
        |> Option.map (fun (value, precision) -> {
            Text = text
            Value = value
            Precision = precision
        })

    /// The values `token` may state, in the order they are tried. A figure in
    /// accounting form is the negative of the figure inside, and where nothing
    /// bears the negative out, the figure an aside set in brackets. A year in
    /// brackets is never a negative.
    let private readingsOf (accounting: NumericToken list) (token: NumericToken) : Reading list =
        let negative =
            if NonQuantity.isYear token.Text then
                None
            else
                accounting
                |> List.tryFind (fun form -> token.Index > form.Index && token.Index < form.Index + form.Length)
                |> Option.bind (fun form -> readingOf form.Text)

        [ negative; readingOf token.Text ] |> List.choose id

    /// Half a unit in the last place a token states: the tolerance a
    /// re-derived comparison is held to. A token agrees with a comparison when
    /// it is the comparison correctly rounded to the token's own precision.
    let comparisonTolerance (tokenPrecision: int) : decimal =
        0.5m * pown 0.1m (min 28 (max 0 tokenPrecision))

    /// Verification of one chat turn under the declared classes. Each token
    /// is tried against the classes in a fixed order and the first that
    /// admits it is recorded on its verdict (`AdmittedBy`); a token no class
    /// admits is unverified: `NumberUnmatched` when Facts were in scope,
    /// `NoFactsInScope` when none were.
    ///
    /// A figure in accounting form, `(£21,240)`, is tried against each of
    /// classes 2 to 5 and 9 as its negative first and as the bare figure
    /// second; the verdict records the reading that was admitted. An
    /// unverified one records the bare figure.
    ///
    ///  1. **Not a quantity claim** — a date, a time, a period label in a
    ///     calendar or a fiscal form, a year a temporal word introduces, an
    ///     ordinal, a list marker, a heading's or section's number (rules in
    ///     `NonQuantity`).
    ///  2. **A grounded value** — a Fact in scope's value, at the token's
    ///     precision.
    ///  3. **An additive derived total** — a total a fact tool computed from
    ///     Facts all in scope, for a metric the registry declares additive,
    ///     within its declared tolerance.
    ///  4. **A registered citable reference** — the value of a reference the
    ///     turn's tools returned that resolved current through its kind.
    ///  5. **A declared comparison** — a difference, a percentage change, a
    ///     ratio or a share the gate re-derives from two Facts in scope of
    ///     the same metric (or a Fact and an additive total it is an input
    ///     of), or a ratio of two Facts of different metrics stated as a
    ///     plain number, within `comparisonTolerance`. A difference is stated
    ///     as a plain number; a percentage change of one subject over two
    ///     periods the turn orders (`AnswerTurn.PeriodStarts`) is over the
    ///     earlier period.
    ///  6. **The instruction echo** — a whole number the user's message
    ///     states, counting the same noun (`GroundingGrammar.echoes`).
    ///  7. **A tool result's count** — a whole number a fact tool's result in
    ///     the turn states, counting the same noun, by the echo's rule.
    ///  8. **The structural count** — a whole number equal to the distinct
    ///     subjects of the Facts the answer's grounded values matched, or to
    ///     the items or rows of a list or table in the answer or the turn's
    ///     results.
    ///  9. **A document citation** — outside `StrictFactOnly`, a canonical
    ///     numeral literally present in a gate-passed `Document` or `Note`
    ///     chunk (`passages`) referenced by a canonical citation marker
    ///     (`[¹]`..`[⁹]`, `[10]`..`[99]`, or ASCII `[1]`..`[9]`) in the same
    ///     sentence. `Narrative` prose is never eligible, and no Fact
    ///     provenance link is recorded.
    let verifyTurnWithPassages
        (answer: string)
        (turn: AnswerTurn)
        (passages: AdmittedChunk list)
        (registry: Grounding.IMetricRegistry option)
        (mode: string)
        : AnswerVerification =
        let facts = turn.Facts
        let plain, derived = facts |> List.partition (fun f -> List.isEmpty f.Inputs)

        // Pre-parse the facts once — `(fact, value)`.
        let parsedFacts =
            plain
            |> List.choose (fun f -> Canonical.parse f.Rendering |> Option.map (fun (v, _) -> f, v))

        // A derived value counts only when every input is a fact in this
        // scope, and only for a metric the registry declares additive: its
        // declared tolerance is the slack the match allows. An undeclared or
        // non-additive metric's total, or one without a registry to say,
        // never verifies anything.
        let inScope =
            plain |> List.map _.FactId |> List.filter (fun id -> id <> "") |> Set.ofList

        let parsedDerived =
            derived
            |> List.choose (fun d ->
                let tolerance =
                    registry
                    |> Option.bind (fun r -> r.TryGetMetric d.Metric)
                    |> Option.bind _.RollUp
                    |> Grounding.RollUp.additiveTolerance

                match tolerance, Canonical.parse d.Rendering with
                | Some tolerance, Some(value, _) when d.Inputs |> List.forall inScope.Contains ->
                    Some(d, value, Fuaran.Facts.DecimalText.toDecimal tolerance)
                | _ -> None)

        let derivedMatch (tokenPrecision: int) (tokenValue: decimal) =
            parsedDerived
            |> List.tryFind (fun (_, value, tolerance) ->
                abs (tokenValue - Canonical.round tokenPrecision value) <= tolerance)

        let referenceMatch (tokenPrecision: int) (tokenValue: decimal) =
            turn.References
            |> List.tryFind (fun r ->
                r.Value |> Option.exists (Canonical.valuesMatch tokenPrecision tokenValue)
                || r.Renderings
                   |> List.exists (fun rendering ->
                       Canonical.parse rendering
                       |> Option.exists (fun (v, _) -> Canonical.valuesMatch tokenPrecision tokenValue v)))

        // The closed set of comparisons, each re-derived from the Facts in
        // scope: two Facts are comparable when they carry the same metric (so
        // the same unit). Two Facts of different metrics have a ratio only, a
        // quantity in a unit of its own (revenue per order), so it is stated
        // as a plain number. Each comparison says whether a percentage states
        // it (`true`) or a plain number does (`false`); a difference is in the
        // metric's own unit, so never a percentage.
        //
        // A percentage change of one subject over two periods the turn orders
        // is over the earlier period alone, by its magnitude, so a change from
        // a negative base keeps its direction. Between two subjects, or where
        // the turn does not order the two periods, it is re-derived both ways.
        let comparisons: (ComparisonKind * decimal * string list * bool) list =
            let metricFacts =
                parsedFacts
                |> List.filter (fun (f, _) -> f.FactId <> "" && f.Metric <> "")
                |> List.distinctBy (fun (f, _) -> f.FactId)

            // Whether `a` is the later of two Facts of one subject over two
            // ordered periods (`Some true`), the earlier (`Some false`), or
            // neither (`None`).
            let isLater (a: ScopedFact) (b: ScopedFact) =
                match
                    turn.Subjects.TryFind a.FactId,
                    turn.Subjects.TryFind b.FactId,
                    turn.PeriodStarts.TryFind a.FactId,
                    turn.PeriodStarts.TryFind b.FactId
                with
                | Some sa, Some sb, Some pa, Some pb when sa = sb && pa <> pb -> Some(pa > pb)
                | _ -> None

            let pairs = [
                for a, av in metricFacts do
                    for b, bv in metricFacts do
                        if a.FactId <> b.FactId && a.Metric = b.Metric then
                            let inputs = [ a.FactId; b.FactId ]
                            ComparisonKind.Difference, av - bv, inputs, false

                            if bv <> 0m then
                                match isLater a b with
                                | None -> ComparisonKind.PercentageChange, (av - bv) / bv, inputs, true
                                | Some true -> ComparisonKind.PercentageChange, (av - bv) / abs bv, inputs, true
                                | Some false -> ()

                                ComparisonKind.Share, av / bv, inputs, true
                                ComparisonKind.Ratio, av / bv, inputs, false
                        elif a.Metric <> b.Metric && bv <> 0m then
                            ComparisonKind.Ratio, av / bv, [ a.FactId; b.FactId ], false
            ]

            let sharesOfTotals = [
                for d, total, _ in parsedDerived do
                    if total <> 0m then
                        for a, av in metricFacts do
                            if a.Metric = d.Metric && List.contains a.FactId d.Inputs then
                                ComparisonKind.Share, av / total, a.FactId :: d.Inputs |> List.distinct, true
            ]

            pairs @ sharesOfTotals

        // A token states its sign when it leads with a minus or follows a
        // plus. An unsigned percentage states a change's magnitude ("fell
        // 20%"), so it agrees with a fall as with a rise; a signed one agrees
        // only with a change in its own direction.
        let comparisonMatch (token: NumericToken) (tokenPrecision: int) (tokenValue: decimal) =
            let isPercent = token.Text.Contains "%"

            let unsigned =
                not (
                    token.Text.StartsWith "-"
                    || token.Text.StartsWith "−"
                    || token.Text.StartsWith "–"
                )
                && not (token.Index > 0 && answer.[token.Index - 1] = '+')

            let within value =
                abs (tokenValue - value) <= comparisonTolerance tokenPrecision

            comparisons
            |> List.tryFind (fun (kind, value, _, statedAsPercent) ->
                statedAsPercent = isPercent
                && (within value
                    || unsigned && kind = ComparisonKind.PercentageChange && within (abs value)))

        let hasFacts = not (List.isEmpty facts)
        let reading = NonQuantity.read answer
        let readings = readingsOf (accountingForms answer)

        let asked =
            GroundingGrammar.mentions GroundingGrammar.englishNumberWords turn.Question

        let wholeOf (token: NumericToken) =
            if token.Text |> Seq.forall (fun c -> c >= '0' && c <= '9') then
                reading.Mentions |> Map.tryFind token.Index |> Option.bind _.Whole
            else
                None

        let admitted (number: VerifiedNumber) (admission: AdmissionClass) = {
            number with
                Verdict = NumberVerified
                AdmittedBy = Some admission
        }

        // `number`, recorded as stating `r`.
        let stating (r: Reading) (number: VerifiedNumber) = {
            number with
                Token = r.Text
                Canonical = Some((Canonical.round r.Precision r.Value).ToString(CultureInfo.InvariantCulture))
        }

        // Every class but the structural count, which reads what the others
        // matched.
        let firstPass =
            extractTokens answer
            |> List.map (fun tok ->
                let unverified = {
                    Token = tok.Text
                    Canonical = None
                    Verdict = (if hasFacts then NumberUnmatched else NoFactsInScope)
                    MatchedFactId = None
                    DerivedFrom = None
                    AdmittedBy = None
                }

                let bare =
                    match readingOf tok.Text with
                    | Some r -> stating r unverified
                    | None -> unverified

                // The first of the token's readings a class admits, recorded
                // on the verdict.
                let admittedAs (matching: Reading -> 'm option) (record: 'm -> VerifiedNumber -> VerifiedNumber) =
                    readings tok
                    |> List.tryPick (fun r -> matching r |> Option.map (fun m -> record m (stating r unverified)))

                let grounded () =
                    admittedAs
                        (fun r ->
                            parsedFacts
                            |> List.tryFind (fun (_, fv) -> Canonical.valuesMatch r.Precision r.Value fv))
                        (fun (f, _) number -> {
                            admitted number GroundedValue with
                                MatchedFactId = (if f.FactId = "" then None else Some f.FactId)
                        })

                let derivedTotal () =
                    admittedAs (fun r -> derivedMatch r.Precision r.Value) (fun (d, _, _) number -> {
                        admitted number DerivedTotal with
                            DerivedFrom = Some d.Inputs
                    })

                let citableReference () =
                    admittedAs (fun r -> referenceMatch r.Precision r.Value) (fun r number ->
                        match r.RunMode with
                        | Some runMode -> admitted number (ModelledReference(r.Reference, runMode))
                        | None -> admitted number (CitableReference r.Reference))

                let comparison () =
                    admittedAs (fun r -> comparisonMatch tok r.Precision r.Value) (fun (kind, _, inputs, _) number -> {
                        admitted number (DeclaredComparison kind) with
                            DerivedFrom = Some inputs
                    })

                let echoes (stated: GroundingGrammar.NumberMention list) =
                    wholeOf tok |> Option.isSome
                    && reading.Mentions
                       |> Map.tryFind tok.Index
                       |> Option.exists (GroundingGrammar.echoes stated)

                let number =
                    match NonQuantity.formOf reading tok with
                    | Some form -> admitted bare (NotAQuantity form)
                    | None ->
                        grounded ()
                        |> Option.orElseWith derivedTotal
                        |> Option.orElseWith citableReference
                        |> Option.orElseWith comparison
                        |> Option.defaultWith (fun () ->
                            if echoes asked then
                                admitted bare InstructionEcho
                            elif echoes turn.StatedCounts then
                                admitted bare ToolResultCount
                            else
                                bare)

                tok, number)

        let counts =
            let subjects =
                firstPass
                |> List.choose (fun (_, n) ->
                    match n.AdmittedBy, n.MatchedFactId with
                    | Some GroundedValue, Some id -> turn.Subjects.TryFind id
                    | _ -> None)
                |> List.distinct
                |> List.length

            subjects :: NonQuantity.answerCounts answer @ turn.ResultCounts
            |> List.filter (fun n -> n > 0)

        let afterStructural =
            firstPass
            |> List.map (fun (tok, n) ->
                match n.Verdict, wholeOf tok with
                | NumberVerified, _ -> tok, n
                | _, Some whole when List.contains whole counts -> tok, admitted n StructuralCount
                | _ -> tok, n)

        let allowDocumentAttribution =
            not (isStrictFactOnlyMode mode) && not (List.isEmpty passages)

        let numbers =
            if not allowDocumentAttribution then
                afterStructural |> List.map snd
            else
                let passageArr = passages |> Array.ofList

                let chunkValuesArr =
                    passageArr
                    |> Array.map (fun chunk -> if isDocumentOrNote chunk then chunkNumerals chunk else [])

                let citations =
                    if String.IsNullOrEmpty answer then
                        []
                    else
                        [
                            for m in canonicalCitationMarker.Matches answer do
                                match parseCitationIndex m.Groups.[1].Value with
                                | Some idx when idx >= 1 && idx <= passageArr.Length -> m.Index, idx
                                | _ -> ()
                        ]

                afterStructural
                |> List.map (fun (tok, n) ->
                    if n.Verdict = NumberVerified then
                        n
                    else
                        let start, stop = sentenceBounds answer tok.Index

                        let cited =
                            citations
                            |> List.filter (fun (mIdx, _) -> mIdx >= start && mIdx < stop)
                            |> List.map (fun (_, idx) -> passageArr.[idx - 1], chunkValuesArr.[idx - 1])

                        readings tok
                        |> List.tryPick (fun r ->
                            cited
                            |> List.tryFind (fun (_, values) -> numeralMatchesChunk tok r.Value values)
                            |> Option.map (fun (chunk, _) -> admitted (stating r n) (DocumentCitation chunk.ChunkId)))
                        |> Option.defaultValue n)

        {
            Verified = numbers |> List.filter (fun n -> n.Verdict = NumberVerified) |> List.length
            Unmatched = numbers |> List.filter (fun n -> n.Verdict = NumberUnmatched) |> List.length
            Unverifiable = numbers |> List.filter (fun n -> n.Verdict = NoFactsInScope) |> List.length
            Numbers = numbers
            Mode = mode
        }

    /// Verification of one chat turn without admitted passage chunks.
    let verifyTurn
        (answer: string)
        (turn: AnswerTurn)
        (registry: Grounding.IMetricRegistry option)
        (mode: string)
        : AnswerVerification =
        verifyTurnWithPassages answer turn [] registry mode

    /// Verification over Facts alone: `verifyTurn` with no question, no
    /// references and no results to count. The classes that read only the
    /// answer and its Facts still apply.
    let verify
        (answer: string)
        (facts: ScopedFact list)
        (registry: Grounding.IMetricRegistry option)
        (mode: string)
        : AnswerVerification =
        verifyTurn answer (AnswerTurn.ofFacts facts) registry mode

/// The default deterministic numeric-fidelity verifier.
type NumericFidelityVerifier() =
    interface IAnswerVerifier with
        member _.Verify(answer, facts, registry, mode) =
            NumericFidelity.verify answer facts registry mode

    interface IAnswerTurnVerifier with
        member _.VerifyTurn(answer, turn, registry, mode) =
            NumericFidelity.verifyTurn answer turn registry mode

    interface IAnswerPassageVerifier with
        member _.VerifyTurnWithPassages(answer, turn, passages, registry, mode) =
            NumericFidelity.verifyTurnWithPassages answer turn passages registry mode

/// Strict fact-only deterministic verifier: withholds even validly cited
/// `Document` or `Note` prose numerals unless backed by a `Fact` or another
/// non-document class. Compose via
/// `AICompose.withAnswerVerifier AnswerGateStrict (StrictFactOnlyVerifier())`.
type StrictFactOnlyVerifier() =
    interface IStrictFactOnlyVerifier

    interface IAnswerVerifier with
        member _.Verify(answer, facts, registry, _) =
            NumericFidelity.verify answer facts registry StrictFactOnlyMode

    interface IAnswerTurnVerifier with
        member _.VerifyTurn(answer, turn, registry, _) =
            NumericFidelity.verifyTurn answer turn registry StrictFactOnlyMode

    interface IAnswerPassageVerifier with
        member _.VerifyTurnWithPassages(answer, turn, passages, registry, _) =
            NumericFidelity.verifyTurnWithPassages answer turn passages registry StrictFactOnlyMode

// ─── Answer rewrites ───────────────────────────────────

[<Literal>]
let private strictFlag =
    "[⚠ figure withheld — an unverified number could not be matched to a grounded fact]"

/// `Annotate`: append a non-destructive footnote listing the unverified
/// figures. The answer body is left intact; only a clearly-marked note is
/// added. Returns the answer verbatim when nothing was unmatched. (`Strict`
/// withholds the sentences instead and adds a count-only note — it never
/// re-lists the values.)
let private appendUnverifiedFootnote (answer: string) (verification: AnswerVerification) : string =
    let unmatched =
        verification.Numbers
        |> List.filter (fun n -> n.Verdict = NumberUnmatched)
        |> List.map _.Token

    match unmatched with
    | [] -> answer
    | tokens ->
        let list = String.Join(", ", tokens)

        answer
        + "\n\n> ⚠️ **Unverified figures:** "
        + list
        + " — these numbers were not found in the retrieved facts and may be inaccurate."

/// `Strict` withholding: replace every sentence carrying a number no class
/// admitted (unmatched, or stated with no Facts in scope) with an explicit
/// inline flag (never a silent rewrite), then append a count-only note.
/// Sentences are delimited by `! ? \n` and by a `.` that is not a decimal
/// point, so a decimal figure is withheld whole; replacements are applied
/// right-to-left so earlier offsets stay valid. Admitted sentences are
/// untouched.
let private withholdUnverifiedSentences (answer: string) (verification: AnswerVerification) : string =
    let tokens = extractTokens answer

    // `verify` maps tokens 1:1 to `Numbers` in order, so the lengths match;
    // guard defensively and skip the rewrite if they ever diverge.
    if tokens.Length <> verification.Numbers.Length then
        appendUnverifiedFootnote answer verification
    else
        // Distinct sentence spans containing at least one number no class
        // admitted.
        let spans =
            List.zip tokens verification.Numbers
            |> List.choose (fun (tok, verdict) ->
                if verdict.Verdict <> NumberVerified then
                    Some(sentenceBounds answer tok.Index)
                else
                    None)
            |> List.distinct
            |> List.sortByDescending fst

        let withheld =
            spans
            |> List.fold
                (fun (text: string) (start, stop) -> text.Substring(0, start) + strictFlag + text.Substring stop)
                answer

        // A COUNT-ONLY note — never the raw values. They were just withheld;
        // re-listing them in a footnote (as `Annotate` does) would defeat the
        // withholding.
        match verification.Unmatched + verification.Unverifiable with
        | 0 -> withheld
        | n ->
            let plural = if n = 1 then "figure" else "figures"
            withheld + $"\n\n> ⚠️ {n} unverified {plural} withheld pending grounding."

// ─── The post-response stage ───────────────────

/// The composed gate config resolved from DI (`withNumericFidelityGate`).
/// Absent from DI ⇒ the gate is `Off` and `runVerificationStage`
/// short-circuits (GP 13).
type AnswerGate = {
    Mode: AnswerGateMode
    Verifier: IAnswerVerifier
}

let private auditJsonOptions = PlatformJson.options

// ─── The provenance join ─────────────────────────────────
//
// Two verifiable chains meet here and nowhere else. The serve-tier chain
// (the boot verification into the hash-chained ledger)
// ends at "a runtime action happened"; the grounding chain (provenance
// traversal into signed grounding certificates) ends at "this fact was
// produced this way". The answer-verification verdict is the one event
// that is BOTH — a runtime action whose whole content is a claim about
// facts — so it is the row that can name each chain's end and let a
// reader walk between them.
//
// What that costs is one audit row per verified answer, carrying the
// fact ids the answer cites, a digest over them, and — where a
// deployment has them — the certificate covering the chain and the
// sealed composition the process affirmed at boot. Nothing here issues,
// signs, or verifies anything: it records the anchors, and each anchor
// resolves in the store that owns it.
//
// **Additive by construction.** The join rides a NEW entry point; the
// original `runVerificationStage` delegates to it with an empty join, so
// a deployment that composes neither an `IAuditLog` nor an anchors
// implementation runs the byte-identical path with no join (GP 11 / GP 13).

/// The audit half of the verification stage: where the typed row is
/// recorded, and what deployment-side anchors it may name.
///
/// A record rather than two more positional parameters on an already
/// long signature — and a NEW record rather than fields on `AnswerGate`,
/// which every consumer of `withAnswerVerifier` constructs.
type AnswerAuditJoin = {
    /// Where the typed `AnswerVerification*` row is recorded. `None`
    /// records nothing, which is what a deployment with no audit log
    /// composed has to mean.
    AuditLog: IAuditLog
    /// The deployment-side anchors the row may name. `None` leaves every
    /// join field `None` — an honest absence, not a placeholder.
    Anchors: IAnswerProvenanceAnchors option
}

[<RequireQualifiedAccess>]
module AnswerAuditJoin =
    /// No audit row, no anchors — the stage with no join composed.
    let none: AnswerAuditJoin = {
        AuditLog = NoOpAuditLog()
        Anchors = None
    }

    /// Record the row through `auditLog`, naming no deployment anchors.
    /// The shape a deployment that has an audit log but neither
    /// certificates nor a sealed composition composes.
    let auditOnly (auditLog: IAuditLog) : AnswerAuditJoin = { AuditLog = auditLog; Anchors = None }

[<RequireQualifiedAccess>]
module AnswerProvenanceAnchors =

    /// Anchors that name nothing. Behaviourally identical to composing
    /// none; useful where a value is required rather than an option.
    let none: IAnswerProvenanceAnchors =
        { new IAnswerProvenanceAnchors with
            member _.CompositionSealId = None
            member _.TryCertificateRef(_, _, _) = async { return None }
        }

    /// Anchors naming a composition seal and no certificate — the shape a
    /// deployment running a verified composition profile without the
    /// certificate substrate composes.
    let compositionSeal (sealId: string option) : IAnswerProvenanceAnchors =
        { new IAnswerProvenanceAnchors with
            member _.CompositionSealId = sealId
            member _.TryCertificateRef(_, _, _) = async { return None }
        }

    /// The composition-seal identity a boot verification affirmed: the
    /// digest of the deploy record the sealed composition binding names.
    ///
    /// **`None` unless the verdict was affirmative.** A binding is present
    /// on a drifted or failed boot too, and naming its seal on an answer
    /// row would assert precisely what the boot check declined to affirm —
    /// that the running composition is the sealed one. Under the
    /// log-and-serve default such a process keeps serving, which is exactly
    /// when the distinction is load-bearing.
    ///
    /// **The test is `isFullyCompared`, not `isAffirmative`,
    /// and this is the one call site where the two must differ.** A
    /// `VerifiedUnrecorded` boot is affirmative: everything the binding
    /// recorded matched, and the process is right to serve. But the
    /// declaration it could NOT compare is the canonical-method selector —
    /// which decides which method's lineage a method-less query resolves
    /// to, and therefore what the very numbers on this answer row mean.
    /// Naming the seal here would be the silent equality the comparison exists
    /// to prevent, restated at the one surface where the selector is
    /// material. The cost is that an answer row carries no seal id until
    /// the composition binding is re-sealed — the same single act the
    /// migration doc names — and the degraded state is the one before boot verification (no
    /// anchor) rather than a claim nobody checked.
    let fromBootVerification
        (result: BootVerificationResult)
        (binding: SealedCompositionBinding option)
        : IAnswerProvenanceAnchors =
        let sealId =
            if BootVerificationVerdict.isFullyCompared result.Verdict then
                binding |> Option.map _.Binding.DeployRecordDigest
            else
                None

        compositionSeal sealId

/// Stable wire label for a token's verdict, matching the vocabulary the
/// `AnswerVerificationTokenAudit.Verdict` field documents.
let private verdictLabel (verdict: NumericVerdict) : string =
    match verdict with
    | NumberVerified -> "verified"
    | NumberUnmatched -> "unmatched"
    | NoFactsInScope -> "no-facts-in-scope"

/// The provenance chain head an answer stands on: SHA-256 over the
/// canonical join of the distinct fact ids it cites.
///
/// Deployment-independent and recomputable — a party holding the cited
/// ids derives the same digest with no access to this deployment, which
/// is what makes it a join key rather than a local handle. `None` for an
/// answer that verified against no fact: a digest over nothing would look
/// like a chain head and name no chain.
let provenanceChainHead (citedFactIds: string list) : string option =
    match citedFactIds with
    | [] -> None
    | ids ->
        use sha = SHA256.Create()

        sha.ComputeHash(Encoding.UTF8.GetBytes(String.Join("\n", ids)))
        |> Array.map (sprintf "%02x")
        |> String.concat ""
        |> Some

/// The post-response numeric-fidelity stage, with the provenance join, over
/// one chat turn: its Facts (the retrieved Facts and those its fact tools
/// returned, `toolResultFacts`) and what the classes beyond a Fact read.
/// Verifies the answer under the declared classes (`NumericFidelity.verifyTurn`;
/// a verifier without `IAnswerTurnVerifier` is asked over the turn's Facts),
/// emits the SSE verification event, audits every unmatched token to
/// `IEventStore` (GP 6), records verified/unmatched counters, records ONE
/// typed `AnswerVerification*` row through `join.AuditLog` naming the
/// provenance the answer stands on and the class that admitted each number,
/// and returns the (possibly `Strict`-withheld / `Annotate`-footnoted) answer
/// plus the verdict to persist on the `ConversationMessage`.
///
/// `Off` mode (or an absent `gate`) returns `(answer, None)` with zero side
/// effects (GP 11 / GP 13). An empty `join` (`AnswerAuditJoin.none`) records
/// no typed row and leaves only the `IEventStore` trail.
let runVerificationStageForTurnWithPassages
    (gate: AnswerGate option)
    (registry: Grounding.IMetricRegistry option)
    (turn: AnswerTurn)
    (passages: AdmittedChunk list)
    (answer: string)
    (metricsSink: IMetricsSink option)
    (eventStore: IEventStore option)
    (join: AnswerAuditJoin)
    (scopeId: string)
    (taskId: Guid)
    (conversationId: Guid)
    (providerName: string)
    (providerModel: string)
    (logger: ILogger)
    : Async<string * AnswerVerification option> =
    async {
        match gate with
        | None
        | Some { Mode = AnswerGateOff } -> return (answer, None)
        | Some g ->
            let modeStr =
                match g.Verifier with
                | :? IStrictFactOnlyVerifier -> StrictFactOnlyMode
                | _ -> AnswerGateMode.toString g.Mode

            let verification =
                match g.Verifier with
                | :? IAnswerPassageVerifier as verifier ->
                    verifier.VerifyTurnWithPassages(answer, turn, passages, registry, modeStr)
                | :? IAnswerTurnVerifier as verifier -> verifier.VerifyTurn(answer, turn, registry, modeStr)
                | verifier -> verifier.Verify(answer, turn.Facts, registry, modeStr)

            // Metrics — one increment per token outcome.
            match metricsSink with
            | Some sink ->
                let tags =
                    Map.ofList [ "provider", providerName; "model", providerModel; "mode", modeStr ]

                for n in verification.Numbers do
                    match n.Verdict with
                    | NumberVerified -> sink.Increment(VerifiedTotal, tags)
                    | NumberUnmatched -> sink.Increment(UnmatchedTotal, tags)
                    | NoFactsInScope -> ()
            | None -> ()

            // Audit — one durable record per unmatched token (GP 6). Bounded
            // + best-effort: a wedged event store must never crash or block
            // the conversation. Mirrors the citation-audit shape.
            match eventStore with
            | Some store ->
                for n in verification.Numbers do
                    if n.Verdict = NumberUnmatched then
                        let payload: UnverifiedNumberAudit = {
                            TaskId = taskId
                            ConversationId = conversationId
                            Token = n.Token
                            Canonical = n.Canonical |> Option.defaultValue ""
                            Mode = modeStr
                            FactsInScope = List.length turn.Facts
                            ProviderName = providerName
                            ProviderModel = providerModel
                        }

                        let evt: ModuleEvent = {
                            Id = Guid.NewGuid()
                            OccurredAt = DateTime.UtcNow
                            ScopeId = scopeId
                            SourceModule = AuditSourceModule
                            EventType = AuditEventType
                            Payload = JsonSerializer.Serialize(payload, auditJsonOptions)
                        }

                        try
                            let writeTask = EventStore.writeOrRaise store evt |> Async.StartAsTask
                            let timeoutTask = Task.Delay 5_000
                            let! winner = Task.WhenAny(writeTask :> Task, timeoutTask) |> Async.AwaitTask

                            if winner = (writeTask :> Task) then
                                do! writeTask |> Async.AwaitTask
                            else
                                logger.Warn
                                    $"AI answer-verification audit write timed out (taskId={taskId}, token={n.Token}); record dropped, conversation unaffected."
                        with ex ->
                            logger.Warn
                                $"AI answer-verification audit write failed (taskId={taskId}, token={n.Token}): {ex.Message}. Record dropped; conversation unaffected."
            | None -> ()

            // ONE typed row per verified answer, through
            // `IAuditLog`, BESIDE the per-token `IEventStore` trail above.
            // The two are different surfaces answering different questions:
            // the event-store rows are the module-scoped query surface for
            // unverified figures, this row is the chained, sink-replicated
            // statement of the whole verdict plus the provenance it stands
            // on. Recorded on the affirmative verdict too (the boot verification's
            // discipline) — absence of a row must stay a different fact
            // from a clean one.
            let citedFactIds =
                verification.Numbers
                |> List.collect (fun n ->
                    match n.Verdict, n.MatchedFactId with
                    | NumberVerified, Some id when id <> "" -> [ id ]
                    | NumberVerified, _ -> n.DerivedFrom |> Option.defaultValue []
                    | _ -> [])
                |> List.distinct
                |> List.sort

            let! certificateRef =
                match join.Anchors with
                | Some anchors -> anchors.TryCertificateRef(scopeId, conversationId, citedFactIds)
                | None -> async { return None }

            let payload: AnswerVerificationPayload = {
                TaskId = taskId
                ConversationId = conversationId
                Mode = modeStr
                Verified = verification.Verified
                Unmatched = verification.Unmatched
                Unverifiable = verification.Unverifiable
                FactsInScope = List.length turn.Facts
                Tokens =
                    verification.Numbers
                    |> List.map (fun n -> {
                        Token = n.Token
                        Canonical = n.Canonical |> Option.defaultValue ""
                        Verdict = verdictLabel n.Verdict
                        MatchedFactId = n.MatchedFactId
                        AdmittedBy = n.AdmittedBy |> Option.map AdmissionClass.label
                    })
                CitedFactIds = citedFactIds
                ProvenanceChainHead = provenanceChainHead citedFactIds
                CertificateRef = certificateRef
                CompositionSealId = join.Anchors |> Option.bind _.CompositionSealId
                ProviderName = providerName
                ProviderModel = providerModel
                OccurredAt = DateTimeOffset.UtcNow
            }

            let event =
                if verification.Unmatched > 0 then
                    AIAuditEvent.event (AnswerVerificationFlagged payload)
                else
                    AIAuditEvent.event (AnswerVerificationPassed payload)

            // Best-effort, exactly as the event-store write above: a
            // wedged audit backend must never crash or block the
            // conversation. `IAuditLog.Record` already swallows its own
            // store failures; this guard covers a composed sink that
            // throws or hangs on the way in.
            try
                let recordTask =
                    join.AuditLog.Record(AuditScope.shard scopeId, AuditSubject.system "AnswerVerifier", event)
                    |> Async.StartAsTask

                let timeoutTask = Task.Delay 5_000
                let! winner = Task.WhenAny(recordTask :> Task, timeoutTask) |> Async.AwaitTask

                if winner = (recordTask :> Task) then
                    // Best-effort: the conversation is unaffected by the row.
                    let! _ = recordTask |> Async.AwaitTask
                    ()
                else
                    logger.Warn
                        $"AI answer-verification audit row timed out (taskId={taskId}); record dropped, conversation unaffected."
            with ex ->
                logger.Warn
                    $"AI answer-verification audit row failed (taskId={taskId}): {ex.Message}. Record dropped; conversation unaffected."

            // Text rewrite by mode.
            let finalAnswer =
                match g.Mode with
                | AnswerGateOff -> answer
                | AnswerGateAnnotate -> appendUnverifiedFootnote answer verification
                | AnswerGateStrict -> withholdUnverifiedSentences answer verification

            return (finalAnswer, Some verification)
    }

/// The post-response verification stage over a turn without admitted passage
/// chunks: delegates to `runVerificationStageForTurnWithPassages` with `[]`.
let runVerificationStageForTurn
    (gate: AnswerGate option)
    (registry: Grounding.IMetricRegistry option)
    (turn: AnswerTurn)
    (answer: string)
    (metricsSink: IMetricsSink option)
    (eventStore: IEventStore option)
    (join: AnswerAuditJoin)
    (scopeId: string)
    (taskId: Guid)
    (conversationId: Guid)
    (providerName: string)
    (providerModel: string)
    (logger: ILogger)
    : Async<string * AnswerVerification option> =
    runVerificationStageForTurnWithPassages
        gate
        registry
        turn
        []
        answer
        metricsSink
        eventStore
        join
        scopeId
        taskId
        conversationId
        providerName
        providerModel
        logger

/// The verification stage over Facts alone: `runVerificationStageForTurn`
/// with no question, no references and no results to count.
let runVerificationStageWithScope
    (gate: AnswerGate option)
    (registry: Grounding.IMetricRegistry option)
    (facts: ScopedFact list)
    (answer: string)
    (metricsSink: IMetricsSink option)
    (eventStore: IEventStore option)
    (join: AnswerAuditJoin)
    (scopeId: string)
    (taskId: Guid)
    (conversationId: Guid)
    (providerName: string)
    (providerModel: string)
    (logger: ILogger)
    : Async<string * AnswerVerification option> =
    runVerificationStageForTurn
        gate
        registry
        (AnswerTurn.ofFacts facts)
        answer
        metricsSink
        eventStore
        join
        scopeId
        taskId
        conversationId
        providerName
        providerModel
        logger

/// The verification stage with the provenance join, over the turn's
/// retrieved facts alone (`scopedFacts sources`).
let runVerificationStageWithJoin
    (gate: AnswerGate option)
    (registry: Grounding.IMetricRegistry option)
    (sources: RetrievedSource list)
    (answer: string)
    (metricsSink: IMetricsSink option)
    (eventStore: IEventStore option)
    (join: AnswerAuditJoin)
    (scopeId: string)
    (taskId: Guid)
    (conversationId: Guid)
    (providerName: string)
    (providerModel: string)
    (logger: ILogger)
    : Async<string * AnswerVerification option> =
    runVerificationStageWithScope
        gate
        registry
        (scopedFacts sources)
        answer
        metricsSink
        eventStore
        join
        scopeId
        taskId
        conversationId
        providerName
        providerModel
        logger

/// The original entry point, preserved: the verification
/// stage with no provenance join. Delegates with `AnswerAuditJoin.none`,
/// so an existing call site records no typed audit row and behaves exactly
/// as it did (GP 11).
let runVerificationStage
    (gate: AnswerGate option)
    (registry: Grounding.IMetricRegistry option)
    (sources: RetrievedSource list)
    (answer: string)
    (metricsSink: IMetricsSink option)
    (eventStore: IEventStore option)
    (scopeId: string)
    (taskId: Guid)
    (conversationId: Guid)
    (providerName: string)
    (providerModel: string)
    (logger: ILogger)
    : Async<string * AnswerVerification option> =
    runVerificationStageWithJoin
        gate
        registry
        sources
        answer
        metricsSink
        eventStore
        AnswerAuditJoin.none
        scopeId
        taskId
        conversationId
        providerName
        providerModel
        logger
// ─── The deployment verification report's join source ────
//
// The report lives in `ToolUp.Platform.Server`, upstream of this
// assembly, so it cannot reach `provenanceChainHead` by reference
// without inverting the dependency graph (GP 1). Its seam is a thunk,
// and this is the adapter that fills it.
//
// **What the check actually establishes, stated precisely because the
// section's verdict is only worth its precision.** The join records, on
// one row, both the distinct fact ids an answer's verified figures cite
// AND the provenance head derived from exactly those ids. So the head
// RECOMPUTES from the ids on its own row, by the same function that
// derived it — and a row where it does not is a row whose join was
// written by something other than this code path.
//
// It is an internal-consistency check over recorded evidence, and it is
// not a claim that the answer was correct, that the cited facts were
// true, or that no answer went unrecorded. The report's own not-proved
// statements carry those bounds; this adapter's job is to be exactly as
// strong as the join it re-derives, and no stronger.

/// The wire `EventType` discriminators the join records answer
/// verifications under. BOTH are read: a flagged answer is still an
/// answer whose join must hold, and reading only the passing rows would
/// skip precisely the turns an assessor cares most about.
let private answerVerificationEventTypes = [ "AnswerVerificationPassed"; "AnswerVerificationFlagged" ]

/// Re-join one recorded answer-verification payload against the
/// provenance it names. `Ok ()` when the head recomputes (including the
/// honest `None`-for-no-facts case); `Error` describing the row when it
/// does not.
///
/// Pure and total — no I/O, no clock — so an auditor holding the exported
/// rows reaches the same verdict this process does.
let rejoinAnswerVerification (payload: AnswerVerificationPayload) : Result<unit, string> =
    // A row persisted before a field existed deserialises its list as
    // `null` on the STJ path, and a null F# list faults on every list
    // operation. Coerce before touching it.
    let citedFactIds =
        if isNull (box payload.CitedFactIds) then
            []
        else
            payload.CitedFactIds

    let recomputed = provenanceChainHead citedFactIds

    match recomputed, payload.ProvenanceChainHead with
    | Some computed, Some recorded when computed = recorded -> Ok()
    | None, None -> Ok()
    | Some computed, Some recorded ->
        Error(
            sprintf
                "task %O: the row records provenance head '%s' and its %d cited fact id(s) recompute to '%s'"
                payload.TaskId
                recorded
                citedFactIds.Length
                computed
        )
    | Some computed, None ->
        Error(
            sprintf
                "task %O: the row cites %d fact id(s) recomputing to '%s' and records no provenance head"
                payload.TaskId
                citedFactIds.Length
                computed
        )
    | None, Some recorded ->
        Error(sprintf "task %O: the row records provenance head '%s' and cites no fact id" payload.TaskId recorded)

/// The deployment verification report's answer-join source, over the
/// composed audit log.
///
/// Reads the recorded answer-verification rows for `scopeId` and
/// re-derives each row's provenance head from its own cited fact ids.
/// A deployment that composed the join but has served no
/// verified answer yet reports zero rows, which the report's section
/// renders as `Observed` rather than as a pass.
let deploymentVerificationSource
    (auditLog: IAuditLog)
    (scopeId: string)
    : unit -> Async<Result<AnswerJoinIntegrity, string>> =
    fun () -> async {
        let! rowSets =
            answerVerificationEventTypes
            |> List.map (fun eventType -> auditLog.GetAuditTrail(AuditScope.shard scopeId, None, Some eventType))
            |> Async.Parallel

        let payloads =
            rowSets
            |> Array.toList
            |> List.collect id
            |> List.choose (function
                | AIAudit(AnswerVerificationPassed p)
                | AIAudit(AnswerVerificationFlagged p) -> Some p
                | _ -> None)

        let results = payloads |> List.map rejoinAnswerVerification

        let mismatched =
            results
            |> List.choose (function
                | Error detail -> Some detail
                | Ok() -> None)

        let unanchored =
            payloads |> List.filter (fun p -> p.ProvenanceChainHead.IsNone) |> List.length

        return
            Ok {
                Rows = payloads.Length
                Rejoined = payloads.Length - mismatched.Length
                Mismatched = mismatched
                Unanchored = unanchored
            }
    }