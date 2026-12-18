// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.DeclaredPagesTests

open System
open System.IO
open Expecto
open Giraffe.ViewEngine
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.Compose
open ToolUp.Platform.Config
open ToolUp.Platform.Narrative
open ToolUp.Platform.Scope
open ToolUp.PublicRendering
open ToolUp.Platform.Testing

let private bodyOf (text: string) (captures: Map<string, string>) =
    Html(text + (captures |> Map.toList |> List.map snd |> String.concat ","))

let private page (route: string) (audience: PageAudience) : DeclaredPage = {
    Id = route
    Route = route
    Title = route
    Layout = LayoutName "report"
    Audience = audience
    Captures = []
    Body = bodyOf route
    Narrative = None
}

let private inner (pages: PublicPage list) : IPublicContentApi =
    let found slug =
        pages |> List.tryFind (fun candidate -> Slug.value candidate.Slug = slug)

    { new IPublicContentApi with
        member _.GetPage slug = async.Return(found slug)
        member _.GetPageInContext(slug, _) = async.Return(found slug)

        member _.ListPages prefix =
            pages
            |> List.filter (fun candidate -> (Slug.value candidate.Slug).StartsWith prefix)
            |> async.Return

        member this.ListPagesPublic(now, prefix) =
            PublicContentApi.defaultListPagesPublic this now prefix

        member _.GetCollection _ = async.Return []
    }

let private filePage (slug: string) : PublicPage = {
    Slug = Slug slug
    Title = "file " + slug
    Description = ""
    Body = Html "from the file"
    Layout = LayoutName "report"
    Frontmatter = Map.empty
    PublishedAt = None
    Collection = None
    Status = Published
    Audience = PageAudience.Public
}

let private over pages =
    DeclaredPages.over DeclaredPages.noNarrative pages (inner [ filePage "about"; filePage "insights/2026" ])

let private publication: PageAudience =
    PageAudience.Publication {
        Readers = [ "readers" ]
        PublishingScope = "team-1"
    }

