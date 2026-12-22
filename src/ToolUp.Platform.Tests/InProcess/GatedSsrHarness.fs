// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.GatedSsrHarness

open System
open System.IO
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Giraffe
open Giraffe.ViewEngine
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Infra.EntityStore
open ToolUp.Platform.Infra.IEntityStore
open ToolUp.Platform.Config.NotificationChannel
open ToolUp.PublicRendering
open ToolUp.Platform.Tests.Support
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// The gated-page host, its publications and its readers, for the core cases and
// for the ones that sign a principal in.

/// The wording a read with no reader's locale is worded in: the SDK's seed in
/// its default locale.
let defaultWording: NarrativeNoteWording = {
    Translations = DeploymentTranslations.sdk.Translations
    Locale = I18nDefaults.defaultFallback
    Fallback = I18nDefaults.defaultFallback
}

let user = AccessContexts.forSubject (AuthenticatedUser "u1")

// ─── 3. Handler authorization pre-check ─────────────────────────────

let layouts: Map<LayoutName, PublicPage -> XmlNode> =
    Map[(LayoutName "page", (fun (p: PublicPage) -> html [] [ body [] [ str p.Title ] ]))]

let mkPage (slug: string) (audience: PageAudience) : PublicPage = {
    Slug = Slug slug
    Title = $"Title-{slug}"
    Description = ""
    Body = Html $"body-{slug}"
    Layout = LayoutName "page"
    Frontmatter = Map.empty
    PublishedAt = None
    Collection = None
    Status = Published
    Audience = audience
}

let mkApi (pages: Map<string, PublicPage>) : IPublicContentApi =
    { new IPublicContentApi with
        member _.GetPage slug = async { return Map.tryFind slug pages }
        member _.ListPages _ = async { return pages |> Map.toList |> List.map snd }

        member this.ListPagesPublic(now, prefix) =
            PublicContentApi.defaultListPagesPublic this now prefix

        member _.GetCollection _ = async { return [] }
        member _.GetPageInContext(slug, _ctx) = async { return Map.tryFind slug pages }
    }

let base64Url (bytes: byte[]) =
    Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=')

/// The pages of the probe: one per audience.
let pipelinePages =
    [
        mkPage "open" PageAudience.Public
        mkPage "members" PageAudience.Authenticated
        mkPage "editors" (PageAudience.ScopeGated [ "editor" ])
        mkPage "client-alice" (PageAudience.ClientGated "alice")
        mkPage "client-team-a" (PageAudience.ClientGated "team-a")
    ]
    |> List.map (fun p -> Slug.value p.Slug, p)
    |> Map.ofList

