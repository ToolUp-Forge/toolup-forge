// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform.Compose

open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs

open System
open System.Collections.Concurrent
open System.Globalization
open System.Text.RegularExpressions
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes

// ─── Grounded narratives — the seams ─────────────────────
//
// A deployment with a fact tier can ask the model for a narrative report
// and publish it ONLY if every number in it is a reference to a Fact. Four
// parts take part, and no package sees all four:
//
//   * the grounding gate — beside the fact tier, because only the fact
//     tier can say whether a Fact resolves, is current, may be disclosed
//     and has the value a narrative states for it;
//   * the generation run — beside the agent loop, because only the AI tier
//     can run the model with a chosen tool set;
//   * the scheduled-report trigger — beside the report producer registry;
//   * the data-arrival trigger — beside the reactive data-change seam.
//
// The types below are what joins them, declared here because every one of
// those packages references this assembly and none references another
// (the shape `IFactDisclosureGate` and `INarrativeIngestor` already take).
// They name Facts by id string and carry no fact-tier type.

/// What a declared citable reference resolves to (see
/// `ICitableReferenceKind`).
type CitableReferenceResolution =
    /// The reference is current. `Renderings` are the forms a narrative
    /// may state it as, its canonical rendering first; `Value` is its
    /// numeric value when it has one, so a stated figure is compared by
    /// number rather than by spelling.
    | CitableReferenceCurrent of renderings: string list * value: decimal option
    /// The scope holds no reference with this id.
    | CitableReferenceUnresolved
    /// The reference has been replaced; `supersededBy` names its successor
    /// when the kind knows it.
    | CitableReferenceSuperseded of supersededBy: string option
    /// The reference exists and the publishing surface may not disclose it.
    | CitableReferenceWithheld of policyRef: string

/// A kind of dated reference, other than a Fact, that a grounded narrative
/// may cite — a calendar event, a published price list, a filed document.
/// A deployment registers one per kind in DI; the gate resolves a span
/// reference written `<kind>:<id>` through the kind of that name and
/// refuses a kind nobody registered. Fact references are bare Fact ids and
/// never take this route.
///
/// GP 12 audit: identity by value (strings), async at the boundary, no
/// callbacks, no state between calls, no cross-scope ordering promise.
type ICitableReferenceKind =
    /// The kind's name — the prefix before the `:` in a reference. Letters,
    /// digits, `-` and `_`.
    abstract Kind: string
    /// Resolve one reference id (the part after the `:`) in `scopeId`, for
    /// `principal`.
    abstract Resolve: scopeId: string * principal: string * referenceId: string -> Async<CitableReferenceResolution>

/// A citable reference kind whose references are read only under a scope the
/// platform resolved: a store keyed on `ResolvedScope` cannot be read from a
/// scope id, so such a kind answers the plain `Resolve` with
/// `CitableReferenceUnresolved`. A reader holding the request's resolved scope
/// asks this face instead, naming the surface the figure was disclosed on:
/// the chat answer gate asks it for the references a turn's tools returned, at
/// the tool-result surface.
///
/// GP 12 audit: identity by value (strings and records), async at the
/// boundary, no callbacks, no state between calls.
type IScopedCitableReferenceKind =
    inherit ICitableReferenceKind

    /// Resolve one reference id (the part after the `:`) for `principal` in
    /// `scope`, judged for disclosure at `surface`.
    abstract ResolveIn:
        scope: ResolvedScope * principal: string * surface: FactEgressSurface * referenceId: string ->
            Async<CitableReferenceResolution>

/// Optional role on an `IScopedCitableReferenceKind` whose current references
/// carry the model run mode (`"promoted"`, `"frozen"`, `"extendedPreview"` or
/// `"refitPreview"`) that produced them, so a reader such as the chat answer
/// gate records the run mode on its verdict.
///
/// GP 12 audit: identity by value (strings and records), async at the
/// boundary, no callbacks, no state between calls.
type IModelledCitableReferenceKind =
    /// Resolve one reference id (the part after the `:`) for `principal` in
    /// `scope`, judged for disclosure and admitted run modes at `surface`,
    /// returning the resolution alongside the record's run-mode code when
    /// current.
    abstract ResolveWithRunModeIn:
        scope: ResolvedScope * principal: string * surface: FactEgressSurface * referenceId: string ->
            Async<CitableReferenceResolution * string option>

/// The names an authorised calculation is known by on both
/// sides of the seam. The fact tier declares the calculations, computes them
/// (the `calculate` tool) and re-derives every `calc:` reference at its gate;
/// the grounded run gives the model the tool and tells it to request a
/// derived figure rather than compute one. Neither package references the
/// other, so the two names live here.
[<RequireQualifiedAccess>]
module AuthorisedCalculation =
    /// The reference kind of an authorised calculation: a narrative cites one
    /// as `calc:<declaration>@<version>/<input fact id>/…/<content address>`.
    /// The fact tier resolves it itself, so a deployment never registers an
    /// `ICitableReferenceKind` of this name.
    [<Literal>]
    let ReferenceKind = NarrativeFacts.CitationRef.CalcKind

    /// The narrative tool the model requests a calculation with.
    [<Literal>]
    let ToolName = "calculate"

/// The names a declared forecast is known by on both sides of the seam, for
/// the reason `AuthorisedCalculation`'s are: the fact tier declares the
/// forecasts, computes them (the `forecast` tool) and fits every `fcst:`
/// reference again at its gate; the grounded run gives the model the tool
/// and tells it to request a forecast rather than compute one.
[<RequireQualifiedAccess>]
module DeclaredForecast =
    /// The reference kind of a declared forecast: a narrative cites one as
    /// `fcst:<declaration>@<version>/<series>/<range>/<horizon>/<as-of>/<content address>`.
    /// The fact tier resolves it itself, so a deployment never registers an
    /// `ICitableReferenceKind` of this name.
    [<Literal>]
    let ReferenceKind = NarrativeFacts.CitationRef.ForecastKind

    /// The narrative tool the model requests a forecast with.
    [<Literal>]
    let ToolName = "forecast"

    /// The kind a forecast's admission carries in a grounding certificate.
    [<Literal>]
    let AdmissionKind = "forecast"

/// What a door decides for one citation a narrative carries past it. Only
/// `Disclosable` admits; every other verdict withholds, so a door that cannot
/// judge a kind fails closed on it.
[<RequireQualifiedAccess>]
type CitationVerdict =
    /// The reference resolves and the surface may disclose it.
    | Disclosable
    /// The reference exists and the surface may not disclose it.
    | Withheld of policyRef: string
    /// The reference has been replaced; nothing judged the replaced figure.
    | Superseded
    /// The reference does not resolve.
    | Unresolved
    /// No resolver for the reference's kind is composed.
    | KindUncomposed of kind: string
    /// A session query commitment, and no session verifier is composed.
    | SessionVerifierUncomposed

/// The verifier of a session's query commitments
/// (`session:<session id>:<commitment>`). Optional: with none composed every
/// session citation is `SessionVerifierUncomposed`, so a narrative citing one
/// is refused at the knowledge-base commit and withheld at retrieval.
///
/// GP 12 audit: identity by value (strings and records), async at the
/// boundary, no callbacks, no state between calls.
type ISessionCitationVerifier =
    /// Judge the commitment `commitment` of session `sessionId` for
    /// `principal` in `scope` at `surface`.
    abstract Verify:
        scope: ResolvedScope * principal: string * surface: FactEgressSurface * sessionId: string * commitment: string ->
            Async<CitationVerdict>

/// The disclosure judgement of every kind a narrative cites, for the doors a
/// narrative passes after it is written: the knowledge-base commit and the
/// retrieval of the chunks it was indexed as. Each kind is judged by its own
/// authority — a Fact by the disclosure gate, a calculation or a forecast
/// derived again at the surface (a declassification routine honoured as the
/// derivation honours it), a published model output, a view point or a
/// knowledge passage read again for the principal. Registered by the fact tier
/// beside its grounding gate.
///
/// Laws: every citation asked about has exactly one verdict; a citation of a
/// kind the gate cannot judge is `KindUncomposed` (a session commitment
/// `SessionVerifierUncomposed`), never `Disclosable`.
///
/// GP 12 audit: identity by value (strings and records), async at the
/// boundary, no callbacks, no state between calls.
type ICitationDisclosureGate =
    /// Judge each of `citations` for `principal` in `scope` at `surface`.
    abstract Disclose:
        scope: ResolvedScope *
        principal: string *
        surface: FactEgressSurface *
        citations: NarrativeFacts.CitationRef list ->
            Async<Map<NarrativeFacts.CitationRef, CitationVerdict>>

