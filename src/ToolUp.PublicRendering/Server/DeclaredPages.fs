// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.PublicRendering

open System
open Giraffe.ViewEngine
open ToolUp.Platform
open ToolUp.Platform.Config
open ToolUp.Platform.Infra
open ToolUp.Platform.Narrative
open ToolUp.Platform.Compose
open ToolUp.Platform.Jobs
open ToolUp.Platform.Scope

// ─── Declared pages ─────────────────────────────────────
//
// A page an application declares as data: its route, audience, layout and
// body. The declarations sit in front of the content API, so forge's page
// handler gates and renders them as it does any page, a slug none of them
// matches falls through to the API behind them, and the gated enumeration
// stays forge's own predicate over the whole set. The audience rides on the
// page: an `IContentSource` would synthesise it `Public` and enumerate it.

/// How a route capture selects the narrative a declared page serves. Either
/// way the narrative is the run's, read in the page's scope, and a value that
/// selects none answers as a missing page does.
[<RequireQualifiedAccess>]
type NarrativeCapture =
    /// The capture's value is the address the narrative was published under
    /// (`GroundedNarrativeDefinition.withAddress`): the page at
    /// `reports/2026-11-30` serves the narrative published for that day,
    /// whatever was published after it.
    | ByAddress of capture: string
    /// The capture's value is the narrative's stored id (`NarrativeId`, as
    /// `string id` writes it): the page at `reports/by-id/<id>` serves that
    /// one narrative, published with an address or without one, whatever
    /// was published after it. An id stored in another scope, one of another
    /// run, one naming nothing and one not well-formed are all missing alike.
    | ById of capture: string

/// A latest page's list of its run's recent narratives: how many it holds at
/// most and the page's body over the list. Each entry leads to the run's dated
/// page at the address the narrative was published under, or, where the run
/// has no dated page, to its permalink page at the narrative's stored id.
type NarrativeListing = {
    /// The most narratives the list holds: 1 to `NarrativeListing.Ceiling`.
    Bound: int
    /// The page's body over the route's captures, the narrative it serves and
    /// the list, newest first.
    Body: Map<string, string> -> NarrativeDocument -> ListedNarrative list -> ContentBody
}

/// The grounded narrative a declared page serves: the latest one its run
/// published, or the one a route capture selects, with the page's own body
/// over it.
type ServedNarrative = {
    /// The grounded-narrative run key whose narrative the page reads.
    Run: string
    /// The route capture that selects the narrative, and how its value
    /// selects it. `None` serves the run's latest narrative, and the page
    /// answers its own body while there is none.
    Capture: NarrativeCapture option
    /// The page's body over the route's captures and that narrative.
    Body: Map<string, string> -> NarrativeDocument -> ContentBody
    /// For a `Publication` page: the user id of a declared principal of the
    /// publishing team, the identity the disclosure re-check resolves its
    /// scope through. `None` serves the narrative with every citation it
    /// carries withheld and named.
    PublishingPrincipal: string option
    /// For a page that serves the run's latest narrative (no `Capture`): the
    /// list of the run's recent narratives its body is given beside it, read
    /// through the gates that decide the narrative it serves. `None` lists
    /// nothing, and the page's body is `Body`.
    Listing: NarrativeListing option
}

/// One page an application declares.
type DeclaredPage = {
    /// The page's identity: the id the composition declares it under. A
    /// layout reads it off the page it frames (`DeclaredPages.idOf`), so it
    /// need not match the route to know which page it frames.
    Id: string
    /// A route shape (`RouteShape`): `insights/latest`, `insights/{date}`.
    Route: string
    Title: string
    /// The registered layout that frames the page. Compose refuses a name
    /// nobody registered.
    Layout: LayoutName
    Audience: PageAudience
    /// The predicate each named capture's value must satisfy. A slug whose
    /// capture does not hold matches no declared page (`DeclaredPages.Capture`
    /// holds the common ones). A capture left out here takes any segment.
    Captures: (string * (string -> bool)) list
    /// The page's body over the route's captures.
    Body: Map<string, string> -> ContentBody
    Narrative: ServedNarrative option
}

