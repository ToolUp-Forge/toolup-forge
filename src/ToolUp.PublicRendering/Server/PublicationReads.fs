// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.PublicRendering

open System
open System.Text.Json
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose

// ─── Publication reads ───────────────────────────────────────────────
//
// A `Publication` page serves readers who are not app users the
// PUBLISHING scope's content. Two things live here, both keyed off that
// scope rather than the reader's:
//
//   1. `PublicationAudit` — the audit row every publication decision
//      writes: who read (or was refused), which publishing scope, which
//      page, what was served. Rows are written to `IEventStore` under the
//      publishing scope, so the publishing team's own trail answers "who
//      read our reports"; a confined reader refused on a page that is not
//      a publication is recorded under `_platform`.
//   2. `PublicationRead.latestNarrative` — the latest narrative a tagged
//      run published in the publishing scope, and `narrativeById`, the one
//      stored there under an id, read only after the page's audience admits
//      the reader. Every citation it carries, of every kind, is judged at
//      `FactNarrativePublication`, and the narrative is served with each one
//      the gate does not clear withheld and named: replaced by the marker
//      naming its policy, listed in the "Withheld values" note, and carried
//      beside the served narrative (`CitationDisclosure.withhold`, the
//      withholding every narrative door shares). With no gate composed every
//      citation is withheld so, and the narrative is still served.
//   3. `PublicationRead.flagStale` — each Fact the served narrative states a
//      figure for that has since been superseded, flagged stale: the span's
//      value marked and the "Restated figures" note appended
//      (`NarrativeSupersession.flag`), the narrative still served. A withheld
//      citation is never flagged. The `…In` reads apply it whenever the fact
//      tier's `IFactLineageHeads` is composed.
//   4. `PublicationRead.recentIn` — a latest page's list of the run's recent
//      narratives, through the same audience decision, read under the
//      publishing scope with a bounded read and audited (`listed`).
//
// The reader never gains the publishing scope: nothing here hands it an
// `AccessContext` for that scope. The read is the SDK's, made on the
// reader's behalf, for one page, with every outcome audited.

/// One audit row of a publication decision. Identity by value (GP 12).
type PublicationAuditRow = {
    /// The reader's user id (`AccessContext.UserId`).
    ReaderId: string
    /// The scope whose content the page reads; `""` when a confined reader
    /// was refused a page that is not a publication.
    PublishingScope: string
    /// The page slug.
    Slug: string
    /// A page decision: `served` | `refused`. A narrative read: `read`
    /// (served, nothing withheld) | `withheld` (served, some citation
    /// withheld) | `nothing-published`. A latest page's list of the run's
    /// recent narratives: `listed`.
    Outcome: string
    /// The narrative served, when there was one.
    NarrativeId: string option
    /// Why, for a refusal or a withholding — the withheld citations and
    /// their policies or reasons, never a value.
    Detail: string option
}