/// Build a host whose request pipeline is the SDK's, in the SDK's order:
/// `ScopeResolutionMiddleware` → `SurfaceEnforcementMiddleware` → routes,
/// with the SDK's own scope-resolution registrations (the `ISubjectResolver`
/// and the scoped `AccessContext` factory). The routes are an `/api/x`
/// control and the public-page catch-all.
///
/// Team data: `team-a` has members `carol` (holds `editor`), `dave` (holds
/// only `viewer`) and `erin` (no permissions configured at all). `alice`
/// and `bob` belong to no team.
let startHostWithApi
    (api: IPublicContentApi)
    (surfaces: SurfaceProfile list)
    (auth: IAuthProvider)
    (configure: IServiceCollection -> unit)
    (extraRoutes: HttpHandler list)
    : Async<IHost> =
    async {
        let config = {
            ServerConfig.defaults with
                Surfaces = surfaces
        }

        let hasTeams = DeploymentConfig.hasTeamScope config
        let blob = ToolUp.Platform.Testing.Fakes.standardBlobStorage ()
        let notifications = InMemoryNotificationChannel(None) :> INotificationChannel
        let teamStore = TeamManagement.TeamStore(blob, notifications, Logger.silent)

        let permissionStore =
            PermissionStore.PermissionStore(blob) :> PermissionStore.IPermissionStore

        if hasTeams then
            let teams = teamStore :> TeamManagement.ITeamStore
            let! _ = teams.CreateTeam(TeamId "team-a", "Team A")

            for userId in [ "carol"; "dave"; "erin" ] do
                let! _ = teams.AddMember(TeamId "team-a", UserId userId, TeamRole.Member)
                let! _ = teams.SetActiveTeam(UserId userId, TeamId "team-a")
                ()

            let! _ =
                permissionStore.SetMemberPermissions(
                    TeamId "team-a",
                    UserId "carol",
                    "editor",
                    [ ModulePermission.Read ]
                )

            let! _ =
                permissionStore.SetMemberPermissions(
                    TeamId "team-a",
                    UserId "dave",
                    "viewer",
                    [ ModulePermission.Read ]
                )

            ()

        let host =
            Host
                .CreateDefaultBuilder()
                .ConfigureWebHostDefaults(fun webHost ->
                    webHost
                        .UseTestServer()
                        .ConfigureServices(fun services ->
                            services.AddGiraffe() |> ignore
                            services.AddDataProtection() |> ignore
                            services.AddSingleton<ILogger>(Logger.silent) |> ignore
                            services.AddSingleton<IAuthProvider>(auth) |> ignore

                            if hasTeams then
                                services.AddSingleton<TeamManagement.ITeamStore>(teamStore) |> ignore

                            configure services

                            services.AddSingleton<PermissionStore.IPermissionStore>(permissionStore)
                            |> ignore

                            ComposeScopeResolver.registerScopeResolution
                                services
                                config
                                (if hasTeams then Some teamStore else None)
                                notifications
                                Logger.silent
                                []
                                []
                                []
                                None)
                        .Configure(fun (app: IApplicationBuilder) ->
                            app.UseMiddleware<Middleware.ScopeResolutionMiddleware>(config) |> ignore
                            app.UseMiddleware<SurfaceEnforcement.SurfaceEnforcementMiddleware>() |> ignore

                            app.UseGiraffe(
                                choose [
                                    yield! extraRoutes
                                    route "/api/x" >=> text "api"
                                    PublicPageHandler.handler api layouts
                                ]
                            ))
                    |> ignore)
                .Build()

        do! host.StartAsync() |> Async.AwaitTask
        return host
    }

let startHostWith
    (surfaces: SurfaceProfile list)
    (auth: IAuthProvider)
    (configure: IServiceCollection -> unit)
    (extraRoutes: HttpHandler list)
    : Async<IHost> =
    startHostWithApi (mkApi pipelinePages) surfaces auth configure extraRoutes

/// The credential a request carries.
type Credential =
    | NoCredential
    | GarbageBearer
    | Bearer of userId: string
    | SessionCookie of sessionId: string

/// The authenticated deployment of the probe, plus a team surface so a
/// principal can actually hold a role.
let authenticatedSurface = [ SurfaceProfile.individual; SurfaceProfile.team ]

let boardAudience: PublicationAudience = {
    Readers = [ "board-readers" ]
    PublishingScope = "team-a"
}

let otherAudience: PublicationAudience = {
    Readers = [ "other-readers" ]
    PublishingScope = "team-b"
}

