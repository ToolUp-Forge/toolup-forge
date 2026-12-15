// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AI.Client.Tests.SlicedStoreTests

// ─── The sliced model store, pinned on the transpiled code ──
//
// Each where it runs (Fable output, a real React 19 tree in jsdom, React's
// own scheduler):
//
//   852.B  the SDK shell under the store re-renders the active module and
//          NO chrome on a module message, and the chrome but NOT the module
//          on a chrome message — while the whole-tree path (every
//          `Client.program` composer) re-renders both, as before.
//   852.C  the AG Grid wrapper's props compare decides as the old
//          serialisation did, without serialising.

open Fable.Core
open Fable.Core.JsInterop
open Feliz
open Fuaran.MVU
open Fuaran.MVU.React
open ToolUp.Platform
open Toolup.UIToolkit
open ToolUp.AI.Client.Tests.NodeTest
open ToolUp.AI.Client.Tests.StepDriver
open ToolUp.AI.Client.Tests.RenderScope

[<Emit("(function () { var a = {}; a.self = a; return a; })()")>]
let private cyclic () : obj = jsNative

[<Emit("new Date($0)")>]
let private date (ms: float) : obj = jsNative

type private CounterMsg = | Bump

/// A counter mounted on the runtime at the element `id`, fresh or over the
/// server's markup: the host every chunk test below renders its view under.
let private mountCounter (id: string) (attach: Attach) (view: int -> (CounterMsg -> unit) -> ReactElement) =
    let init () : int * Step<CounterMsg, RemoteEffect<CounterMsg>> list = 0, []
    let update Bump (model: int) : int * Step<CounterMsg, RemoteEffect<CounterMsg>> list = model + 1, []

    Live.elements
        id
        attach
        (Host.create (fun () -> 0L) 0UL ignore)
        (Component.plain init update (fun _ -> Map.empty) (ElementView.ofView view))
        RemoteEffect.interpreter
        ()
    |> fun mounted -> NodeTest.atCaseEnd (fun () -> mounted.Unmount())

// ─── A throwing view keeps the last good tree ──────────────────────────

let private heldViewTests =
    testList "the shell's view, mounted, keeps the last good tree when it throws" [

        testCaseDeferred "a view that throws keeps the last good tree and reports the error once, as uncaught" 300
        <| fun () ->
            let document = installDom "held-t"
            let uncaught = ResizeArray<string>()
            let sink = ResizeArray<ErrorContext>()
            document?defaultView?reportError <- (fun (e: exn) -> uncaught.Add e.Message)

            let config = {
                ClientConfig.defaults with
                    Composition.OnElmishError = Some sink.Add
            }

            let program =
                Client.programOver
                    config
                    (fun () -> 0, [])
                    (fun Bump model -> model + 1, [])
                    (fun _ -> Map.empty)
                    id
                    (fun model _ ->
                        if model = 1 then
                            failwith "view broke at 1"

                        Html.p [ prop.id "held-t-out"; prop.text (sprintf "count %d" model) ])

            let mounted = Client.mountAt "held-t" Fresh (ModelStore()) program
            NodeTest.atCaseEnd (fun () -> mounted.Unmount())
            JS.setTimeout (fun () -> mounted.Dispatch Bump |> ignore) 80 |> ignore

            fun () ->
                Expect.equal
                    ((document?getElementById "held-t-out")?textContent: string)
                    "count 0"
                    "the last good tree is still mounted"

                Expect.equal (List.ofSeq uncaught) [ "view broke at 1" ] "the error was reported once, as uncaught"
                Expect.equal (sink |> Seq.map _.Phase |> List.ofSeq) [ ErrorPhase.View ] "and once to the error sink"
    ]

// ─── 852.B — the sliced shell ──────────────────────────────────────────