/// Building, combining and reading citation verdicts.
[<RequireQualifiedAccess>]
module CitationDisclosure =

    /// The verdict of a citation whose kind no composed resolver judges.
    let uncomposed (citation: NarrativeFacts.CitationRef) : CitationVerdict =
        match citation with
        | NarrativeFacts.CitationRef.Session _ -> CitationVerdict.SessionVerifierUncomposed
        | other -> CitationVerdict.KindUncomposed(NarrativeFacts.CitationRef.kind other)

    /// The verdict of a citation where no gate is composed at all: a Fact has
    /// nothing to classify it and is admitted, as a deployment with no fact
    /// tier always admitted it (GP 13); every other kind fails closed.
    let ungated (citation: NarrativeFacts.CitationRef) : CitationVerdict =
        match citation with
        | NarrativeFacts.CitationRef.Fact _ -> CitationVerdict.Disclosable
        | other -> uncomposed other

    /// The verdict `verdicts` holds for `citation`; a citation the map does
    /// not hold is `Unresolved` (default-deny).
    let verdictFor
        (verdicts: Map<NarrativeFacts.CitationRef, CitationVerdict>)
        (citation: NarrativeFacts.CitationRef)
        : CitationVerdict =
        verdicts.TryFind citation |> Option.defaultValue CitationVerdict.Unresolved

    /// Why a citation was not admitted, naming its reference and any policy,
    /// never a value.
    let describe (citation: NarrativeFacts.CitationRef) (verdict: CitationVerdict) : string =
        let reference = NarrativeFacts.CitationRef.render citation

        match verdict with
        | CitationVerdict.Disclosable -> sprintf "%s (disclosable)" reference
        | CitationVerdict.Withheld policyRef -> sprintf "%s (policy %s)" reference policyRef
        | CitationVerdict.Superseded -> sprintf "%s (superseded)" reference
        | CitationVerdict.Unresolved -> sprintf "%s (does not resolve)" reference
        | CitationVerdict.KindUncomposed kind -> sprintf "%s (no resolver for kind '%s' is composed)" reference kind
        | CitationVerdict.SessionVerifierUncomposed -> sprintf "%s (no session verifier is composed)" reference

    /// The gate that judges Facts through `facts` and no other kind: what a
    /// composition holding a disclosure gate and no fact tier's citation gate
    /// judges with.
    let ofFactGate (facts: IFactDisclosureGate) : ICitationDisclosureGate =
        { new ICitationDisclosureGate with
            member _.Disclose(scope, principal, surface, citations) = async {
                let citations = List.distinct citations

                let factIds =
                    citations
                    |> List.choose (function
                        | NarrativeFacts.CitationRef.Fact id -> Some id
                        | _ -> None)

                let! verdicts =
                    match factIds with
                    | [] -> async.Return Map.empty
                    | ids -> facts.Check(scope, principal, surface, ids)

                return
                    citations
                    |> List.map (fun citation ->
                        citation,
                        match citation with
                        | NarrativeFacts.CitationRef.Fact id ->
                            match verdicts.TryFind id with
                            | Some FactDisclosable -> CitationVerdict.Disclosable
                            | Some(FactNotDisclosable policyRef) -> CitationVerdict.Withheld policyRef
                            | None -> CitationVerdict.Unresolved
                        | other -> uncomposed other)
                    |> Map.ofList
            }
        }

    /// `gate` with its session citations judged by `sessions` when one is
    /// composed; `gate` itself when none is.
    let withSessions
        (sessions: ISessionCitationVerifier option)
        (gate: ICitationDisclosureGate)
        : ICitationDisclosureGate =
        match sessions with
        | None -> gate
        | Some verifier ->
            { new ICitationDisclosureGate with
                member _.Disclose(scope, principal, surface, citations) = async {
                    let sessionCitations, others =
                        citations
                        |> List.distinct
                        |> List.partition (function
                            | NarrativeFacts.CitationRef.Session _ -> true
                            | _ -> false)

                    let! judged =
                        match others with
                        | [] -> async.Return Map.empty
                        | others -> gate.Disclose(scope, principal, surface, others)

                    let! verified =
                        sessionCitations
                        |> List.map (fun citation -> async {
                            match citation with
                            | NarrativeFacts.CitationRef.Session(sessionId, commitment) ->
                                let! verdict = verifier.Verify(scope, principal, surface, sessionId, commitment)
                                return citation, verdict
                            | other -> return other, uncomposed other
                        })
                        |> Async.Sequential

                    return verified |> Array.fold (fun acc (c, v) -> Map.add c v acc) judged
                }
            }

    /// Each of `citations` judged by `gate` in the scope paired with it, or
    /// `ungated` when no gate is composed.
    let judge
        (gate: (ICitationDisclosureGate * ResolvedScope) option)
        (principal: string)
        (surface: FactEgressSurface)
        (citations: NarrativeFacts.CitationRef list)
        : Async<Map<NarrativeFacts.CitationRef, CitationVerdict>> =
        async {
            match gate, List.distinct citations with
            | _, [] -> return Map.empty
            | None, citations -> return citations |> List.map (fun c -> c, ungated c) |> Map.ofList
            | Some(gate, scope), citations -> return! gate.Disclose(scope, principal, surface, citations)
        }

    /// The gate a door judges with over `services`: the composed citation
    /// gate, else the composed fact disclosure gate judging Facts alone
    /// (`ofFactGate`, so every other kind is `KindUncomposed`), else none.
    let composedIn (services: IServiceProvider) : ICitationDisclosureGate option =
        ServiceComposition.tryService<ICitationDisclosureGate> services
        |> Option.orElseWith (fun () ->
            ServiceComposition.tryService<IFactDisclosureGate> services
            |> Option.map ofFactGate)

    /// Each of `references` a fail-closed door withholds from `principal` at
    /// `surface`: the reference as the narrative writes it, its verdict, and
    /// why, naming the reference and any policy and never a value. The
    /// citations come in reference order, then the references that read as no
    /// citation. Only `Disclosable` serves:
    ///
    /// - with no gate (`gate = None`) nothing can clear a citation, so each is
    ///   `Withheld FactDisclosureVerdict.NoDisclosureGateRef`. Unlike `judge`,
    ///   whose ungated arm admits a Fact, this admits nothing without a gate;
    /// - a gate with no scope resolved to ask it in (`Some(gate, None)`) is not
    ///   asked, and every citation is `Unresolved`;
    /// - otherwise one `Disclose` call judges every distinct citation, and one
    ///   the gate gives no verdict for is `Unresolved` (`verdictFor`).
    ///
    /// A reference that reads as no citation is `Unresolved` whatever the gate.
    /// With nothing cited the answer is empty and the gate is not asked.
    let withheldIn
        (gate: (ICitationDisclosureGate * ResolvedScope option) option)
        (principal: string)
        (surface: FactEgressSurface)
        (references: string seq)
        : Async<(string * CitationVerdict * string) list> =
        async {
            let read =
                references
                |> Seq.distinct
                |> List.ofSeq
                |> List.map (fun reference -> reference, NarrativeFacts.CitationRef.tryParse reference)

            let cited =
                read
                |> List.choose (fun (reference, citation) -> citation |> Option.map (fun c -> reference, c))

            let! verdicts =
                match gate, List.map snd cited with
                | _, [] -> async.Return Map.empty
                | None, citations ->
                    citations
                    |> List.map (fun c -> c, CitationVerdict.Withheld FactDisclosureVerdict.NoDisclosureGateRef)
                    |> Map.ofList
                    |> async.Return
                | Some(gate, Some scope), citations -> gate.Disclose(scope, principal, surface, List.distinct citations)
                | Some(_, None), _ -> async.Return Map.empty

            let refused =
                cited
                |> List.choose (fun (reference, citation) ->
                    match verdictFor verdicts citation with
                    | CitationVerdict.Disclosable -> None
                    | verdict -> Some(reference, verdict, describe citation verdict))

            let unreadable =
                read
                |> List.filter (snd >> Option.isNone)
                |> List.map (fun (reference, _) ->
                    reference, CitationVerdict.Unresolved, sprintf "%s (not a reference of any citable kind)" reference)

            return refused @ unreadable
        }

    /// The policy ref the marker of a citation withheld with `verdict` names:
    /// the policy the gate gave, or why nothing could clear the citation.
    /// (`Disclosable` withholds nothing; it names itself.)
    let markerRef (verdict: CitationVerdict) : string =
        match verdict with
        | CitationVerdict.Withheld policyRef -> policyRef
        | CitationVerdict.Superseded -> "superseded"
        | CitationVerdict.Unresolved -> "unresolved"
        | CitationVerdict.KindUncomposed kind -> "no-resolver:" + kind
        | CitationVerdict.SessionVerifierUncomposed -> "no-session-verifier"
        | CitationVerdict.Disclosable -> "disclosable"

    /// The "Withheld values" section appended to a redacted document, worded
    /// in `wording` (`sdk.narrative.withheld.*`): it notes each withheld
    /// reference (a Fact by its id, any other citation as the narrative
    /// writes it, with the policy that withholds it) without ever carrying
    /// the value.
    let private withheldNote (wording: NarrativeNoteWording) (withheld: (string * string) list) : NarrativeSection = {
        Id = "withheld-values"
        Heading = NarrativeNoteWording.text wording "sdk.narrative.withheld.heading" []
        Subheading = None
        Elements =
            withheld
            |> List.map (fun (reference, policyRef) ->
                let key =
                    match NarrativeFacts.CitationRef.tryParse reference with
                    | Some(NarrativeFacts.CitationRef.Fact _) -> "sdk.narrative.withheld.fact"
                    | _ -> "sdk.narrative.withheld.citation"

                Callout(
                    Notice,
                    [
                        InlineSpan.Text(
                            NarrativeNoteWording.text wording key [ "reference", reference; "policy", policyRef ]
                        )
                    ]
                ))
    }

    /// `document` with each withheld `(reference, policyRef)` redacted to the
    /// policy-naming marker (`NarrativeFacts.redactDeniedFacts`) and the
    /// "Withheld values" note appended, worded in `wording`. Withholding
    /// nothing returns `document` unchanged. Every door that serves a
    /// narrative with its refused citations withheld and named builds the
    /// marker and the note here.
    let withhold
        (wording: NarrativeNoteWording)
        (withheld: (string * string) list)
        (document: NarrativeDocument)
        : NarrativeDocument =
        match withheld with
        | [] -> document
        | withheld ->
            let redacted = NarrativeFacts.redactDeniedFacts (Map.ofList withheld) document

            {
                redacted with
                    Sections = redacted.Sections @ [ withheldNote wording withheld ]
            }

