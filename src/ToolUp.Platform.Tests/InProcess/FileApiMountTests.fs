// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.FileApiMountTests

// ─── The client calls the file API only where the server mounts it ───
//
// The server mounts `FileManagementApi` only when some composed module
// declares a data type, and the client shell used to call it whenever its
// data-manager slot was filled — so a deployment that filled the slot with a
// module that does not use forge's file API paid a 404 boot degradation and a
// recurring epoch-check failure. The fix is ONE predicate on the server
// (`BuildRouteHandlers.fileManagementMounted`) that both mounts the API and is
// advertised on `PlatformInfo.FileManagementMounted`; the client reads that
// advertisement before any file-API call.
//
// The claims are pinned where they are decided:
//
//   1. Through the REAL composed router, the advertisement equals the mount:
//      with no data type `ListFiles` is a 404 and `GetPlatformInfo` says
//      `false`; with one, the route answers and it says `true`. A test of the
//      predicate alone would pass unchanged if the router stopped using it.
//   2. The client's boot decision, fed the advertisement the server actually
//      sent, loads the snapshot exactly where the route exists — so the two
//      sides cannot drift.
//   3. `SessionEpoch` makes no read while unarmed (no data types: no call, no
//      "epoch check failed"), and armed it reads and still detects a reset.

open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Giraffe
open ProcessedDataTypes
open ToolUp.Platform
open ToolUp.Platform.FileProcessor
open ToolUp.Platform.Config
open ToolUp.Platform.Compose

// ─── Fixtures ─────────────────────────────────────────────────────────

/// A minimal `DataType` whose `Detect` / `Process` are never invoked — the
/// route composition reads only whether the list is empty.
let private stubDataType (id: string) : DataType = {
    Info = {
        Id = id
        DisplayName = id
        Schema = None
    }
    Id = id
    SchemaVersion = DataTypes.initialSchemaVersion
    Migrations = []
    Detect = fun _ -> async { return false }
    Process = fun _ -> async { return failwith "stub DataType.Process is never called by route composition" }
}

/// The route list exactly as `compose` mounts it: the real
/// `buildRouteHandlers` over `config`, the composition's handlers, its data
/// types and its notification mode.
let private composedRouterWith
    (config: ServerConfig)
    (handlers: HttpHandler list)
    (dataTypes: DataType list)
    (notifications: NotificationMode)
    : HttpHandler list =
    let built =
        BuildRouteHandlers.buildRouteHandlers
            config
            handlers
            dataTypes
            ComposeExtensions.empty
            []
            None
            notifications
            None
            None

    [ built.Router [] ]

/// The route list over `ServerConfig.defaults` with only the data types varied.
let private composedRouter (dataTypes: DataType list) : HttpHandler list =
    composedRouterWith ServerConfig.defaults [] dataTypes NoNotifications

/// A logger that drops everything — the remoting error handler resolves one,
/// and a mounted-but-unprovisioned file API (no store registered here) must
/// answer with an error status rather than throw past the host.
let private silentLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

/// POST each remoting path against one fresh host; returns status and body
/// per path, in order.
let private postAllWith (register: IServiceCollection -> unit) (routes: HttpHandler list) (paths: string list) = async {
    use host =
        Host
            .CreateDefaultBuilder()
            .ConfigureWebHostDefaults(fun webHost ->
                webHost
                    .UseTestServer()
                    .ConfigureServices(fun services ->
                        services.AddGiraffe() |> ignore
                        services.AddSingleton<ILogger>(silentLogger) |> ignore
                        register services)
                    .Configure(fun (app: IApplicationBuilder) ->
                        // A mounted file API reaches its handler, which fails
                        // here for want of a store; the error handler turns that
                        // into a 500, so "mounted" reads as any status but 404 —
                        // the route matched — exactly as an unmounted one 404s.
                        app
                            .UseGiraffeErrorHandler(fun _ _ -> setStatusCode 500 >=> text "handler reached")
                            .UseGiraffe(choose routes))
                |> ignore)
            .Build()

    do! host.StartAsync() |> Async.AwaitTask
    use client = host.GetTestClient()

    let! results =
        paths
        |> List.map (fun path -> async {
            use content = new StringContent("[]", Encoding.UTF8, "application/json")
            use! resp = client.PostAsync(path, content) |> Async.AwaitTask
            let! text = resp.Content.ReadAsStringAsync() |> Async.AwaitTask
            return resp.StatusCode, text
        })
        |> Async.Sequential

    do! host.StopAsync() |> Async.AwaitTask
    return List.ofArray results
}

