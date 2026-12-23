// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AI.Client.Tests.BuiltInResourcesTests

// Forge's own modules list what they listen to from their model. For
// each of the seven: the keys it lists in each state that
// matters, and, started with a recording dispatch, what each subscription
// makes of the notices it is sent: the one it listens for becomes the
// message it became when a view hook held it, and an unrelated or
// malformed one becomes nothing. A timer is pinned by its key and label;
// its period is in the label, because the label is its identity. Last, a
// message a subscription sends while it starts reaches the module's
// `update`, and does so again on each return to the module: the reload a
// mount hook used to make.

open System
open Fable.Core
open Fable.SimpleJson
open Fuaran.MVU
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Facts
open ToolUp.AI.Client.Tests.NodeTest

/// The globals the notification stream opens with, stubbed where the run
/// has none: a subscription started here joins the tab's one stream, and
/// `NotificationClient.publishLocal` delivers to it.
[<Emit("""(() => {
    if (typeof globalThis.EventSource === 'undefined') {
        globalThis.EventSource = class {
            constructor(url) { this.url = url; this.readyState = 0; }
            addEventListener() {}
            close() { this.readyState = 2; }
        };
    }
    globalThis.window = globalThis.window || {};
    if (!globalThis.window.localStorage) {
        globalThis.window.localStorage = { getItem: () => null, setItem: () => {}, removeItem: () => {} };
    }
})()""")>]
let private installStreamStubs () : unit = jsNative