/// A grounding certificate issued over a published grounded narrative: the
/// narrative id at its root and a `CitesFact` edge to every Fact it cites.
type NarrativeGroundingCertificate = {
    /// The narrative id the certificate is rooted at.
    Root: string
    /// Lowercase-hex SHA-256 over the certificate's canonical signed bytes
    /// — the identity the issuance log records it under.
    Digest: string
    /// The signing key the certificate names.
    KeyId: string
    IssuedAt: DateTimeOffset
    /// The Fact ids the certificate was issued over.
    CitedFactIds: string list
    /// The sealed certificate itself, in its open interchange JSON form, so
    /// a holder can verify it offline against the deployment's public key.
    /// The numbers the narrative states without a Fact, and why each was
    /// admitted, are inside its signed body (`grounding-certificate/v2`),
    /// which is the one place they are recorded.
    CertificateJson: string
}

/// The fact tier's face toward narratives: the grounding gate and the
/// certificate that records what a published narrative cites. Registered by
/// the fact tier whenever its store is composed; absent, the grounded run
/// refuses every narrative, because a gate it cannot consult is a gate that
/// would have failed open.
type INarrativeGroundingGate =
    /// Check `document` for publication at `surface` in `scopeId` as
    /// `principal`. Every numeric claim in the document's content must be a
    /// `Metric` span whose reference resolves to a current Fact (or a
    /// current declared reference) the surface may disclose, and whose
    /// stated value is that reference's value. A label in a key position —
    /// a table's header or row label, a grid's key, a chart's axis tick — is
    /// a key, not a claim, when it is a period or names the subject of the
    /// Facts beside it. Refusals name every offending span.
    abstract Check:
        scope: ResolvedScope * principal: string * surface: FactEgressSurface * document: NarrativeDocument ->
            Async<NarrativeGroundingVerdict>

    /// Issue a grounding certificate over a published narrative. `Error`
    /// carries the reason (for example, no signing substrate composed).
    abstract Certify:
        scope: ResolvedScope * principal: string * narrativeId: string * citedFactIds: string list ->
            Async<Result<NarrativeGroundingCertificate, string>>

/// The wording a grounded run's instruction was built from, as the gate reads
/// it: the narrative's prompt and each section's guidance, and the version
/// they were saved under (0 for the declaration).
type GroundingInstruction = {
    /// The wording version — 0 for the declaration, else the administrator's
    /// saved version in force.
    Version: int
    /// The narrative's prompt: the instruction in force for every section.
    Prompt: string
    /// Each section's guidance, by section id: the instruction in force for
    /// that section, beside the prompt.
    Guidance: Map<string, string>
}

/// Which narrative a grounding check judges, and the reference kinds
/// (`NarrativeCitation.ReferenceKind`) that narrative declares it may cite.
type GroundingNarrative = {
    /// The narrative run's key (`GroundedNarrativeDefinition.Key`), named on
    /// `GroundingOffenceReason.UndeclaredReferenceKind`.
    Key: string
    /// The reference kinds (`"fact"`, `"calc"`, `"fcst"`, `"view"`,
    /// `"knowledge"`, `"mfact"`, or a registered `ICitableReferenceKind.Kind`)
    /// this narrative may cite. Every other kind is refused by name.
    ReferenceKinds: Set<string>
}

/// What a grounding check is asked to admit beyond Fact references, and which
/// narrative's citable reference-kind boundary it enforces.
type GroundingCheckOptions = {
    /// The wording in force. A whole number in prose that the wording states
    /// counting the same thing ("the top three categories" when the wording
    /// asks for the top three categories) is admitted, cited as
    /// `instruction:<version>#<section id>`. `None` admits no such number.
    Instruction: GroundingInstruction option
    /// The repair loop's late stage: the model has been asked to cite or
    /// rephrase and could not. A whole number in prose that counts what the
    /// document itself lists is then admitted, cited as
    /// `structural-count:<location>`. Never set on a first draft.
    LateStage: bool
    /// The narrative being judged and the reference kinds it declares it may
    /// cite. `None` (`GroundingCheckOptions.none`, `INarrativeGroundingGate.Check`)
    /// checks a bare document against every registered kind on the gate.
    Narrative: GroundingNarrative option
}

module GroundingCheckOptions =
    /// No instruction, not the late stage, and no per-narrative reference-kind
    /// restriction: exactly the check `Check` makes.
    let none: GroundingCheckOptions = {
        Instruction = None
        LateStage = false
        Narrative = None
    }