/// POST each remoting path against one fresh host with no further services.
let private postAll (routes: HttpHandler list) (paths: string list) = postAllWith ignore routes paths

let private platformInfoPath = "/api/PlatformInfoApi/GetPlatformInfo"
let private listFilesPath = "/api/FileManagementApi/ListFiles"
let private sessionInfoPath = "/api/FileManagementApi/GetSessionInfo"

/// What a client sees for a composition: the advertisement it decodes from
/// `GetPlatformInfo`, and whether the file API's routes resolve at all.
let private observe (dataTypes: DataType list) = async {
    let! results = postAll (composedRouter dataTypes) [ platformInfoPath; listFilesPath; sessionInfoPath ]

    match results with
    | [ (infoStatus, infoBody); (listStatus, _); (sessionStatus, _) ] ->
        Expect.equal infoStatus HttpStatusCode.OK "PlatformInfoApi is always mounted and ungated"
        use doc = JsonDocument.Parse infoBody
        let root = doc.RootElement

        let info: PlatformInfo = {
            RequiresAuth = root.GetProperty("RequiresAuth").GetBoolean()
            FileManagementMounted = root.GetProperty("FileManagementMounted").GetBoolean()
            NotificationsMounted = root.GetProperty("NotificationsMounted").GetBoolean()
            PresenceServed = None
        }

        let routeMounted =
            listStatus <> HttpStatusCode.NotFound
            && sessionStatus <> HttpStatusCode.NotFound

        let routeAbsent =
            listStatus = HttpStatusCode.NotFound && sessionStatus = HttpStatusCode.NotFound

        Expect.isTrue (routeMounted || routeAbsent) "ListFiles and GetSessionInfo are mounted together or not at all"
        return info, routeMounted
    | other -> return failtestf "expected three responses, got %A" other
}

let private compositions = [ "no data types", []; "one data type", [ stubDataType "SalesData" ] ]

/// A counting epoch source: each read returns the next epoch in `epochs`
/// (the last one repeating), so a test sees both how many reads a check
/// made and what a reset looks like.
let private countingSource (epochs: System.Guid list) =
    let mutable calls = 0

    let read () = async {
        let epoch = epochs |> List.item (min calls (epochs.Length - 1))
        calls <- calls + 1

        return ({ Epoch = epoch; FileCount = 0 }: SessionStoreInfo)
    }

    read, (fun () -> calls)

/// Leave the process-wide `SessionEpoch` exactly as a fresh tab has it.
let private disarm () =
    SessionEpoch.useSessionInfoSource None
    SessionEpoch.reset ()