module PublicationAudit =
    /// The `SourceModule` of every publication audit row.
    [<Literal>]
    let SourceModule = "_publication"

    /// A publication page was served to a reader (the page decision).
    [<Literal>]
    let ServedType = "PublicationServed"

    /// A publication's narrative was read for a reader, under the publishing
    /// scope — or the run had published nothing there yet.
    [<Literal>]
    let NarrativeReadType = "PublicationNarrativeRead"

    /// A signed-in principal was refused a publication page — or, as a
    /// publication reader, any page that is not one of its publications.
    [<Literal>]
    let RefusedType = "PublicationRefused"

    /// The narrative was served with a citation it carries withheld and
    /// named, because it is not disclosable at `FactNarrativePublication` or
    /// no gate is composed to clear it.
    [<Literal>]
    let WithheldType = "PublicationWithheld"

    /// A latest publication page listed its run's recent narratives for a
    /// reader, under the publishing scope: the pages it listed, never what
    /// any narrative says.
    [<Literal>]
    let ListedType = "PublicationNarrativesListed"

    let private jsonOptions = JsonSerializerOptions(JsonSerializerDefaults.Web)

    let private eventTypeOf (row: PublicationAuditRow) =
        match row.Outcome with
        | "refused" -> RefusedType
        | "withheld" -> WithheldType
        | "listed" -> ListedType
        | "read"
        | "nothing-published" -> NarrativeReadType
        | _ -> ServedType

    /// Write `row` to `events`, under the publishing scope (or `_platform`
    /// when the row names none). Best-effort, as every audit write on a
    /// request path is: a store failure never fails the read it records,
    /// and no store composed records nothing.
    let record (events: IEventStore option) (row: PublicationAuditRow) : Async<unit> = async {
        match events with
        | None -> return ()
        | Some store ->
            try
                do!
                    EventStore.writeOrRaise store {
                        Id = Guid.NewGuid()
                        OccurredAt = DateTime.UtcNow
                        ScopeId =
                            if String.IsNullOrWhiteSpace row.PublishingScope then
                                ScopeKey.PlatformContainer
                            else
                                row.PublishingScope
                        SourceModule = SourceModule
                        EventType = eventTypeOf row
                        Payload = JsonSerializer.Serialize(row, jsonOptions)
                    }
            with _ ->
                ()
    }

    /// The `IEventStore` composed in `services`, if any.
    let eventsIn (services: IServiceProvider) : IEventStore option =
        match services.GetService(typeof<IEventStore>) with
        | :? IEventStore as e -> Some e
        | _ -> None

    /// Whether a page decision is one this audit records: any decision on a
    /// `Publication` page, and any decision for a publication reader. An
    /// anonymous request carries no reader identity, so its `401` challenge
    /// is not recorded (it is the sign-in redirect, not a refusal of a
    /// reader); every other app page decision is out of scope here. An
    /// anonymous request whose credential the identity provider refused is
    /// recorded, with the refusal's class, by the page gate's 401
    /// (`SurfaceEnforcement.recordRefusedCredential`), not here: it names no
    /// reader either.
    let concerns (access: AccessContext) (audience: PageAudience) : bool =
        AccessContext.isAuthenticated access
        && (AccessContext.isPublicationReader access
            || (match audience with
                | PageAudience.Publication _ -> true
                | _ -> false))

    /// The audit row of a page decision (`AudienceGate.evaluate`'s verdict
    /// on `audience` for `access`).
    let pageRow (access: AccessContext) (slug: string) (audience: PageAudience) (decision: AudienceDecision) = {
        ReaderId = access.UserId
        PublishingScope =
            match audience with
            | PageAudience.Publication a -> a.PublishingScope
            | _ -> ""
        Slug = slug
        Outcome =
            match decision with
            | AudienceDecision.Allow -> "served"
            | AudienceDecision.RequireAuthentication
            | AudienceDecision.Forbidden -> "refused"
        NarrativeId = None
        Detail =
            match decision, audience with
            | AudienceDecision.Allow, _ -> None
            | _, PageAudience.Publication _ -> Some "the principal holds none of the page's readers"
            | _ -> Some "a publication reader may read its publications only"
    }

/// The outcome of reading a publication's narrative: the latest one its run
/// published, or the one stored under an id.
[<RequireQualifiedAccess>]
type PublicationNarrative =
    /// The narrative, with each citation the citation gate does not admit at
    /// `FactNarrativePublication`, or that no gate is composed to clear
    /// (`CitationVerdict.Withheld PublicationRead.NoDisclosureGateRef`),
    /// withheld and named: `document` carries the marker naming its policy
    /// in place of the value and the "Withheld values" note, and `withheld`
    /// lists each reference as the citation algebra writes it, with its
    /// verdict, never a value. A reference that reads as no citation is
    /// `Unresolved`. Every citation cleared: `withheld` is empty and
    /// `document` is the narrative as stored.
    | Served of id: NarrativeId * document: NarrativeDocument * withheld: (string * CitationVerdict) list
    /// The audience admits the reader; the run has published nothing in
    /// the publishing scope yet, or nothing of the run is stored there under
    /// the id asked for.
    | NothingPublished
    /// The audience does not admit the reader (401 / 403).
    | Refused of AudienceDecision

/// Which narrative of a run a read finds in one scope: the newest carrying
/// the run's tag, or the one stored under an id when it carries that tag.
[<RequireQualifiedAccess>]
type internal NarrativeLookup =
    | Latest of tag: string
    | ById of tag: string * id: string

