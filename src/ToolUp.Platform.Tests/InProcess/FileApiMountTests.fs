// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.FileApiMountTests

// ─── Phase 1046 — the client calls the file API only where the server mounts it ───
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

// ─── Phase 1442 — the stream and module APIs, advertised from their mount ───
//
// The same claim as above, for the two surfaces Phase 1442 adds: the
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

/// A composition of the probe module, through the real `ServerApp.addModule`:
/// with or without its typed API, and with or without a handler the
/// composition cannot read. Returns what the accessible-modules answer names
/// and whether the probe API's route resolves.
let private observeModuleApis (config: ServerConfig) (withApi: bool) (withOpaque: bool) = async {
    let probe =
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

    let app = ServerApp.empty |> ServerApp.addModule probe
    let served = ServerApp.servedModuleApis app.ModuleClassifiedRoutes []

    let config = {
        config with
            ModuleNames = app.ModuleNames
    }

    let register (services: IServiceCollection) =
        services.AddSingleton<PlatformApiHandler.ServedModuleApis>(served) |> ignore

    let! results =
        postAllWith register (composedRouterWith config app.Handlers [] NoNotifications) [ accessiblePath; probePath ]

    match results with
    | [ (accessStatus, accessBody); (probeStatus, _) ] ->
        Expect.equal accessStatus HttpStatusCode.OK "AccessibilityApi is always mounted"
        use doc = JsonDocument.Parse accessBody
        return servedApisOf doc.RootElement, probeStatus <> HttpStatusCode.NotFound
    | other -> return failtestf "expected two responses, got %A" other
}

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
            let! named, mounted = observeModuleApis ServerConfig.defaults true false
            Expect.isTrue mounted "the guarded API's route resolves"
            Expect.equal named (Some [ "ProbeLibraryApi" ]) "and the answer names it"

            let! namedNone, mountedNone = observeModuleApis ServerConfig.defaults false false
            Expect.isFalse mountedNone "no API, no route"
            Expect.equal namedNone (Some []) "and the answer is a definite 'none'"
        }

        testAsync "module APIs: where a handler the composition cannot read is mounted, the answer is 'not known'" {
            let! named, _ = observeModuleApis ServerConfig.defaults false true
            Expect.isNone named "an opaque handler could serve any route: not known, so the client asks"

            let! namedWithApi, mounted = observeModuleApis ServerConfig.defaults true true
            Expect.isTrue mounted "the guarded API still resolves"
            Expect.isNone namedWithApi "and the answer is still 'not known'"
        }

        testAsync "module APIs: a signed-out caller of a deployment that requires sign-in learns none" {
            let signInRequired = {
                ServerConfig.defaults with
                    Surfaces = [ SurfaceProfile.individual ]
            }

            let! named, _ = observeModuleApis signInRequired true false
            Expect.isNone named "nothing about the deployment's module APIs before sign-in"
        }

        test "module APIs: a caller learns only the APIs of modules they may open" {
            let served: PlatformApiHandler.ServedModuleApis = {
                ByModule = [ "Open", [ "OpenApi" ]; "Closed", [ "ClosedApi" ] ]
                Opaque = false
            }

            Expect.equal
                (PlatformApiHandler.ServedModuleApis.answerFor [ "Open" ] served)
                (Some [ "OpenApi" ])
                "the closed module's API is never reported"

            Expect.equal
                (PlatformApiHandler.ServedModuleApis.answerFor [ "Open" ] { served with Opaque = true })
                None
                "opaque: not known"
        }
    ]