/// The grammar both grounding gates read numbers with: a number a reader never
/// mistakes for a figure (a whole number and the noun it counts, which the
/// instruction echo and the structural count admit) and the calendar's period
/// labels. The narrative grounding gate and the chat answer gate both read it,
/// and neither package references the other, so it lives here.
[<RequireQualifiedAccess>]
module GroundingGrammar =

    /// English cardinals, scale words and multiplicatives. Ordinals
    /// ("first", "third") are left out on purpose: they order, they do not
    /// quantify. "one" is in: "one percent" is a figure, and refusing "one
    /// of the strongest weeks" costs a rewording, never a wrong number.
    let englishNumberWords: Set<string> =
        set [
            "zero"
            "one"
            "two"
            "three"
            "four"
            "five"
            "six"
            "seven"
            "eight"
            "nine"
            "ten"
            "eleven"
            "twelve"
            "thirteen"
            "fourteen"
            "fifteen"
            "sixteen"
            "seventeen"
            "eighteen"
            "nineteen"
            "twenty"
            "thirty"
            "forty"
            "fifty"
            "sixty"
            "seventy"
            "eighty"
            "ninety"
            "hundred"
            "hundreds"
            "thousand"
            "thousands"
            "million"
            "millions"
            "billion"
            "billions"
            "trillion"
            "dozen"
            "dozens"
            "percent"
            "twice"
            "double"
            "doubled"
            "triple"
            "tripled"
            "quadrupled"
            "halved"
        ]

    /// `s` with surrounding and repeated whitespace collapsed to single spaces.
    let collapseSpaces (s: string) : string =
        String.Join(" ", s.Split([| ' '; '\t'; ' ' |], StringSplitOptions.RemoveEmptyEntries))

    /// A period pattern, matched against the whole of a label, ignoring case.
    let periodPattern (pattern: string) : Regex =
        Regex(sprintf "^(?:%s)$" pattern, RegexOptions.CultureInvariant ||| RegexOptions.IgnoreCase)

    // ── Periods ─────────────────────────────────────────────────────

    let private year = @"(?:19|20|21)[0-9]{2}"
    let private isoWeek = @"(?:0?[1-9]|[1-4][0-9]|5[0-3])"

    /// The calendar periods written with a number the day forms below do not
    /// read: weeks, a numbered month, quarters and a year.
    let private calendarPatterns: Regex list =
        [
            sprintf @"%s-?W%s" year isoWeek // 2026-W32, 2026W32
            sprintf @"(?:W|Wk|Week) ?%s(?: %s)?" isoWeek year // W32, Week 32, Week 32 2026
            sprintf @"%s-(?:0[1-9]|1[0-2])" year // 2026-08
            sprintf @"%s[- ]?Q[1-4]" year // 2026-Q3, 2026 Q3
            sprintf @"Q[1-4](?:[- ]%s)?" year // Q3, Q3 2026, Q3-2026
            year // 2026
        ]
        |> List.map periodPattern

    let private dayForms = [| "yyyy-MM-dd"; "d MMM yyyy"; "d MMMM yyyy"; "MMM yyyy"; "MMMM yyyy" |]

    /// Is `label`, the whole of it, a period: a calendar day (`2026-08-03`,
    /// `3 Aug 2026`), an ISO week (`2026-W32`, `Week 32`), a month (`2026-08`,
    /// `August 2026`), a quarter (`2026-Q3`, `Q3 2026`), a year from 1900 to
    /// 2199, or a period `declared` names (each pattern matching the whole
    /// label)? Surrounding and repeated spaces are ignored. A free number
    /// (`1250`), a currency figure or a percentage is not a period, and
    /// neither is a calendar form written in any digits but ASCII (`W4٩`).
    let isPeriodLabel (declared: Regex list) (label: string) : bool =
        let l = if isNull label then "" else collapseSpaces label

        let whole (r: Regex) =
            let m = r.Match l
            m.Success && m.Index = 0 && m.Length = l.Length

        let calendarDay () =
            match DateTime.TryParseExact(l, dayForms, CultureInfo.InvariantCulture, DateTimeStyles.None) with
            | true, d -> d.Year >= 1900 && d.Year <= 2199
            | _ -> false

        l <> ""
        && (calendarDay ()
            || List.exists whole calendarPatterns
            || List.exists whole declared)

    // ── Numbers a reader never mistakes for a figure ────────────────

    /// One number stated in a run of text, as the two admissions read it.
    type NumberMention = {
        /// Its value when it is a WHOLE number (digits alone, or an English
        /// cardinal from zero to ninety-nine) and nothing marks it as a
        /// figure. `None` for a percentage, a currency amount, a fraction, a
        /// decimal, a signed or grouped figure, an ordinal, a scale word
        /// ("million") or a multiplicative ("doubled"): no admission reaches
        /// those.
        Whole: int option
        /// The words that follow it up to the end of its noun phrase,
        /// stopped by punctuation, another number, a function word or the
        /// fourth word, lower-cased and singularised. "three largest
        /// categories all fell" reads `["largest"; "category"]`.
        Following: string list
    }

    let private cardinals: Map<string, int> =
        [
            "zero"
            "one"
            "two"
            "three"
            "four"
            "five"
            "six"
            "seven"
            "eight"
            "nine"
            "ten"
            "eleven"
            "twelve"
            "thirteen"
            "fourteen"
            "fifteen"
            "sixteen"
            "seventeen"
            "eighteen"
            "nineteen"
        ]
        |> List.mapi (fun i w -> w, i)
        |> Map.ofList

    let private tens: Map<string, int> =
        [ "twenty"; "thirty"; "forty"; "fifty"; "sixty"; "seventy"; "eighty"; "ninety" ]
        |> List.mapi (fun i w -> w, (i + 2) * 10)
        |> Map.ofList

    /// A cardinal written in words: "seven", "forty", "twenty-one".
    let private cardinalValue (word: string) : int option =
        match word.Split '-' with
        | [| w |] ->
            match cardinals.TryFind w with
            | Some v -> Some v
            | None -> tens.TryFind w
        | [| t; u |] ->
            match tens.TryFind t, cardinals.TryFind u with
            | Some t, Some u when u >= 1 && u <= 9 -> Some(t + u)
            | _ -> None
        | _ -> None

    /// Words that end a noun phrase.
    let private phraseStops: Set<string> =
        set [
            "a"
            "all"
            "an"
            "and"
            "are"
            "as"
            "at"
            "be"
            "been"
            "both"
            "but"
            "by"
            "each"
            "for"
            "from"
            "had"
            "has"
            "have"
            "in"
            "into"
            "is"
            "its"
            "of"
            "on"
            "or"
            "over"
            "per"
            "than"
            "that"
            "the"
            "their"
            "these"
            "this"
            "those"
            "to"
            "was"
            "were"
            "which"
            "while"
            "who"
            "with"
        ]

    /// Nouns that make the number before them a currency amount.
    let private currencyNouns: Set<string> =
        set [
            "cent"
            "dollar"
            "euro"
            "franc"
            "penny"
            "pence"
            "pound"
            "rupee"
            "yen"
            "yuan"
        ]

    /// `word` lower-cased and read in the singular: "categories" is
    /// "category", "boxes" is "box", "markets" is "market"; "business" stays.
    let singular (word: string) : string =
        let w = word.ToLowerInvariant()

        if w.Length > 4 && w.EndsWith "ies" then
            w.Substring(0, w.Length - 3) + "y"
        elif
            w.Length > 4
            && (w.EndsWith "sses"
                || w.EndsWith "shes"
                || w.EndsWith "ches"
                || w.EndsWith "xes"
                || w.EndsWith "zes")
        then
            w.Substring(0, w.Length - 2)
        elif
            w.Length > 2
            && w.EndsWith "s"
            && not (w.EndsWith "ss")
            && not (w.EndsWith "us")
            && not (w.EndsWith "is")
        then
            w.Substring(0, w.Length - 1)
        else
            w

    /// Does `word`, in either number and any case, make a number beside it a
    /// currency amount ("pounds", "Euro", "pence")?
    let isCurrencyNoun (word: string) : bool = currencyNouns.Contains(singular word)

    let private tokenPattern =
        Regex(@"(?<num>\p{N}+)|(?<word>\p{L}+(?:[-'’]\p{L}+)*)|(?<other>\S)", RegexOptions.CultureInvariant)

    type private Token =
        | NumToken of text: string * start: int * finish: int
        | WordToken of text: string * start: int
        | OtherToken

    /// Every number `text` states, in order, with the index it starts at: each
    /// numeral run and each word of `numberWords`.
    let mentionsAt (numberWords: Set<string>) (text: string) : (int * NumberMention) list =
        if String.IsNullOrEmpty text then
            []
        else
            let tokens =
                tokenPattern.Matches(text)
                |> Seq.map (fun m ->
                    if m.Groups["num"].Success then
                        NumToken(m.Value, m.Index, m.Index + m.Length)
                    elif m.Groups["word"].Success then
                        WordToken(m.Value, m.Index)
                    else
                        OtherToken)
                |> Array.ofSeq

            let isNumberWord (word: string) =
                word.ToLowerInvariant().Split([| '-'; '\''; '’' |], StringSplitOptions.RemoveEmptyEntries)
                |> Array.exists numberWords.Contains

            let wordAt (k: int) =
                if k >= 0 && k < tokens.Length then
                    match tokens[k] with
                    | WordToken(w, _) -> Some w
                    | _ -> None
                else
                    None

            let following (i: int) : string list =
                let rec go j acc =
                    match wordAt j with
                    | Some w when
                        List.length acc < 4
                        && not (isNumberWord w)
                        && not (phraseStops.Contains(w.ToLowerInvariant()))
                        ->
                        go (j + 1) (singular w :: acc)
                    | _ -> List.rev acc

                go (i + 1) []

            // "3 percent", "three per cent", "40 pounds": a percentage or a
            // currency amount written with a word after it.
            let unitAfter (i: int) =
                match wordAt (i + 1) |> Option.map singular with
                | Some "percent" -> true
                | Some "per" -> wordAt (i + 2) |> Option.map singular = Some "cent"
                | Some noun -> currencyNouns.Contains noun
                | None -> false

            let charAt (k: int) =
                if k >= 0 && k < text.Length then Some text[k] else None

            // Digits joined to anything but space or ordinary punctuation are
            // a figure: "£40", "-3", "1,200", "3.5", "3%", "1/3", "3m", "3rd",
            // "Q3"; so are digits after a currency code ("GBP 40").
            let markedAsFigure (i: int) (start: int) (finish: int) =
                let joinedBefore =
                    match charAt (start - 1) with
                    | Some c -> Char.IsLetterOrDigit c || Char.IsSymbol c || "-−+.,/".Contains c
                    | None -> false

                let joinedAfter =
                    match charAt finish with
                    | Some c when Char.IsLetterOrDigit c || Char.IsSymbol c || "%‰/".Contains c -> true
                    | Some c when ".,".Contains c -> charAt (finish + 1) |> Option.exists Char.IsDigit
                    | _ -> false

                let currencyCode =
                    match wordAt (i - 1) with
                    | Some w -> w.Length = 3 && w |> Seq.forall Char.IsUpper
                    | None -> false

                joinedBefore || joinedAfter || currencyCode || unitAfter i

            tokens
            |> Array.mapi (fun i token ->
                match token with
                | NumToken(digits, start, finish) ->
                    let whole =
                        if
                            digits |> Seq.forall (fun c -> c >= '0' && c <= '9')
                            && not (markedAsFigure i start finish)
                        then
                            match Int32.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture) with
                            | true, v -> Some v
                            | _ -> None
                        else
                            None

                    Some(
                        start,
                        {
                            Whole = whole
                            Following = following i
                        }
                    )
                | WordToken(word, start) when isNumberWord word ->
                    Some(
                        start,
                        {
                            Whole =
                                if unitAfter i then
                                    None
                                else
                                    cardinalValue (word.ToLowerInvariant())
                            Following = following i
                        }
                    )
                | _ -> None)
            |> Array.choose id
            |> List.ofArray

    /// Every number `text` states, in order: each numeral run and each word of
    /// `numberWords`.
    let mentions (numberWords: Set<string>) (text: string) : NumberMention list =
        mentionsAt numberWords text |> List.map snd

    /// Does the instruction state `mention`'s number counting the same thing?
    /// Some number in `instruction` has the same whole value, and the last
    /// word of ITS noun phrase (the noun it counts) is among the words that
    /// follow `mention`: "the three largest categories" echoes "report on the
    /// top 3 categories"; "three markets" and "four categories" do not.
    let echoes (instruction: NumberMention list) (mention: NumberMention) : bool =
        match mention.Whole with
        | None -> false
        | Some value ->
            instruction
            |> List.exists (fun asked ->
                asked.Whole = Some value
                && (match List.tryLast asked.Following with
                    | Some noun -> List.contains noun mention.Following
                    | None -> false))