let private shellScopeTests =
    let mutable whole: ScopeRun option = None
    let mutable sliced: ScopeRun option = None

    testList "852.B - a module message re-renders the module and no chrome" [

        testCaseDeferred "the whole-tree path (every Client.program composer) re-renders both, as before" (RunMs + 100)
        <| fun () ->
            run false (fun r -> whole <- Some r)

            fun () ->
                let r = whole.Value

                printfn
                    "[852] %s: mount %A -> module msg %A -> chrome msg %A"
                    r.Path
                    r.AfterMount
                    r.AfterModuleMsg
                    r.AfterChromeMsg

                Expect.equal r.ModuleText "count 1" "the module message reached the screen"

                Expect.equal
                    (r.AfterModuleMsg.Chrome - r.AfterMount.Chrome)
                    1
                    "the chrome re-rendered for a module message"

                Expect.equal (r.AfterModuleMsg.Module - r.AfterMount.Module) 1 "and so did the module"

                Expect.equal
                    (r.AfterChromeMsg.Chrome - r.AfterModuleMsg.Chrome)
                    1
                    "the chrome re-rendered for a chrome message"

                Expect.equal
                    (r.AfterChromeMsg.Module - r.AfterModuleMsg.Module)
                    1
                    "and so did the module, whose state had not moved"

        testCaseDeferred "the sliced path (Client.run) re-renders only the slice that moved" (RunMs + 100)
        <| fun () ->
            run true (fun r -> sliced <- Some r)

            fun () ->
                let r = sliced.Value

                printfn
                    "[852] %s: mount %A -> module msg %A -> chrome msg %A"
                    r.Path
                    r.AfterMount
                    r.AfterModuleMsg
                    r.AfterChromeMsg

                Expect.equal
                    (r.AfterMount.Chrome, r.AfterMount.Module)
                    (1, 1)
                    "one chrome render and one module render to mount"

                Expect.equal r.ModuleText "count 1" "the module message reached the screen"
                Expect.equal (r.AfterModuleMsg.Chrome - r.AfterMount.Chrome) 0 "NO chrome render for a module message"
                Expect.equal (r.AfterModuleMsg.Module - r.AfterMount.Module) 1 "one module render for it"

                Expect.equal
                    (r.AfterChromeMsg.Chrome - r.AfterModuleMsg.Chrome)
                    1
                    "one chrome render for a chrome message"

                Expect.equal
                    (r.AfterChromeMsg.Module - r.AfterModuleMsg.Module)
                    0
                    "NO module render: its state did not move"

        testCase "the chrome's comparison masks Children and nothing else" (fun () ->
            let m: Client.Model = {
                ActiveModuleId = "m"
                ActivePageRoute = None
                Children = {
                    Slots =
                        Map.ofList [
                            "m",
                            {
                                Incarnation = 1
                                Status = ChildStatus.Ready(box 1)
                            }
                        ]
                }
                AccessibleModules = None
                ShowAllModules = false
                ModuleConfigs = Map.empty
                PlatformConfig = Map.empty
                ResolvedFlags = Map.empty
                SidebarPrefs = SidebarPreferences.UserSidebarPreferences.empty
                ProcessedData = []
                PrefetchedProcessedData = []
                MyTeams = []
                ActiveTeamId = None
                ActiveTeamLoadCompleted = false
                PlatformRole = None
                ActiveTeamRole = None
                CurrentArea = ModuleArea.Product
                AwaitingFirstInit = Client.firstInitGates
                InitPhase = Client.Ready
                Degradations = []
                AppAccessRefused = false
                CommandPalette = CommandPaletteNav.closed
                LocaleOverride = None
            }

            let moduleOnly = {
                m with
                    Children = {
                        Slots =
                            m.Children.Slots
                            |> Map.add "m" {
                                Incarnation = 1
                                Status = ChildStatus.Ready(box 2)
                            }
                    }
            }

            let chromeToo = {
                moduleOnly with
                    ShowAllModules = true
            }

            Expect.isTrue (Client.chromeSliceEqual m moduleOnly) "a Children-only change is not a chrome change"
            Expect.isFalse (Client.chromeSliceEqual m chromeToo) "any other field is"

            Expect.isFalse
                (Client.chromeSliceEqual m { m with ActivePageRoute = Some "/x" })
                "including the active page route")
    ]

// ─── 852.C — the grid's props compare ──────────────────────────────────

type private Row = { Name: string; Value: int }