module internal NarrativeLookup =

    /// The stored id `value` names: a `NarrativeId` in its canonical form,
    /// lowercase and hyphenated as `string id` writes it. Any other spelling
    /// names nothing, so a narrative has one address.
    let private storedId (value: string) : NarrativeId option =
        match Guid.TryParseExact(value, "D") with
        | true, id when id.ToString("D") = value -> Some id
        | _ -> None

    /// The entry `lookup` finds in `scope`. The store answers from `scope`
    /// alone, so an id stored in any other scope finds nothing; an entry not
    /// carrying the run's tag is another run's, and is not found either.
    let find (store: INarrativeStore) (scope: string) (lookup: NarrativeLookup) : Async<NarrativeEntry option> = async {
        match lookup with
        | NarrativeLookup.Latest tag ->
            match! store.ListByTag(scope, 1, Some tag) with
            | info :: _ -> return! store.Get(scope, info.Id)
            | [] -> return None
        | NarrativeLookup.ById(tag, value) ->
            match storedId value with
            | Some id ->
                let! entry = store.Get(scope, id)
                return entry |> Option.filter (fun found -> List.contains tag found.Tags)
            | None -> return None
    }

/// One narrative a latest page lists: where it is served and when it was
/// published, and nothing of what it says.
type ListedNarrative = {
    /// The path of the page that serves it.
    Slug: string
    /// The address it was published under; `None` for one published under none.
    Address: string option
    /// When it was published, in UTC.
    PublishedAt: DateTime
}

/// The bounded read behind a latest page's list: a run's newest narratives in
/// one scope, as the page lists them.
module internal RecentNarratives =

    /// How far past its bound the read looks, at most, for narratives the list
    /// keeps: this many times the bound.
    [<Literal>]
    let Widening = 4

    /// The address the narrative of run `run` described by `info` was published
    /// under, read off its addressed tag.
    let addressOf (run: string) (info: NarrativeEntryInfo) : string option =
        let prefix = GroundedNarrativeTags.addressed run ""

        info.Tags
        |> List.tryPick (fun tag ->
            if tag.StartsWith(prefix, StringComparison.Ordinal) then
                Some(tag.Substring prefix.Length)
            else
                None)

    /// The first `bound` narratives `listed` keeps of run `run`'s in `scope`,
    /// newest first. The store is asked for the newest `bound`, then for a
    /// window twice the last while `listed` keeps fewer than `bound` and the
    /// store had more to give, never for more than `Widening` times the bound:
    /// the read costs what the bound does, however much the run has published.
    let find
        (store: INarrativeStore)
        (scope: string)
        (run: string)
        (bound: int)
        (listed: NarrativeEntryInfo list -> ListedNarrative list)
        : Async<ListedNarrative list> =
        let widest = bound * Widening

        let rec widen (window: int) = async {
            let! found = store.ListByTag(scope, window, Some(GroundedNarrativeTags.run run))
            let kept = listed found

            if kept.Length >= bound || found.Length < window || window >= widest then
                return List.truncate bound kept
            else
                return! widen (min widest (window * 2))
        }

        if bound < 1 then async.Return [] else widen bound

/// The `Accept-Language` a render carries as a value (`RenderLanguage.carrying`).
type private CarriedLanguage = { AcceptLanguage: string option }

