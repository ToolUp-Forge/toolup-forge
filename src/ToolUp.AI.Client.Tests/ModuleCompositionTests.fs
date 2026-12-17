// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AI.Client.Tests.ModuleCompositionTests

// `RemoteEffect.legacy` is obsolete; this pack keeps it on purpose, as a
// body that holds its dispatch until the test answers it.
#nowarn "44"

// How the shell holds its modules, driven through the real `Client.update`
// under Node the way the runtime does: when a module is initialised and from
// what, which inbound messages reach it, what a failed `Init` leaves, and
// what a team switch, a locale switch and a retry reset. Then what the
// runtime's composition refuses: a message no module can read, and an answer
// to an incarnation that no longer exists; and that a module registered
// through each of the shell's paths is reached the same way.

open Fuaran.MVU
open Feliz
open ToolUp.Platform
open ToolUp.AI.Client.Tests.NodeTest
open ToolUp.AI.Client.Tests.StepDriver

type private CountMsg =
    | Bump
    | Ask of string
    | Answered of string

type private CountModel = {
    Seen: string
    Updates: int
    Answer: string
}

/// Every command a module started, with the dispatch its answer comes back
/// on. Answered only when a test answers it.
type private Pending = ResizeArray<string * (CountMsg -> unit)>

let private firstId = "_testcomp.first"
let private secondId = "_testcomp.second"
let private topic = "testcomp.bump"

/// A module whose `Init` records what its context said: the module's config
/// key `k` and the active team.
let private counter (pending: Pending) (id: string) : ErasedModule =
    let ask question : Step<CountMsg, RemoteEffect<CountMsg>> list = [
        Do(RemoteEffect.legacy ("ask " + question) (fun dispatch -> pending.Add(question, dispatch)))
    ]

    ClientModule.create {
        Init =
            fun () ->
                {
                    Seen = ""
                    Updates = 0
                    Answer = "none"
                },
                []
        Update =
            fun msg m ->
                match msg with
                | Bump -> { m with Updates = m.Updates + 1 }, []
                | Ask question -> { m with Updates = m.Updates + 1 }, ask question
                | Answered answer ->
                    {
                        m with
                            Answer = answer
                            Updates = m.Updates + 1
                    },
                    []
        Name = id
        Icon = Html.none
    }
    |> ClientModule.withContextInit (fun ctx ->
        let key = ctx.Config |> Map.tryFind "k" |> Option.defaultValue "-"

        let team =
            ctx.TeamId |> Option.map (fun (TeamId team) -> team) |> Option.defaultValue "-"

        {
            Seen = key + "|" + team
            Updates = 0
            Answer = "none"
        },
        [])
    |> ClientModule.withView (fun _ _ -> PageContent.SplitPanel(Html.none, Html.none))
    |> ClientModule.withId id
    |> ClientModule.withActionDecoder (fun (key, payload) ->
        match key with
        | "bump" -> Some Bump
        | "ask" -> Some(Ask payload)
        | _ -> None)
    |> ClientModule.withEventSubscription topic (fun _ -> Bump)
    |> ClientModule.register

let private shellModel (activeId: string) : Client.Model = {
    ActiveModuleId = activeId
    ActivePageRoute = None
    Children = ChildrenState.empty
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
    AwaitingFirstInit = Set.empty
    InitPhase = Client.Ready
    Degradations = []
    AppAccessRefused = false
    CommandPalette = CommandPaletteNav.closed
    LocaleOverride = None
}

let private noBus = Unchecked.defaultof<IModuleQueryBus>

/// One message through `update`, its steps kept and not run.
let private stepOnce config modules msg model : Client.Model * Step<Client.Msg, RemoteEffect<Client.Msg>> list =
    Client.update config noBus modules msg model