[<Tests>]
let tests =
    testList "Phase 1046 — the client calls the file API only where the server mounts it" [

        test "the server predicate is 'some module declares a data type'" {
            Expect.isFalse (BuildRouteHandlers.fileManagementMounted []) "no data type ⇒ not mounted"

            Expect.isTrue
                (BuildRouteHandlers.fileManagementMounted [ stubDataType "SalesData" ])
                "a data type ⇒ mounted"
        }

        testAsync "no data types: the file API 404s and PlatformInfo advertises it as not mounted" {
            let! info, routeMounted = observe []
            Expect.isFalse routeMounted "no data type ⇒ FileManagementApi is not mounted"
            Expect.isFalse info.FileManagementMounted "the advertisement says so"
        }

        testAsync "data types: the file API answers and PlatformInfo advertises it as mounted" {
            let! info, routeMounted = observe [ stubDataType "SalesData" ]
            Expect.isTrue routeMounted "a data type ⇒ FileManagementApi is mounted"
            Expect.isTrue info.FileManagementMounted "the advertisement says so"
        }

        testAsync "client and server agree: the boot snapshot load happens exactly where the route exists" {
            for name, dataTypes in compositions do
                let! info, routeMounted = observe dataTypes

                // A filled data-manager slot — the FortnumInsights shape the
                // phase is about, and the only case the shell ever loaded in.
                Expect.equal
                    (Client.loadsDataSnapshotOnBoot (Some "data-manager") info)
                    routeMounted
                    (sprintf "%s: the client loads the snapshot iff the server mounted the API" name)

                Expect.isFalse
                    (Client.loadsDataSnapshotOnBoot None info)
                    (sprintf "%s: an empty data-manager slot never loads the snapshot" name)
        }

        testSequenced
        <| testList "SessionEpoch reads only where the file API is mounted" [

            testAsync "unarmed (no data types): a check makes no read and reports nothing" {
                try
                    let read, calls = countingSource [ System.Guid.NewGuid() ]
                    SessionEpoch.useSessionInfoSource (Some read)
                    // The advertisement for a composition with no data type.
                    SessionEpoch.setFileApiMounted false

                    let! first = SessionEpoch.check ()
                    let! second = SessionEpoch.check ()

                    Expect.equal (calls ()) 0 "no GetSessionInfo call while the file API is not mounted"
                    Expect.isNone first "no reset reported"
                    Expect.isNone second "no reset reported"
                    Expect.isNone (SessionEpoch.current ()) "nothing cached"
                    Expect.isFalse (SessionEpoch.fileApiMounted ()) "disarmed"
                finally
                    disarm ()
            }

            testAsync "armed (data types): the check reads the epoch and still detects a reset" {
                try
                    let before, after = System.Guid.NewGuid(), System.Guid.NewGuid()
                    let read, calls = countingSource [ before; after ]
                    SessionEpoch.useSessionInfoSource (Some read)

                    do! SessionEpoch.prime ()
                    Expect.equal (SessionEpoch.current ()) (Some before) "prime seeds the epoch"

                    let! reset = SessionEpoch.check ()
                    Expect.equal (calls ()) 2 "one read per check"

                    match reset with
                    | Some notice ->
                        Expect.equal notice.PreviousEpoch (Some before) "the epoch this tab held"
                        Expect.equal notice.CurrentEpoch after "the store now behind it"
                    | None -> failtest "a moved epoch is a reset"
                finally
                    disarm ()
            }

            test "disarming drops the cached epoch" {
                try
                    let read, _ = countingSource [ System.Guid.NewGuid() ]
                    SessionEpoch.useSessionInfoSource (Some read)
                    SessionEpoch.prime () |> Async.RunSynchronously
                    Expect.isSome (SessionEpoch.current ()) "seeded"

                    SessionEpoch.setFileApiMounted false
                    Expect.isNone (SessionEpoch.current ()) "an epoch from an unmounted store is not kept"
                finally
                    disarm ()
            }
        ]
    ]

// ─── The stream and module APIs, advertised from their mount ───
//
// The same claim as above, for two more surfaces: the
// notification stream (one predicate mounts it and fills
// `PlatformInfo.NotificationsMounted`), and the typed module APIs (what
// `ServerModule.withGuardedApi` mounts is what `AccessibleModulesResponse.ServedApis`
// names, to a caller who may open the module, and only where no handler the
// composition cannot read could serve a route too).

/// A typed module API the probe module serves.
type ProbeLibraryApi = {
    [<AllowAnonymous>]
    ListProbes: unit -> Async<string list>
}

let private probeApi: ProbeLibraryApi = {
    ListProbes = fun () -> async { return [] }
}

let private notificationsPath = "/api/notifications"
let private accessiblePath = "/api/AccessibilityApi/GetAccessibleModules"
let private probePath = "/api/ProbeLibraryApi/ListProbes"

/// What a client sees of the notification stream for a notification mode:
/// the advertisement, and whether the route resolves at all.
let private observeNotifications (mode: NotificationMode) = async {
    let! results = postAll (composedRouterWith ServerConfig.defaults [] [] mode) [ platformInfoPath; notificationsPath ]

    match results with
    | [ (infoStatus, infoBody); (streamStatus, _) ] ->
        Expect.equal infoStatus HttpStatusCode.OK "PlatformInfoApi is always mounted and ungated"
        use doc = JsonDocument.Parse infoBody
        return doc.RootElement.GetProperty("NotificationsMounted").GetBoolean(), streamStatus <> HttpStatusCode.NotFound
    | other -> return failtestf "expected two responses, got %A" other
}