/// How a declared page reads its narrative for one reader: the page's served
/// narrative, the value its capture holds (`None` for the latest), the
/// page's audience and slug, and the reader.
type DeclaredNarrativeRead =
    ServedNarrative -> string option -> PageAudience -> string -> AccessContext -> Async<NarrativeDocument option>

/// How a latest page reads its run's recent narratives for one reader: the
/// page's served narrative, the list's bound, what the list keeps of the
/// narratives the store answers, newest first, the page's audience and slug,
/// and the reader.
type internal DeclaredNarrativeList =
    ServedNarrative
        -> int
        -> (NarrativeEntryInfo list -> ListedNarrative list)
        -> PageAudience
        -> string
        -> AccessContext
        -> Async<ListedNarrative list>

[<RequireQualifiedAccess>]
module NarrativeCapture =
    /// The name of the route capture `capture` reads.
    let name (capture: NarrativeCapture) : string =
        match capture with
        | NarrativeCapture.ByAddress name
        | NarrativeCapture.ById name -> name

[<RequireQualifiedAccess>]
module NarrativeListing =
    /// The most narratives a list may hold. The read behind it costs what this
    /// bound does, however much the run has published.
    [<Literal>]
    let Ceiling = 50

[<RequireQualifiedAccess>]
module DeclaredPages =

    /// The capture predicates a route commonly declares.
    module Capture =
        let private isDigit (c: char) = c >= '0' && c <= '9'

        /// An ISO 8601 calendar date, YYYY-MM-DD, that exists.
        let date (value: string) : bool =
            value.Length = 10
            && value
               |> Seq.mapi (fun i c -> if i = 4 || i = 7 then c = '-' else isDigit c)
               |> Seq.forall id
            && (let year = int (value.Substring(0, 4))
                let month = int (value.Substring(5, 2))
                let day = int (value.Substring(8, 2))

                year >= 1
                && month >= 1
                && month <= 12
                && day >= 1
                && day <= DateTime.DaysInMonth(year, month))

        /// Runs of lowercase ASCII letters and digits joined by single hyphens.
        let slug (value: string) : bool =
            value <> ""
            && value |> Seq.forall (fun c -> (c >= 'a' && c <= 'z') || isDigit c || c = '-')
            && not (value.StartsWith("-", StringComparison.Ordinal))
            && not (value.EndsWith("-", StringComparison.Ordinal))
            && not (value.Contains("--", StringComparison.Ordinal))

        /// An optional `-` then ASCII digits, within the signed 32-bit range.
        let integer (value: string) : bool =
            let digits =
                if value.StartsWith("-", StringComparison.Ordinal) then
                    value.Substring 1
                else
                    value

            digits <> ""
            && Seq.forall isDigit digits
            && fst (
                Int32.TryParse(
                    value,
                    Globalization.NumberStyles.AllowLeadingSign,
                    Globalization.CultureInfo.InvariantCulture
                )
            )

    let private isCaptured (page: DeclaredPage) =
        page.Route.Contains("{", StringComparison.Ordinal)

    let private hasCapture (page: DeclaredPage) (name: string) =
        page.Route.Contains("{" + name + "}", StringComparison.Ordinal)

    /// The frontmatter key a declared page's id rides on, on the page a
    /// layout is handed.
    [<Literal>]
    let IdKey = "declared:id"

    /// The id of the declared page `page` was served from; `None` for a page
    /// no declaration served.
    let idOf (page: PublicPage) : string option = page.Frontmatter.TryFind IdKey

    // ── A latest page's list ──

    /// The page a latest page's list over `served` leads to, and the capture
    /// its entries fill: the run's dated page, else its permalink page, among
    /// `pages`, whose route carries no capture but the one that selects its
    /// narrative.
    let private leadOf (pages: DeclaredPage list) (served: ServedNarrative) : (DeclaredPage * NarrativeCapture) option =
        let leads =
            pages
            |> List.choose (fun page ->
                match page.Narrative with
                | Some other when other.Run = served.Run ->
                    other.Capture
                    |> Option.filter (fun capture ->
                        page.Route.Split('{').Length = 2
                        && hasCapture page (NarrativeCapture.name capture))
                    |> Option.map (fun capture -> page, capture)
                | _ -> None)

        let first (byAddress: bool) =
            leads
            |> List.tryFind (fun (_, capture) ->
                match capture with
                | NarrativeCapture.ByAddress _ -> byAddress
                | NarrativeCapture.ById _ -> not byAddress)

        first true |> Option.orElse (first false)

    /// What is wrong with the lists the declarations declare: a list on a
    /// page that serves a narrative a capture selects, a bound outside 1 to
    /// `NarrativeListing.Ceiling`, a run with no page its entries could lead
    /// to, and a page they lead to whose audience is not the list's own, which
    /// would list to a reader narratives it may not open.
    let private listingRefusals (pages: DeclaredPage list) : string list = [
        for page in pages do
            match page.Narrative with
            | Some({ Listing = Some listing } as served) ->
                if served.Capture.IsSome then
                    sprintf
                        "route '%s' lists its run's narratives, and only a page serving the latest one does"
                        page.Route

                if listing.Bound < 1 || listing.Bound > NarrativeListing.Ceiling then
                    sprintf
                        "route '%s' lists %d narratives, outside 1 to %d"
                        page.Route
                        listing.Bound
                        NarrativeListing.Ceiling

                match leadOf pages served with
                | None ->
                    sprintf
                        "route '%s' lists run '%s', and no dated or permalink page of that run with one capture serves its entries"
                        page.Route
                        served.Run
                | Some(lead, _) when lead.Audience <> page.Audience ->
                    sprintf
                        "route '%s' lists narratives served at '%s', whose audience is not its own"
                        page.Route
                        lead.Route
                | Some _ -> ()
            | _ -> ()
    ]

    /// What is wrong with the declarations themselves, apart from their
    /// layouts: a blank id, an id or a route declared twice, a predicate on a
    /// capture its route does not have, which would never run and leave the
    /// segment unchecked, a narrative selected by a capture the route
    /// does not have, which no request could ever name, and a list
    /// `listingRefusals` refuses.
    let shapeRefusals (pages: DeclaredPage list) : string list =
        let twice (what: string) (key: DeclaredPage -> string) =
            pages
            |> List.countBy key
            |> List.filter (fun (_, count) -> count > 1)
            |> List.map (fun (value, _) -> sprintf "%s '%s' is declared more than once" what value)

        let blank =
            pages
            |> List.filter (fun page -> String.IsNullOrWhiteSpace page.Id)
            |> List.map (fun page -> sprintf "route '%s' has a blank id" page.Route)

        let unknownCaptures =
            pages
            |> List.collect (fun page ->
                page.Captures
                |> List.choose (fun (name, _) ->
                    if hasCapture page name then
                        None
                    else
                        Some(sprintf "route '%s' has no capture '%s' to check" page.Route name)))

        let unknownNarrativeCaptures =
            pages
            |> List.choose (fun page ->
                match page.Narrative |> Option.bind _.Capture |> Option.map NarrativeCapture.name with
                | Some name when not (hasCapture page name) ->
                    Some(sprintf "route '%s' has no capture '%s' to select its narrative by" page.Route name)
                | _ -> None)

        blank
        @ twice "id" _.Id
        @ twice "route" _.Route
        @ unknownCaptures
        @ unknownNarrativeCaptures
        @ listingRefusals pages

    /// Refuse declarations no request could serve: a layout nobody registered
    /// (`LayoutRefusedException`, the refusal the handler would otherwise answer
    /// 500 with on every request) or a `shapeRefusals` finding.
    let refuseAtCompose (layouts: Map<LayoutName, PublicPage -> XmlNode>) (pages: DeclaredPage list) : unit =
        match shapeRefusals pages with
        | [] -> ()
        | refusals -> invalidOp ("PublicRendering: declared pages: " + String.concat "; " refusals)

        let refused =
            pages
            |> List.choose (fun page ->
                match PublicLayouts.resolve layouts page.Layout with
                | Ok _ -> None
                | Error refusal -> Some(sprintf "declared page '%s'" page.Route, refusal))

        if not refused.IsEmpty then
            raise (LayoutRefusedException refused)

    let private pageOf (slug: string) (page: DeclaredPage) (captures: Map<string, string>) : PublicPage = {
        Slug = Slug slug
        Title = page.Title
        Description = ""
        Body = page.Body captures
        Layout = page.Layout
        Frontmatter = Map.ofList [ IdKey, page.Id ]
        PublishedAt = None
        Collection = None
        Status = Published
        Audience = page.Audience
    }

    let private capturesOf (page: DeclaredPage) (slug: string) : Map<string, string> option =
        RouteShape.tryMatch page.Route slug
        |> Option.filter (fun found ->
            page.Captures
            |> List.forall (fun (name, holds) -> found |> Map.tryFind name |> Option.forall holds))

    /// A list read that lists nothing.
    let internal noListing: DeclaredNarrativeList = fun _ _ _ _ _ _ -> async.Return []

    /// `over`, with a latest page that declares a list given the narratives
    /// `listNarratives` reads for its reader. Each entry leads to the page
    /// `leadOf` names, at the value the narrative fills its capture with, and
    /// only where that page answers the path; one address is listed once, for
    /// the newest narrative published under it, which is the one its page
    /// serves.
    let internal overListing
        (readNarrative: DeclaredNarrativeRead)
        (listNarratives: DeclaredNarrativeList)
        (pages: DeclaredPage list)
        (inner: IPublicContentApi)
        : IPublicContentApi =
        let literalFirst = pages |> List.sortBy isCaptured

        let matching (slug: string) =
            literalFirst
            |> List.tryPick (fun page -> capturesOf page slug |> Option.map (fun found -> page, found))

        let keeps (served: ServedNarrative) (lead: DeclaredPage, capture: NarrativeCapture) =
            fun (window: NarrativeEntryInfo list) ->
                window
                |> List.choose (fun info ->
                    let address = RecentNarratives.addressOf served.Run info

                    match capture with
                    | NarrativeCapture.ByAddress _ -> address
                    | NarrativeCapture.ById _ -> Some(string info.Id)
                    |> Option.map (fun value -> lead.Route.Replace("{" + NarrativeCapture.name capture + "}", value))
                    |> Option.filter (fun slug -> matching slug |> Option.exists (fun (page, _) -> page.Id = lead.Id))
                    |> Option.map (fun slug -> {
                        Slug = slug
                        Address = address
                        PublishedAt = info.PublishedAt
                    }))
                |> List.distinctBy _.Slug

        let kept =
            pages
            |> List.choose (fun page ->
                match page.Narrative with
                | Some({ Listing = Some _; Capture = None } as served) ->
                    leadOf pages served |> Option.map (fun lead -> page.Id, keeps served lead)
                | _ -> None)
            |> Map.ofList

        let bodyOver (page: DeclaredPage) (served: ServedNarrative) slug ctx found document = async {
            match served.Listing, served.Capture with
            | Some listing, None ->
                let! listed =
                    match kept.TryFind page.Id with
                    | Some keep -> listNarratives served listing.Bound keep page.Audience slug ctx
                    | None -> async.Return []

                return listing.Body found document listed
            | _ -> return served.Body found document
        }

        let listed = pages |> List.filter (isCaptured >> not)

        if pages.IsEmpty then
            inner
        else
            { new IPublicContentApi with
                member _.GetPage slug = async {
                    match matching slug with
                    | Some(page, found) -> return Some(pageOf slug page found)
                    | None -> return! inner.GetPage slug
                }

                member _.GetPageInContext(slug, ctx) = async {
                    match matching slug with
                    | Some(page, found) ->
                        let plain = pageOf slug page found

                        match page.Narrative with
                        | None -> return Some plain
                        | Some served ->
                            let value = served.Capture |> Option.bind (NarrativeCapture.name >> found.TryFind)

                            match! readNarrative served value page.Audience slug ctx with
                            | Some document ->
                                let! body = bodyOver page served slug ctx found document
                                return Some { plain with Body = body }
                            | None when
                                served.Capture.IsSome
                                && AudienceGate.evaluate ctx page.Audience = AudienceDecision.Allow
                                ->
                                // Nothing published at this address or id: the
                                // page is missing. A reader the audience refuses
                                // is handed the page, which the handler refuses as
                                // it refuses any page, so the answer never says
                                // whether something was published there.
                                return None
                            | None -> return Some plain
                    | None -> return! inner.GetPageInContext(slug, ctx)
                }

                member _.ListPages prefix = async {
                    let ours =
                        listed
                        |> List.filter (fun page -> page.Route.StartsWith(prefix, StringComparison.Ordinal))
                        |> List.map (fun page -> pageOf page.Route page Map.empty)

                    let declared = ours |> List.map _.Slug |> Set.ofList
                    let! theirs = inner.ListPages prefix

                    // A declared route answers its slug, so the page it shadows is not listed.
                    return
                        (theirs |> List.filter (fun page -> not (declared.Contains page.Slug))) @ ours
                        |> List.sortBy (fun page -> Slug.value page.Slug)
                }

                member this.ListPagesPublic(now, prefix) =
                    PublicContentApi.defaultListPagesPublic this now prefix

                member _.GetCollection collectionId = inner.GetCollection collectionId
            }

    /// The declared pages in front of `inner`, which answers every slug none of
    /// them matches. Literal routes match before captured ones, whatever the
    /// declaration order, so a capture never shadows a literal. A captured route
    /// names a family of pages nobody listed, so it is never enumerated. No
    /// pages leaves `inner` as it is. A page declaring a list is given an empty
    /// one: the composed content API (`withDeclaredPages`) lists through the
    /// gates that decide the narrative it serves.
    let over
        (readNarrative: DeclaredNarrativeRead)
        (pages: DeclaredPage list)
        (inner: IPublicContentApi)
        : IPublicContentApi =
        overListing readNarrative noListing pages inner

    /// How the narrative a page serves is found: by the run's own tag, by the
    /// addressed tag when its capture holds an address, or by the stored id
    /// its capture holds, among the run's narratives. A stored-id page with
    /// no value finds nothing.
    let private lookupOf (served: ServedNarrative) (value: string option) =
        let run = GroundedNarrativeTags.run served.Run

        match served.Capture, value with
        | Some(NarrativeCapture.ById _), id -> NarrativeLookup.ById(run, defaultArg id "")
        | _, Some address -> NarrativeLookup.Latest(GroundedNarrativeTags.addressed served.Run address)
        | _, None -> NarrativeLookup.Latest run

    /// The scope a publication's disclosure re-check runs in: its declared
    /// principal, through the platform's resolver. A principal that does not
    /// resolve, or resolves to another scope, is logged and answers `None`, and
    /// the read then serves the narrative with every citation it carries
    /// withheld and named.
    let private publishingScope
        (logger: ILogger)
        (principals: DeclaredPrincipalResolver option)
        (served: ServedNarrative)
        (audience: PublicationAudience)
        : Async<ResolvedScope option> =
        async {
            match served.PublishingPrincipal, principals with
            | Some userId, Some resolver ->
                match! DeclaredPrincipal.resolveInScope resolver audience.PublishingScope userId with
                | Ok scope -> return Some scope
                | Error refusal ->
                    logger.Warn(
                        sprintf
                            "PublicRendering: publication '%s': %s; every citation a narrative carries is withheld"
                            audience.PublishingScope
                            refusal
                    )

                    return None
            | _ -> return None
        }

    /// The store and the reader's own scope a page that is not a publication
    /// reads in, once the page's audience admits the reader: none when it
    /// refuses, when no store is composed, or when the reader resolves to no
    /// scope.
    let private readersStore
        (config: ServerConfig)
        (logger: ILogger)
        (narratives: INarrativeStore option)
        (audience: PageAudience)
        (reader: AccessContext)
        : (INarrativeStore * string) option =
        match
            AudienceGate.evaluate reader audience,
            narratives,
            Middleware.StorageScopeDerivation.tryFromSubject (Some logger) config reader.Subject
        with
        | AudienceDecision.Allow, Some store, Some scope -> Some(store, scope.ScopeId)
        | _ -> None

    /// The narrative read over composed services. A `Publication` page reads the
    /// publishing scope through `PublicationRead`: the audience decides, disclosure
    /// is re-checked and the read is audited, and its notes are worded in the
    /// locale of the render (`RenderLanguage.acceptLanguageIn`), the deployment's
    /// default locale with none. Any other page reads the reader's own
    /// scope once its audience admits the reader. A page whose capture holds a
    /// stored id reads that one narrative of its run on the same two paths
    /// (`PublicationRead.narrativeByIdIn`'s read for a publication). A page answers
    /// its own body when there is nothing to serve.
    ///
    /// The composition root resolves `principals` and `narratives` in its
    /// registration factory and hands them over as values.
    let narrativeReadIn
        (config: ServerConfig)
        (logger: ILogger)
        (principals: DeclaredPrincipalResolver option)
        (narratives: INarrativeStore option)
        (services: IServiceProvider)
        : DeclaredNarrativeRead =
        fun served value audience slug reader -> async {
            let lookup = lookupOf served value

            match audience with
            | PageAudience.Publication publication ->
                let! publishing = publishingScope logger principals served publication

                match!
                    PublicationRead.readIn
                        services
                        publishing
                        publication
                        slug
                        lookup
                        reader
                        (RenderLanguage.acceptLanguageIn services)
                with
                | PublicationNarrative.Served(_, document, _) -> return Some document
                | _ -> return None
            | _ ->
                match readersStore config logger narratives audience reader with
                | Some(store, scope) ->
                    let! entry = NarrativeLookup.find store scope lookup
                    return entry |> Option.map _.Document
                | None -> return None
        }

    /// The list read over composed services, through the gates `narrativeReadIn`
    /// reads the narrative the page serves through: a `Publication` page's
    /// audience decides and its list is read under the publishing scope and
    /// audited (`PublicationRead.recentIn`); any other page's is read in the
    /// reader's own scope once its audience admits the reader. Either read is
    /// bounded (`RecentNarratives.find`).
    let internal narrativeListIn
        (config: ServerConfig)
        (logger: ILogger)
        (narratives: INarrativeStore option)
        (services: IServiceProvider)
        : DeclaredNarrativeList =
        fun served bound keep audience slug reader ->
            match audience with
            | PageAudience.Publication publication ->
                PublicationRead.recentIn narratives services publication slug served.Run bound keep reader
            | _ ->
                match readersStore config logger narratives audience reader with
                | Some(store, scope) -> RecentNarratives.find store scope served.Run bound keep
                | None -> async.Return []

    /// A read that serves nothing: where no request is in hand, as in a static
    /// export, a page answers its own body.
    let noNarrative: DeclaredNarrativeRead = fun _ _ _ _ _ -> async.Return None