let private run (work: Async<'T>) = Async.RunSynchronously work

let private slugs (pages: PublicPage list) =
    pages |> List.map (fun listed -> Slug.value listed.Slug)

let private bodyText (found: PublicPage option) =
    match found with
    | Some { Body = Html text } -> text
    | other -> failtestf "%A" other

let private composed (root: TempDir) (configure: PublicRenderingOptions -> PublicRenderingOptions) =
    ServerApp.empty
    |> ServerApp.withConfig {
        ServerConfig.defaults with
            PublicRendering = EnabledPublicRendering(ContentRoot root.Path)
    }
    |> PublicRenderingCompose.withPublicRendering (configure (PublicRenderingOptions.create ()))
    |> ServerApp.resolve

let private anyLayout (_: PublicPage) : XmlNode = div [] []

[<Tests>]
let tests =
    testList "Declared pages" [
        testCase "a literal route answers before a capture, whatever the declaration order"
        <| fun _ ->
            let api =
                over [
                    page "insights/{date}" PageAudience.Public
                    page "insights/latest" PageAudience.Public
                ]

            Expect.equal (bodyText (run (api.GetPage "insights/latest"))) "insights/latest" "the literal"
            Expect.equal (bodyText (run (api.GetPage "insights/2026-11-06"))) "insights/{date}2026-11-06" "the capture"

        testCase "a typed capture that does not hold falls through to forge's API, and so to a 404"
        <| fun _ ->
            let typed = {
                page "insights/{date}" PageAudience.Public with
                    Captures = [ "date", DeclaredPages.Capture.date ]
            }

            let api = over [ typed ]

            Expect.equal (bodyText (run (api.GetPage "insights/2026-11-06"))) "insights/{date}2026-11-06" "it holds"

            let reader = AccessContexts.forSubject (AnonymousSession "session")

            Expect.equal
                (bodyText (run (api.GetPage "insights/2026")))
                "from the file"
                "does not hold, the inner API answers"

            Expect.isNone (run (api.GetPage "insights/2026-02-30")) "a date that does not exist is no page"
            Expect.isNone (run (api.GetPageInContext("insights/2026-02-30", reader))) "in context as well"

        testCase "the capture predicates"
        <| fun _ ->
            let date = DeclaredPages.Capture.date
            Expect.isTrue (date "2024-02-29") "a leap day"
            Expect.isFalse (date "2023-02-29") "no leap day"
            Expect.isFalse (date "2023-13-01") "no month 13"
            Expect.isFalse (date "20230101xx") "not the shape"

            let slug = DeclaredPages.Capture.slug
            Expect.isTrue (slug "a-1") "joined by a hyphen"

            for bad in [ ""; "-a"; "a-"; "a--b"; "A" ] do
                Expect.isFalse (slug bad) bad

            let integer = DeclaredPages.Capture.integer
            Expect.isTrue (integer "-12") "signed"

            for bad in [ ""; "-"; "+1"; " 1"; "99999999999" ] do
                Expect.isFalse (integer bad) bad

        testCase "enumeration lists literal routes and never a captured one"
        <| fun _ ->
            let api =
                over [
                    page "insights/{date}" PageAudience.Public
                    page "reports/latest" PageAudience.Public
                ]

            Expect.equal
                (slugs (run (api.ListPages "")))
                [ "about"; "insights/2026"; "reports/latest" ]
                "the file pages and the literal, sorted"

            Expect.equal (slugs (run (api.ListPages "reports"))) [ "reports/latest" ] "under a prefix"

        testCase "a declared route shadows the page it answers for, in the list as well"
        <| fun _ ->
            let api = over [ page "about" PageAudience.Public ]
            Expect.equal (slugs (run (api.ListPages "about"))) [ "about" ] "listed once"
            Expect.equal (bodyText (run (api.GetPage "about"))) "about" "the declared body"

        testCase "the gated enumeration omits a gated page that the ungated one lists"
        <| fun _ ->
            let api =
                over [ page "reports/open" PageAudience.Public; page "reports/closed" publication ]

            Expect.equal
                (slugs (run (api.ListPages "reports")))
                [ "reports/closed"; "reports/open" ]
                "the ungated enumeration has both"

            Expect.equal
                (slugs (run (api.ListPagesPublic(DateTimeOffset.UtcNow, "reports"))))
                [ "reports/open" ]
                "only the public one reaches a public surface"

        testCase "a page serves its narrative when one reads, and its own body when none does"
        <| fun _ ->
            let document = Narrative.create "Latest"

            let served = {
                page "insights/latest" PageAudience.Public with
                    Narrative =
                        Some {
                            Run = "daily"
                            Capture = None
                            Body = fun _ document -> Narrative document
                            PublishingPrincipal = None
                            Listing = None
                        }
            }

            let reader = AccessContexts.forSubject (AnonymousSession "session")

            let reading =
                DeclaredPages.over
                    (fun narrative address _ _ _ ->
                        Expect.equal narrative.Run "daily" "the page's run"
                        Expect.isNone address "a literal page asks for the latest"
                        async.Return(Some document))
                    [ served ]
                    (inner [])

            match run (reading.GetPageInContext("insights/latest", reader)) with
            | Some { Body = Narrative _ } -> ()
            | other -> failtestf "%A" other

            let quiet = DeclaredPages.over DeclaredPages.noNarrative [ served ] (inner [])

            Expect.equal
                (bodyText (run (quiet.GetPageInContext("insights/latest", reader))))
                "insights/latest"
                "nothing to serve: its own body"

        testCaseAsync "the composed content API answers a declared page, with its narrative, over the composed store"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore
            let! _ = store.PublishTagged("team-1", "m", None, Narrative.create "Daily", [ "grounded-run:daily" ])

            let served = {
                page "insights/latest" PageAudience.Public with
                    Narrative =
                        Some {
                            Run = "daily"
                            Capture = None
                            Body = fun _ document -> Narrative document
                            PublishingPrincipal = None
                            Listing = None
                        }
            }

            use root = TempDir.create "declared"

            let app =
                composed
                    root
                    (PublicRenderingOptions.withLayout (LayoutName "report") anyLayout
                     >> PublicRenderingCompose.withDeclaredPages [ served ])

            let services = ServiceCollection()

            services.AddSingleton<ILogger>(ConsoleLogger.ConsoleLogger() :> ILogger)
            |> ignore

            (ServerApp.serviceConfig app).Value services |> ignore
            services.AddSingleton<INarrativeStore>(store) |> ignore
            use provider = services.BuildServiceProvider()
            let api = provider.GetRequiredService<IPublicContentApi>()

            let! listed = api.ListPagesPublic(DateTimeOffset.UtcNow, "")
            Expect.equal (slugs listed) [ "insights/latest" ] "the literal route is listed through the composed API"

            let member' = AccessContexts.forSubject (TeamMember("u1", "team-1"))

            match! api.GetPageInContext("insights/latest", member') with
            | Some { Body = Narrative document } -> Expect.equal document.Title "Daily" "the run's latest narrative"
            | other -> failtestf "%A" other

            let stranger = AccessContexts.forSubject (TeamMember("u2", "team-2"))

            match! api.GetPageInContext("insights/latest", stranger) with
            | Some { Body = Html _ } -> ()
            | other -> failtestf "another team's scope has no narrative: %A" other
        }

        testCaseAsync "a publication's narrative is read in the publishing scope, and only for its readers"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore
            let! _ = store.PublishTagged("team-1", "m", None, Narrative.create "Board", [ "grounded-run:daily" ])
            let services = ServiceCollection()
            services.AddSingleton<INarrativeStore>(store) |> ignore
            use provider = services.BuildServiceProvider()

            let read =
                DeclaredPages.narrativeReadIn
                    ServerConfig.defaults
                    (ConsoleLogger.ConsoleLogger() :> ILogger)
                    None
                    (Some store)
                    provider

            let served = {
                Run = "daily"
                Capture = None
                Body = fun _ document -> Narrative document
                PublishingPrincipal = None
                Listing = None
            }

            let reader = Subject.PublicationReader "rhea"

            let admitted = {
                AccessContexts.forSubject reader with
                    TokenRoles = AccessContext.tokenRolesFor reader [ "readers" ]
                    Admission = AccessContext.admissionFor reader PrincipalAdmission.PublicationReader
            }

            let! document = read served None publication "reports/latest" admitted
            Expect.equal (document |> Option.map _.Title) (Some "Board") "the publishing scope's narrative"

            let refused = AccessContexts.forSubject (TeamMember("u2", "team-2"))
            let! none = read served None publication "reports/latest" refused
            Expect.isNone none "a principal the audience does not admit reads nothing"

            let gated =
                PageAudience.Publication {
                    Readers = [ "readers" ]
                    PublishingScope = "team-9"
                }

            let! elsewhere = read served None gated "reports/latest" admitted
            Expect.isNone elsewhere "another publishing scope has published nothing"
        }

        testCaseAsync "a static export writes a declared public page and no gated or captured one"
        <| async {
            use dir = TempDir.create "declared"
            let root = dir.Sub "content"
            // The export target is left uncreated: the export makes it.
            let output = dir.File "export"

            let app =
                ServerApp.empty
                |> ServerApp.withConfig {
                    ServerConfig.defaults with
                        PublicRendering = EnabledPublicRendering(ContentRoot root)
                }

            let options =
                PublicRenderingOptions.create ()
                |> PublicRenderingOptions.withLayout (LayoutName "report") anyLayout
                |> PublicRenderingCompose.withDeclaredPages [
                    page "open" PageAudience.Public
                    page "closed" publication
                    page "dated/{date}" PageAudience.Public
                ]

            let! count = PublicRenderingCompose.PublicRenderingExport.exportStatic output (app, options)
            Expect.equal count 1 "the one public literal"
            Expect.isTrue (File.Exists(Path.Combine(output, "open", "index.html"))) "written"
            Expect.isFalse (Directory.Exists(Path.Combine(output, "closed"))) "a gated page is not"
        }

        testCase "no declared pages leaves the API as it is"
        <| fun _ ->
            let api = inner []
            Expect.isTrue (obj.ReferenceEquals(api, DeclaredPages.over DeclaredPages.noNarrative [] api)) "the same API"

        testCase "compose refuses a page whose layout nobody registered, naming the route and the layout"
        <| fun _ ->
            use root = TempDir.create "declared"

            let raised =
                Expect.throwsC
                    (fun () ->
                        composed
                            root
                            (PublicRenderingOptions.withLayout (LayoutName "other") anyLayout
                             >> PublicRenderingCompose.withDeclaredPages [ page "insights/latest" PageAudience.Public ])
                        |> ignore)
                    (fun ex ->
                        Expect.isTrue (ex :? LayoutRefusedException) "the layout refusal"
                        ex.Message)

            Expect.stringContains raised "insights/latest" "the route"
            Expect.stringContains raised "report" "the layout"

        testCase "a registered layout composes, and withDeclaredPages adds to what is declared"
        <| fun _ ->
            let options =
                PublicRenderingOptions.create ()
                |> PublicRenderingCompose.withDeclaredPages [ page "a" PageAudience.Public ]
                |> PublicRenderingCompose.withDeclaredPages [ page "b" PageAudience.Public ]

            Expect.equal (options.DeclaredPages |> List.map _.Route) [ "a"; "b" ] "both, in order"

            use root = TempDir.create "declared"

            let app =
                composed
                    root
                    (PublicRenderingOptions.withLayout (LayoutName "report") anyLayout
                     >> PublicRenderingCompose.withDeclaredPages [ page "a" PageAudience.Public ])

            Expect.contains app.ComposedCompanions "ToolUp.PublicRendering" "composed"

        testCase "a repeated route and a predicate on a capture the route lacks are refused"
        <| fun _ ->
            let typo = {
                page "insights/{date}" PageAudience.Public with
                    Captures = [ "dat", DeclaredPages.Capture.date ]
            }

            let again = {
                page "a" PageAudience.Public with
                    Id = "a-again"
            }

            let refusals =
                DeclaredPages.shapeRefusals [ page "a" PageAudience.Public; again; typo ]

            Expect.equal refusals.Length 2 "both"
            Expect.stringContains refusals[0] "route 'a'" "the repeat"
            Expect.stringContains refusals[1] "'dat'" "the capture"

            use root = TempDir.create "declared"

            Expect.throwsT<InvalidOperationException>
                (fun () ->
                    composed
                        root
                        (PublicRenderingOptions.withLayout (LayoutName "report") anyLayout
                         >> PublicRenderingCompose.withDeclaredPages [ typo ])
                    |> ignore)
                "compose refuses it"

        testCase "a blank or repeated id, and a narrative selected by a capture the route lacks, are refused"
        <| fun _ ->
            let blank = {
                page "b" PageAudience.Public with
                    Id = " "
            }

            let twin = {
                page "c" PageAudience.Public with
                    Id = "a"
            }

            let typo = {
                page "reports/{date}" PageAudience.Public with
                    Narrative =
                        Some {
                            Run = "daily"
                            Capture = Some(NarrativeCapture.ByAddress "day")
                            Body = fun _ document -> Narrative document
                            PublishingPrincipal = None
                            Listing = None
                        }
            }

            let refusals =
                DeclaredPages.shapeRefusals [ page "a" PageAudience.Public; blank; twin; typo ]

            Expect.equal refusals.Length 3 "all three"
            Expect.stringContains refusals[0] "route 'b' has a blank id" "the blank id"
            Expect.stringContains refusals[1] "id 'a'" "the repeated id"
            Expect.stringContains refusals[2] "'day' to select its narrative by" "the narrative's capture"

        testCase "a layout reads the id of the declared page it frames, not its route"
        <| fun _ ->
            let dated = {
                page "insights/{date}" PageAudience.Public with
                    Id = "daily-insights"
            }

            let api = over [ dated ]

            match run (api.GetPage "insights/2026-11-30") with
            | Some served -> Expect.equal (DeclaredPages.idOf served) (Some "daily-insights") "the declared id"
            | None -> failtest "the page answers"

            match run (api.GetPage "about") with
            | Some file -> Expect.isNone (DeclaredPages.idOf file) "a page no declaration served has none"
            | None -> failtest "the file page answers"

        testCaseAsync "a page reads the narrative its capture addresses, whatever was published after it"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore

            let tags day =
                GroundedNarrativeTags.published "daily" [] (Some day)

            let! _ = store.PublishTagged("team-1", "m", None, Narrative.create "Monday", tags "2026-11-30")
            // The next delivery's run publishes after it, and is the latest.
            let! _ = store.PublishTagged("team-1", "m", None, Narrative.create "Tuesday", tags "2026-12-01")

            let dated = {
                page "reports/{date}" PageAudience.Public with
                    Captures = [ "date", DeclaredPages.Capture.date ]
                    Narrative =
                        Some {
                            Run = "daily"
                            Capture = Some(NarrativeCapture.ByAddress "date")
                            Body = fun _ document -> Narrative document
                            PublishingPrincipal = None
                            Listing = None
                        }
            }

            use root = TempDir.create "declared"

            let app =
                composed
                    root
                    (PublicRenderingOptions.withLayout (LayoutName "report") anyLayout
                     >> PublicRenderingCompose.withDeclaredPages [ dated ])

            let services = ServiceCollection()

            services.AddSingleton<ILogger>(ConsoleLogger.ConsoleLogger() :> ILogger)
            |> ignore

            (ServerApp.serviceConfig app).Value services |> ignore
            services.AddSingleton<INarrativeStore>(store) |> ignore
            use provider = services.BuildServiceProvider()
            let api = provider.GetRequiredService<IPublicContentApi>()
            let member' = AccessContexts.forSubject (TeamMember("u1", "team-1"))

            for day, title in [ "2026-11-30", "Monday"; "2026-12-01", "Tuesday" ] do
                match! api.GetPageInContext("reports/" + day, member') with
                | Some { Body = Narrative document } -> Expect.equal document.Title title ("the narrative for " + day)
                | other -> failtestf "%s: %A" day other

            let! missing = api.GetPageInContext("reports/2026-12-02", member')
            Expect.isNone missing "a day nothing was published for answers as a missing page does"
        }

        testCaseAsync "a reader outside a publication's audience is refused at an address as at a fixed tag"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore

            let! _ =
                store.PublishTagged(
                    "team-1",
                    "m",
                    None,
                    Narrative.create "Board",
                    GroundedNarrativeTags.published "daily" [] (Some "2026-11-30")
                )

            let services = ServiceCollection()
            services.AddSingleton<INarrativeStore>(store) |> ignore
            use provider = services.BuildServiceProvider()

            let read =
                DeclaredPages.narrativeReadIn
                    ServerConfig.defaults
                    (ConsoleLogger.ConsoleLogger() :> ILogger)
                    None
                    (Some store)
                    provider

            let servedBy capture = {
                Run = "daily"
                Capture = capture
                Body = fun _ document -> Narrative document
                PublishingPrincipal = None
                Listing = None
            }

            let pages = [
                {
                    page "board/latest" publication with
                        Narrative = Some(servedBy None)
                }
                {
                    page "board/{date}" publication with
                        Narrative = Some(servedBy (Some(NarrativeCapture.ByAddress "date")))
                }
            ]

            let api = DeclaredPages.over read pages (inner [])
            let reader = Subject.PublicationReader "rhea"

            let admitted = {
                AccessContexts.forSubject reader with
                    TokenRoles = AccessContext.tokenRolesFor reader [ "readers" ]
                    Admission = AccessContext.admissionFor reader PrincipalAdmission.PublicationReader
            }

            for slug in [ "board/latest"; "board/2026-11-30" ] do
                match! api.GetPageInContext(slug, admitted) with
                | Some { Body = Narrative document } -> Expect.equal document.Title "Board" (slug + " serves a reader")
                | other -> failtestf "%s: %A" slug other

            let refused = AccessContexts.forSubject (TeamMember("u2", "team-2"))

            // Each answers the page itself, which the handler's audience gate refuses: the refused
            // reader cannot tell a day with a narrative from a day without one.
            for slug in [ "board/latest"; "board/2026-11-30"; "board/2026-12-02" ] do
                match! api.GetPageInContext(slug, refused) with
                | Some found ->
                    Expect.equal found.Audience publication (slug + " carries the publication's audience")

                    Expect.notEqual
                        (AudienceGate.evaluate refused found.Audience)
                        AudienceDecision.Allow
                        (slug + " is refused")
                | None -> failtestf "%s answered as missing to a refused reader" slug

            let! missing = api.GetPageInContext("board/2026-12-02", admitted)
            Expect.isNone missing "an admitted reader finds a day with nothing published missing"
        }

        testCase "a narrative selected by a stored id the route has no capture for is refused"
        <| fun _ ->
            let typo = {
                page "reports/by-id/{id}" PageAudience.Public with
                    Narrative =
                        Some {
                            Run = "daily"
                            Capture = Some(NarrativeCapture.ById "narrative")
                            Body = fun _ document -> Narrative document
                            PublishingPrincipal = None
                            Listing = None
                        }
            }

            match DeclaredPages.shapeRefusals [ typo ] with
            | [ refusal ] -> Expect.stringContains refusal "'narrative' to select its narrative by" "the id's capture"
            | other -> failtestf "%A" other

        testCaseAsync
            "a page serves the narrative its capture names by stored id, one published with no address included"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore

            let! unaddressed =
                store.PublishTagged(
                    "team-1",
                    "m",
                    None,
                    Narrative.create "Before addresses",
                    GroundedNarrativeTags.published "daily" [] None
                )

            let! monday =
                store.PublishTagged(
                    "team-1",
                    "m",
                    None,
                    Narrative.create "Monday",
                    GroundedNarrativeTags.published "daily" [] (Some "2026-11-30")
                )

            // A later run is the latest; neither id serves it.
            let! _ =
                store.PublishTagged(
                    "team-1",
                    "m",
                    None,
                    Narrative.create "Latest",
                    GroundedNarrativeTags.published "daily" [] None
                )

            let byId = {
                page "reports/by-id/{id}" PageAudience.Public with
                    Narrative =
                        Some {
                            Run = "daily"
                            Capture = Some(NarrativeCapture.ById "id")
                            Body = fun _ document -> Narrative document
                            PublishingPrincipal = None
                            Listing = None
                        }
            }

            use root = TempDir.create "declared"

            let app =
                composed
                    root
                    (PublicRenderingOptions.withLayout (LayoutName "report") anyLayout
                     >> PublicRenderingCompose.withDeclaredPages [ byId ])

            let services = ServiceCollection()

            services.AddSingleton<ILogger>(ConsoleLogger.ConsoleLogger() :> ILogger)
            |> ignore

            (ServerApp.serviceConfig app).Value services |> ignore
            services.AddSingleton<INarrativeStore>(store) |> ignore
            use provider = services.BuildServiceProvider()
            let api = provider.GetRequiredService<IPublicContentApi>()
            let member' = AccessContexts.forSubject (TeamMember("u1", "team-1"))

            for id, title in [ unaddressed, "Before addresses"; monday, "Monday" ] do
                match! api.GetPageInContext("reports/by-id/" + string id, member') with
                | Some { Body = Narrative document } ->
                    Expect.equal document.Title title ("the narrative stored as " + title)
                | other -> failtestf "%s: %A" title other

            let stranger = AccessContexts.forSubject (TeamMember("u2", "team-2"))
            let! elsewhere = api.GetPageInContext("reports/by-id/" + string monday, stranger)
            Expect.isNone elsewhere "another team's scope holds nothing under that id: a missing page"
        }

        testCaseAsync
            "an id of another scope or run, one naming nothing and one not well-formed answer as a missing page, each audited"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore
            let events = Fakes.TestEventStore() :> IEventStore
            let daily = GroundedNarrativeTags.published "daily" [] None
            let! board = store.PublishTagged("team-1", "m", None, Narrative.create "Board", daily)
            let! otherScope = store.PublishTagged("team-2", "m", None, Narrative.create "Elsewhere", daily)

            let! otherRun =
                store.PublishTagged(
                    "team-1",
                    "m",
                    None,
                    Narrative.create "Weekly",
                    GroundedNarrativeTags.published "weekly" [] None
                )

            let services = ServiceCollection()
            services.AddSingleton<INarrativeStore>(store) |> ignore
            services.AddSingleton<IEventStore>(events) |> ignore
            use provider = services.BuildServiceProvider()

            let read =
                DeclaredPages.narrativeReadIn
                    ServerConfig.defaults
                    (ConsoleLogger.ConsoleLogger() :> ILogger)
                    None
                    (Some store)
                    provider

            let byId = {
                page "board/by-id/{id}" publication with
                    Narrative =
                        Some {
                            Run = "daily"
                            Capture = Some(NarrativeCapture.ById "id")
                            Body = fun _ document -> Narrative document
                            PublishingPrincipal = None
                            Listing = None
                        }
            }

            let api = DeclaredPages.over read [ byId ] (inner [])
            let reader = Subject.PublicationReader "rhea"

            let admitted = {
                AccessContexts.forSubject reader with
                    TokenRoles = AccessContext.tokenRolesFor reader [ "readers" ]
                    Admission = AccessContext.admissionFor reader PrincipalAdmission.PublicationReader
            }

            match! api.GetPageInContext("board/by-id/" + string board, admitted) with
            | Some { Body = Narrative document } -> Expect.equal document.Title "Board" "the stored narrative"
            | other -> failtestf "%A" other

            let missing = [
                "another scope", string otherScope
                "another run", string otherRun
                "nothing", string (Guid.NewGuid())
                "not well-formed", "not-an-id"
                "not canonical", (string board).ToUpperInvariant()
            ]

            for case, id in missing do
                let! found = api.GetPageInContext("board/by-id/" + id, admitted)
                Expect.isNone found (case + ": a missing page")

            let refused = AccessContexts.forSubject (TeamMember("u2", "team-2"))

            // A reader the audience refuses is handed every one of them, the stored id and the
            // missing ones alike, and the handler refuses it: no answer says which one exists.
            for case, id in ("stored", string board) :: missing do
                match! api.GetPageInContext("board/by-id/" + id, refused) with
                | Some found ->
                    Expect.notEqual
                        (AudienceGate.evaluate refused found.Audience)
                        AudienceDecision.Allow
                        (case + " is refused")
                | None -> failtestf "%s answered as missing to a refused reader" case

            let! rows = events.ReadBySource("team-1", PublicationAudit.SourceModule)

            Expect.equal
                (rows |> List.map _.EventType |> List.countBy id |> List.sort)
                [ PublicationAudit.NarrativeReadType, 1 + missing.Length ]
                "the read and every missing id are audited under the publishing scope; a refusal reads nothing"
        }
        testCaseAsync
            "a publication page serves a narrative citing a view in full to a reader its citation gate admits, and with the view withheld and named to one it refuses"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore

            let citingView = {
                Narrative.create "Board" with
                    Sections = [
                        {
                            Id = "headline"
                            Heading = "Headline"
                            Subheading = None
                            Elements = [ Paragraph [ Metric("Revenue", "1,204", Some "view:regional-sales") ] ]
                        }
                    ]
            }

            let! _ =
                store.PublishTagged("team-1", "m", None, citingView, GroundedNarrativeTags.published "daily" [] None)

            let events = Fakes.TestEventStore() :> IEventStore
            let asked = ResizeArray<string * string>()

            // The view's own rule, as the citation gate judges it: rhea may read the
            // view, nobody else may.
            let views =
                { new ICitationDisclosureGate with
                    member _.Disclose(scope, principal, _, citations) = async {
                        asked.Add((scope.ScopeId, principal))

                        return
                            citations
                            |> List.map (fun citation ->
                                citation,
                                (if principal = "rhea" then
                                     CitationVerdict.Disclosable
                                 else
                                     CitationVerdict.Withheld "Restricted:view-rule"))
                            |> Map.ofList
                    }
                }

            let services = ServiceCollection()
            services.AddSingleton<INarrativeStore>(store) |> ignore
            services.AddSingleton<IEventStore>(events) |> ignore
            services.AddSingleton<ICitationDisclosureGate>(views) |> ignore
            use provider = services.BuildServiceProvider()

            let principals =
                ToolUp.Platform.Jobs.DeclaredPrincipalResolver(
                    Fakes.TestSubjectResolver(Subject.AuthenticatedUser "svc-publisher"),
                    fun _ ->
                        Some {
                            ScopeId = "team-1"
                            Container = "team-team-1"
                            Persist = true
                        }
                )

            let read =
                DeclaredPages.narrativeReadIn
                    ServerConfig.defaults
                    (ConsoleLogger.ConsoleLogger() :> ILogger)
                    (Some principals)
                    (Some store)
                    provider

            let board = {
                page "board/latest" publication with
                    Narrative =
                        Some {
                            Run = "daily"
                            Capture = None
                            Body = fun _ document -> Narrative document
                            PublishingPrincipal = Some "svc-publisher"
                            Listing = None
                        }
            }

            let api = DeclaredPages.over read [ board ] (inner [])

            let readerOf (userId: string) =
                let reader = Subject.PublicationReader userId

                {
                    AccessContexts.forSubject reader with
                        TokenRoles = AccessContext.tokenRolesFor reader [ "readers" ]
                        Admission = AccessContext.admissionFor reader PrincipalAdmission.PublicationReader
                }

            match! api.GetPageInContext("board/latest", readerOf "rhea") with
            | Some { Body = Narrative document } ->
                let text = sprintf "%A" document
                Expect.equal document.Title "Board" "the view's reader is served"
                Expect.stringContains text "1,204" "the figure in full"
                Expect.isFalse (text.Contains "Withheld values") "and no note"
            | other -> failtestf "rhea: %A" other

            match! api.GetPageInContext("board/latest", readerOf "otto") with
            | Some { Body = Narrative document } ->
                let text = sprintf "%A" document
                Expect.equal document.Title "Board" "the narrative is served to a reader the view refuses"
                Expect.isFalse (text.Contains "1,204") "never the figure"

                Expect.stringContains
                    text
                    (NarrativeFacts.notDisclosableMarker "Restricted:view-rule")
                    "the marker names the view's policy"

                Expect.stringContains text "Withheld values" "the note is appended"
                Expect.stringContains text "view:regional-sales" "the note names the citation"
            | other -> failtestf "otto: %A" other

            Expect.equal
                (List.ofSeq asked)
                [ "team-1", "rhea"; "team-1", "otto" ]
                "the citation gate judged each read in the publishing scope, for the reader"

            let! rows = events.ReadBySource("team-1", PublicationAudit.SourceModule)

            Expect.equal
                (rows |> List.map _.EventType |> List.sort)
                (List.sort [ PublicationAudit.NarrativeReadType; PublicationAudit.WithheldType ])
                "the read and the withholding are audited"

            Expect.stringContains
                (rows
                 |> List.find (fun row -> row.EventType = PublicationAudit.WithheldType)
                 |> _.Payload)
                "view:regional-sales (policy Restricted:view-rule)"
                "the withholding names the view citation and its policy"
        }

        // ── A latest page lists its run's recent narratives ──

        let addressed (run: string) (address: string) =
            GroundedNarrativeTags.published run [] (Some address)

        // The list's body writes the narrative's title and each entry's page, newest first.
        let listing (bound: int) : NarrativeListing option =
            Some {
                Bound = bound
                Body =
                    fun _ document listed ->
                        Html(document.Title + "|" + (listed |> List.map _.Slug |> String.concat ";"))
            }

        let servedBy (capture: NarrativeCapture option) (listed: NarrativeListing option) : ServedNarrative = {
            Run = "daily"
            Capture = capture
            Body = fun _ document -> Html document.Title
            PublishingPrincipal = None
            Listing = listed
        }

        let latestListing (audience: PageAudience) (bound: int) = {
            page "reports/latest" audience with
                Narrative = Some(servedBy None (listing bound))
        }

        let datedPage (audience: PageAudience) = {
            page "reports/{date}" audience with
                Captures = [ "date", DeclaredPages.Capture.date ]
                Narrative = Some(servedBy (Some(NarrativeCapture.ByAddress "date")) None)
        }

        let permalinkPage (audience: PageAudience) = {
            page "reports/by-id/{id}" audience with
                Narrative = Some(servedBy (Some(NarrativeCapture.ById "id")) None)
        }

        // The content API the composition root builds over `store`, and `events` when given.
        let listingApi (store: INarrativeStore) (events: IEventStore option) (pages: DeclaredPage list) =
            let root = TempDir.create "declared-listing"

            let app =
                composed
                    root
                    (PublicRenderingOptions.withLayout (LayoutName "report") anyLayout
                     >> PublicRenderingCompose.withDeclaredPages pages)

            let services = ServiceCollection()

            services.AddSingleton<ILogger>(ConsoleLogger.ConsoleLogger() :> ILogger)
            |> ignore

            (ServerApp.serviceConfig app).Value services |> ignore
            services.AddSingleton<INarrativeStore>(store) |> ignore

            events |> Option.iter (fun e -> services.AddSingleton<IEventStore>(e) |> ignore)

            let provider = services.BuildServiceProvider()
            root, provider, provider.GetRequiredService<IPublicContentApi>()

        // The title and the listed pages `slug` answers `reader` with.
        let listedOn (api: IPublicContentApi) (slug: string) (reader: AccessContext) = async {
            match! api.GetPageInContext(slug, reader) with
            | Some { Body = Html text } ->
                match text.Split '|' with
                | [| title; "" |] -> return title, []
                | [| title; pages |] -> return title, List.ofArray (pages.Split ';')
                | _ -> return text, []
            | other -> return failtestf "%s: %A" slug other
        }

        // `inner`, with each list and fetch it is asked for recorded.
        let counting (inner: INarrativeStore) (asked: ResizeArray<string>) =
            { new INarrativeStore with
                member _.Publish(scope, moduleId, route, document) =
                    inner.Publish(scope, moduleId, route, document)

                member _.PublishTagged(scope, moduleId, route, document, tags) =
                    inner.PublishTagged(scope, moduleId, route, document, tags)

                member _.ReplaceLatest(scope, moduleId, route, key, document) =
                    inner.ReplaceLatest(scope, moduleId, route, key, document)

                member _.ReplaceLatestTagged(scope, moduleId, route, key, document, tags) =
                    inner.ReplaceLatestTagged(scope, moduleId, route, key, document, tags)

                member _.List(scope, limit) =
                    asked.Add(sprintf "List %d" limit)
                    inner.List(scope, limit)

                member _.ListByTag(scope, limit, tag) =
                    asked.Add(sprintf "ListByTag %d" limit)
                    inner.ListByTag(scope, limit, tag)

                member _.Get(scope, id) =
                    asked.Add "Get"
                    inner.Get(scope, id)

                member _.GetSection(scope, id, section) = inner.GetSection(scope, id, section)
                member _.DeleteScope scope = inner.DeleteScope scope
            }

        let publicationReader (userId: string) =
            let reader = Subject.PublicationReader userId

            {
                AccessContexts.forSubject reader with
                    TokenRoles = AccessContext.tokenRolesFor reader [ "readers" ]
                    Admission = AccessContext.admissionFor reader PrincipalAdmission.PublicationReader
            }

        testCaseAsync
            "a latest page lists its run's newest narratives, newest first, each at its dated page, to the bound"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore

            for day in 1..7 do
                let! _ =
                    store.PublishTagged(
                        "team-1",
                        "m",
                        None,
                        Narrative.create (sprintf "Day %d" day),
                        addressed "daily" (sprintf "2026-12-%02d" day)
                    )

                ()

            let root, provider, api =
                listingApi store None [ latestListing PageAudience.Public 5; datedPage PageAudience.Public ]

            use _ = root
            use _ = provider
            let! title, listed = listedOn api "reports/latest" (AccessContexts.forSubject (TeamMember("u1", "team-1")))
            Expect.equal title "Day 7" "the page serves the latest narrative"

            Expect.equal
                listed
                [ for day in 7..-1..3 -> sprintf "reports/2026-12-%02d" day ]
                "the five newest, newest first, each at the page that serves it"

            for slug in listed do
                let! found, _ = listedOn api slug (AccessContexts.forSubject (TeamMember("u1", "team-1")))
                Expect.stringStarts found "Day" (slug + " leads to a served narrative")
        }

        testCaseAsync
            "a narrative the reader may not see is never listed, and the list is no shorter for the ones it may not"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore

            for day in 1..3 do
                let! _ =
                    store.PublishTagged(
                        "team-1",
                        "m",
                        None,
                        Narrative.create "Ours",
                        addressed "daily" (sprintf "2026-11-%02d" day)
                    )

                ()

            // Newer than every one of the reader's own: another team's narratives of the run, and
            // the reader's team's narratives of another run, each under addresses of their own.
            for day in 10..28 do
                let! _ =
                    store.PublishTagged(
                        "team-2",
                        "m",
                        None,
                        Narrative.create "Theirs",
                        addressed "daily" (sprintf "2026-12-%02d" day)
                    )

                let! _ =
                    store.PublishTagged(
                        "team-1",
                        "m",
                        None,
                        Narrative.create "Weekly",
                        addressed "weekly" (sprintf "2026-12-%02d" day)
                    )

                ()

            let root, provider, api =
                listingApi store None [ latestListing PageAudience.Public 3; datedPage PageAudience.Public ]

            use _ = root
            use _ = provider
            let! title, ours = listedOn api "reports/latest" (AccessContexts.forSubject (TeamMember("u1", "team-1")))
            Expect.equal title "Ours" "the reader's own latest narrative"

            Expect.equal
                ours
                [ "reports/2026-11-03"; "reports/2026-11-02"; "reports/2026-11-01" ]
                "exactly the reader's own three: no other team's and no other run's, and none missing for them"

            // A second reader, in another scope, is listed its own and none of the first's.
            let! _, theirs = listedOn api "reports/latest" (AccessContexts.forSubject (TeamMember("u2", "team-2")))

            Expect.equal
                theirs
                [ "reports/2026-12-28"; "reports/2026-12-27"; "reports/2026-12-26" ]
                "the other team's reader is listed its own three"
        }

        testCaseAsync
            "a narrative published again under its address is listed once, at the address, for the one its page serves"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore

            let publish title address =
                store.PublishTagged("team-1", "m", None, Narrative.create title, addressed "daily" address)

            let! _ = publish "Monday" "2026-11-30"
            let! _ = publish "Tuesday" "2026-12-01"

            // A run the next delivery overtook publishes Tuesday's report again, five times: each
            // supersedes the last at its address.
            for again in 1..5 do
                let! _ = publish (sprintf "Tuesday again %d" again) "2026-12-01"
                ()

            let root, provider, api =
                listingApi store None [ latestListing PageAudience.Public 2; datedPage PageAudience.Public ]

            use _ = root
            use _ = provider
            let reader = AccessContexts.forSubject (TeamMember("u1", "team-1"))
            let! _, listed = listedOn api "reports/latest" reader

            Expect.equal
                listed
                [ "reports/2026-12-01"; "reports/2026-11-30" ]
                "each address once, and the bound still filled past the superseded ones"

            let! served, _ = listedOn api "reports/2026-12-01" reader
            Expect.equal served "Tuesday again 5" "the entry leads to the narrative its page serves"
        }

        testCaseAsync
            "a run with no dated page lists each narrative at its permalink, one published with no address included"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore

            let! first =
                store.PublishTagged(
                    "team-1",
                    "m",
                    None,
                    Narrative.create "First",
                    GroundedNarrativeTags.published "daily" [] None
                )

            let! second =
                store.PublishTagged("team-1", "m", None, Narrative.create "Second", addressed "daily" "2026-12-01")

            let root, provider, api =
                listingApi store None [ latestListing PageAudience.Public 5; permalinkPage PageAudience.Public ]

            use _ = root
            use _ = provider
            let! _, listed = listedOn api "reports/latest" (AccessContexts.forSubject (TeamMember("u1", "team-1")))

            Expect.equal
                listed
                [ "reports/by-id/" + string second; "reports/by-id/" + string first ]
                "each narrative at its stored id, newest first"
        }

        testCaseAsync "a run that has published nothing lists nothing: its latest page answers its own body"
        <| async {
            let store = InMemoryNarrativeStore() :> INarrativeStore

            let! _ = store.PublishTagged("team-2", "m", None, Narrative.create "Theirs", addressed "daily" "2026-12-01")

            let root, provider, api =
                listingApi store None [ latestListing PageAudience.Public 5; datedPage PageAudience.Public ]

            use _ = root
            use _ = provider

            let! found = api.GetPageInContext("reports/latest", AccessContexts.forSubject (TeamMember("u1", "team-1")))

            Expect.equal
                (bodyText found)
                "reports/latest"
                "the page's own body, with no list and no sign of another team's"
        }

        testCaseAsync "the list's read costs its bound, however much the run has published"
        <| async {
            let inner = InMemoryNarrativeStore() :> INarrativeStore

            // Years of daily narratives, and as many again re-publishing the newest address.
            for day in 0..999 do
                let! _ =
                    inner.PublishTagged(
                        "team-1",
                        "m",
                        None,
                        Narrative.create "Day",
                        addressed "daily" ((DateTime(2024, 1, 1).AddDays(float day)).ToString("yyyy-MM-dd"))
                    )

                ()

            let asked = ResizeArray<string>()

            let root, provider, api =
                listingApi (counting inner asked) None [
                    latestListing PageAudience.Public 5
                    datedPage PageAudience.Public
                ]

            use _ = root
            use _ = provider
            let reader = AccessContexts.forSubject (TeamMember("u1", "team-1"))
            let! _, listed = listedOn api "reports/latest" reader
            Expect.equal listed.Length 5 "the bound"

            Expect.equal
                (List.ofSeq asked)
                [ "ListByTag 1"; "Get"; "ListByTag 5" ]
                "the latest narrative, then the newest five: no narrative fetched and nothing more listed"

            // Every newest entry superseding the same address: the read widens, and stops at four times the bound.
            for _ in 1..100 do
                let! _ =
                    inner.PublishTagged("team-1", "m", None, Narrative.create "Again", addressed "daily" "2026-09-26")

                ()

            asked.Clear()
            let! _, again = listedOn api "reports/latest" reader

            Expect.equal again [ "reports/2026-09-26" ] "one address, the rest beyond the widest window"

            Expect.equal
                (List.ofSeq asked)
                [ "ListByTag 1"; "Get"; "ListByTag 5"; "ListByTag 10"; "ListByTag 20" ]
                "never more than four times the bound"
        }

        testCaseAsync
            "a publication's list is read through its audience and audited, and a refused reader is read nothing and recorded nothing"
        <| async {
            let inner = InMemoryNarrativeStore() :> INarrativeStore
            let events = Fakes.TestEventStore() :> IEventStore

            for day in 1..3 do
                let! _ =
                    inner.PublishTagged(
                        "team-1",
                        "m",
                        None,
                        Narrative.create "Board",
                        addressed "daily" (sprintf "2026-12-%02d" day)
                    )

                ()

            let asked = ResizeArray<string>()

            let root, provider, api =
                listingApi (counting inner asked) (Some events) [ latestListing publication 5; datedPage publication ]

            use _ = root
            use _ = provider
            let! title, listed = listedOn api "reports/latest" (publicationReader "rhea")
            Expect.equal title "Board" "the publication's latest narrative"

            Expect.equal
                listed
                [ "reports/2026-12-03"; "reports/2026-12-02"; "reports/2026-12-01" ]
                "the publishing scope's narratives"

            let! rows = events.ReadBySource("team-1", PublicationAudit.SourceModule)

            let listedRows =
                rows |> List.filter (fun row -> row.EventType = PublicationAudit.ListedType)

            Expect.equal listedRows.Length 1 "the list is audited once, under the publishing scope"

            Expect.stringContains
                listedRows.Head.Payload
                "listed 3 of at most 5 [reports/2026-12-03, reports/2026-12-02, reports/2026-12-01]"
                "naming each page it listed"

            // A reader the audience refuses is handed the page, which the handler refuses, and the
            // store is not asked: neither the answer nor its timing says what the run published.
            asked.Clear()
            let refused = AccessContexts.forSubject (TeamMember("u2", "team-2"))

            match! api.GetPageInContext("reports/latest", refused) with
            | Some found ->
                Expect.equal (bodyText (Some found)) "reports/latest" "the page's own body, listing nothing"
                Expect.notEqual (AudienceGate.evaluate refused found.Audience) AudienceDecision.Allow "and refused"
            | None -> failtest "a refused reader is handed the page"

            Expect.isEmpty (List.ofSeq asked) "nothing is read for a refused reader"
            let! after = events.ReadBySource("team-1", PublicationAudit.SourceModule)
            Expect.equal after.Length rows.Length "and nothing is recorded for it"
        }

        testCase
            "a list is refused on a page selecting by a capture, outside its bound, with nowhere to lead, or to another audience"
        <| fun _ ->
            let refusalsOf pages =
                DeclaredPages.shapeRefusals pages |> String.concat "; "

            let onDated = {
                datedPage PageAudience.Public with
                    Narrative = Some(servedBy (Some(NarrativeCapture.ByAddress "date")) (listing 5))
            }

            Expect.stringContains
                (refusalsOf [ onDated ])
                "only a page serving the latest one does"
                "a dated page lists nothing"

            for bound in [ 0; NarrativeListing.Ceiling + 1 ] do
                Expect.stringContains
                    (refusalsOf [ latestListing PageAudience.Public bound; datedPage PageAudience.Public ])
                    (sprintf "lists %d narratives, outside 1 to %d" bound NarrativeListing.Ceiling)
                    "a bound outside the ceiling"

            Expect.isEmpty
                (DeclaredPages.shapeRefusals [
                    latestListing PageAudience.Public NarrativeListing.Ceiling
                    datedPage PageAudience.Public
                ])
                "the ceiling itself is admitted"

            Expect.stringContains
                (refusalsOf [ latestListing PageAudience.Public 5 ])
                "no dated or permalink page of that run"
                "a run with no page to lead to"

            Expect.stringContains
                (refusalsOf [ latestListing PageAudience.Public 5; datedPage publication ])
                "whose audience is not its own"
                "entries leading to a page of another audience"

            Expect.throws
                (fun () ->
                    DeclaredPages.refuseAtCompose (Map.ofList [ LayoutName "report", anyLayout ]) [
                        latestListing PageAudience.Public 51
                        datedPage PageAudience.Public
                    ])
                "the composition refuses it"
    ]