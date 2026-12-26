// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform.Compose

open System
open ToolUp.Platform

open ToolUp.Platform.Narrative

/// A deployment's merged translations on the server: the SDK's seed
/// (`I18nDefaults.sdkTranslations`) with every table the deployment adds over
/// it, the server-side counterpart of the table the client's `I18n.provider`
/// mounts. A deployment registers one in its services
/// (`ServerApp.addServiceConfig`) to word what the server writes for a reader
/// in its own locales; with none registered the seed alone is read (GP 11).
/// The same table is the one the translation-coverage validator
/// (`I18nCoverage.validator`) audits.
type DeploymentTranslations = {
    /// The seed with the deployment's tables merged over it.
    Translations: Translations
}

/// Building and reading `DeploymentTranslations`.
[<RequireQualifiedAccess>]
module DeploymentTranslations =
    /// `translations` merged over the SDK's seed (`Translations.merge`): the
    /// deployment's wording wins per key and locale, and a key it does not
    /// word keeps the seed's.
    let over (translations: Translations) : DeploymentTranslations = {
        Translations = Translations.merge I18nDefaults.sdkTranslations translations
    }

    /// The SDK's seed alone: what a deployment registering none reads.
    let sdk: DeploymentTranslations = over Translations.empty

    /// The translations registered in `services`, else `sdk`.
    let composedIn (services: IServiceProvider) : DeploymentTranslations =
        ServiceComposition.tryService<DeploymentTranslations> services
        |> Option.defaultValue sdk

/// What the notes a door writes into a narrative it serves are worded in:
/// the deployment's translations, the reader's locale, and the locale a key
/// the reader's locale does not word falls back to (the deployment's default
/// locale), exactly as the catalogue's lookup falls back
/// (`Translations.lookupOrKey`: the locale, its language, the fallback, then
/// the key itself), so a note is never dropped and never blank.
type NarrativeNoteWording = {
    /// The deployment's merged translations.
    Translations: Translations
    /// The reader's locale.
    Locale: LocaleCode
    /// The deployment's default locale.
    Fallback: LocaleCode
}