/// A grounding gate that also takes the wording in force and the repair
/// stage. The grounded run asks for this face and falls back to
/// `INarrativeGroundingGate.Check` — which admits neither number — on a gate
/// that does not offer it (`GroundingCheck.run`).
type IInstructedNarrativeGroundingGate =
    inherit INarrativeGroundingGate

    /// `Check`, with the numbers `options` admits. Under
    /// `GroundingCheckOptions.none` the verdict is `Check`'s.
    abstract CheckWith:
        scope: ResolvedScope *
        principal: string *
        surface: FactEgressSurface *
        document: NarrativeDocument *
        options: GroundingCheckOptions ->
            Async<NarrativeGroundingVerdict>

    /// Issue a grounding certificate over a published narrative whose
    /// verdict, under `options`, was `Grounded citations`. The gate checks
    /// `document` again under `options` and seals every number it admits
    /// without a Fact into the signed body, in document order, with where it
    /// sits. `Error` when the document no longer passes, when the admissions
    /// it finds are not the ones `citations` records, or when no certificate
    /// can be issued.
    abstract CertifyWith:
        scope: ResolvedScope *
        principal: string *
        surface: FactEgressSurface *
        narrativeId: string *
        document: NarrativeDocument *
        options: GroundingCheckOptions *
        citations: NarrativeCitation list ->
            Async<Result<NarrativeGroundingCertificate, string>>

module GroundingCheck =
    /// Check `document` through `gate` under `options`: through `CheckWith`
    /// when the gate offers it, else through `Check`, which admits no number
    /// without a Fact.
    let run
        (gate: INarrativeGroundingGate)
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (options: GroundingCheckOptions)
        (document: NarrativeDocument)
        : Async<NarrativeGroundingVerdict> =
        match gate with
        | :? IInstructedNarrativeGroundingGate as instructed ->
            instructed.CheckWith(scope, principal, surface, document, options)
        | _ -> gate.Check(scope, principal, surface, document)

module GroundingCertification =
    /// Certify `document`, published as `narrativeId` after `gate` returned
    /// `Grounded citations` under `options`: through `CertifyWith` when the
    /// gate offers it, so every admission is sealed into the signed body.
    /// A gate that does not offer it checked through `Check`, which admits
    /// nothing without a Fact, so it certifies the Fact ids alone; handed
    /// admissions it could not have made, it refuses rather than seal a
    /// certificate that leaves them out.
    let run
        (gate: INarrativeGroundingGate)
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (options: GroundingCheckOptions)
        (narrativeId: string)
        (document: NarrativeDocument)
        (citations: NarrativeCitation list)
        : Async<Result<NarrativeGroundingCertificate, string>> =
        match gate with
        | :? IInstructedNarrativeGroundingGate as instructed ->
            instructed.CertifyWith(scope, principal, surface, narrativeId, document, options, citations)
        | _ ->
            match NarrativeCitation.admissions citations with
            | [] -> gate.Certify(scope, principal, narrativeId, NarrativeCitation.factIds citations)
            | admitted -> async {
                return
                    Error(
                        sprintf
                            "the gate cannot sign admissions, and the narrative cites %d (%s)"
                            (List.length admitted)
                            (admitted |> List.map _.Reference |> String.concat ", ")
                    )
              }

/// One section of a grounded narrative's shape. The heading is the
/// deployment's, never the model's; `Guidance` tells the model what the
/// section's prose should cover.
type GroundedSectionShape = {
    Id: string
    Heading: string
    Guidance: string
}

/// What a grounded run's projections are built under: the
/// run's resolved scope, the principal it reads and publishes as, the
/// surface its narrative is checked at, and the run's request context.
///
/// `Request` is the context the model's fact tools read through: the
/// resolved scope carried (never minted), the principal as the request's
/// user, over the run's own DI scope. It is the gated fact reader: a
/// projection reads facts through the fact tier's per-request API over it
/// (`FactBrowseHandler.factBrowseApi context.Request`), so every point it
/// reads has passed the disclosure gate for the narrative's principal, and
/// a withheld point arrives marked as withheld rather than as a number. The
/// type names no fact-tier type, like every seam in this file. Valid only
/// while the projection it is handed to runs.
type GroundedProjectionContext = {
    /// The scope the run reads and publishes in, as the platform resolved it.
    Scope: ResolvedScope
    /// The definition's principal: the actor every read is judged for.
    Principal: string
    /// The surface the narrative is checked at.
    Surface: FactEgressSurface
    /// The run's request context — the gated fact reader.
    Request: Microsoft.AspNetCore.Http.HttpContext
}

/// One projection a grounded run's model asked for: the
/// request's `kind` and the request itself, the JSON object the model wrote.
/// The run reads nothing else of it; the builder registered for the kind
/// does. It names what to draw and carries no number.
type GroundedProjectionRequest = {
    /// The request's `kind`, lower-cased; empty when it names none.
    Kind: string
    /// The request object as the model wrote it.
    Json: string
}

/// Builds the elements one requested projection draws, under
/// the run's projection context. `Error` names why the request cannot be
/// drawn; the run refuses that request on its audit row and publishes the
/// rest. Whatever it builds is checked by the grounding gate before it is
/// published, so a builder cannot put an ungrounded number on the page.
type GroundedRequestBuilder =
    GroundedProjectionContext -> GroundedProjectionRequest -> Async<Result<NarrativeElement list, string>>

/// How a grounded run answers a draft the gate refused: it repairs the draft
/// while the repair makes progress, then publishes what is grounded and
/// reports the rest.
///
/// A repair round sends the model the gate's offences in the same
/// conversation, splices the elements it rewrites into the draft, and
/// re-checks the WHOLE document. A round is progress when the offence set
/// shrinks, or keeps its size with different members. The loop stops at
/// the first of: no offence left, `MaxRoundsWithoutProgress` rounds in a
/// row without progress, `MaxRepairRounds` rounds, or the run's model calls
/// reaching `MaxRunTokens`. What is still refused then is withheld from the
/// published report, with a note naming each withheld claim's place and
/// reason, never its value — when `PublishGroundedRemainder` is set.
/// Otherwise the run is refused, as a run that is not repaired always was.
type GroundedRepairPolicy = {
    /// The most repair rounds a run takes. `0` repairs nothing.
    MaxRepairRounds: int
    /// Consecutive rounds without progress after which the loop stops.
    MaxRoundsWithoutProgress: int
    /// The most tokens (prompt plus output, as the provider reports them)
    /// the run's model calls may spend before the loop stops; `None` sets no
    /// budget. A provider that reports no usage never reaches it.
    MaxRunTokens: int64 option
    /// Whether a run that ends with offences publishes its grounded
    /// remainder. `false` refuses the whole narrative instead.
    PublishGroundedRemainder: bool
}