let private gridCompareTests =
    let same (a: obj) (b: obj) = Feliz.AgGrid.sameGridProps a b

    testList "852.C - the AG Grid wrapper compares without serialising" [

        testCase "shared references are equal; a fresh array of the same rows is equal" (fun () ->
            let rows = [| { Name = "a"; Value = 1 }; { Name = "b"; Value = 2 } |]
            let props = createObj [ "rowData" ==> rows ]
            Expect.isTrue (same props props) "same object"
            Expect.isTrue (same props (createObj [ "rowData" ==> Array.copy rows ])) "fresh array, same row objects"

            Expect.isTrue
                (same props (createObj [ "rowData" ==> [| { Name = "a"; Value = 1 }; { Name = "b"; Value = 2 } |] ]))
                "fresh rows carrying the same data")

        testCase "a changed row, a changed option or a changed key count is a change" (fun () ->
            let rows = [| { Name = "a"; Value = 1 } |]
            let props = createObj [ "rowData" ==> rows; "pagination" ==> true ]

            Expect.isFalse
                (same props (createObj [ "rowData" ==> [| { Name = "a"; Value = 2 } |]; "pagination" ==> true ]))
                "row value"

            Expect.isFalse (same props (createObj [ "rowData" ==> rows; "pagination" ==> false ])) "option value"
            Expect.isFalse (same props (createObj [ "rowData" ==> rows ])) "a key dropped")

        testCase "functions and undefined keys are invisible, as they were to JSON" (fun () ->
            let a = createObj [ "rowData" ==> [||]; "onCellClicked" ==> (fun () -> 1) ]
            let b = createObj [ "rowData" ==> [||]; "onCellClicked" ==> (fun () -> 2) ]
            let c = createObj [ "rowData" ==> [||]; "extra" ==> None ]
            Expect.isTrue (same a b) "a fresh closure alone is not a change"
            Expect.isTrue (same a (createObj [ "rowData" ==> [||] ])) "a function-valued key is absent"
            Expect.isTrue (same c (createObj [ "rowData" ==> [||] ])) "an undefined-valued key is absent")

        testCase "column definitions rebuilt with the same content are equal" (fun () ->
            let colDefs () = [|
                createObj [
                    "field" ==> "Name"
                    "headerName" ==> "Name"
                    "valueFormatter" ==> (fun () -> "")
                ]
                createObj [ "field" ==> "Value"; "sortable" ==> true ]
            |]

            Expect.isTrue
                (same (createObj [ "columnDefs" ==> colDefs () ]) (createObj [ "columnDefs" ==> colDefs () ]))
                "rebuilt literals"

            Expect.isFalse
                (same
                    (createObj [ "columnDefs" ==> colDefs () ])
                    (createObj [ "columnDefs" ==> [| createObj [ "field" ==> "Name" ] |] ]))
                "a dropped column")

        testCase "F# lists, dates and NaN compare by content; a long list does not recurse down its spine" (fun () ->
            Expect.isTrue (same (box [ 1; 2; 3 ]) (box [ 1; 2; 3 ])) "fresh equal lists"
            Expect.isFalse (same (box [ 1; 2; 3 ]) (box [ 1; 2 ])) "a shorter list"
            Expect.isTrue (same (date 5.0) (date 5.0)) "equal dates"
            Expect.isFalse (same (date 5.0) (date 6.0)) "different dates"
            Expect.isTrue (same (box nan) (box nan)) "NaN, as JSON's null"
            let long = List.init 200_000 id
            Expect.isTrue (same (box long) (box (List.init 200_000 id))) "200k-element lists, compared iteratively")

        testCase "a cycle is a change, never a hang" (fun () ->
            Expect.isFalse
                (same (cyclic ()) (cyclic ()))
                "two distinct cycles: past the depth cap the answer is the safe one")
    ]

// ─── Phase 883 — the sidebar is its own memo boundary ──────────────────
//
// A chrome message that leaves the sidebar's inputs alone renders the
// sidebar 0 times, on BOTH render paths (the boundary is inside the shell
// view every composer builds, not a property of the store binding); a
// navigation still renders it once. The mount count is the instrument's
// positive control: a counter that never counted would read 0 everywhere.