let reportDocument (title: string) (factRef: string option) : ToolUp.Platform.Narrative.NarrativeDocument = {
    Title = title
    Subtitle = None
    Sections = [
        {
            Id = "headline"
            Heading = "Headline"
            Subheading = None
            Elements = [
                ToolUp.Platform.Narrative.Paragraph [ ToolUp.Platform.Narrative.Metric("Revenue", "1,204", factRef) ]
            ]
        }
    ]
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

let auditJson = JsonSerializerOptions(JsonSerializerDefaults.Web)

let publicationRows (events: IEventStore) (scopeId: string) = async {
    let! rows = events.ReadBySource(scopeId, PublicationAudit.SourceModule)

    return
        rows
        |> List.map (fun e -> e.EventType, JsonSerializer.Deserialize<PublicationAuditRow>(e.Payload, auditJson))
}

// ─── 7b. the composed pipeline ───────────────────────────────────────

/// The probe's content API: `reports/latest` is the board's publication,
/// its body the latest narrative the run published in team-a — read through
/// `PublicationRead`, as a deployment's page producer would; every other
/// slug is a fixed page.
let publicationApi (store: INarrativeStore) (events: IEventStore) : IPublicContentApi =
    let fixedPages =
        pipelinePages
        |> Map.add "other/latest" (mkPage "other/latest" (PageAudience.Publication otherAudience))

    { new IPublicContentApi with
        member _.GetPage slug = async { return Map.tryFind slug fixedPages }
        member _.ListPages _ = async { return fixedPages |> Map.toList |> List.map snd }

        member this.ListPagesPublic(now, prefix) =
            PublicContentApi.defaultListPagesPublic this now prefix

        member _.GetCollection _ = async { return [] }

        member _.GetPageInContext(slug, ctx) = async {
            match slug with
            | "reports/latest" ->
                let shell = mkPage slug (PageAudience.Publication boardAudience)

                match!
                    PublicationRead.latestNarrative
                        defaultWording
                        store
                        None
                        (Some events)
                        boardAudience
                        slug
                        "run:board"
                        ctx
                with
                | PublicationNarrative.Served(_, doc, _) ->
                    return
                        Some {
                            shell with
                                Title = doc.Title
                                Body = ContentBody.Narrative doc
                        }
                | _ -> return Some shell
            | _ -> return Map.tryFind slug fixedPages
        }
    }

/// A request with `token` (if any) as a bearer.
let sendMethod (client: HttpClient) (verb: HttpMethod) (token: string option) (path: string) = async {
    use request = new HttpRequestMessage(verb, path)

    token
    |> Option.iter (fun t -> request.Headers.Add("Authorization", "Bearer " + t))

    use! response = client.SendAsync request |> Async.AwaitTask
    let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
    return int response.StatusCode, body
}

/// The non-publication API surface of the probe beside `/api/x`: team
/// management and the assistant.
let appApiRoutes: HttpHandler list = [
    POST >=> route "/api/TeamApi/CreateTeam" >=> text "team created"
    POST >=> route "/api/ai/chat" >=> text "assistant"
]

/// A non-`/api`, non-page probe that reports what scope
/// resolution stashed: the subject's kind and the storage container, or
/// `none` when no scope was stashed.
let scopeProbeRoute: HttpHandler =
    GET
    >=> route "/probe/scope"
    >=> fun next ctx ->
        let kind =
            match AccessContext.subjectOf ctx.Items with
            | Some subject -> $"%A{Subject.kind subject}"
            | _ -> "unresolved"

        let container =
            match AccessContext.scopeOf ctx.Items with
            | Some scope -> scope.Container
            | _ -> "none"

        text $"{kind}|{container}" next ctx

/// The anonymous-open `/api` routes a reader is also refused:
/// `/api/x` (open to anonymous callers on an anonymous-only deployment,
/// whose `/api/` bridge is `public_`) and the two query-param SSE routes
/// (`public_` under the default `SseAuthMode = QueryParamFallback`).
let anonymousOpenApiRoutes: HttpHandler list = [
    GET >=> route "/api/notifications" >=> text "notification stream"
    GET >=> route "/api/ai/events" >=> text "assistant stream"
]

/// The `(stream, event)` rows an audit log has been handed so far.
let rowsOf (audit: TestAuditLog) =
    audit.Records |> List.map (fun r -> r.StreamKey, r.Event)

/// A grant store over a fresh in-memory blob storage.
let freshGrantStore () =
    BlobPublicationReaderGrantStore(ToolUp.Platform.Testing.Fakes.standardBlobStorage (), None)
    :> IPublicationReaderGrantStore