module GroundedRepairPolicy =
    /// Repair up to twelve rounds, stop after three without progress or at
    /// half a million tokens, and publish the grounded remainder.
    let defaults: GroundedRepairPolicy = {
        MaxRepairRounds = 12
        MaxRoundsWithoutProgress = 3
        MaxRunTokens = Some 500_000L
        PublishGroundedRemainder = true
    }

    /// No repair, and a refusal on the first offence: the behaviour of a run
    /// before the repair loop existed.
    let refuseOnOffence: GroundedRepairPolicy = {
        defaults with
            MaxRepairRounds = 0
            PublishGroundedRemainder = false
    }

/// What the repair loop did for a published narrative: the rounds it took
/// and the claims it withheld, each as the gate refused it. A narrative the
/// gate passed whole withholds nothing.
type GroundedRepairSummary = {
    /// Repair rounds taken; `0` when the first draft passed.
    Rounds: int
    /// The claims withheld from the published narrative, as the gate
    /// reported them.
    Withheld: GroundingOffence list
}

module GroundedRepairSummary =
    /// A narrative published whole after `rounds` repair rounds.
    let complete (rounds: int) : GroundedRepairSummary = { Rounds = rounds; Withheld = [] }

    /// Whether the narrative was published whole.
    let isComplete (summary: GroundedRepairSummary) : bool = List.isEmpty summary.Withheld

    /// The id of the section a narrative published with claims withheld
    /// carries its withheld-claims note as. A reader of the published
    /// document, which never sees the run's summary, recognises such a
    /// narrative by it.
    [<Literal>]
    let WithheldSectionId = "withheld-claims"

    /// The warning a job that published with withheld claims carries: the
    /// count, the rounds and each claim with its reason.
    let warning (summary: GroundedRepairSummary) : string =
        sprintf
            "published with %d claim(s) withheld after %d repair round(s): %s"
            (List.length summary.Withheld)
            summary.Rounds
            (summary.Withheld |> List.map GroundingOffence.describe |> String.concat "; ")

/// A registered grounded narrative run — what a deployment declares. The
/// SDK holds the registry and names no report (GP 9): the deployment says
/// which runs exist, and both triggers address a run by its `Key`.
///
/// **Stateless between invocations** (GP 12 rule 4): `Project` and every
/// request builder derive their result from the context they are handed
/// plus whatever the deployment closed over at registration.
type GroundedNarrativeDefinition = {
    /// Stable key both triggers address the run by.
    Key: string
    DisplayName: string
    /// The module the published narrative is attributed to.
    ModuleId: string
    PageRoute: string option
    /// The principal the run reads facts and publishes as.
    Principal: string
    /// The document title. Structure, not prose: the model never writes it.
    Title: string
    /// What the report is for — the instruction the model works from.
    Prompt: string
    /// The metric ids whose facts the narrative is written from. The prompt
    /// names them to the model, and the data-arrival trigger enqueues the
    /// run when a fact of one of them is invalidated. Empty means the run
    /// reacts to no data change.
    DependsOnMetrics: string list
    Sections: GroundedSectionShape list
    /// The deterministic projections — tables — built from Facts by
    /// deployment code (for example `NarrativeFromData`'s fact-bearing
    /// grids), keyed by section id, under the run's projection context
    /// (`withProjection` adapts a scope-id form). They are
    /// appended after the section's prose, before any requested projection,
    /// and checked by the same gate.
    Project: GroundedProjectionContext -> Async<Result<(string * NarrativeElement list) list, string>>
    /// The builders for the projections the model may
    /// request, by request kind. Empty (the default) means the model is
    /// told nothing of projections and a request it writes anyway is
    /// refused as an unregistered kind.
    RequestBuilders: Map<string, GroundedRequestBuilder>
    /// Whether the model is told it may write a hypothesis
    /// marked as conjecture. A conjecture renders as a labelled callout
    /// and carries no figure; whether or not this is set, a conjecture the
    /// model writes is rendered so, never as plain prose. Off by default.
    AllowsConjecture: bool
    /// Tags the published narrative carries, beside the ones the run adds
    /// itself (`GroundedNarrativeTags.published`).
    Tags: string list
    /// The egress surface the narrative is checked for.
    Surface: FactEgressSurface
    /// How a refused draft is repaired and what is published when the
    /// repair stops (`GroundedRepairPolicy.defaults` unless set with
    /// `withRepairPolicy`).
    RepairPolicy: GroundedRepairPolicy
    /// The address each run's narrative is published under, computed by the
    /// deployment under the run's projection context when the run STARTS,
    /// before the model drafts anything: a run that a later delivery
    /// overtakes keeps the address it started with. The narrative carries
    /// it as the tag `GroundedNarrativeTags.addressed`, which a declared
    /// page reads by a route capture. `None` (the default) publishes under
    /// no address; `Error`, or a blank address, fails the run before the
    /// model is called (`withAddress`).
    Address: (GroundedProjectionContext -> Async<Result<string, string>>) option
    /// The reference kinds (`NarrativeCitation.ReferenceKind`) this narrative
    /// may cite. Defaults to `GroundedNarrativeDefinition.defaultReferenceKinds`
    /// (observed Facts, calculations, forecasts and views derived from observed
    /// Facts, and context-only knowledge passages — excluding published model
    /// outputs `"mfact"` and custom `ICitableReferenceKind`s unless declared
    /// with `withCitableReferenceKinds` or `withReferenceKinds`).
    ReferenceKinds: Set<string>
}

/// The tags a grounded run publishes its narrative under, and the
/// spellings a reader selects it by: `grounded`, the run's own tag, and
/// the addressed tag when the run computed an address.
[<RequireQualifiedAccess>]
module GroundedNarrativeTags =
    /// The tag every narrative of run `key` carries.
    let run (key: string) = "grounded-run:" + key

    /// The tag the narrative of run `key` published under `address` carries.
    let addressed (key: string) (address: string) = run key + "@" + address

    /// What a run of `key` publishes under: the declared `tags`, then
    /// `grounded`, the run's tag and, with an address, the addressed tag.
    let published (key: string) (tags: string list) (address: string option) : string list =
        tags
        @ [ "grounded"; run key ]
        @ (address |> Option.map (addressed key) |> Option.toList)
        |> List.distinct