let private sidebarScope (label: string) (r: ScopeRun) =
    printfn
        "[883] %s: sidebar renders mount %d -> module msg +%d -> chrome msg +%d -> navigation +%d"
        label
        r.AfterMount.Sidebar
        (r.AfterModuleMsg.Sidebar - r.AfterMount.Sidebar)
        (r.AfterChromeMsg.Sidebar - r.AfterModuleMsg.Sidebar)
        (r.AfterNavigation.Sidebar - r.AfterChromeMsg.Sidebar)

    Expect.equal r.AfterMount.Sidebar 1 "the sidebar rendered once to mount (the counter counts)"

    Expect.equal
        (r.AfterChromeMsg.Chrome - r.AfterModuleMsg.Chrome)
        1
        "the chrome message did re-render the chrome (so the sidebar's parent ran)"

    Expect.equal
        (r.AfterChromeMsg.Sidebar - r.AfterModuleMsg.Sidebar)
        0
        "NO sidebar render for a chrome message that left its inputs alone"

    Expect.equal (r.AfterModuleMsg.Sidebar - r.AfterMount.Sidebar) 0 "NO sidebar render for a module message"

    Expect.equal
        (r.AfterNavigation.Sidebar - r.AfterChromeMsg.Sidebar)
        1
        "one sidebar render for a navigation, which moves the highlighted row"

let private sidebarBoundaryTests =
    let mutable whole: ScopeRun option = None
    let mutable sliced: ScopeRun option = None

    testList "883 - a chrome message renders no sidebar" [

        testCaseDeferred "the whole-tree path (every Client.program composer)" (RunMs + 100)
        <| fun () ->
            run false (fun r -> whole <- Some r)
            fun () -> sidebarScope "whole-tree" whole.Value

        testCaseDeferred "the sliced path (Client.run)" (RunMs + 100)
        <| fun () ->
            run true (fun r -> sliced <- Some r)
            fun () -> sidebarScope "sliced" sliced.Value

        testCase "the sidebar's callbacks are the same functions for one loop, and new ones for another" (fun () ->
            let seen = ResizeArray<Client.Dispatchers>()

            let view =
                Client.programOver
                    ClientConfig.defaults
                    (fun () -> (), [])
                    (fun (_: Client.Msg) () -> (), [])
                    (fun _ -> Map.empty)
                    Client.dispatchers
                    (fun () dispatchers ->
                        seen.Add dispatchers
                        Feliz.Html.none)
                |> viewOf

            let loopA = fun (_: Client.Msg) -> ()
            let loopB = fun (_: Client.Msg) -> ()
            view () loopA |> ignore
            view () loopA |> ignore
            let a1, a2 = seen[0].Sidebar, seen[1].Sidebar
            Expect.isTrue (obj.ReferenceEquals(a1, a2)) "the same set, render after render"
            Expect.isTrue (obj.ReferenceEquals(a1.Select, a2.Select)) "so each callback is the same function"
            view () loopB |> ignore
            let b = seen[2].Sidebar
            Expect.isFalse (obj.ReferenceEquals(a1, b)) "a different loop (HMR re-ran the program) gets its own"
            view () loopA |> ignore

            Expect.isFalse
                (obj.ReferenceEquals(seen[3].Sidebar, b))
                "and the first loop's are rebuilt, never reused for the second")

        testCase "the boundary compares by value, and callbacks and elements by reference" (fun () ->
            let same (a: obj) (b: obj) =
                Toolup.UIToolkit.Layout.sameRendered a b

            let icon = Html.span "i"

            let row (name: string) (icon: ReactElement) =
                createObj [ "Name" ==> name; "Icon" ==> icon ]

            Expect.isTrue (same (box [ row "a" icon ]) (box [ row "a" icon ])) "fresh rows, same content, same icon"
            Expect.isFalse (same (box [ row "a" icon ]) (box [ row "b" icon ])) "a changed name"

            Expect.isFalse
                (same (box [ row "a" icon ]) (box [ row "a" (Html.span "i") ]))
                "an equal-looking but different element: the sidebar cannot know it renders the same"

            let f = fun (_: string) -> ()
            Expect.isTrue (same (createObj [ "On" ==> f ]) (createObj [ "On" ==> f ])) "the same callback"

            Expect.isFalse
                (same (createObj [ "On" ==> f ]) (createObj [ "On" ==> (fun (_: string) -> ()) ]))
                "a fresh closure is a change"

            Expect.isTrue (same (box (Some "x", nan)) (box (Some "x", nan))) "options and NaN"
            Expect.isFalse (same (box [ 1; 2 ]) (box [ 1; 2; 3 ])) "a longer list"
            Expect.isFalse (same (cyclic ()) (cyclic ())) "past the depth cap the answer is 'changed', never a hang")
    ]