/// Building `NarrativeNoteWording` for a door, and wording a note line.
[<RequireQualifiedAccess>]
module NarrativeNoteWording =
    /// The text `key` reads in the wording's locale, each `{name}`
    /// placeholder replaced by its value (`ApiError.applyPlaceholders`, the
    /// catalogue's placeholder convention), so a translation may place the
    /// values in any order.
    let text (wording: NarrativeNoteWording) (key: TranslationKey) (values: (string * string) list) : string =
        ApiError.applyPlaceholders
            (Translations.lookupOrKey wording.Translations wording.Locale (Some wording.Fallback) key)
            (Map.ofList values)

    let private resolverIn (services: IServiceProvider) : ILocaleResolver =
        ServiceComposition.tryService<ILocaleResolver> services
        |> Option.defaultWith ToolUp.Platform.Config.LocaleResolver.create

    /// The wording for `reader` over the translations and the locale resolver
    /// composed in `services` (`DeploymentTranslations.composedIn`; the
    /// SDK's default resolver when none is). The reader's locale is the
    /// resolver's answer for `reader` and the request's `Accept-Language`
    /// header (`None`: no request in hand); the fallback is its answer for
    /// `reader` with no header, which for the default resolver is the
    /// deployment's default locale. No platform-config snapshot reaches a
    /// door, so the resolver is handed an empty one.
    let forReader
        (services: IServiceProvider)
        (reader: AccessContext)
        (acceptLanguage: string option)
        : NarrativeNoteWording =
        let resolver = resolverIn services
        let fallback = resolver.Resolve(Map.empty, reader, None)

        {
            Translations = (DeploymentTranslations.composedIn services).Translations
            Locale =
                match acceptLanguage with
                | Some header when not (String.IsNullOrWhiteSpace header) ->
                    resolver.Resolve(Map.empty, reader, Some header)
                | _ -> fallback
            Fallback = fallback
        }

    /// Where the notes `wording` words read otherwise than in the deployment's
    /// default locale, the locale they read in: for each note key (the
    /// catalogue's `sdk.narrative.*` family), the first locale the
    /// translations hold whose text is the one the wording reads, joined with
    /// commas when the keys read in more than one. `None` when every note reads
    /// as it does in the default locale, as a locale the translations do not
    /// word does. Only a locale the translations hold is ever named, never the
    /// reader's own, so the answers are as few as the table's locales, and two
    /// wordings with the same answer word every note alike.
    let wordedIn (wording: NarrativeNoteWording) : string option =
        let keys =
            wording.Translations
            |> Map.keys
            |> Seq.filter _.StartsWith("sdk.narrative.", StringComparison.Ordinal)
            |> List.ofSeq

        let readIn (locale: LocaleCode) : string option list =
            keys
            |> List.map (fun key ->
                match
                    Translations.tryLookup wording.Translations locale (Some wording.Fallback) key,
                    Map.tryFind key wording.Translations
                with
                | Some text, Some perLocale ->
                    perLocale
                    |> Map.tryFindKey (fun _ worded -> worded = text)
                    |> Option.map LocaleCode.value
                | _ -> None)

        let read = readIn wording.Locale

        if read = readIn wording.Fallback then
            None
        else
            match List.distinct read with
            | [ Some single ] -> Some single
            | _ -> read |> List.map (Option.defaultValue "-") |> String.concat "," |> Some

    /// The `Accept-Language` header `request` carries; `None` when it carries
    /// none.
    let acceptLanguageOf (request: Microsoft.AspNetCore.Http.HttpRequest) : string option =
        match request.Headers.AcceptLanguage.ToString() with
        | "" -> None
        | header -> Some header

    /// The wording of a read with no reader in hand, such as a scheduled
    /// run: the deployment's default locale over `services`.
    let forDeployment (services: IServiceProvider) : NarrativeNoteWording =
        forReader services (AccessContext.unresolved "NarrativeNoteWording") None

/// The fact tier's lineage-head read, for a door serving a narrative: which
/// of the facts it cites are no longer the head of their lineage. Filled by
/// the fact tier over its store's existing supersession-chain read and
/// registered with the store; absent (no fact tier composed), nothing is
/// known superseded and nothing is flagged (GP 13).
///
/// GP 12 audit: identity by value (a resolved scope, strings), async at the
/// boundary, no callbacks, no state between calls; the scope is the shard
/// key, so a fact another scope holds is never read.
type IFactLineageHeads =
    /// Of `factIds`, each one `scope` holds that is no longer the head of its
    /// lineage, mapped to the head (`None` when the lineage has none to name).
    /// A fact that is still its lineage's head, and one the scope does not
    /// hold, is absent from the map.
    abstract Superseded: scope: ResolvedScope * factIds: string list -> Async<Map<string, string option>>