/// Every message through `update`, every command's effects onto one queue,
/// drained: the runtime's loop, without a renderer.
type private Loop(config: ClientConfig, modules: ErasedModule list, start: Client.Model) =
    let queue = System.Collections.Generic.Queue<Client.Msg>()
    let mutable model = start

    member _.Model = model

    member _.Drain() =
        while queue.Count > 0 do
            let next, steps = Client.update config noBus modules (queue.Dequeue()) model
            model <- next
            runSteps queue.Enqueue steps

    member this.Send(msg: Client.Msg) =
        queue.Enqueue msg
        this.Drain()

    member this.Answer(dispatch: CountMsg -> unit, answer: string) =
        dispatch (Answered answer)
        this.Drain()

let private stateIn (id: string) (model: Client.Model) : CountModel option =
    model |> Client.moduleState id |> Option.map unbox<CountModel>

let private stateOf (id: string) (loop: Loop) : CountModel option = stateIn id loop.Model

/// A visibility profile that governs `id` and selects nothing.
let private excluding (id: string) : AccessibleModulesResponse = {
    Managed = []
    Accessible = []
    VisibilityProfile =
        Some {
            GovernedModuleIds = [ id ]
            SelectedModuleIds = []
            ExcludedEntryIds = []
            ContributingScopes = [ FlagScope.Platform ]
        }
    ServedApis = None
}

/// The shell's program over `modules`, mounted on a runtime, with every error
/// the runtime reports going to `reported`.
let private mounted (modules: ErasedModule list) (reported: ResizeArray<ErrorContext>) (start: Client.Model) =
    let config = {
        ClientConfig.defaults with
            Composition.OnElmishError = Some reported.Add
    }

    let program =
        Client.programOver
            config
            (fun () -> start, [])
            (Client.update config noBus modules)
            (fun _ -> Map.empty)
            ignore
            (fun _ _ -> Html.none)

    let runtime = Runtime(program.Component, program.Interpreter, program.Host, ())
    runtime.Start()
    atCaseEnd (fun () -> runtime.Terminate())
    runtime

/// A module message addressed to the incarnation of `id` that `model` holds.
let private toCurrent (id: string) (model: Client.Model) (message: obj) : Client.Msg =
    Client.ModuleMsg(Composition.toIncarnation id (ChildrenState.incarnation id model.Children) message)

/// Two counters, both opened and each moved once.
let private twoOpened () : Loop * ErasedModule list =
    let modules = [ counter (Pending()) firstId; counter (Pending()) secondId ]
    let loop = Loop(ClientConfig.defaults, modules, shellModel secondId)
    loop.Send(Client.ModuleSelected firstId)
    loop.Send(Client.ModuleSelected secondId)
    loop.Send(Client.ModuleActionReceived(firstId, "bump", ""))
    loop.Send(Client.ModuleActionReceived(secondId, "bump", ""))
    loop, modules