let private renderToString: ReactElement -> string =
    import "renderToString" "react-dom/server"

/// AG Grid reads both at mount, and `installDom`'s globals are what the
/// shell's own views need. jsdom has no ResizeObserver.
[<Emit("globalThis.MutationObserver = $0.MutationObserver; globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} }")>]
let private installGridGlobals (window: obj) : unit = jsNative

/// Phase 1168 — a grid is a dynamic import now, so the first render of one has
/// nothing to show yet. The prerender pass must emit the placeholder rather
/// than throw, and hydration must adopt what it emitted. The real chunk then
/// loads under jsdom, which is how a mounted grid proves the import resolves.
let private gridChunkTests =
    let grid () =
        Feliz.AgGrid.MemoizedGrid(createObj [ "rowData" ==> [||]; "columnDefs" ==> [||] ])

    testList "1168 - the grid chunk" [

        testCase "the prerender pass emits the loading state and no grid" (fun () ->
            let html = renderToString (Html.div [ prop.id "ssr"; prop.children [ grid () ] ])
            Expect.isTrue (html.Contains "aria-busy=\"true\"") $"the placeholder is in the markup: {html}"
            Expect.isFalse (html.Contains "ag-root") "no grid can render before its chunk has loaded")

        testCaseDeferred "hydration adopts the prerendered page, and the grid replaces the placeholder" 15000
        <| fun () ->
            let document = installDom "grid-h"
            installGridGlobals document?defaultView

            let view () =
                Html.div [ prop.id "grid-h-out"; prop.children [ grid () ] ]

            let host = document?getElementById "grid-h"
            host?innerHTML <- renderToString (view ())
            let serverNode = document?getElementById "grid-h-out"
            let mutable adopted = false
            let mutable placeholders = -1
            let mutable grids = 0
            mountCounter "grid-h" Hydrate (fun _ _ -> view ())

            JS.setTimeout
                (fun () ->
                    adopted <- obj.ReferenceEquals(document?getElementById "grid-h-out", serverNode)
                    placeholders <- unbox<int> (document?querySelectorAll "[aria-busy=true]")?length
                    grids <- unbox<int> (document?querySelectorAll ".ag-root-wrapper")?length)
                12000
            |> ignore

            fun () ->
                Expect.isTrue adopted "hydration kept the server's node"
                Expect.equal placeholders 0 "the loading state is gone"
                Expect.equal grids 1 "and the grid from the chunk is mounted"
    ]

[<Emit("Promise.reject(new Error($0))")>]
let private rejected (reason: string) : JS.Promise<obj> = jsNative

[<Emit("Array.from($0)")>]
let private arrayFrom (arrayLike: obj) : obj array = jsNative