/// Each listed key's segments, in key order.
let private keysOf (listing: Map<ResourceKey, Subscription<'msg>>) : string list list =
    listing |> Map.toList |> List.map (fst >> ResourceKey.segments)

/// The subscription listed under `key`.
let private under (key: string) (listing: Map<ResourceKey, Subscription<'msg>>) : Subscription<'msg> =
    match Map.tryFind (ResourceKey.constant key) listing with
    | Some subscription -> subscription
    | None -> failwithf "nothing is listed under %s; listed: %A" key (keysOf listing)

/// What `subscription` sends while it runs `deliver`, started on a
/// recording dispatch and stopped after it, the start's own messages first.
let private heard (subscription: Subscription<'msg>) (deliver: unit -> unit) : 'msg list =
    installStreamStubs ()
    let got = ResizeArray<'msg>()
    let running = subscription.Start got.Add

    try
        deliver ()
    finally
        running.Dispose()

    List.ofSeq got

/// A notice published on this tab, as the server's stream would deliver it.
let private notify (notification: Notification) =
    NotificationClient.publishLocal (NotificationEnvelope.create "builtin-resources" notification)

/// A built-in as its shell slot builds it: the declared extensions applied.
let private extended (b: BuiltIn<'Model, 'Msg>) : ClientModule<'Model, 'Msg> =
    ClientModule.create {
        Init = fun () -> b.Init ClientModuleContext.empty
        Update = b.Update
        Name = b.Defaults.Name
        Icon = b.Defaults.Icon
    }
    |> b.Extend

let private ingestion (fileName: string) =
    Notification.CustomNotification(
        DataManagementTypes.DataManagerIngestionStatusKey,
        Json.serialize (
            {
                FileName = fileName
                Status = DataManagementTypes.FileIngestionStatus.Indexed
            }
            : DataManagementTypes.DataManagerIngestionUpdate
        )
    )

let private malformedIngestion =
    Notification.CustomNotification(DataManagementTypes.DataManagerIngestionStatusKey, "{not json")

let private storeReset () =
    SessionEpoch.applyServerNotice {
        Container = "builtin-resources"
        PreviousEpoch = None
        CurrentEpoch = Guid.NewGuid()
        Reason = "test"
    }

// ── The metrics timers ───────────────────────────────────────────────

let private datadogTests =
    testList "Datadog readback" [
        let m0, _ = DatadogReadbackUI.init DatadogReadbackConfig.defaults ()

        let on tab =
            fst (DatadogReadbackUI.update (DatadogReadbackUI.SwitchTab tab) m0)

        testCase "a fresh model, on the monitors tab, lists nothing" (fun () ->
            Expect.equal (keysOf (DatadogReadbackUI.resources m0)) [] "no timer off the metrics tab")

        testCase "the metrics tab lists the 30-second chart re-read, and the other tabs do not" (fun () ->
            let listing = DatadogReadbackUI.resources (on DatadogReadbackUI.KeyMetricsTab)
            Expect.equal (keysOf listing) [ [ "metrics-refresh" ] ] "the timer, while the tab shows"
            Expect.equal (under "metrics-refresh" listing).Site "datadog-readback.metrics-refresh.30000ms" "its label"

            Expect.equal
                (keysOf (DatadogReadbackUI.resources (on DatadogReadbackUI.RecentErrorsTab)))
                []
                "none on the errors tab")

        testCase "the built-in declares its listing" (fun () ->
            let model = on DatadogReadbackUI.KeyMetricsTab

            Expect.equal
                (keysOf ((extended (DatadogReadbackUI.builtIn DatadogReadbackConfig.defaults)).Resources model))
                (keysOf (DatadogReadbackUI.resources model))
                "Extend sets it")
    ]

let private observabilityTests =
    testList "Observability" [
        let m0, _ = ObservabilityUI.init ()

        let loaded sources =
            fst (ObservabilityUI.update (ObservabilityUI.SourcesLoaded(Ok sources)) m0)

        let metricsOn: ObservabilitySources = {
            Logs = true
            Metrics = true
            Alerts = false
        }

        let onMetrics model =
            fst (ObservabilityUI.update (ObservabilityUI.SwitchTab ObservabilityUI.MetricsTab) model)

        testCase "a fresh model, its sources still loading, lists nothing" (fun () ->
            Expect.equal (keysOf (ObservabilityUI.resources m0)) [] "no tab is drawn"
            Expect.equal (keysOf (ObservabilityUI.resources (onMetrics m0))) [] "not even with the metrics tab chosen")

        testCase "the metrics tab, its sources loaded, lists the one-minute chart re-read" (fun () ->
            let listing = ObservabilityUI.resources (onMetrics (loaded metricsOn))
            Expect.equal (keysOf listing) [ [ "metrics-refresh" ] ] "the timer, while the tab shows"
            Expect.equal (under "metrics-refresh" listing).Site "observability.metrics-refresh.60000ms" "its label"
            Expect.equal (keysOf (ObservabilityUI.resources (loaded metricsOn))) [] "none on the logs tab")

        testCase "sources absent or failed list nothing, whatever tab is chosen" (fun () ->
            let none: ObservabilitySources = {
                Logs = false
                Metrics = false
                Alerts = false
            }

            Expect.equal (keysOf (ObservabilityUI.resources (onMetrics (loaded none)))) [] "no source is on"

            let failed =
                fst (
                    ObservabilityUI.update
                        (ObservabilityUI.SourcesLoaded(Error(ObservabilityUI.Unreachable "down")))
                        (onMetrics m0)
                )

            Expect.equal (keysOf (ObservabilityUI.resources failed)) [] "the sources read failed")

        testCase "the built-in declares its listing" (fun () ->
            let model = onMetrics (loaded metricsOn)

            Expect.equal
                (keysOf ((extended ObservabilityUI.builtIn).Resources model))
                (keysOf (ObservabilityUI.resources model))
                "Extend sets it")
    ]

// ── The file lists ───────────────────────────────────────────────────

let private fileListTests =
    testList "File manager and mapping data manager" [
        let fileModel, _ = FileManagerUI.init ClientModuleContext.empty
        let mappingModel, _ = MappingDataManagerUI.init ClientModuleContext.empty

        testCase "each lists the ingestion-status and store-reset listeners on a fresh model" (fun () ->
            let expected = [ [ "ingestion-status" ]; [ "session-reset" ] ]
            Expect.equal (keysOf (FileManagerUI.resources fileModel)) expected "the file manager"
            Expect.equal (keysOf (MappingDataManagerUI.resources mappingModel)) expected "the mapping data manager")

        testCase "an ingestion notice becomes the status change, an unrelated or malformed one nothing" (fun () ->
            let fileHeard =
                heard (under "ingestion-status" (FileManagerUI.resources fileModel)) (fun () ->
                    notify (ingestion "a.csv")
                    notify (Notification.CustomNotification("Other.Key", "{}"))
                    notify malformedIngestion)

            Expect.equal
                fileHeard
                [
                    FileManagerUI.IngestionStatusChanged("a.csv", DataManagementTypes.FileIngestionStatus.Indexed)
                ]
                "the file manager's one message"

            let mappingHeard =
                heard (under "ingestion-status" (MappingDataManagerUI.resources mappingModel)) (fun () ->
                    notify (ingestion "b.csv")
                    notify (Notification.DataRefreshed("KnowledgeBase", "scope"))
                    notify malformedIngestion)

            Expect.equal
                mappingHeard
                [
                    MappingDataManagerUI.IngestionStatusChanged(
                        "b.csv",
                        DataManagementTypes.FileIngestionStatus.Indexed
                    )
                ]
                "the mapping data manager's one message")

        testCase "a session-store reset becomes the store-cleared message" (fun () ->
            Expect.equal
                (heard (under "session-reset" (FileManagerUI.resources fileModel)) storeReset)
                [ FileManagerUI.SessionStoreCleared ]
                "the file manager"

            Expect.equal
                (heard (under "session-reset" (MappingDataManagerUI.resources mappingModel)) storeReset)
                [ MappingDataManagerUI.SessionStoreCleared ]
                "the mapping data manager")

        testCase "a stopped listener hears nothing" (fun () ->
            let got = ResizeArray<FileManagerUI.Msg>()
            installStreamStubs ()

            let running =
                (under "ingestion-status" (FileManagerUI.resources fileModel)).Start got.Add

            running.Dispose()
            notify (ingestion "late.csv")
            Expect.equal (List.ofSeq got) [] "nothing after the stop")

        testCase "both built-ins declare their listing" (fun () ->
            Expect.equal
                (keysOf ((extended (FileManagerUI.builtIn [] DataManagerConfig.unlabelled)).Resources fileModel))
                (keysOf (FileManagerUI.resources fileModel))
                "the file manager"

            Expect.equal
                (keysOf (
                    (extended (MappingDataManagerUI.builtIn [] DataManagerConfig.unlabelled)).Resources mappingModel
                ))
                (keysOf (MappingDataManagerUI.resources mappingModel))
                "the mapping data manager")
    ]

// ── The knowledge modules ────────────────────────────────────────────

let private platformRefreshed =
    Notification.DataRefreshed("PlatformKnowledgeBase", "_platform")

let private teamRefreshed = Notification.DataRefreshed("KnowledgeBase", "team")

/// A module context carrying the shell's served-API answer: `None` is "not
/// known", `Some names` the route type names this deployment serves.
let private servingContext (served: string list option) : ClientModuleContext = {
    ClientModuleContext.empty with
        ServedApis = served
}

/// The platform library's route type name, as the server records it.
let private platformLibrary = "IPlatformKnowledgeApi"

/// A reply that says the deployment has no such route.
let private notFound: exn =
    ToolUp.Remoting.Client.ProxyRequestException({ StatusCode = 404; ResponseBody = "" }, "Not Found", "")

/// A reply that failed for another reason.
let private serverError: exn =
    ToolUp.Remoting.Client.ProxyRequestException({ StatusCode = 500; ResponseBody = "" }, "boom", "")

let private knowledgeAdminTests =
    testList "Platform knowledge admin" [
        let m0, _ = PlatformKnowledgeAdminUI.init ClientModuleContext.empty

        testCase "a fresh model lists the library-refreshed listener" (fun () ->
            Expect.equal
                (keysOf (PlatformKnowledgeAdminUI.resources m0))
                [ [ "library-refreshed" ] ]
                "while the module is open")

        testCase "a platform library refresh becomes a re-read, a team refresh nothing" (fun () ->
            Expect.equal
                (heard (under "library-refreshed" (PlatformKnowledgeAdminUI.resources m0)) (fun () ->
                    notify platformRefreshed
                    notify teamRefreshed))
                [ PlatformKnowledgeAdminUI.RefreshDocs ]
                "one re-read")

        testCase "a deployment with no platform library says so plainly, not as a success (Phase 1442)" (fun () ->
            Expect.equal
                MessageCatalog.english.KnowledgeBase.PlatformLibrary.NotServed
                "No Platform Library is available here."
                "the notice text")

        testCase "where the deployment serves no platform library, it neither reads nor listens (Phase 1442)" (fun () ->
            let m, steps = PlatformKnowledgeAdminUI.init (servingContext (Some []))

            Expect.isEmpty steps "no first read"
            Expect.equal m.Library ApiServed.NotServed "the module knows there is none"
            Expect.isEmpty (keysOf (PlatformKnowledgeAdminUI.resources m)) "no listener")

        testCase "where it serves one, it reads and listens as before (Phase 1442)" (fun () ->
            let m, steps =
                PlatformKnowledgeAdminUI.init (servingContext (Some [ platformLibrary ]))

            Expect.equal steps.Length 1 "the first read"
            Expect.equal m.Library ApiServed.Served "served"
            Expect.equal (keysOf (PlatformKnowledgeAdminUI.resources m)) [ [ "library-refreshed" ] ] "the listener")

        testCase
            "where it is not known, a 404 to the first read means none, shown plainly and never asked again (Phase 1442)"
            (fun () ->
                let m, steps = PlatformKnowledgeAdminUI.init ClientModuleContext.empty

                Expect.equal steps.Length 1 "the first read, as today"
                Expect.equal m.Library ApiServed.NotKnown "not known"

                let reply = PlatformKnowledgeAdminUI.docsAnswer (Error notFound)
                Expect.equal reply PlatformKnowledgeAdminUI.LibraryNotServed "a 404 is an answer, not a failure"

                let after, next = PlatformKnowledgeAdminUI.update reply m
                Expect.isEmpty next "no further request"
                Expect.equal after.Library ApiServed.NotServed "none here"
                Expect.equal after.Documents Remote.NotAsked "not an error, and nothing to load"
                Expect.isEmpty (keysOf (PlatformKnowledgeAdminUI.resources after)) "the listener is dropped"

                let refreshed, again =
                    PlatformKnowledgeAdminUI.update PlatformKnowledgeAdminUI.RefreshDocs after

                Expect.isEmpty again "a refresh asks nothing of a deployment that has none"
                Expect.equal refreshed.Library ApiServed.NotServed "still none")

        testCase "any other failure of the first read is still an error (Phase 1442)" (fun () ->
            match PlatformKnowledgeAdminUI.docsAnswer (Error serverError) with
            | PlatformKnowledgeAdminUI.DocsLoaded(Error _) -> ()
            | other -> failwithf "a 500 is an error, got %A" other)

        testCase "the built-in declares its listing" (fun () ->
            Expect.equal
                (keysOf ((extended PlatformKnowledgeAdminUI.builtIn).Resources m0))
                (keysOf (PlatformKnowledgeAdminUI.resources m0))
                "Extend sets it")
    ]

let private knowledgeBaseTests =
    testList "Knowledge Base" [
        let m0, _ = ClientModel.init ClientModuleContext.empty

        testCase "a fresh model lists its documents and the platform library, module-wide" (fun () ->
            Expect.equal
                (keysOf (KnowledgeBaseView.resources m0))
                [ [ "documents" ]; [ "platform-library" ] ]
                "both, whatever page is open")

        testCase "its init no longer reads the documents: the listening start does" (fun () ->
            let _, steps = ClientModel.init ClientModuleContext.empty

            Expect.equal steps [ Then(ClientModel.LoadAIContext(Start())) ] "only the AI context")

        testCase "the documents listener reads on starting, and again on a team refresh only" (fun () ->
            Expect.equal
                (heard (under "documents" (KnowledgeBaseView.resources m0)) (fun () ->
                    notify teamRefreshed
                    notify platformRefreshed
                    notify (Notification.CustomNotification("KnowledgeBase", "{}"))))
                [ ClientModel.LoadDocuments(Start()); ClientModel.LoadDocuments(Start()) ]
                "the start's read, then the refresh's")

        testCase "the platform library listener reads on starting, and again on a library refresh only" (fun () ->
            Expect.equal
                (heard (under "platform-library" (KnowledgeBaseView.resources m0)) (fun () ->
                    notify platformRefreshed
                    notify teamRefreshed))
                [
                    ClientModel.LoadPlatformDocuments(Start())
                    ClientModel.LoadPlatformDocuments(Start())
                ]
                "the start's read, then the refresh's")

        testCase "a failed read of the library does not stop its listener, so the next opening reads again" (fun () ->
            let failed =
                fst (ClientModel.update (ClientModel.PlatformDocumentsLoadFailed "down") m0)

            Expect.equal
                (keysOf (KnowledgeBaseView.resources failed))
                [ [ "documents" ]; [ "platform-library" ] ]
                "both, after the failure as before it")

        testCase
            "where the deployment serves no platform library, the module lists only its documents (Phase 1442)"
            (fun () ->
                let m, steps = ClientModel.init (servingContext (Some []))

                Expect.equal m.PlatformLibrary ApiServed.NotServed "the module knows there is none"
                Expect.equal (keysOf (KnowledgeBaseView.resources m)) [ [ "documents" ] ] "no library listener"
                Expect.equal steps [ Then(ClientModel.LoadAIContext(Start())) ] "and no library read")

        testCase "where it serves one, both listeners, as before (Phase 1442)" (fun () ->
            let m, _ = ClientModel.init (servingContext (Some [ platformLibrary ]))

            Expect.equal m.PlatformLibrary ApiServed.Served "served"

            Expect.equal (keysOf (KnowledgeBaseView.resources m)) [ [ "documents" ]; [ "platform-library" ] ] "both")

        testCase
            "where it is not known, a 404 means none: shown plainly, never as an error, and not asked again (Phase 1442)"
            (fun () ->
                Expect.equal m0.PlatformLibrary ApiServed.NotKnown "an empty context does not know"

                let reply = ClientModel.platformDocumentsAnswer (Error notFound)
                Expect.equal reply ClientModel.PlatformLibraryNotServed "a 404 is an answer, not a failure"

                let after, next = ClientModel.update reply m0
                Expect.isEmpty next "no further request"
                Expect.equal after.PlatformLibrary ApiServed.NotServed "none here"
                Expect.isNone after.PlatformDocsLoadError "not an error"
                Expect.equal (keysOf (KnowledgeBaseView.resources after)) [ [ "documents" ] ] "the listener is dropped"

                let reloaded, again =
                    ClientModel.update (ClientModel.LoadPlatformDocuments(Start())) after

                Expect.isEmpty again "a reload asks nothing of a deployment that has none"
                Expect.isFalse reloaded.PlatformDocsLoading "and shows no spinner")

        testCase "any other failure of the library read is still an error (Phase 1442)" (fun () ->
            match ClientModel.platformDocumentsAnswer (Error serverError) with
            | ClientModel.PlatformDocumentsLoadFailed _ -> ()
            | other -> failwithf "a 500 is an error, got %A" other)
    ]

let private factBrowseTests =
    testList "Fact browse" [
        let notice: FactTableRunNotice = {
            TableId = "prices"
            RunId = "run-7"
            RowCount = 3
            New = 1
            Changed = 1
            Unchanged = 1
            Removed = 0
        }

        let committed =
            Notification.CustomNotification(FactBrowseLinks.RunCommittedNotificationKey, Json.serialize notice)

        testCase "a fresh model lists the run-committed listener, module-wide" (fun () ->
            Expect.equal
                (keysOf (ToolUp.Facts.Client.FactBrowseView.resources ToolUp.Facts.Client.FactBrowseModel.empty))
                [ [ "run-committed" ] ]
                "whatever page is open")

        testCase "a run notice becomes the run-committed message, an unrelated or malformed one nothing" (fun () ->
            Expect.equal
                (heard
                    (under
                        "run-committed"
                        (ToolUp.Facts.Client.FactBrowseView.resources ToolUp.Facts.Client.FactBrowseModel.empty))
                    (fun () ->
                        notify committed
                        notify (Notification.CustomNotification("Other.Key", Json.serialize notice))
                        notify (Notification.CustomNotification(FactBrowseLinks.RunCommittedNotificationKey, "{nope"))))
                [ ToolUp.Facts.Client.FactBrowseModel.RunCommitted notice ]
                "one message")
    ]

// ── A start's own message ────────────────────────────────────────────

type private StartMsg = | Started

/// A module whose one subscription sends `Started` as it starts: its model
/// counts the starts its `update` saw.
let private startCounting (id: string) : ErasedModule =
    ClientModule.create {
        Init = fun () -> 0, []
        Update = fun Started count -> count + 1, []
        Name = id
        Icon = Unchecked.defaultof<_>
    }
    |> ClientModule.withView (fun _ _ -> PageContent.FullWidth Unchecked.defaultof<_>)
    |> ClientModule.withId id
    |> ClientModule.withResources (fun _ ->
        Map.ofList [
            ResourceKey.constant "reload",
            Subscription(
                "start-counting.reload",
                fun dispatch ->
                    dispatch Started

                    { new IDisposable with
                        member _.Dispose() = ()
                    }
            )
        ])
    |> ClientModule.register

let private startTests =
    testList "A message sent while a subscription starts" [
        testCase "reaches the module's update, and again on each return to the module" (fun () ->
            let counting = "_builtinres.counting"
            let other = "_builtinres.other"
            let reported = ResizeArray<ErrorContext>()

            let runtime =
                ModuleResourcesTests.shell
                    [ startCounting counting; startCounting other ]
                    reported
                    (ModuleResourcesTests.shellModel "_builtinres.none")

            let count id =
                runtime.Model |> Client.moduleState id |> Option.map unbox<int>

            ModuleResourcesTests.send runtime (Client.ModuleSelected counting)
            Expect.equal (count counting) (Some 1) "the first open's start reached update"

            ModuleResourcesTests.send runtime (Client.ModuleSelected other)
            ModuleResourcesTests.send runtime (Client.ModuleSelected counting)
            Expect.equal (count counting) (Some 2) "the return's start reached it again"
            Expect.equal reported.Count 0 "nothing was refused")
    ]

let tests =
    testList "Forge's own modules list their timers and listeners from their model" [
        datadogTests
        observabilityTests
        fileListTests
        knowledgeAdminTests
        knowledgeBaseTests
        factBrowseTests
        startTests
    ]