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
    ]