/// The tree renderer is a dynamic import, the same shape as the grid's: the
/// prerender pass emits the loading state, hydration adopts it and the real
/// chunk then draws the tree under jsdom. The failed chunk is driven through
/// the loader seam, because a real import cannot be made to fail on demand.
let private treeChunkTests =
    let tree () =
        Nodes.Layout.column "tree" [ Nodes.heading "tree-heading" 2 "Tree from the chunk" ]

    let lowered () =
        TreeLowering.lower (TreeLowering.TreeHost.ofSources HostBindingSources.empty) ignore<unit> (tree ())

    let headings (document: obj) =
        unbox<int> (document?querySelectorAll "h2")?length

    testList "the tree renderer chunk" [

        testCase "the prerender pass emits the loading state and no tree" (fun () ->
            let html = renderToString (Html.div [ prop.id "ssr"; prop.children [ lowered () ] ])
            Expect.isTrue (html.Contains "aria-busy=\"true\"") $"the placeholder is in the markup: {html}"
            Expect.isFalse (html.Contains "Tree from the chunk") "no tree can render before its chunk has loaded")

        testCaseDeferred "hydration adopts the prerendered page, and the tree replaces the placeholder" 15000
        <| fun () ->
            let document = installDom "tree-h"

            let view () =
                Html.div [ prop.id "tree-h-out"; prop.children [ lowered () ] ]

            let host = document?getElementById "tree-h"
            host?innerHTML <- renderToString (view ())
            let serverNode = document?getElementById "tree-h-out"
            let mutable adopted = false
            let mutable placeholders = -1
            let mutable drawn = 0
            mountCounter "tree-h" Hydrate (fun _ _ -> view ())

            JS.setTimeout
                (fun () ->
                    adopted <- obj.ReferenceEquals(document?getElementById "tree-h-out", serverNode)
                    placeholders <- unbox<int> (document?querySelectorAll "[aria-busy=true]")?length
                    drawn <- headings document)
                12000
            |> ignore

            fun () ->
                Expect.isTrue adopted "hydration kept the server's node"
                Expect.equal placeholders 0 "the loading state is gone"
                Expect.equal drawn 1 "and the tree from the chunk is drawn"

        testCaseDeferred "a failed chunk shows the module error, and Reload fetches it again" 15000
        <| fun () ->
            let document = installDom "tree-f"
            let mutable fetches = 0

            // The first fetch fails and every later one is the real import, so
            // the Reload below succeeds only if the failed component was dropped.
            TreeLowering.useLoader (
                Some(fun () ->
                    fetches <- fetches + 1

                    if fetches = 1 then
                        rejected "the renderer chunk did not arrive"
                    else
                        TreeLowering.importRuntime ())
            )

            let messages = MessageCatalog.english.ModuleBoundary

            let view (resets: int) dispatch =
                Components.ModuleBoundary.wrapWith
                    messages
                    "tree-module"
                    (string resets)
                    (Some ignore)
                    (fun () -> dispatch Bump)
                    InputsPaneWidth.Narrow
                    (fun () -> PageContent.Custom(lowered ()))

            mountCounter "tree-f" Fresh view

            let reloadButton () =
                arrayFrom (document?querySelectorAll "button")
                |> Array.tryFind (fun b -> string b?textContent = messages.Reload)

            let mutable failedFetches = 0
            let mutable errorShown = false
            let mutable blank = true
            let mutable drawnAfterReload = 0
            let mutable totalFetches = 0
            let mutable boundaryAfterReload = true

            JS.setTimeout
                (fun () ->
                    failedFetches <- fetches
                    errorShown <- (reloadButton ()).IsSome
                    blank <- string document?body?textContent = ""
                    reloadButton () |> Option.iter (fun b -> b?click ())

                    JS.setTimeout
                        (fun () ->
                            totalFetches <- fetches
                            drawnAfterReload <- headings document
                            boundaryAfterReload <- (reloadButton ()).IsSome)
                        8000
                    |> ignore)
                3000
            |> ignore

            fun () ->
                TreeLowering.useLoader None
                Expect.equal failedFetches 1 "the chunk was asked for once"
                Expect.isTrue errorShown "the module error with its Reload button is shown"
                Expect.isFalse blank "not a blank module"
                Expect.equal totalFetches 2 "Reload asked for the chunk again"
                Expect.equal drawnAfterReload 1 "and the tree from it is drawn"
                Expect.isFalse boundaryAfterReload "and the module error is gone"
    ]

[<Emit("Promise.resolve($0)")>]
let private resolved (value: obj) : JS.Promise<obj> = jsNative

/// A deferred tree surface's body, the shape a surface's on-demand file
/// exports: it builds its tree and draws it with the renderer directly.
let private surfaceBody (props: {| Title: string |}) : ReactElement =
    Nodes.Layout.column "surface" [ Nodes.heading "surface-heading" 2 props.Title ]
    |> TreeLowering.treeProps (TreeLowering.TreeHost.ofSources HostBindingSources.empty) ignore<unit>
    |> TreeLoweringRuntime.Tree