let tests =
    testList "The shell's modules as children of the composition" [
        testCase "a module's context is built from the shell's model when the module is first used" (fun () ->
            let modules = [ counter (Pending()) firstId; counter (Pending()) secondId ]

            let start = {
                shellModel secondId with
                    ActiveTeamId = Some "team-a"
                    ModuleConfigs =
                        Map [ firstId, Map [ "k", "first-config" ]; secondId, Map [ "k", "second-config" ] ]
            }

            let loop = Loop(ClientConfig.defaults, modules, start)
            Expect.isNone (stateOf firstId loop) "nothing is initialised before it is used"

            loop.Send(Client.ModuleSelected firstId)
            Expect.equal (stateOf firstId loop |> Option.map _.Seen) (Some "first-config|team-a") "opened"

            loop.Send(Client.ModuleActionReceived(secondId, "bump", ""))

            Expect.equal
                (stateOf secondId loop |> Option.map (fun s -> s.Seen, s.Updates))
                (Some("second-config|team-a", 1))
                "first reached by an action: initialised from the same model, then the action delivered")

        testCase
            "an inbound action or event while the shell is prefetching is dropped and initialises nothing"
            (fun () ->
                let pending = Pending()
                let modules = [ counter pending firstId; counter (Pending()) secondId ]

                let start = {
                    shellModel secondId with
                        InitPhase = Client.Prefetching
                }

                let afterAction, actionSteps =
                    stepOnce ClientConfig.defaults modules (Client.ModuleActionReceived(firstId, "ask", "q")) start

                Expect.isNone (stateIn firstId afterAction) "the action initialised nothing"
                runSteps ignore actionSteps
                Expect.equal pending.Count 0 "and none of the module's commands went out"

                let afterEvent, eventSteps =
                    stepOnce ClientConfig.defaults modules (Client.ModuleEventPublished(topic, "x")) start

                Expect.isNone (stateIn firstId afterEvent) "the event initialised nothing"
                Expect.isNone (stateIn secondId afterEvent) "for any subscriber"
                Expect.isEmpty eventSteps "and sent nothing")

        testCase
            "an inbound action or event for a module the navigation decision refuses initialises nothing"
            (fun () ->
                let modules = [ counter (Pending()) firstId; counter (Pending()) secondId ]

                let start = {
                    shellModel secondId with
                        AccessibleModules = Some(excluding firstId)
                }

                let afterAction, actionSteps =
                    stepOnce ClientConfig.defaults modules (Client.ModuleActionReceived(firstId, "bump", "")) start

                Expect.isNone (stateIn firstId afterAction) "the action initialised nothing"
                Expect.isEmpty actionSteps "and sent nothing"

                let afterEvent, _ =
                    stepOnce ClientConfig.defaults modules (Client.ModuleEventPublished(topic, "x")) start

                Expect.isNone (stateIn firstId afterEvent) "the refused subscriber initialised nothing"

                Expect.equal
                    (stateIn secondId afterEvent |> Option.map _.Updates)
                    (Some 1)
                    "the admitted subscriber took the event")

        testCase "an Init that throws is reported, the shell's own step commits, and the next use retries" (fun () ->
            let reported = ResizeArray<string>()
            let mutable inits = 0

            let config = {
                ClientConfig.defaults with
                    Composition.OnError = Some(fun error -> reported.Add error.ModuleId)
            }

            let flaky =
                ClientModule.create {
                    Init =
                        fun () ->
                            inits <- inits + 1

                            if inits = 1 then
                                failwith "Init exploded"

                            {
                                Seen = "flaky"
                                Updates = 0
                                Answer = "none"
                            },
                            []
                    Update =
                        fun msg m ->
                            match msg with
                            | Bump -> { m with Updates = m.Updates + 1 }, []
                            | _ -> m, []
                    Name = firstId
                    Icon = Html.none
                }
                |> ClientModule.withView (fun _ _ -> PageContent.SplitPanel(Html.none, Html.none))
                |> ClientModule.withId firstId
                |> ClientModule.withActionDecoder (fun (key, _) -> if key = "bump" then Some Bump else None)
                |> ClientModule.register

            let modules = [ flaky; counter (Pending()) secondId ]

            let opened, steps =
                stepOnce config modules (Client.ModuleSelected firstId) (shellModel secondId)

            Expect.equal opened.ActiveModuleId firstId "the selection committed"
            Expect.isNone (stateIn firstId opened) "the module has no state"
            Expect.equal reported.Count 0 "update reported nothing itself"
            runSteps ignore steps
            Expect.equal (List.ofSeq reported) [ firstId ] "the command reports it"

            let retried, _ =
                stepOnce config modules (Client.ModuleActionReceived(firstId, "bump", "")) opened

            Expect.equal inits 2 "an inbound action ran Init again"

            Expect.equal
                (stateIn firstId retried |> Option.map _.Updates)
                (Some 1)
                "and the action reached the module it initialised")

        testCase "a team switch resets every module" (fun () ->
            let loop, modules = twoOpened ()
            Expect.isTrue (stateOf firstId loop).IsSome "the first is open"
            Expect.isTrue (stateOf secondId loop).IsSome "the second is open"

            let switched, _ =
                stepOnce ClientConfig.defaults modules (Client.TeamSwitched(Some "team-b")) loop.Model

            Expect.isNone (stateIn firstId switched) "the first was reset"
            Expect.isNone (stateIn secondId switched) "the second was reset")

        testCase "a locale switch resets every module" (fun () ->
            let loop, modules = twoOpened ()

            let switched, _ =
                stepOnce ClientConfig.defaults modules (Client.LocaleSwitched "fr") loop.Model

            Expect.isNone (stateIn firstId switched) "the first was reset"
            Expect.isNone (stateIn secondId switched) "the second was reset")

        testCase "a retry resets the one module and leaves the others" (fun () ->
            let loop, _ = twoOpened ()
            loop.Send(Client.ResetModule firstId)

            Expect.equal (stateOf firstId loop |> Option.map _.Updates) (Some 0) "the first is back to its Init"
            Expect.equal (stateOf secondId loop |> Option.map _.Updates) (Some 1) "the second kept its state")

        testCase "a message the module cannot read is refused and reported" (fun () ->
            let reported = ResizeArray<ErrorContext>()
            let modules = [ counter (Pending()) firstId; counter (Pending()) secondId ]
            let runtime = mounted modules reported (shellModel secondId)
            runtime.Dispatch(Client.ModuleSelected firstId, User "test") |> ignore
            let before = stateIn firstId runtime.Model

            runtime.Dispatch(toCurrent firstId runtime.Model (box "not a counter message"), User "test")
            |> ignore

            Expect.equal (stateIn firstId runtime.Model) before "the module's state did not move"

            match List.ofSeq reported with
            | [ error ] ->
                Expect.isTrue
                    (error.Exception.Message.Contains "mis-addressed")
                    "the report names the message as mis-addressed"
            | other -> failwithf "expected one report, got %d" other.Length)

        testCase "two modules that start the same effect start two effects, each answered to its own module" (fun () ->
            let pending = Pending()
            let modules = [ counter pending firstId; counter pending secondId ]
            let loop = Loop(ClientConfig.defaults, modules, shellModel secondId)
            loop.Send(Client.ModuleSelected firstId)
            loop.Send(Client.ModuleSelected secondId)

            let _, fromFirst =
                stepOnce ClientConfig.defaults modules (Client.ModuleActionReceived(firstId, "ask", "q")) loop.Model

            let _, fromSecond =
                stepOnce ClientConfig.defaults modules (Client.ModuleActionReceived(secondId, "ask", "q")) loop.Model

            // The module's own effects only: an action for a module off screen
            // also raises the shell's toast.
            let moduleEffects steps =
                Step.effects steps
                |> List.filter (function
                    | RemoteEffect.Child _ -> true
                    | _ -> false)

            match moduleEffects fromFirst, moduleEffects fromSecond with
            | [ first ], [ second ] -> Expect.isFalse (first = second) "the same label from two modules is two effects"
            | other -> failwithf "expected one module effect each, got %A" other

            loop.Send(Client.ModuleActionReceived(firstId, "ask", "q"))
            loop.Send(Client.ModuleActionReceived(secondId, "ask", "q"))
            Expect.equal pending.Count 2 "both went out"

            let _, answerFirst = pending[0]
            let _, answerSecond = pending[1]
            loop.Answer(answerFirst, "to-first")
            loop.Answer(answerSecond, "to-second")

            Expect.equal (stateOf firstId loop |> Option.map _.Answer) (Some "to-first") "the first's answer"
            Expect.equal (stateOf secondId loop |> Option.map _.Answer) (Some "to-second") "the second's answer")

        testCase "an answer to an effect a reset module started does not reach its fresh state" (fun () ->
            let pending = Pending()
            let reported = ResizeArray<ErrorContext>()
            let modules = [ counter pending firstId; counter (Pending()) secondId ]
            let runtime = mounted modules reported (shellModel secondId)

            runtime.Dispatch(Client.ModuleActionReceived(firstId, "ask", "q"), User "test")
            |> ignore

            Expect.equal pending.Count 1 "the module asked"
            runtime.Dispatch(Client.ResetModule firstId, User "test") |> ignore
            Expect.equal (stateIn firstId runtime.Model |> Option.map _.Updates) (Some 0) "a fresh state"

            let _, answer = pending[0]
            answer (Answered "late")

            Expect.equal
                (stateIn firstId runtime.Model |> Option.map (fun s -> s.Answer, s.Updates))
                (Some("none", 0))
                "the late answer did not reach the fresh state"

            Expect.equal reported.Count 0 "and a late answer is not an error"

            runtime.Dispatch(Client.ModuleActionReceived(firstId, "ask", "again"), User "test")
            |> ignore

            let _, live = pending[1]
            live (Answered "live")

            Expect.equal
                (stateIn firstId runtime.Model |> Option.map _.Answer)
                (Some "live")
                "the answer to the live incarnation lands")

        testCase "an answer that outlives a team switch does not reach the module's fresh state" (fun () ->
            let pending = Pending()
            let modules = [ counter pending firstId; counter (Pending()) secondId ]
            let before = Loop(ClientConfig.defaults, modules, shellModel firstId)
            before.Send(Client.ModuleActionReceived(firstId, "ask", "q"))

            let switched, _ =
                stepOnce ClientConfig.defaults modules (Client.TeamSwitched(Some "team-b")) before.Model

            // The boot loads have answered for the new team, and the reader comes back
            // to the module from another.
            let loop =
                Loop(
                    ClientConfig.defaults,
                    modules,
                    {
                        switched with
                            ActiveModuleId = secondId
                            AwaitingFirstInit = Set.empty
                            InitPhase = Client.Ready
                    }
                )

            loop.Send(Client.ModuleSelected firstId)
            Expect.equal (stateOf firstId loop |> Option.map _.Updates) (Some 0) "the module opened afresh"

            let _, answer = pending[0]
            loop.Answer(answer, "late")

            Expect.equal (stateOf firstId loop |> Option.map _.Answer) (Some "none") "the late answer was dropped")

        testCase "a module's effect reaches its performer when the shell is embedded in the chat composer" (fun () ->
            let pending = Pending()
            let reported = ResizeArray<ErrorContext>()
            let modules = [ counter pending firstId; counter (Pending()) secondId ]

            let config = {
                ClientConfig.defaults with
                    Composition.OnElmishError = Some reported.Add
            }

            let start: ToolUp.AI.Client.AIClientConfig.OuterModel = {
                Shell = shellModel secondId
                SidePanel = ToolUp.AI.Client.AIClientConfig.composerSidePanelInit ()
            }

            let program =
                Client.programOver
                    config
                    (fun () -> start, [])
                    (ToolUp.AI.Client.AIClientConfig.composerUpdate config noBus modules)
                    (fun _ -> Map.empty)
                    ignore
                    (fun _ _ -> Html.none)

            let runtime = Runtime(program.Component, program.Interpreter, program.Host, ())
            runtime.Start()
            atCaseEnd (fun () -> runtime.Terminate())

            runtime.Dispatch(
                ToolUp.AI.Client.AIClientConfig.ShellMsg(Client.ModuleActionReceived(firstId, "ask", "q")),
                User "test"
            )
            |> ignore

            Expect.equal pending.Count 1 "the composer's runtime performed the module's effect"

            let _, answer = pending[0]
            answer (Answered "through the composer")

            Expect.equal
                (stateIn firstId runtime.Model.Shell |> Option.map _.Answer)
                (Some "through the composer")
                "and its answer came back to the module, through the composer's message"

            Expect.equal reported.Count 0 "nothing was refused")

        testCase "a message reaches a module registered through ShellSlots.builtIn" (fun () ->
            let builtIn: BuiltIn<CountModel, CountMsg> = {
                Id = firstId
                Defaults = { Name = "Built in"; Icon = Html.none }
                Group = None
                NavRole = None
                Area = ModuleArea.Product
                Visibility = fun _ -> true
                Init =
                    fun _ ->
                        {
                            Seen = "built-in"
                            Updates = 0
                            Answer = "none"
                        },
                        []
                Update =
                    fun msg m ->
                        match msg with
                        | Bump -> { m with Updates = m.Updates + 1 }, []
                        | _ -> m, []
                View = BuiltInView.Page(fun _ _ -> PageContent.SplitPanel(Html.none, Html.none))
                Extend = ClientModule.withActionDecoder (fun (key, _) -> if key = "bump" then Some Bump else None)
            }

            let modules = [ ShellSlots.builtIn builtIn None; counter (Pending()) secondId ]
            let loop = Loop(ClientConfig.defaults, modules, shellModel secondId)
            loop.Send(Client.ModuleActionReceived(firstId, "bump", ""))
            loop.Send(toCurrent firstId loop.Model (box Bump))

            Expect.equal
                (stateOf firstId loop |> Option.map (fun s -> s.Seen, s.Updates))
                (Some("built-in", 2))
                "an inbound action and a module message both reached it")

        testCase "a message reaches the fact browse module" (fun () ->
            let factId = ToolUp.Platform.VectorKnowledgeTypes.FactBrowseLinks.ModuleId
            // Open to an anonymous shell: the module is visible to signed-in callers.
            let factBrowse = {
                ToolUp.Facts.Client.FactBrowseView.create None with
                    Visibility = fun _ -> true
            }

            let modules = [ factBrowse; counter (Pending()) secondId ]

            let opened, _ =
                stepOnce
                    ClientConfig.defaults
                    modules
                    (Client.ModuleEventPublished(
                        ToolUp.Platform.VectorKnowledgeTypes.FactBrowseLinks.OpenTableTopic,
                        "orders"
                    ))
                    (shellModel secondId)

            let selected () =
                opened
                |> Client.moduleState factId
                |> Option.map (unbox<ToolUp.Facts.Client.FactBrowseModel.Model> >> _.SelectedTable)

            Expect.equal (selected ()) (Some(Some "orders")) "the event initialised it and was delivered"

            let next, _ =
                stepOnce
                    ClientConfig.defaults
                    modules
                    (toCurrent factId opened (box (ToolUp.Facts.Client.FactBrowseModel.OpenTable "returns")))
                    opened

            Expect.equal
                (next
                 |> Client.moduleState factId
                 |> Option.map (unbox<ToolUp.Facts.Client.FactBrowseModel.Model> >> _.SelectedTable))
                (Some(Some "returns"))
                "a module message reached it")

        testCase "a message reaches the knowledge base module" (fun () ->
            // Open to an anonymous shell, as above.
            let knowledgeBase = {
                KnowledgeBaseView.create None with
                    Visibility = fun _ -> true
            }

            let kbId = knowledgeBase.Definition.Id
            let modules = [ knowledgeBase; counter (Pending()) secondId ]

            let opened, _ =
                stepOnce ClientConfig.defaults modules (Client.ModuleSelected kbId) (shellModel secondId)

            let next, _ =
                stepOnce
                    ClientConfig.defaults
                    modules
                    (toCurrent kbId opened (box (ClientModel.UploadFailed "too large")))
                    opened

            Expect.equal
                (next
                 |> Client.moduleState kbId
                 |> Option.map (unbox<ClientModel.Model> >> _.UploadError))
                (Some(Some "too large"))
                "a module message reached it")
    ]