/// `ServedApis` as the wire carries an option of a string list.
let private servedApisOf (root: JsonElement) : string list option =
    let names (array: JsonElement) =
        array.EnumerateArray() |> Seq.map _.GetString() |> List.ofSeq

    match root.GetProperty("ServedApis") with
    | value when value.ValueKind = JsonValueKind.Null -> None
    | value when value.ValueKind = JsonValueKind.Array -> Some(names value)
    | value when value.ValueKind = JsonValueKind.Object && value.TryGetProperty("Fields") |> fst ->
        Some(names (value.GetProperty("Fields").[0]))
    | other -> failtestf "unexpected ServedApis shape: %s" (other.GetRawText())

/// What a client of `app` sees: the accessible-modules answer's
/// `ServedApis`, and the status of a POST to the probe API's route.
/// `ServedModuleApis` is built as `ServerApp.run` builds it, from the module
/// routes and the composed extensions (the tiers' and the deployment's own
/// handlers); `register` adds what else the host registers, such as the
/// caller's `AccessContext`.
let private observeComposition (config: ServerConfig) (register: IServiceCollection -> unit) (app: ServerApp) = async {
    let served = ServerApp.servedModuleApis app (ServerApp.composedExtensions app)

    let config = {
        config with
            ModuleNames = app.ModuleNames
    }

    let registerAll (services: IServiceCollection) =
        services.AddSingleton<PlatformApiHandler.ServedModuleApis>(served) |> ignore
        register services

    let! results =
        postAllWith registerAll (composedRouterWith config app.Handlers [] NoNotifications) [
            accessiblePath
            probePath
        ]

    match results with
    | [ (accessStatus, accessBody); probe ] ->
        Expect.equal accessStatus HttpStatusCode.OK "AccessibilityApi is always mounted"
        use doc = JsonDocument.Parse accessBody
        return servedApisOf doc.RootElement, probe
    | other -> return failtestf "expected two responses, got %A" other
}

/// Whether the probe route's guard refused the caller: a guarded API answers
/// its refusal with 403.
let private refused (status: HttpStatusCode, _: string) = status = HttpStatusCode.Forbidden

/// The probe module: with or without its typed API, and with or without a
/// handler the composition cannot read.
let private probeModule (withApi: bool) (withOpaque: bool) =
    ServerModule.create "Probe"
    |> fun m ->
        if withApi then
            m |> ServerModule.withGuardedApi (fun _ -> probeApi)
        else
            m
    |> fun m ->
        if withOpaque then
            m |> ServerModule.withHandlers [ route "/probe/raw" >=> text "raw" ]
        else
            m

/// A composition of the probe module, through the real `ServerApp.addModule`,
/// observed by the caller `register` stamps. Returns what the
/// accessible-modules answer names and whether the probe API's route resolves.
let private observeModuleApis
    (config: ServerConfig)
    (register: IServiceCollection -> unit)
    (withApi: bool)
    (withOpaque: bool)
    =
    async {
        let! named, (probeStatus, _) =
            ServerApp.empty
            |> ServerApp.addModule (probeModule withApi withOpaque)
            |> observeComposition config register

        return named, probeStatus <> HttpStatusCode.NotFound
    }

/// The probe module with its API, observed by a caller whose `AccessContext`
/// is `access`.
let private observeAs (access: AccessContext) =
    ServerApp.empty
    |> ServerApp.addModule (probeModule true false)
    |> observeComposition ServerConfig.defaults (fun services -> services.AddSingleton<AccessContext>(access) |> ignore)

let private teamMember (permissions: ModulePermissions) =
    AccessContext.ofSubject permissions (TeamMember("member", "team"))

/// Stamps a member with every module as the caller.
let private asMember (services: IServiceCollection) =
    services.AddSingleton<AccessContext>(teamMember ModulePermissions.Unrestricted)
    |> ignore

/// A platform administrator viewing a team that hides the probe module from
/// its navigation.
let private adminOfTeamHidingProbe = {
    teamMember ModulePermissions.Unrestricted with
        ModuleExposure = Map [ "Probe", ModuleExposure.Hidden ]
        PlatformRole = Some PlatformRole.PlatformAdmin
}