module GroundedNarrativeDefinition =
    let private cleanKinds (kinds: string seq) : Set<string> =
        kinds
        |> Seq.map (fun k -> if isNull k then "" else k.Trim())
        |> Seq.filter (fun k -> k <> "")
        |> Set.ofSeq

    /// The reference kinds a definition that states none may cite by default:
    /// observed Facts (`"fact"`), calculations (`"calc"`), forecasts (`"fcst"`)
    /// and view slices (`"view"`) derived from observed Facts, and context-only
    /// knowledge passages (`"knowledge"`, which ground no figure). Published
    /// model outputs (`"mfact"`) and custom `ICitableReferenceKind`s are not in
    /// the default and must be declared per narrative.
    let defaultReferenceKinds: Set<string> =
        set [
            NarrativeCitation.FactKind
            AuthorisedCalculation.ReferenceKind
            DeclaredForecast.ReferenceKind
            NarrativeFacts.CitationRef.ViewKind
            NarrativeCitation.KnowledgeKind
        ]

    /// A definition with no projections, no metric dependencies, no tags,
    /// admitting `defaultReferenceKinds`, checked at the narrative-publication
    /// surface.
    let create
        (key: string)
        (displayName: string)
        (moduleId: string)
        (principal: string)
        (title: string)
        (prompt: string)
        (sections: GroundedSectionShape list)
        : GroundedNarrativeDefinition =
        {
            Key = key
            DisplayName = displayName
            ModuleId = moduleId
            PageRoute = None
            Principal = principal
            Title = title
            Prompt = prompt
            DependsOnMetrics = []
            Sections = sections
            Project = fun _ -> async { return Ok [] }
            RequestBuilders = Map.empty
            AllowsConjecture = false
            Tags = []
            Surface = FactNarrativePublication
            RepairPolicy = GroundedRepairPolicy.defaults
            Address = None
            ReferenceKinds = defaultReferenceKinds
        }

    /// Repair and publish under `policy` instead of
    /// `GroundedRepairPolicy.defaults`. **Sets** the policy.
    let withRepairPolicy (policy: GroundedRepairPolicy) (definition: GroundedNarrativeDefinition) = {
        definition with
            RepairPolicy = policy
    }

    let dependingOn (metricIds: string list) (definition: GroundedNarrativeDefinition) = {
        definition with
            DependsOnMetrics = metricIds
    }

    /// Deterministic projections from the scope id alone — the form that
    /// predates the projection context, kept for the projections that need
    /// nothing else.
    let withProjection
        (project: string -> Async<Result<(string * NarrativeElement list) list, string>>)
        (definition: GroundedNarrativeDefinition)
        =
        {
            definition with
                Project = fun context -> project context.Scope.ScopeId
        }

    /// Deterministic projections built under the run's
    /// projection context, so they can read facts through its gated
    /// request (see `GroundedProjectionContext`).
    let withProjectionContext
        (project: GroundedProjectionContext -> Async<Result<(string * NarrativeElement list) list, string>>)
        (definition: GroundedNarrativeDefinition)
        =
        { definition with Project = project }

    /// Let the model request projections of `kind`, built by
    /// `builder`. The run then tells the model the request form and the
    /// registered kinds; registering a kind again replaces its builder.
    let withRequestBuilder (kind: string) (builder: GroundedRequestBuilder) (definition: GroundedNarrativeDefinition) = {
        definition with
            RequestBuilders = definition.RequestBuilders |> Map.add (kind.Trim().ToLowerInvariant()) builder
    }

    /// Tell the model it may write a hypothesis, marked as
    /// conjecture (see `AllowsConjecture`).
    let withConjecture (definition: GroundedNarrativeDefinition) = {
        definition with
            AllowsConjecture = true
    }

    let withTags (tags: string list) (definition: GroundedNarrativeDefinition) = { definition with Tags = tags }

    /// Publish each run's narrative under the address `address` computes
    /// when the run starts (see `Address`): a briefing addressed by the day
    /// it is for, whatever day it is published on. **Sets** the address.
    let withAddress
        (address: GroundedProjectionContext -> Async<Result<string, string>>)
        (definition: GroundedNarrativeDefinition)
        =
        {
            definition with
                Address = Some address
        }

    /// Admit `kinds` (for example `[ ModelledFactCitation.ReferenceKind ]` or a
    /// deployment `ICitableReferenceKind.Kind`) alongside
    /// `defaultReferenceKinds`. **Sets** the additional citable reference kinds
    /// over `defaultReferenceKinds`.
    let withCitableReferenceKinds (kinds: string list) (definition: GroundedNarrativeDefinition) = {
        definition with
            ReferenceKinds = Set.union defaultReferenceKinds (cleanKinds kinds)
    }

    /// **Sets** the exact reference kinds this narrative may cite alongside
    /// observed Facts (`"fact"`, which every grounded narrative admits), so a
    /// deployment can also exclude `"calc"`, `"fcst"`, `"view"`, or
    /// `"knowledge"` on a report restricted to raw observed Facts.
    let withReferenceKinds (kinds: string list) (definition: GroundedNarrativeDefinition) = {
        definition with
            ReferenceKinds = cleanKinds kinds |> Set.add NarrativeCitation.FactKind
    }

    /// Whether `definition` admits citations of `kind`
    /// (`NarrativeCitation.ReferenceKind`).
    let admitsReferenceKind (kind: string) (definition: GroundedNarrativeDefinition) : bool =
        let normalized = if isNull kind then "" else kind.Trim()
        definition.ReferenceKinds.Contains normalized

    /// The definition with an administrator's wording in place
    /// of the declared wording: `prompt` replaces `Prompt`, and each
    /// `(section id, guidance)` pair replaces that section's `Guidance`.
    /// Nothing else moves: the key, the title, the section ids, headings and
    /// order, the metrics, the projections, the principal and the surface
    /// all stay the declaration's, and the grounding rules the run appends
    /// are not part of a definition at all. A section the definition does
    /// not declare, or one named twice, is refused by name and nothing is
    /// applied.
    let reword
        (prompt: string)
        (guidance: (string * string) list)
        (definition: GroundedNarrativeDefinition)
        : Result<GroundedNarrativeDefinition, string> =
        let declared = definition.Sections |> List.map _.Id |> Set.ofList
        let named = guidance |> List.map fst

        let undeclared = named |> List.filter (declared.Contains >> not) |> List.distinct

        let repeated =
            named |> List.countBy id |> List.filter (fun (_, n) -> n > 1) |> List.map fst

        if not (List.isEmpty undeclared) then
            Error(
                sprintf
                    "grounded narrative '%s' declares no section %s; its sections are %s"
                    definition.Key
                    (undeclared |> List.map (sprintf "'%s'") |> String.concat ", ")
                    (definition.Sections
                     |> List.map (fun s -> sprintf "'%s'" s.Id)
                     |> String.concat ", ")
            )
        elif not (List.isEmpty repeated) then
            Error(
                sprintf
                    "grounded narrative '%s': section %s is given guidance more than once"
                    definition.Key
                    (repeated |> List.map (sprintf "'%s'") |> String.concat ", ")
            )
        else
            let byId = Map.ofList guidance

            Ok {
                definition with
                    Prompt = prompt
                    Sections =
                        definition.Sections
                        |> List.map (fun shape ->
                            match byId.TryFind shape.Id with
                            | Some text -> { shape with Guidance = text }
                            | None -> shape)
            }

module GroundingInstruction =
    /// The wording `definition` carries, saved as `version` (0 for the
    /// declaration).
    let ofDefinition (version: int) (definition: GroundedNarrativeDefinition) : GroundingInstruction = {
        Version = version
        Prompt = definition.Prompt
        Guidance = definition.Sections |> List.map (fun s -> s.Id, s.Guidance) |> Map.ofList
    }

[<RequireQualifiedAccess>]
module GroundingNarrative =
    /// The narrative key and admitted reference kinds of `definition`.
    let ofDefinition (definition: GroundedNarrativeDefinition) : GroundingNarrative = {
        Key = definition.Key
        ReferenceKinds = definition.ReferenceKinds
    }

/// Compose-time registry of grounded narrative runs. Written during
/// composition, read by both triggers thereafter; the same posture as the
/// report producer registry, including refusing a contested key.
type GroundedNarrativeRegistry() =
    let definitions =
        ConcurrentDictionary<string, GroundedNarrativeDefinition>(StringComparer.Ordinal)

    /// Register a run. `Error` names both claimants when the key is taken.
    member _.Register(definition: GroundedNarrativeDefinition) : Result<unit, string> =
        if definitions.TryAdd(definition.Key, definition) then
            Ok()
        else
            let existing = definitions[definition.Key]

            Error(
                $"grounded narrative key '{definition.Key}' is already registered by '{existing.DisplayName}'; "
                + $"'{definition.DisplayName}' cannot also claim it"
            )

    member _.TryResolve(key: string) : GroundedNarrativeDefinition option =
        match definitions.TryGetValue key with
        | true, definition -> Some definition
        | _ -> None

    /// Every registered run, ordered by key.
    member _.Definitions: GroundedNarrativeDefinition list =
        definitions.Values |> Seq.sortBy _.Key |> List.ofSeq

    /// The runs that react to a change in any of `metricIds`.
    member this.DependentOn(metricIds: string list) : GroundedNarrativeDefinition list =
        let changed = Set.ofList metricIds

        this.Definitions
        |> List.filter (fun d -> d.DependsOnMetrics |> List.exists changed.Contains)

/// One fact a move names, as it stands when the run starts. A move is named
/// by the trigger and run later, so the fact it named may have been
/// superseded in between; the run is told which, and never handed a stale
/// fact as the figure.
[<RequireQualifiedAccess>]
type GroundedNarrativeMoveFact =
    /// Still the head of its lineage: the figure the trigger saw.
    | Current of factId: string
    /// Superseded since the trigger named it. `head` is its lineage's head
    /// when the run started, the fact that now states the figure.
    | Restated of factId: string * head: string
    /// No longer readable in the run's scope, so nothing states the figure.
    | Withdrawn of factId: string
    /// A derived figure, which no one fact states: a sum of cells, or a ratio of
    /// two sums, at the period starting `period`. The run reads the cells it is
    /// derived from through its tools.
    | Derived of period: DateTime

/// One subject a tolerance trigger saw move beyond its tolerance, by the
/// facts that say so. It carries no figure: the run reads each figure
/// through its fact tools, under the fact's disclosure stance.
type GroundedNarrativeMove = {
    /// The declared fact table whose commit asked the question.
    Table: string
    /// The figure that moved: a scalar metric, or a figure derived from one,
    /// named as the trigger names it ("revenue summed to region").
    Metric: string
    /// The subject's path, joined by `>`.
    Subject: string
    /// The fact, or the derived figure's period, the move is measured from.
    From: GroundedNarrativeMoveFact
    /// The newest fact, or the derived figure's newest period: what moved.
    To: GroundedNarrativeMoveFact
}

