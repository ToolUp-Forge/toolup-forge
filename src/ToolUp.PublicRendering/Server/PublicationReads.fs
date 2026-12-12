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
//      the reader, and served only while the citation gate clears every
//      citation it carries, of every kind, at `FactNarrativePublication` (a
//      citation refused since the run published withholds the narrative, and
//      so does any citation when no gate is composed — the publication door's
//      refusal posture, never a silent redaction).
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
    /// A page decision: `served` | `refused`. A narrative read: `read` |
    /// `withheld` | `nothing-published`.
    Outcome: string
    /// The narrative served (or withheld), when there was one.
    NarrativeId: string option
    /// Why, for a refusal or a withholding — the citations and their
    /// policies or reasons, never a value.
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

    /// The narrative was withheld because a citation it carries is not
    /// disclosable at `FactNarrativePublication`, or no gate is composed to
    /// clear it.
    [<Literal>]
    let WithheldType = "PublicationWithheld"

    let private jsonOptions = JsonSerializerOptions(JsonSerializerDefaults.Web)

    let private eventTypeOf (row: PublicationAuditRow) =
        match row.Outcome with
        | "refused" -> RefusedType
        | "withheld" -> WithheldType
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
    /// The narrative, every citation it carries still disclosable.
    | Served of id: NarrativeId * document: NarrativeDocument
    /// The audience admits the reader; the run has published nothing in
    /// the publishing scope yet, or nothing of the run is stored there under
    /// the id asked for.
    | NothingPublished
    /// The narrative carries citations the citation gate does not admit at
    /// `FactNarrativePublication`, or that no gate is composed to clear
    /// (`CitationVerdict.Withheld PublicationRead.NoDisclosureGateRef`):
    /// each reference as the citation algebra writes it, with its verdict,
    /// never a value. A reference that reads as no citation is `Unresolved`.
    | Withheld of denied: (string * CitationVerdict) list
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
                    let citations, unreadable =
                        NarrativeFacts.factRefs entry.Document |> NarrativeFacts.CitationRef.parseAll

                    let! verdicts =
                        match disclosure, citations with
                        | _, [] -> async.Return Map.empty
                        | None, citations ->
                            citations
                            |> List.map (fun citation -> citation, CitationVerdict.Withheld NoDisclosureGateRef)
                            |> Map.ofList
                            |> async.Return
                        | Some(gate, Some publishing), citations when publishing.ScopeId = scope ->
                            CitationDisclosure.judge
                                (Some(gate, publishing))
                                reader.UserId
                                FactNarrativePublication
                                citations
                        // No publishing scope resolved, or one naming another
                        // shard: nothing is judged, so every citation is
                        // unresolved.
                        | Some _, _ -> async.Return Map.empty

                    // Fail-closed: only an affirmative verdict admits, and a
                    // reference that reads as no citation is never admitted.
                    let denied =
                        (citations
                         |> List.choose (fun citation ->
                             match CitationDisclosure.verdictFor verdicts citation with
                             | CitationVerdict.Disclosable -> None
                             | verdict ->
                                 Some(
                                     (NarrativeFacts.CitationRef.render citation, verdict),
                                     CitationDisclosure.describe citation verdict
                                 )))
                        @ (unreadable
                           |> List.map (fun reference ->
                               (reference, CitationVerdict.Unresolved),
                               sprintf "%s (not a reference of any citable kind)" reference))

                    let narrativeId = Some(string entry.Id)

                    match denied with
                    | [] ->
                        do! PublicationAudit.record events (row "read" narrativeId None)
                        return PublicationNarrative.Served(entry.Id, entry.Document)
                    | denied ->
                        let detail = denied |> List.map snd |> String.concat "; "

                        do!
                            PublicationAudit.record
                                events
                                (row "withheld" narrativeId (Some("not disclosable: " + detail)))

                        return PublicationNarrative.Withheld(List.map fst denied)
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
    ///    string — with the reader as principal. Any citation not
    ///    `Disclosable` withholds the whole narrative: one refused, one of a
    ///    kind no resolver is composed for, one the gate gives no verdict for,
    ///    and a reference that reads as no citation. A narrative citing
    ///    anything with no resolved publishing scope (or one naming another
    ///    shard) is withheld whole, and with no gate composed
    ///    (`disclosure = None`) every citation is withheld under
    ///    `NoDisclosureGateRef`; a narrative citing nothing needs no gate and
    ///    is served.
    /// 4. Every READ is audited (`PublicationAudit`) — served, withheld, or
    ///    nothing published — naming the reader, the publishing scope, the
    ///    page and the narrative. A refusal reads nothing and records
    ///    nothing here: the page it belongs to is refused, and recorded, by
    ///    the page handler's own gate (`PublicPageHandler`), which judges the
    ///    same audience — one refusal, one row. A caller using this outside
    ///    the page handler records its own refusal
    ///    (`PublicationAudit.pageRow`).
    let latestNarrative
        (store: INarrativeStore)
        (disclosure: (ICitationDisclosureGate * ResolvedScope option) option)
        (events: IEventStore option)
        (audience: PublicationAudience)
        (slug: string)
        (tag: string)
        (reader: AccessContext)
        : Async<PublicationNarrative> =
        read (NarrativeLookup.Latest tag) store disclosure events audience slug reader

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
        (store: INarrativeStore)
        (disclosure: (ICitationDisclosureGate * ResolvedScope option) option)
        (events: IEventStore option)
        (audience: PublicationAudience)
        (slug: string)
        (tag: string)
        (id: string)
        (reader: AccessContext)
        : Async<PublicationNarrative> =
        read (NarrativeLookup.ById(tag, id)) store disclosure events audience slug reader

    /// `read` over the services composed in `services`.
    let internal readIn
        (services: IServiceProvider)
        (publishing: ResolvedScope option)
        (audience: PublicationAudience)
        (slug: string)
        (lookup: NarrativeLookup)
        (reader: AccessContext)
        : Async<PublicationNarrative> =
        let events = PublicationAudit.eventsIn services

        // The fact tier's citation gate, else the composed fact gate judging
        // Facts alone (every other kind then has no resolver), else none.
        let disclosure =
            ServiceComposition.tryService<ICitationDisclosureGate> services
            |> Option.orElseWith (fun () ->
                ServiceComposition.tryService<IFactDisclosureGate> services
                |> Option.map CitationDisclosure.ofFactGate)
            |> Option.map (fun gate -> gate, publishing)

        match services.GetService(typeof<INarrativeStore>) with
        | :? INarrativeStore as store -> read lookup store disclosure events audience slug reader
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
    /// Facts alone (`CitationDisclosure.ofFactGate`; neither composed ⇒ a
    /// narrative citing anything is withheld), and the `IEventStore`, when
    /// present.
    /// `publishing` is the resolved publishing scope the disclosure check
    /// runs in (see `latestNarrative`).
    let latestNarrativeIn
        (services: IServiceProvider)
        (publishing: ResolvedScope option)
        (audience: PublicationAudience)
        (slug: string)
        (tag: string)
        (reader: AccessContext)
        : Async<PublicationNarrative> =
        readIn services publishing audience slug (NarrativeLookup.Latest tag) reader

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
        : Async<PublicationNarrative> =
        readIn services publishing audience slug (NarrativeLookup.ById(tag, id)) reader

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