/// The callers the law is checked over.
let private callers: (string * AccessContext) list = [
    "a platform admin, the hosting module hidden", adminOfTeamHidingProbe
    "a member with every module", teamMember ModulePermissions.Unrestricted
    "a member with no module", teamMember ModulePermissions.none
    "a member granted the module", teamMember (ModulePermissions.Restricted(Map [ "Probe", [ ModulePermission.Read ] ]))
    "a member granted another module",
    teamMember (ModulePermissions.Restricted(Map [ "Other", [ ModulePermission.Read ] ]))
    "a member, the module unavailable to the team",
    {
        teamMember ModulePermissions.Unrestricted with
            ModuleExposure = Map [ "Probe", ModuleExposure.Unavailable ]
    }
]

/// The Knowledge Base as a deployment composes it: the RAG tier (and the AI
/// tier beneath it), the Knowledge Base module with or without its Platform
/// Library API, and the dev usage endpoint.
let private knowledgeBaseDeployment (withLibrary: bool) =
    let config = {
        ServerConfig.defaults with
            EnableDevEndpoints = true
    }

    let rag =
        ToolUp.RAG.RAGCompose.RagOptions.create
            HostedServiceGateTests.stubAiFactory
            HostedServiceGateTests.stubProviderProfile
            HostedServiceGateTests.embedder

    let knowledgeBase =
        ServerModule.create "KnowledgeBase"
        |> fun m ->
            if withLibrary then
                m
                |> ServerModule.withGuardedApi KnowledgeBase.ServerPlatformAdmin.platformKnowledgeApi
            else
                m

    ServerApp.empty
    |> ServerApp.withConfig config
    |> ToolUp.RAG.RAGCompose.withRAG rag
    |> ServerApp.addModule knowledgeBase
    |> KnowledgeBase.ServerUploadPolicy.withKnowledgeUsageEndpoint

let private libraryApi = "IPlatformKnowledgeApi"

/// Source files under `src/` that append to the router outside the one
/// builder that records what each handler serves.
let private rawAppends () : string list =
    let srcRoot =
        System.IO.Path.Combine(ToolUp.Platform.Tests.Contracts.ArchitectureFitness.repoRoot (), "src")

    let rawAppend =
        System.Text.RegularExpressions.Regex(@"(Extensions\.Handlers|baseExt\w*\.Handlers)\s*@|Contribution\.routes\s")

    // The extension record's own builder and the composition fold that
    // reads it, and the tests.
    let exempt (path: string) =
        let file = System.IO.Path.GetFileName path

        file = "ComposeExtensions.fs"
        || file = "ServerApp.fs"
        || path.Contains("Tests")
        || ToolUp.Platform.Tests.Contracts.ArchitectureFitness.isGeneratedPath path
        || ToolUp.Platform.Tests.Contracts.ArchitectureFitness.isPrunedPath path

    System.IO.Directory.EnumerateFiles(srcRoot, "*.fs", System.IO.SearchOption.AllDirectories)
    |> Seq.filter (fun path -> not (exempt path))
    |> Seq.filter (fun path ->
        let source = System.IO.File.ReadAllText path
        // A doc comment may name the API it replaces.
        let code =
            source.Split('\n')
            |> Array.filter (fun line -> not (line.TrimStart().StartsWith "//"))
            |> String.concat "\n"

        rawAppend.IsMatch code)
    |> Seq.map (fun path -> System.IO.Path.GetRelativePath(srcRoot, path))
    |> List.ofSeq

let private presenceRosterPath = "/api/IPresenceApi/Roster"