/// One request to run a registered grounded narrative.
type GroundedNarrativeRequest = {
    RunKey: string
    /// The scope the run reads, publishes and indexes in. A RESOLVED scope,
    /// because the model reads facts through the request-path fact tools,
    /// which take only a scope the platform resolved — a job
    /// passes its `JobContext.Scope`. The anonymous scope is refused: it
    /// holds only what was asserted anonymously, so a run over it could
    /// cite nothing a reader cares about.
    Scope: ResolvedScope
    /// The access context the model provider is resolved under. `None`
    /// (what both triggers pass) resolves it under the scope the run
    /// CARRIES: a team scope as a member of that team, a user
    /// scope as that user (`AccessContext.forConfigScope`), so the AI key
    /// configured at the scope that triggered the run is the key that funds
    /// it. Only a scope that names no team or user — which holds no AI
    /// configuration of its own — resolves as the definition's principal.
    /// Either way the definition's principal stays the actor the narrative
    /// is read, checked, certified and indexed as.
    Access: AccessContext option
    /// What started the run (`"report-subscription"`, `"data-arrival"`, …),
    /// recorded on the audit event.
    Trigger: string
    /// What moved, when a tolerance trigger started the run: each subject
    /// beyond its tolerance. The run names them in the model's instruction,
    /// by fact id. Empty for every other trigger, and the instruction is
    /// then the one a run given no moves always had, byte for byte.
    Moves: GroundedNarrativeMove list
}

/// What one grounded run did.
type GroundedNarrativeOutcome =
    /// The narrative passed the gate and was published. `Indexed` is the
    /// knowledge-base commit's outcome (`None` when no knowledge base is
    /// composed); `Certificate` is the grounding certificate, or why none
    /// could be issued. `Repair` says whether it was published whole or
    /// with claims withheld, and how many repair rounds it took; the
    /// document is what was published, withheld-claims note included.
    /// `Audit` is `Ok` when every audit row of the run was written;
    /// otherwise it says which were not. A narrative whose row is missing is
    /// published all the same, so a caller that requires the record reads
    /// this member.
    | GroundedNarrativePublished of
        narrativeId: NarrativeId *
        document: NarrativeDocument *
        citations: NarrativeCitation list *
        indexed: NarrativeIngestOutcome option *
        certificate: Result<NarrativeGroundingCertificate, string> *
        repair: GroundedRepairSummary *
        audit: Result<unit, string>
    /// The narrative failed the gate and was NOT published. Every offending
    /// claim is named, and the refusal is on the audit trail unless `Audit`
    /// says which of the run's rows were not written.
    | GroundedNarrativeRefused of offences: GroundingOffence list * audit: Result<unit, string>
    /// The run could not produce a narrative to check — no such run, no
    /// gate, no provider, no scope, or model output that is not the
    /// narrative format. Nothing was published; this is on the audit trail
    /// too.
    | GroundedNarrativeFailed of reason: string
    /// The run's scope holds no AI provider it may use under the
    /// deployment's funding policy — no key configured there, a key for a
    /// provider the deployment does not offer, or a strict bring-your-own-
    /// key policy with nothing brought. Nothing was generated or
    /// published. Unlike `GroundedNarrativeFailed` this does not pass by
    /// waiting: another attempt resolves the same configuration the same
    /// way, so a trigger treats it as permanent. `reason` says what is
    /// missing; the failure is on the audit trail as a failed row whose
    /// outcome is `unfunded`.
    | GroundedNarrativeUnfunded of reason: string
    /// The model was still writing the narrative when a provider call
    /// reached the run's call budget. Nothing was published.
    /// Like `GroundedNarrativeUnfunded` this does not pass by waiting:
    /// another attempt over the same facts meets the same budget, and each
    /// attempt is a paid, partial model call — so a trigger treats it as
    /// permanent. `reason` names the budget and how a deployment raises it;
    /// the failure is on the audit trail as a failed row whose outcome is
    /// `over-budget`.
    | GroundedNarrativeOverBudget of reason: string

module GroundedNarrativeOutcome =
    /// What a description adds when the run's audit is incomplete.
    let private unrecorded (audit: Result<unit, string>) : string =
        match audit with
        | Ok() -> ""
        | Error lost -> "; " + lost

    /// One-paragraph description, for a subscription's last-run outcome or
    /// a log line.
    let describe (outcome: GroundedNarrativeOutcome) : string =
        match outcome with
        | GroundedNarrativePublished(id, _, citations, _, certificate, repair, audit) ->
            let cert =
                match certificate with
                | Ok c -> sprintf "certificate %s" c.Digest
                | Error reason -> sprintf "no certificate (%s)" reason

            let withheld =
                if GroundedRepairSummary.isComplete repair then
                    ""
                else
                    sprintf
                        "; %d claim(s) withheld after %d repair round(s)"
                        (List.length repair.Withheld)
                        repair.Rounds

            sprintf
                "published narrative %O citing %d reference(s); %s%s%s"
                id
                (List.length citations)
                cert
                withheld
                (unrecorded audit)
        | GroundedNarrativeRefused(offences, audit) ->
            let claims = offences |> List.map GroundingOffence.describe |> String.concat "; "
            sprintf "refused, %d ungrounded claim(s): %s%s" (List.length offences) claims (unrecorded audit)
        | GroundedNarrativeFailed reason -> sprintf "failed: %s" reason
        | GroundedNarrativeUnfunded reason -> sprintf "unfunded: no usable AI provider for the run's scope: %s" reason
        | GroundedNarrativeOverBudget reason -> sprintf "over budget: %s" reason

    /// The job result of a grounded run's outcome — the one place a narrative
    /// job decides whether another attempt is worth paying for, so the
    /// data-arrival and the regeneration handlers cannot disagree.
    let toJobResult (outcome: GroundedNarrativeOutcome) : JobResult =
        match outcome with
        // Published with claims withheld, or with an audit row missing: the
        // job did its work, and either is a warning the jobs view shows, not
        // a failure. A retry would publish a second narrative.
        | GroundedNarrativePublished(repair = repair; audit = audit) ->
            let warnings = [
                if not (GroundedRepairSummary.isComplete repair) then
                    GroundedRepairSummary.warning repair
                match audit with
                | Ok() -> ()
                | Error lost -> lost
            ]

            if List.isEmpty warnings then
                Success
            else
                SuccessWithWarning(String.concat "; " warnings)
        // A refusal is a decision, recorded on the audit trail by the run;
        // another attempt over the same facts would refuse again.
        | GroundedNarrativeRefused _ -> PermanentFailure(describe outcome)
        // A failure to produce a narrative (a provider outage, unparseable
        // model output) may not recur.
        | GroundedNarrativeFailed _ -> TransientFailure(describe outcome)
        // A scope with no usable AI key has none on the next
        // attempt either: retrying would spend the backoff and publish
        // nothing.
        | GroundedNarrativeUnfunded _ -> PermanentFailure(describe outcome)
        // A reply cut at the run's call budget is cut at the
        // same budget next time, and each attempt is a paid, partial model
        // call: permanent, naming how to raise it.
        | GroundedNarrativeOverBudget _ -> PermanentFailure(describe outcome)

/// The generation run (seam:GroundedNarrativeRun). Implemented beside the
/// agent loop; both triggers call it.
///
/// GP 12 audit: the request is a value, the one method is async, no state
/// is held between calls.
type IGroundedNarrativeRun =
    abstract Run: request: GroundedNarrativeRequest -> Async<GroundedNarrativeOutcome>

/// A run started in two steps, optional beside `IGroundedNarrativeRun`:
/// first everything a run settles without reading a fact (its definition,
/// gate and scope, and the AI provider the deployment's funding policy
/// admits there), then the run itself, given its moves. A trigger that reads
/// facts to make its request starts the run first, so a run that cannot be
/// funded ends before any fact is read. A run that does not implement it is
/// asked nothing early and runs as before.
type IGroundedNarrativeStart =
    /// `Error` is the outcome of a run that ended before reading a fact, its
    /// audit row written unless its reason says otherwise
    /// (`GroundedNarrativeUnfunded` when the scope holds no provider the
    /// funding policy admits). `Ok` finishes the
    /// run, on the provider just resolved, with the moves it is given; the
    /// rest of the request is `request`. `Start` then the moves is `Run`.
    abstract Start:
        request: GroundedNarrativeRequest ->
            Async<Result<GroundedNarrativeMove list -> Async<GroundedNarrativeOutcome>, GroundedNarrativeOutcome>>

/// The audit trail's vocabulary for grounded runs. Every run that reaches
/// the gate records exactly one outcome row (published, refused or failed),
/// and a repaired run one `RepairRoundType` row per round beside it.
module GroundedNarrativeEvents =
    [<Literal>]
    let SourceModule = "_narratives"

    [<Literal>]
    let PublishedType = "GroundedNarrativePublished"

    [<Literal>]
    let RefusedType = "GroundedNarrativeRefused"

    [<Literal>]
    let FailedType = "GroundedNarrativeFailed"

    /// One repair round of a run whose draft the gate refused: the offences
    /// in and out, whether it made progress, and the tokens spent so far.
    /// Written beside — never instead of — the run's one outcome row.
    [<Literal>]
    let RepairRoundType = "GroundedNarrativeRepairRound"