/// Stale-narrative discovery over the narrative store.
///
/// Given a set of fact ids known to be superseded, enumerate the
/// committed narratives visible to a scope that cite any of them, and
/// return each with its staleness flags. Discovery / flagging only (plan
/// D4): a superseded fact never rewrites a narrative — it makes the
/// staleness a queryable annotation the surface (UI, an AI tool, an audit
/// sweep) can act on.
///
/// `IFactStore` is deliberately *not* a dependency here — this stays in
/// the platform tier, decoupled from the fact companion (GP 1). The caller
/// holds the fact store, resolves each superseded fact's lineage head
/// (`IFactStore.QuerySupersessionChain`), and passes the resulting
/// `superseded id → superseding id option` map in; the walk itself is a
/// pure application of `NarrativeFacts.staleFlags` over the store's
/// entries.
module NarrativeSupersession =

    /// The narratives visible to `scopeId` (newest first, up to `limit`)
    /// that cite at least one superseded fact, each paired with its
    /// staleness flags. `supersededBy` maps a superseded fact id to the id
    /// that superseded it (the lineage's current head), or `None` when the
    /// caller doesn't know the head. An empty map short-circuits to `[]`
    /// (no fact-store round-trips, no per-entry reads).
    ///
    /// When `store` implements `IIndexedNarrativeStaleQuery`, answers in a
    /// single indexed query without per-entry full-document reads; otherwise
    /// falls back to `List` followed by `Get` per entry so every
    /// `INarrativeStore` implementation stays supported.
    let findStaleNarratives
        (store: INarrativeStore)
        (scopeId: string)
        (limit: int)
        (supersededBy: Map<string, string option>)
        : Async<(NarrativeEntryInfo * NarrativeFacts.StaleNarrativeFlag list) list> =
        async {
            if Map.isEmpty supersededBy || limit <= 0 then
                return []
            else
                match store with
                | :? IIndexedNarrativeStaleQuery as indexed ->
                    return! indexed.FindStaleNarratives(scopeId, limit, supersededBy)
                | _ ->
                    let! infos = store.List(scopeId, limit)

                    let! flagged =
                        infos
                        |> List.map (fun info -> async {
                            let! entry = store.Get(scopeId, info.Id)

                            match entry with
                            | Some e ->
                                match NarrativeFacts.staleFlags supersededBy e.Document with
                                | [] -> return None
                                | flags -> return Some(info, flags)
                            | None -> return None
                        })
                        |> Async.Sequential

                    return flagged |> Array.toList |> List.choose id
        }

    /// The staleness flags of `document` as a door serving it in `scope`
    /// reads them: each Fact it cites that `heads` reports superseded, with
    /// the head that superseded it. A reference in `withheld` is never asked
    /// about and never flagged: the door did not serve its figure, so there is
    /// no served figure to call stale. A document citing no other Fact asks
    /// nothing.
    let staleIn
        (heads: IFactLineageHeads)
        (scope: ResolvedScope)
        (withheld: Set<string>)
        (document: NarrativeDocument)
        : Async<NarrativeFacts.StaleNarrativeFlag list> =
        async {
            let asked =
                NarrativeFacts.factRefs document
                |> Set.filter (fun reference ->
                    not (withheld.Contains reference)
                    && (match NarrativeFacts.CitationRef.tryParse reference with
                        | Some(NarrativeFacts.CitationRef.Fact _) -> true
                        | _ -> false))

            if Set.isEmpty asked then
                return []
            else
                let! superseded = heads.Superseded(scope, Set.toList asked)

                return
                    NarrativeFacts.staleFlags
                        (superseded |> Map.filter (fun factId _ -> asked.Contains factId))
                        document
        }

    /// The "Restated figures" section appended to a flagged document, worded
    /// in `wording` (`sdk.narrative.restated.*`): it notes each superseded
    /// fact the document cites and, when known, the fact that now states the
    /// figure, by id, never by value.
    let private restatedNote
        (wording: NarrativeNoteWording)
        (flags: NarrativeFacts.StaleNarrativeFlag list)
        : NarrativeSection =
        {
            Id = "restated-figures"
            Heading = NarrativeNoteWording.text wording "sdk.narrative.restated.heading" []
            Subheading = None
            Elements =
                flags
                |> List.map (fun flag ->
                    let text =
                        match flag.SupersededByFactId with
                        | Some head ->
                            NarrativeNoteWording.text wording "sdk.narrative.restated.withHead" [
                                "fact", flag.SupersededFactId
                                "head", head
                            ]
                        | None ->
                            NarrativeNoteWording.text wording "sdk.narrative.restated.noHead" [
                                "fact", flag.SupersededFactId
                            ]

                    Callout(Notice, [ InlineSpan.Text text ]))
        }

    /// `document` with each citation `flags` names flagged stale, worded in
    /// `wording`: the span's stated value marked
    /// (`sdk.narrative.restated.marker`, `NarrativeFacts.markStale`) and the
    /// "Restated figures" note appended. The narrative is still served, and no
    /// flag returns `document` unchanged.
    let flag
        (wording: NarrativeNoteWording)
        (flags: NarrativeFacts.StaleNarrativeFlag list)
        (document: NarrativeDocument)
        : NarrativeDocument =
        match flags with
        | [] -> document
        | flags ->
            let marked =
                NarrativeFacts.markStale
                    (NarrativeNoteWording.text wording "sdk.narrative.restated.marker" [])
                    flags
                    document

            {
                marked with
                    Sections = marked.Sections @ [ restatedNote wording flags ]
            }

    /// Retrieval-time admission decision for one cited reference at transaction
    /// time `AsOf`, separated from supersession/restatement notices.
    [<RequireQualifiedAccess>]
    type BitemporalCitationVerdict =
        /// The originally cited reference resolves and is disclosable to the
        /// caller; if superseded at or before `AsOf`, the passage is kept and
        /// annotated via `CitationStalenessSnapshot`.
        | Admitted
        /// The reference is withheld, unresolved, or of an uncomposed kind, so
        /// any passage citing it must be dropped.
        | Denied of reason: string

    /// Batched result of bitemporal citation disclosure and supersession
    /// inspection at optional transaction time `AsOf`.
    type BitemporalCitationInspection = {
        /// Per-citation admission decision for the retrieving caller.
        Verdicts: Map<NarrativeFacts.CitationRef, BitemporalCitationVerdict>
        /// Pure seven-kind DAG snapshot at `AsOf` for computing per-chunk or
        /// per-document `NarrativeFacts.RestatementNotice` annotations.
        Snapshot: NarrativeFacts.CitationStalenessSnapshot
    }

    /// Additive capability interface implemented alongside
    /// `ICitationDisclosureGate` (for example by `FactNarrativeGroundingGate`)
    /// to resolve bitemporal Fact supersession chains, disclosure-gated head
    /// renderings, and transitive `Calc`/`Forecast`/`ModelledFact`/`View`/`Knowledge`/`Session` staleness.
    type IBitemporalCitationInspector =
        /// Inspect `citations` for `principal` in `scope` at `surface` and
        /// optional transaction timestamp `asOf`.
        abstract Inspect:
            scope: ResolvedScope *
            principal: string *
            surface: VectorKnowledgeTypes.FactEgressSurface *
            asOf: DateTimeOffset option *
            citations: NarrativeFacts.CitationRef list ->
                Async<BitemporalCitationInspection>

    /// Evaluate structured `RestatementNotice` annotations for `document` at
    /// optional transaction timestamp `asOf` using `inspector`, skipping any
    /// reference in `withheld`.
    let restatementsIn
        (inspector: IBitemporalCitationInspector)
        (scope: ResolvedScope)
        (principal: string)
        (surface: VectorKnowledgeTypes.FactEgressSurface)
        (asOf: DateTimeOffset option)
        (withheld: Set<string>)
        (document: NarrativeDocument)
        : Async<NarrativeFacts.RestatementNotice list> =
        async {
            let citations =
                NarrativeFacts.CitationStaleness.citationsInDocument document
                |> List.filter (fun c -> not (withheld.Contains(NarrativeFacts.CitationRef.render c)))

            if citations.IsEmpty then
                return []
            else
                let! inspection = inspector.Inspect(scope, principal, surface, asOf, citations)
                let asOfTicks = asOf |> Option.map (fun d -> d.ToUniversalTime().Ticks)

                return NarrativeFacts.CitationStaleness.evaluateCitations asOfTicks inspection.Snapshot citations
        }

    /// Internal differential-testing bridge forwarding `NarrativeFacts.TransitiveStalenessKernel`
    /// and pure `withheld`-filtered document restatement evaluation to `ToolUp.Platform.Tests`
    /// over public `ToolUp.Platform.Core` types without altering the public API surface.
    module internal TransitiveStalenessBridge =

        open NarrativeFacts.TransitiveStalenessKernel

        let roundtripClosedDocument (doc: NarrativeDocument) : NarrativeDocument =
            doc |> toClosedDocument |> ofClosedDocument

        let isBmpWhitespace (c: char) : bool = isBmpWhitespace c
        let isComponentSeparator (c: char) : bool = isComponentSeparator c
        let componentReferencesKernel (value: string) : string list = componentReferencesKernel value

        let tryParseCitationRefKernel (reference: string) : NarrativeFacts.CitationRef option =
            tryParseCitationRefKernel reference

        let renderCitationRefKernel (citation: NarrativeFacts.CitationRef) : string = renderCitationRefKernel citation

        let factRefsInDocumentKernel (doc: NarrativeDocument) : string list =
            doc |> toClosedDocument |> factRefsInDocumentKernel

        let componentRefsInDocumentKernel (doc: NarrativeDocument) : string list =
            doc |> toClosedDocument |> componentRefsInDocumentKernel

        let unmaskedRefsInDocumentKernel (denied: Map<string, string>) (doc: NarrativeDocument) : string list =
            unmaskedRefsInDocumentKernel (toDeniedEntries denied) (toClosedDocument doc)

        let citationsInDocumentKernel (doc: NarrativeDocument) : NarrativeFacts.CitationRef list =
            doc |> toClosedDocument |> citationsInDocumentKernel

        let redactDeniedFactsKernel (denied: Map<string, string>) (doc: NarrativeDocument) : NarrativeDocument =
            redactDeniedFactsKernel (toDeniedEntries denied) (toClosedDocument doc)
            |> ofClosedDocument

        let reachableFactIdsKernel
            (snapshot: NarrativeFacts.CitationStalenessSnapshot)
            (citations: NarrativeFacts.CitationRef list)
            : string list =
            let closed = toClosedSnapshot snapshot
            reachableFactIdsKernel closed.DerivedInputs citations

        let resolveEffectiveHeadKernel
            (asOfTicks: int64 option)
            (snapshot: NarrativeFacts.CitationStalenessSnapshot)
            (startFactId: string)
            : NarrativeFacts.BitemporalFactNode option =
            let closed = toClosedSnapshot snapshot
            resolveEffectiveHeadKernel asOfTicks closed.Facts startFactId

        let evaluateCitationsKernel
            (asOfTicks: int64 option)
            (snapshot: NarrativeFacts.CitationStalenessSnapshot)
            (citations: NarrativeFacts.CitationRef list)
            : NarrativeFacts.RestatementNotice list =
            evaluateCitationsKernel asOfTicks (toClosedSnapshot snapshot) citations

        let isStaleAtKernel
            (asOfTicks: int64 option)
            (snapshot: NarrativeFacts.CitationStalenessSnapshot)
            (citations: NarrativeFacts.CitationRef list)
            : bool =
            isStaleAtKernel asOfTicks (toClosedSnapshot snapshot) citations

        let evaluateDocumentKernel
            (asOfTicks: int64 option)
            (snapshot: NarrativeFacts.CitationStalenessSnapshot)
            (doc: NarrativeDocument)
            : NarrativeFacts.RestatementNotice list =
            evaluateDocumentKernel asOfTicks (toClosedSnapshot snapshot) (toClosedDocument doc)

        let restatementsInKernel
            (withheld: string list)
            (asOfTicks: int64 option)
            (snapshot: NarrativeFacts.CitationStalenessSnapshot)
            (doc: NarrativeDocument)
            : NarrativeFacts.RestatementNotice list =
            let closedSnap = toClosedSnapshot snapshot

            let citations =
                citationsInDocumentKernel doc
                |> List.filter (fun c -> not (List.contains (renderCitationRefKernel c) withheld))

            if List.isEmpty citations then
                []
            else
                NarrativeFacts.TransitiveStalenessKernel.evaluateCitationsKernel asOfTicks closedSnap citations