/// What a client of `app` under `config` sees of the presence API:
/// `PlatformInfo.PresenceServed`, and whether the API's route resolves at
/// all. The routes are the composition's own (`ServerApp.Handlers` and the
/// composed extensions' handlers) under the real router; `ServedModuleApis`
/// is registered as `ServerApp.run` registers it, unless `registerServed` is
/// false (a deployment that composes its routes without the fluent root).
let private observePresenceWith (registerServed: bool) (config: ServerConfig) (app: ServerApp) = async {
    let extensions = ServerApp.composedExtensions app
    let served = ServerApp.servedModuleApis app extensions

    let register (services: IServiceCollection) =
        if registerServed then
            services.AddSingleton<PlatformApiHandler.ServedModuleApis>(served) |> ignore

    let routes =
        let built =
            BuildRouteHandlers.buildRouteHandlers
                {
                    config with
                        ModuleNames = app.ModuleNames
                }
                app.Handlers
                []
                extensions
                []
                None
                NoNotifications
                None
                None

        [ built.Router [] ]

    let! results = postAllWith register routes [ platformInfoPath; presenceRosterPath ]

    match results with
    | [ (infoStatus, infoBody); (rosterStatus, _) ] ->
        Expect.equal infoStatus HttpStatusCode.OK "PlatformInfoApi is always mounted and ungated"
        use doc = JsonDocument.Parse infoBody

        let advertised =
            match doc.RootElement.GetProperty("PresenceServed") with
            | value when value.ValueKind = JsonValueKind.Null -> None
            | value when value.ValueKind = JsonValueKind.True -> Some true
            | value when value.ValueKind = JsonValueKind.False -> Some false
            | value when value.ValueKind = JsonValueKind.Object && value.TryGetProperty("Fields") |> fst ->
                Some(value.GetProperty("Fields").[0].GetBoolean())
            | other -> failtestf "unexpected PresenceServed shape: %s" (other.GetRawText())

        return advertised, rosterStatus <> HttpStatusCode.NotFound
    | other -> return failtestf "expected two responses, got %A" other
}

let private observePresence = observePresenceWith true

let private presenceOn = {
    ServerConfig.defaults with
        Presence = FeatureMode.Enabled
}

/// A deployment that mounts forge's presence handler itself, with the
/// server setting off, through the builder that records what it serves.
let private describedOwnPresence =
    ServerApp.empty
    |> ServerApp.withExtensions (
        ComposeExtensions.addHandlers
            [ DescribedHandler.makeApi ToolUp.Platform.Jobs.PresenceApiHandler.presenceApi ]
            ComposeExtensions.empty
    )

/// The same, appended as a raw handler the server cannot read.
let private rawOwnPresence =
    ServerApp.empty
    |> ServerApp.withExtensions {
        ComposeExtensions.empty with
            Handlers = [ RemotingHelpers.makeApi ToolUp.Platform.Jobs.PresenceApiHandler.presenceApi ]
    }

let private presenceTests =
    testList "presence: the advertisement follows the mount" [

        test "the server predicate for presence is 'ServerConfig.Presence is on'" {
            Expect.isFalse (BuildRouteHandlers.presenceMounted ServerConfig.defaults) "off by default"
            Expect.isTrue (BuildRouteHandlers.presenceMounted presenceOn) "on"
        }

        testAsync "server setting off: not served, and the route 404s" {
            let! advertised, mounted = observePresence ServerConfig.defaults ServerApp.empty
            Expect.isFalse mounted "nothing mounts IPresenceApi"
            Expect.equal advertised (Some false) "and the answer is a definite 'not served'"
        }

        testAsync "server setting on: served, and the route resolves" {
            let! advertised, mounted = observePresence presenceOn ServerApp.empty
            Expect.isTrue mounted "the platform mounts IPresenceApi"
            Expect.equal advertised (Some true) "and the answer says so"
        }

        testAsync "a deployment's own described presence handler, setting off: served" {
            let! advertised, mounted = observePresence ServerConfig.defaults describedOwnPresence
            Expect.isTrue mounted "the deployment's own handler serves the route"
            Expect.equal advertised (Some true) "so its heartbeat keeps running"
        }

        testAsync "a deployment's own raw presence handler, setting off: not known" {
            let! advertised, mounted = observePresence ServerConfig.defaults rawOwnPresence
            Expect.isTrue mounted "the deployment's own handler serves the route"
            Expect.isNone advertised "the server cannot read it, so the client sends as before"
        }

        testAsync "routes composed without the fluent root, setting off: not known" {
            let! advertised, _ = observePresenceWith false ServerConfig.defaults ServerApp.empty
            Expect.isNone advertised "nothing says what the composition serves"
        }

        testAsync "for every composition, a definite answer equals the mount" {
            for label, config, app in
                [
                    "off", ServerConfig.defaults, ServerApp.empty
                    "on", presenceOn, ServerApp.empty
                    "on, with the deployment's own described handler", presenceOn, describedOwnPresence
                    "off, with the deployment's own described handler", ServerConfig.defaults, describedOwnPresence
                    "off, with a raw handler", ServerConfig.defaults, rawOwnPresence
                    "on, with a raw handler", presenceOn, rawOwnPresence
                ] do
                let! advertised, mounted = observePresence config app

                match advertised with
                | Some served -> Expect.equal served mounted label
                | None -> Expect.isTrue mounted (label + ": 'not known' only where something serves the route")
        }

        test "a module's own presence API, or an opaque handler, makes the answer 'not known'" {
            let served: PlatformApiHandler.ServedModuleApis = {
                ByModule = [ "Collab", [ "IPresenceApi" ] ]
                AppApis = []
                Opaque = false
            }

            let presence = PlatformApiHandler.ServedModuleApis.presence

            Expect.isNone (presence false (Some served)) "a module serves it: only its callers may learn that"

            Expect.isNone
                (presence
                    false
                    (Some {
                        served with
                            ByModule = []
                            Opaque = true
                    }))
                "an opaque handler could serve it"

            Expect.equal
                (presence
                    false
                    (Some {
                        served with
                            ByModule = []
                            AppApis = [ "IPresenceApi" ]
                    }))
                (Some true)
                "a described app-level handler serves it"

            Expect.equal (presence false (Some { served with ByModule = [] })) (Some false) "nothing serves it"
            Expect.equal (presence true None) (Some true) "the platform's own mount decides first"
            Expect.isNone (presence false None) "no record of what is served: not known"
        }

        test "client and server agree: the shell reads the advertisement as the API-served answer" {
            let info served : PlatformInfo = {
                RequiresAuth = false
                FileManagementMounted = false
                NotificationsMounted = false
                PresenceServed = served
            }

            Expect.equal (Client.presenceServed (info (Some true))) ApiServed.Served "served"
            Expect.equal (Client.presenceServed (info (Some false))) ApiServed.NotServed "not served"
            Expect.equal (Client.presenceServed (info None)) ApiServed.NotKnown "not known"
        }
    ]