/// A surface mounted through `TreeSurface.deferred`: the placeholder until its
/// code arrives, then the body it resolves to, drawn with the props it was
/// given; a load that fails goes to the module boundary and Reload loads again.
let private deferredSurfaceTests =
    let headings (document: obj) =
        unbox<int> (document?querySelectorAll "h2")?length

    testList "a deferred tree surface" [

        testCase "the prerender pass emits the loading state and not the surface" (fun () ->
            let html =
                renderToString (
                    TreeSurface.deferred "test.prerender" (fun () -> resolved (box surfaceBody)) {|
                        Title = "Deferred surface"
                    |}
                )

            Expect.isTrue (html.Contains "aria-busy=\"true\"") $"the placeholder is in the markup: {html}"
            Expect.isFalse (html.Contains "Deferred surface") "no surface can render before its code has loaded")

        testCaseDeferred "a failed load shows the module error, and Reload loads the surface again" 15000
        <| fun () ->
            let document = installDom "surface-f"
            let mutable loads = 0

            let load () =
                loads <- loads + 1

                if loads = 1 then
                    rejected "the surface's code did not arrive"
                else
                    resolved (box surfaceBody)

            let messages = MessageCatalog.english.ModuleBoundary

            let view (resets: int) dispatch =
                Components.ModuleBoundary.wrapWith
                    messages
                    "surface-module"
                    (string resets)
                    (Some ignore)
                    (fun () -> dispatch Bump)
                    InputsPaneWidth.Narrow
                    (fun () ->
                        PageContent.Custom(TreeSurface.deferred "test.failing" load {| Title = "Deferred surface" |}))

            mountCounter "surface-f" Fresh view

            let reloadButton () =
                arrayFrom (document?querySelectorAll "button")
                |> Array.tryFind (fun b -> string b?textContent = messages.Reload)

            let mutable failedLoads = 0
            let mutable errorShown = false
            let mutable drawnAfterReload = 0
            let mutable totalLoads = 0
            let mutable title = ""

            JS.setTimeout
                (fun () ->
                    failedLoads <- loads
                    errorShown <- (reloadButton ()).IsSome
                    reloadButton () |> Option.iter (fun b -> b?click ())

                    JS.setTimeout
                        (fun () ->
                            totalLoads <- loads
                            drawnAfterReload <- headings document
                            title <- string document?body?textContent)
                        8000
                    |> ignore)
                3000
            |> ignore

            fun () ->
                Expect.equal failedLoads 1 "the surface's code was asked for once"
                Expect.isTrue errorShown "the module error with its Reload button is shown"
                Expect.equal totalLoads 2 "Reload asked for the code again"
                Expect.equal drawnAfterReload 1 "and the surface's tree is drawn"
                Expect.isTrue (title.Contains "Deferred surface") "with the props it was mounted with"

        // The palette's public component, mounted open: its tree file arrives
        // through `TreeSurface.deferred`, which hands the props object to
        // React as they are. Calling the surface directly would wrap the
        // record for it, which is why only this path shows what a shell sees.
        testCaseDeferred "the command palette, mounted open, draws its overlay with the props it was given" 3000
        <| fun () ->
            let document = installDom "palette-f"
            // jsdom does no layout, so it has no `scrollIntoView`; the overlay
            // calls it to keep the highlighted row in view.
            document?defaultView?HTMLElement?prototype?scrollIntoView <- ignore

            let entry: Components.CommandPalette.CommandPaletteEntry = {
                SidebarId = "kb"
                ModuleName = "Knowledge Base"
                PageTitle = None
                Group = None
                Icon = Html.none
            }

            let props: Components.CommandPalette.CommandPaletteProps = {
                IsOpen = true
                Query = ""
                Highlight = 0
                Entries = [ entry ]
                OnOpen = ignore
                OnDismiss = ignore
                OnQueryChanged = ignore
                OnHighlightMoved = ignore
                OnSelect = ignore
            }

            mountCounter "palette-f" Fresh (fun _ _ -> Components.CommandPalette.CommandPalette props)

            fun () ->
                let input = document?querySelector "[data-toolup-palette='input']"

                Expect.isFalse (isNull input) "the overlay's query box is drawn"

                Expect.isTrue
                    ((string document?body?textContent).Contains "Knowledge Base")
                    "with the entry it was given"
    ]

let tests =
    testList "Phase 852 - the sliced model store" [
        heldViewTests
        shellScopeTests
        gridCompareTests
        sidebarBoundaryTests
        gridChunkTests
        treeChunkTests
        deferredSurfaceTests
    ]