/// The language a page render words its notes for: the `Accept-Language` of
/// the request it renders for. The page handler carries it as a value through
/// every render it runs, so a render that outlives its request (a
/// stale-while-revalidate refresh) words its notes for that request, never
/// for whichever request the host has since recycled the context for (GP 7).
[<RequireQualifiedAccess>]
module RenderLanguage =
    let private carried = System.Threading.AsyncLocal<CarriedLanguage option>()

    /// Run `work` with `acceptLanguage` as the language of every render in it.
    let carrying (acceptLanguage: string option) (work: Async<'T>) : Async<'T> = async {
        let previous = carried.Value
        carried.Value <- Some { AcceptLanguage = acceptLanguage }

        try
            return! work
        finally
            carried.Value <- previous
    }

    /// The `Accept-Language` of the render in hand: the one it carries
    /// (`carrying`), else the request being served, read through the
    /// platform's `IHttpContextAccessor` composed in `services`; `None` off
    /// the request path (no accessor, no request, or one already completed).
    let acceptLanguageIn (services: IServiceProvider) : string option =
        match carried.Value with
        | Some render -> render.AcceptLanguage
        | None ->
            match ServiceComposition.tryService<Microsoft.AspNetCore.Http.IHttpContextAccessor> services with
            | Some accessor ->
                match accessor.HttpContext with
                | null -> None
                | ctx ->
                    try
                        NarrativeNoteWording.acceptLanguageOf ctx.Request
                    with :? ObjectDisposedException ->
                        None
            | None -> None

module PublicationRead =

    /// The policy ref every citation is withheld under when no gate is
    /// composed: nothing can clear a citation for `FactNarrativePublication`,
    /// so nothing cited is served. It reads
    /// `FactDisclosureVerdict.NoDisclosureGateRef`, the marker every door
    /// names.
    [<Literal>]
    let NoDisclosureGateRef = FactDisclosureVerdict.NoDisclosureGateRef

    let private narrativeRow (reader: AccessContext) (audience: PublicationAudience) slug outcome narrativeId detail = {
        ReaderId = reader.UserId
        PublishingScope = audience.PublishingScope
        Slug = slug
        Outcome = outcome
        NarrativeId = narrativeId
        Detail = detail
    }

    /// The read behind `latestNarrative` and `narrativeById`, finding the
    /// narrative by `lookup`.
    let internal read
        (wording: NarrativeNoteWording)
        (lookup: NarrativeLookup)
        (store: INarrativeStore)
        (disclosure: (ICitationDisclosureGate * ResolvedScope option) option)
        (events: IEventStore option)
        (audience: PublicationAudience)
        (slug: string)
        (reader: AccessContext)
        : Async<PublicationNarrative> =
        async {
            let row = narrativeRow reader audience slug

            match AudienceGate.evaluate reader (PageAudience.Publication audience) with
            | AudienceDecision.Allow ->
                let scope = audience.PublishingScope

                match! NarrativeLookup.find store scope lookup with
                | None ->
                    do! PublicationAudit.record events (row "nothing-published" None None)
                    return PublicationNarrative.NothingPublished
                | Some entry ->
                    // A publishing scope naming another shard is no scope to
                    // judge in: the gate is not asked, and every citation is
                    // unresolved.
                    let judgedIn =
                        disclosure
                        |> Option.map (fun (gate, publishing) ->
                            gate, publishing |> Option.filter (fun publishing -> publishing.ScopeId = scope))

                    let! denied =
                        CitationDisclosure.withheldIn
                            judgedIn
                            reader.UserId
                            FactNarrativePublication
                            (NarrativeFacts.factRefs entry.Document)

                    let narrativeId = Some(string entry.Id)

                    match denied with
                    | [] -> do! PublicationAudit.record events (row "read" narrativeId None)
                    | denied ->
                        let detail = denied |> List.map (fun (_, _, why) -> why) |> String.concat "; "

                        do!
                            PublicationAudit.record
                                events
                                (row "withheld" narrativeId (Some("not disclosable: " + detail)))

                    let withheld =
                        denied |> List.map (fun (reference, verdict, _) -> reference, verdict)

                    let document =
                        CitationDisclosure.withhold
                            wording
                            (withheld
                             |> List.map (fun (reference, verdict) -> reference, CitationDisclosure.markerRef verdict))
                            entry.Document

                    return PublicationNarrative.Served(entry.Id, document, withheld)
            | decision -> return PublicationNarrative.Refused decision
        }

    /// The latest narrative tagged `tag` in `audience.PublishingScope`,
    /// for `reader` on the page `slug`.
    ///
    /// 1. The audience decides first (`AudienceGate.evaluate` on
    ///    `PageAudience.Publication audience`); a refusal reads nothing.
    /// 2. The store is read under the PUBLISHING scope — the scope the page
    ///    names, never the reader's.
    /// 3. Disclosure still applies: every citation the narrative carries, of
    ///    every kind, is judged by the citation gate at
    ///    `FactNarrativePublication` in the publishing scope — the
    ///    `ResolvedScope` the caller resolved for it (a declared principal of
    ///    the publishing team, through the platform's
    ///    `DeclaredPrincipalResolver`), never one built from the page's
    ///    string — with the reader as principal. The narrative is served with
    ///    each citation not `Disclosable` withheld and named
    ///    (`CitationDisclosure.withhold`): one refused, one of a kind no
    ///    resolver is composed for, one the gate gives no verdict for, and a
    ///    reference that reads as no citation. With no resolved publishing
    ///    scope (or one naming another shard) every citation is withheld as
    ///    `Unresolved`, and with no gate composed (`disclosure = None`) every
    ///    citation is withheld under `NoDisclosureGateRef`; a narrative citing
    ///    nothing needs no gate and is served as stored.
    /// 4. Every READ is audited (`PublicationAudit`) — served with nothing
    ///    withheld (`read`), served with citations withheld (`withheld`, naming
    ///    each and its policy or reason, never a value), or nothing
    ///    published — naming the reader, the publishing scope, the
    ///    page and the narrative. A refusal reads nothing and records
    ///    nothing here: the page it belongs to is refused, and recorded, by
    ///    the page handler's own gate (`PublicPageHandler`), which judges the
    ///    same audience — one refusal, one row. A caller using this outside
    ///    the page handler records its own refusal
    ///    (`PublicationAudit.pageRow`).
    let latestNarrative
        (wording: NarrativeNoteWording)
        (store: INarrativeStore)
        (disclosure: (ICitationDisclosureGate * ResolvedScope option) option)
        (events: IEventStore option)
        (audience: PublicationAudience)
        (slug: string)
        (tag: string)
        (reader: AccessContext)
        : Async<PublicationNarrative> =
        read wording (NarrativeLookup.Latest tag) store disclosure events audience slug reader

    /// The narrative stored under `id` in `audience.PublishingScope`, when
    /// it carries `tag`, for `reader` on the page `slug`: the read
    /// `latestNarrative` makes — the audience first, the publishing scope,
    /// the disclosure re-check, the audit row — of one narrative chosen by
    /// its stored id, whatever its run published after it. `id` is a
    /// `NarrativeId` in its canonical form (`string id`). An id stored in
    /// another scope, one of another run, one naming nothing and one not
    /// well-formed all answer `NothingPublished`, audited alike, so the
    /// answer never says which it was.
    let narrativeById
        (wording: NarrativeNoteWording)
        (store: INarrativeStore)
        (disclosure: (ICitationDisclosureGate * ResolvedScope option) option)
        (events: IEventStore option)
        (audience: PublicationAudience)
        (slug: string)
        (tag: string)
        (id: string)
        (reader: AccessContext)
        : Async<PublicationNarrative> =
        read wording (NarrativeLookup.ById(tag, id)) store disclosure events audience slug reader

    /// `narrative` with each Fact citation it serves whose fact `heads`
    /// reports superseded in `publishing` flagged stale
    /// (`NarrativeSupersession.flag`: the span's stated value marked and the
    /// "Restated figures" note appended, the narrative still served), and the
    /// flags. A citation the read withheld is never asked about and never
    /// flagged; a narrative that is not `Served` is returned unchanged, with
    /// no flag. `publishing` is the resolved publishing scope the read judged
    /// disclosure in.
    let flagStale
        (wording: NarrativeNoteWording)
        (heads: IFactLineageHeads)
        (publishing: ResolvedScope)
        (narrative: PublicationNarrative)
        : Async<PublicationNarrative * NarrativeFacts.StaleNarrativeFlag list> =
        async {
            match narrative with
            | PublicationNarrative.Served(id, document, withheld) ->
                let! flags =
                    NarrativeSupersession.staleIn heads publishing (withheld |> List.map fst |> Set.ofList) document

                return
                    PublicationNarrative.Served(id, NarrativeSupersession.flag wording flags document, withheld), flags
            | other -> return other, []
        }

    /// `read` over the services composed in `services`, each superseded
    /// citation it serves flagged stale (`flagStale`) when the fact tier's
    /// `IFactLineageHeads` is composed and `publishing` names the page's
    /// publishing scope.
    let internal readIn
        (services: IServiceProvider)
        (publishing: ResolvedScope option)
        (audience: PublicationAudience)
        (slug: string)
        (lookup: NarrativeLookup)
        (reader: AccessContext)
        (acceptLanguage: string option)
        : Async<PublicationNarrative> =
        let events = PublicationAudit.eventsIn services
        let wording = NarrativeNoteWording.forReader services reader acceptLanguage

        let disclosure =
            CitationDisclosure.composedIn services
            |> Option.map (fun gate -> gate, publishing)

        match services.GetService(typeof<INarrativeStore>) with
        | :? INarrativeStore as store -> async {
            let! narrative = read wording lookup store disclosure events audience slug reader

            match services.GetService(typeof<IFactLineageHeads>), publishing with
            | :? IFactLineageHeads as heads, Some publishing when publishing.ScopeId = audience.PublishingScope ->
                let! flagged, _ = flagStale wording heads publishing narrative
                return flagged
            | _ -> return narrative
          }
        | _ -> async {
            match AudienceGate.evaluate reader (PageAudience.Publication audience) with
            | AudienceDecision.Allow ->
                do!
                    PublicationAudit.record
                        events
                        (narrativeRow
                            reader
                            audience
                            slug
                            "nothing-published"
                            None
                            (Some "no narrative store is composed"))

                return PublicationNarrative.NothingPublished
            | decision -> return PublicationNarrative.Refused decision
          }

    /// `latestNarrative` over the services composed in `services`: the
    /// `INarrativeStore` (none composed ⇒ `NothingPublished`, audited), the
    /// `ICitationDisclosureGate`, else the `IFactDisclosureGate` judging
    /// Facts alone (`CitationDisclosure.ofFactGate`; neither composed ⇒ every
    /// citation is withheld and named), the `IEventStore`, when present, and
    /// the `IFactLineageHeads`, when present, flagging each superseded
    /// citation served (`flagStale`).
    /// `publishing` is the resolved publishing scope the disclosure check
    /// runs in (see `latestNarrative`).
    let latestNarrativeIn
        (services: IServiceProvider)
        (publishing: ResolvedScope option)
        (audience: PublicationAudience)
        (slug: string)
        (tag: string)
        (reader: AccessContext)
        (acceptLanguage: string option)
        : Async<PublicationNarrative> =
        readIn services publishing audience slug (NarrativeLookup.Latest tag) reader acceptLanguage

    /// `narrativeById` over the services composed in `services`, as
    /// `latestNarrativeIn` is `latestNarrative` over them.
    let narrativeByIdIn
        (services: IServiceProvider)
        (publishing: ResolvedScope option)
        (audience: PublicationAudience)
        (slug: string)
        (tag: string)
        (id: string)
        (reader: AccessContext)
        (acceptLanguage: string option)
        : Async<PublicationNarrative> =
        readIn services publishing audience slug (NarrativeLookup.ById(tag, id)) reader acceptLanguage

    // ── A latest page's list of its run's recent narratives ──

    /// The run's recent narratives `listed` keeps in `audience.PublishingScope`
    /// of `narratives`, at most `bound`, newest first, for `reader` on the
    /// latest page `slug`, audited to the `IEventStore` composed in `services`.
    /// The audience decides first, as it does for the narrative the page
    /// serves, and a reader it refuses is listed nothing and nothing is read
    /// or recorded: the page it belongs to is refused, and recorded, by the
    /// page handler. An admitted reader's list is read under the publishing
    /// scope (`RecentNarratives.find`, bounded) and audited, under that scope,
    /// naming each page it listed.
    let internal recentIn
        (narratives: INarrativeStore option)
        (services: IServiceProvider)
        (audience: PublicationAudience)
        (slug: string)
        (run: string)
        (bound: int)
        (listed: NarrativeEntryInfo list -> ListedNarrative list)
        (reader: AccessContext)
        : Async<ListedNarrative list> =
        async {
            match AudienceGate.evaluate reader (PageAudience.Publication audience) with
            | AudienceDecision.Allow ->
                let events = PublicationAudit.eventsIn services

                let! found, detail =
                    match narratives with
                    | Some store -> async {
                        let! found = RecentNarratives.find store audience.PublishingScope run bound listed
                        let pages = found |> List.map _.Slug |> String.concat ", "
                        return found, sprintf "listed %d of at most %d [%s]" found.Length bound pages
                      }
                    | None -> async.Return([], "no narrative store is composed")

                do! PublicationAudit.record events (narrativeRow reader audience slug "listed" None (Some detail))
                return found
            | _ -> return []
        }

/// The reader roles a publishing scope's publications declare,
/// read off the pages the content API lists. The platform's publication
/// reader admin refuses a grant naming any other role, so a grant can only
/// ever name a role some page of that scope admits on.
module PublicationReaderRoles =

    /// The distinct readers of every listed `Publication` page whose
    /// publishing scope is `publishingScope`, ordered.
    let declaredIn (pages: PublicPage list) (publishingScope: string) : string list =
        pages
        |> List.collect (fun page ->
            match page.Audience with
            | PageAudience.Publication audience when audience.PublishingScope = publishingScope -> audience.Readers
            | _ -> [])
        |> List.distinct
        |> List.sort

    /// An `IPublicationReaderRoleSource` over `api`'s full page listing.
    /// Deliberately the RAW `ListPages`, not `ListPagesPublic`: a
    /// `Publication` page is never publicly discoverable, so the gated set
    /// would declare no role. Only role names leave this function, and its
    /// one consumer is the Owner/Admin-gated `IPublicationReaderApi`
    /// (allow-listed in the enumeration probe).
    let fromApi (api: IPublicContentApi) : IPublicationReaderRoleSource =
        { new IPublicationReaderRoleSource with
            member _.DeclaredRoles publishingScope = async {
                let! pages = api.ListPages ""
                return declaredIn pages publishingScope
            }
        }