[<Tests>]
let servedSurfaceTests =
    testList "Phase 1442 — the shell calls only the APIs its deployment mounts" [

        test "the server predicate for the stream is 'notifications are on'" {
            Expect.isFalse (BuildRouteHandlers.notificationsMounted NoNotifications) "off"
            Expect.isFalse (BuildRouteHandlers.notificationsMounted NoNotificationsExplicit) "explicitly off"
            Expect.isTrue (BuildRouteHandlers.notificationsMounted InMemoryNotifications) "on"
        }

        testAsync "the stream: the advertisement equals the mount, off and on" {
            for mode in [ NoNotifications; NoNotificationsExplicit; InMemoryNotifications ] do
                let! advertised, mounted = observeNotifications mode
                Expect.equal advertised mounted (sprintf "%A: PlatformInfo says what the router mounts" mode)

            let! off, _ = observeNotifications NoNotifications
            let! on, _ = observeNotifications InMemoryNotifications
            Expect.isFalse off "off: not served"
            Expect.isTrue on "on: served"
        }

        testAsync "module APIs: a guarded API is named where it is mounted, and none is named where none is" {
            let! named, mounted = observeModuleApis ServerConfig.defaults asMember true false
            Expect.isTrue mounted "the guarded API's route resolves"
            Expect.equal named (Some [ "ProbeLibraryApi" ]) "and the answer names it"

            let! namedNone, mountedNone = observeModuleApis ServerConfig.defaults asMember false false
            Expect.isFalse mountedNone "no API, no route"
            Expect.equal namedNone (Some []) "and the answer is a definite 'none'"
        }

        testAsync "module APIs: where a handler the composition cannot read is mounted, the answer is 'not known'" {
            let! named, _ = observeModuleApis ServerConfig.defaults asMember false true
            Expect.isNone named "an opaque handler could serve any route: not known, so the client asks"

            let! namedWithApi, mounted = observeModuleApis ServerConfig.defaults asMember true true
            Expect.isTrue mounted "the guarded API still resolves"
            Expect.isNone namedWithApi "and the answer is still 'not known'"
        }

        testAsync "module APIs: a signed-out caller of a deployment that requires sign-in learns none" {
            let signInRequired = {
                ServerConfig.defaults with
                    Surfaces = [ SurfaceProfile.individual ]
            }

            let! named, _ = observeModuleApis signInRequired ignore true false
            Expect.isNone named "nothing about the deployment's module APIs before sign-in"
        }

        testAsync "module APIs: a request with no principal is not named the API, and the route refuses it" {
            let! named, probe =
                ServerApp.empty
                |> ServerApp.addModule (probeModule true false)
                |> observeComposition ServerConfig.defaults ignore

            Expect.isTrue (refused probe) "no module permission was read for it"
            Expect.equal named (Some []) "and the answer does not name it"
        }

        testAsync "module APIs: an admin viewing a team that hides the hosting module is named the API" {
            let! named, probe = observeAs adminOfTeamHidingProbe
            Expect.isFalse (refused probe) "the route admits the admin"
            Expect.equal named (Some [ "ProbeLibraryApi" ]) "so the answer names it: exposure is not authorization"
        }

        testAsync "module APIs: a caller without permission is not named the API" {
            let! named, probe = observeAs (teamMember ModulePermissions.none)
            Expect.isTrue (refused probe) "the route refuses the caller"
            Expect.equal named (Some []) "and the answer does not name it"
        }

        testAsync "module APIs: for every caller, named equals 'the route does not refuse this caller'" {
            for label, access in callers do
                let! named, probe = observeAs access
                let isNamed = named |> Option.exists (List.contains "ProbeLibraryApi")
                Expect.equal isNamed (not (refused probe)) label
        }

        testAsync "tiers: a Knowledge Base deployment without the library gets a definite answer that leaves it out" {
            let! named, _ = knowledgeBaseDeployment false |> observeComposition ServerConfig.defaults ignore
            Expect.isSome named "the RAG and AI tiers' routes are described, so the answer is known"
            Expect.isFalse (named.Value |> List.contains libraryApi) "and the library is not served"
        }

        testAsync "tiers: a Knowledge Base deployment with the library is named it, and the tier's own APIs" {
            let! named, _ =
                knowledgeBaseDeployment true
                |> observeComposition ServerConfig.defaults asMember

            Expect.isSome named "known"
            Expect.contains named.Value libraryApi "the library"
            Expect.contains named.Value "AISettingsApi" "a tier API, named by its record type"
        }

        testAsync "tiers: a handler the deployment itself appends makes the answer 'not known'" {
            let consumerRaw = route "/consumer/raw" >=> text "raw"

            let! named, _ =
                ServerApp.empty
                |> ServerApp.withExtensions {
                    ComposeExtensions.empty with
                        Handlers = [ consumerRaw ]
                }
                |> ServerApp.addModule (probeModule true false)
                |> observeComposition ServerConfig.defaults ignore

            Expect.isNone named "the server cannot read it"
        }

        testAsync "app handlers: a route appended to `ServerApp.Handlers` makes the answer 'not known'" {
            let composed = ServerApp.empty |> ServerApp.addModule (probeModule true false)

            let! named, _ =
                {
                    composed with
                        Handlers = composed.Handlers @ [ route "/consumer/raw" >=> text "raw" ]
                }
                |> observeComposition ServerConfig.defaults ignore

            Expect.isNone named "the server cannot read it"
        }

        testAsync "app handlers: the build-identity route leaves the answer definite" {
            let! named, _ =
                ServerApp.empty
                |> ServerApp.addModule (probeModule true false)
                |> ServerApp.withBuildIdentity
                |> observeComposition ServerConfig.defaults asMember

            Expect.equal named (Some [ "ProbeLibraryApi" ]) "forge's own route serves no remoting API"
        }

        test "tiers: no forge source appends a handler without what it serves" {
            Expect.isEmpty
                (rawAppends ())
                "append through ComposeExtensions.addHandlers or Contribution.describedRoutes"
        }

        test "module APIs: a caller learns the APIs of modules the guard admits it to, and the tiers' APIs" {
            let served: PlatformApiHandler.ServedModuleApis = {
                ByModule = [ "Open", [ "OpenApi" ]; "Closed", [ "ClosedApi" ] ]
                AppApis = [ "TierApi" ]
                Opaque = false
            }

            let admits moduleName = moduleName = "Open"

            Expect.equal
                (PlatformApiHandler.ServedModuleApis.answerFor admits served)
                (Some [ "OpenApi"; "TierApi" ])
                "the closed module's API is never reported"

            Expect.equal
                (PlatformApiHandler.ServedModuleApis.answerFor admits { served with Opaque = true })
                None
                "opaque: not known"
        }

        presenceTests
    ]