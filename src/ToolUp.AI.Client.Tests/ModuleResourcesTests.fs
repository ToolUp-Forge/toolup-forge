// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AI.Client.Tests.ModuleResourcesTests

// What a module listens to, held as resources: a module lists subscriptions
// as a function of its model (`ClientModule.withResources`), and the shell
// lists them beside its own while the module is live, under the module's
// id. Driven through a real runtime over `Client.programOver` and
// `Client.update`, in the plain shell and in the chat composer, which lists
// the shell's resources under a prefix of its own. The runtimes list only
// the modules' resources, so the shell's own sources (the buses, the
// notification stream) are not started under Node; the shell's own listing
// is pinned beside them.

open System
open Fable.Core
open Fuaran.MVU
open Feliz
open ToolUp.Platform
open ToolUp.AI.Client
open ToolUp.AI.Client.Tests.NodeTest

type private ListenMsg =
    | Listen of key: string * label: string
    | Forget of key: string
    | Heard of string
    | Break

type private ListenModel = {
    Listening: Map<string, string>
    Heard: string list
    Broken: bool
}

/// Every start and stop, as `<module>:<label> start|stop`, and the emitter
/// of each running subscription, by `<module>:<label>`.
type private Log() =
    member val Events = ResizeArray<string>()
    member val Emitters = Collections.Generic.Dictionary<string, string -> unit>()

    member this.Count(event: string) =
        this.Events |> Seq.filter (fun e -> e = event) |> Seq.length

let private firstId = "_testres.first"
let private secondId = "_testres.second"

/// An active id no module has, so selecting a module opens it.
let private noneId = "_testres.none"

/// A module that listens under each key of its model to a subscription
/// labelled with the key's value, starting from `boot`. Its action decoder
/// takes `listen` (`key=label`), `forget` (`key`) and `break`, after which
/// its listing throws.
let private listening (log: Log) (id: string) (boot: (string * string) list) : ErasedModule =
    let subscription (label: string) : Subscription<ListenMsg> =
        let name = id + ":" + label

        Subscription(
            label,
            fun emit ->
                log.Events.Add(name + " start")
                log.Emitters[name] <- fun what -> emit (Heard what)

                { new IDisposable with
                    member _.Dispose() =
                        log.Events.Add(name + " stop")
                        log.Emitters.Remove name |> ignore
                }
        )

    ClientModule.create {
        Init =
            fun () ->
                {
                    Listening = Map.ofList boot
                    Heard = []
                    Broken = false
                },
                []
        Update =
            fun msg m ->
                match msg with
                | Listen(key, label) ->
                    {
                        m with
                            Listening = Map.add key label m.Listening
                    },
                    []
                | Forget key ->
                    {
                        m with
                            Listening = Map.remove key m.Listening
                    },
                    []
                | Heard what -> { m with Heard = m.Heard @ [ what ] }, []
                | Break -> { m with Broken = true }, []
        Name = id
        Icon = Html.none
    }
    |> ClientModule.withView (fun _ _ -> PageContent.FullWidth Html.none)
    |> ClientModule.withId id
    |> ClientModule.withActionDecoder (fun (action, payload) ->
        match action, payload.Split('=') with
        | "listen", [| key; label |] -> Some(Listen(key, label))
        | "forget", _ -> Some(Forget payload)
        | "break", _ -> Some Break
        | _ -> None)
    |> ClientModule.withResources (fun m ->
        if m.Broken then
            failwith "the listing threw on purpose"

        m.Listening
        |> Map.toList
        |> List.map (fun (key, label) -> ResourceKey.constant key, subscription label)
        |> Map.ofList)
    |> ClientModule.register

let private noBus = Unchecked.defaultof<IModuleQueryBus>

/// The shell ready, `activeId` active and no module initialised.
let shellModel (activeId: string) : Client.Model = {
    ComposerScope.shellModel0 () with
        ActiveModuleId = activeId
        Children = ChildrenState.empty
        AwaitingFirstInit = Set.empty
}

/// A module's resource: its key has the module's id, and the shell's own
/// have one segment.
let private isModuleKey (prefix: string list) (key: ResourceKey) =
    List.length (ResourceKey.segments key) > List.length prefix + 1

let private configWith (reported: ResizeArray<ErrorContext>) = {
    ClientConfig.defaults with
        Composition.OnElmishError = Some reported.Add
}

/// The plain shell over `modules` on a runtime, listing the modules'
/// resources as `Client.resources` does.
let shell (modules: ErasedModule list) (reported: ResizeArray<ErrorContext>) (start: Client.Model) =
    let config = configWith reported
    let listing = Client.resources config noBus modules

    let program =
        Client.programOver
            config
            (fun () -> start, [])
            (Client.update config noBus modules)
            (listing >> Map.filter (fun key _ -> isModuleKey [] key))
            ignore
            (fun _ _ -> Html.none)

    let runtime = Runtime(program.Component, program.Interpreter, program.Host, ())
    runtime.Start()
    atCaseEnd (fun () -> runtime.Terminate())
    runtime

let send (runtime: Runtime<unit, Client.Model, Client.Msg, _, _, _>) (msg: Client.Msg) =
    runtime.Dispatch(msg, User "test") |> ignore

/// The token store `UserSession.getAuthToken` reads, held by the case: empty
/// until `holdToken`, and the page's own store put back by `restoreTokens`.
[<Emit("""(() => {
    const w = (globalThis.window = globalThis.window || {});
    const saved = Object.getOwnPropertyDescriptor(w, 'localStorage');
    const held = {
        token: null,
        restore: () => { if (saved) Object.defineProperty(w, 'localStorage', saved); else delete w.localStorage; },
    };
    Object.defineProperty(w, 'localStorage', {
        configurable: true,
        writable: true,
        value: { getItem: (k) => k === 'toolup-auth-token' ? held.token : null, setItem: () => {}, removeItem: () => {} },
    });
    return held;
})()""")>]
let private installTokenStore () : obj = jsNative

[<Emit("$0.token = $1")>]
let private holdToken (tokens: obj) (token: string) : unit = jsNative

[<Emit("$0.restore()")>]
let private restoreTokens (tokens: obj) : unit = jsNative

/// A deployment whose callers sign in, with no team scope, under `authUI`.
let private signedInConfig (reported: ResizeArray<ErrorContext>) (authUI: AuthUIMode) = {
    configWith reported with
        Surfaces = Surfaces.individual
        Auth.AuthUI = authUI
}

/// The module keys a listing holds.
let private moduleKeys (listing: Map<ResourceKey, Subscription<Client.Msg>>) =
    listing |> Map.toList |> List.map fst |> List.filter (isModuleKey [])

let private act id action payload =
    Client.ModuleActionReceived(id, action, payload)

let private stateIn (id: string) (model: Client.Model) : ListenModel option =
    model |> Client.moduleState id |> Option.map unbox<ListenModel>

let tests =
    testList "A module lists resources, and the shell lists them from the model" [
        testCase "a module's subscription starts when its model lists it and stops when it does not" (fun () ->
            let log = Log()
            let reported = ResizeArray<ErrorContext>()
            let runtime = shell [ listening log firstId [] ] reported (shellModel firstId)

            send runtime (act firstId "listen" "tick=every-second")
            Expect.equal (List.ofSeq log.Events) [ firstId + ":every-second start" ] "started when listed"

            log.Emitters[firstId + ":every-second"]"t1"

            Expect.equal
                (stateIn firstId runtime.Model |> Option.map _.Heard)
                (Some [ "t1" ])
                "its event reached the module's update"

            send runtime (act firstId "forget" "tick")

            Expect.equal
                (List.ofSeq log.Events)
                [ firstId + ":every-second start"; firstId + ":every-second stop" ]
                "stopped when no longer listed"

            Expect.equal reported.Count 0 "nothing was refused")

        testCase "a changed description restarts that key only" (fun () ->
            let log = Log()
            let reported = ResizeArray<ErrorContext>()

            let runtime =
                shell [ listening log firstId [ "a", "one"; "b", "two" ] ] reported (shellModel noneId)

            send runtime (Client.ModuleSelected firstId)
            Expect.equal (log.Count(firstId + ":one start")) 1 "a started"
            Expect.equal (log.Count(firstId + ":two start")) 1 "b started"

            send runtime (act firstId "listen" "a=three")

            Expect.equal (log.Count(firstId + ":one stop")) 1 "a's old description stopped"
            Expect.equal (log.Count(firstId + ":three start")) 1 "a's new one started"
            Expect.equal (log.Count(firstId + ":two stop")) 0 "b kept running"
            Expect.equal (log.Count(firstId + ":two start")) 1 "and was not started again")

        testCase "two modules that use one key hold two subscriptions" (fun () ->
            let log = Log()
            let reported = ResizeArray<ErrorContext>()
            let both = [ "tick", "every-second" ]

            let modules = [ listening log firstId both; listening log secondId both ]
            let config = configWith reported
            let runtime = shell modules reported (shellModel noneId)

            send runtime (Client.ModuleSelected firstId)

            Expect.equal
                (Client.resources config noBus modules runtime.Model
                 |> Map.toList
                 |> List.map fst
                 |> List.filter (isModuleKey []))
                [ ResourceKey [ firstId; "tick" ] ]
                "listed under the module's id"

            send runtime (Client.ModuleSelected secondId)

            Expect.equal
                (List.ofSeq log.Events)
                [
                    firstId + ":every-second start"
                    firstId + ":every-second stop"
                    secondId + ":every-second start"
                ]
                "the second module's subscription is its own, though its key and label are the first's"

            log.Emitters[secondId + ":every-second"]"for the second"

            Expect.equal
                (stateIn secondId runtime.Model |> Option.map _.Heard)
                (Some [ "for the second" ])
                "its event reached the second module"

            Expect.equal (stateIn firstId runtime.Model |> Option.map _.Heard) (Some []) "and not the first")

        testCase
            "a module that is reset has its subscriptions stopped and started again from its fresh model"
            (fun () ->
                let log = Log()
                let reported = ResizeArray<ErrorContext>()

                let runtime =
                    shell [ listening log firstId [ "beat", "heartbeat" ] ] reported (shellModel firstId)

                send runtime (act firstId "listen" "extra=extra")
                Expect.equal (log.Count(firstId + ":heartbeat start")) 1 "the boot listing started"
                Expect.equal (log.Count(firstId + ":extra start")) 1 "the added one started"

                send runtime (Client.ResetModule firstId)

                Expect.equal (log.Count(firstId + ":heartbeat stop")) 1 "the old incarnation's heartbeat stopped"
                Expect.equal (log.Count(firstId + ":heartbeat start")) 2 "and the fresh model's started again"
                Expect.equal (log.Count(firstId + ":extra stop")) 1 "the added one stopped"
                Expect.equal (log.Count(firstId + ":extra start")) 1 "and the fresh model does not list it")

        testCase "a module that stops being live has all of its subscriptions stopped and no other module's" (fun () ->
            let log = Log()
            let reported = ResizeArray<ErrorContext>()

            let modules = [
                listening log firstId [ "a", "one"; "b", "two" ]
                listening log secondId [ "c", "three" ]
            ]

            let config = configWith reported
            let runtime = shell modules reported (shellModel noneId)

            send runtime (Client.ModuleSelected firstId)
            log.Emitters[firstId + ":one"]"kept"
            send runtime (Client.ModuleSelected secondId)

            Expect.equal (log.Count(firstId + ":one stop")) 1 "the first module's subscriptions stopped"
            Expect.equal (log.Count(firstId + ":two stop")) 1 "all of them"
            Expect.equal (log.Count(secondId + ":three start")) 1 "the module opened listens"

            send runtime (Client.ModuleSelected firstId)

            Expect.equal (log.Count(secondId + ":three stop")) 1 "leaving it stops it in turn"
            Expect.equal (log.Count(firstId + ":one start")) 2 "on return the listing starts again"

            Expect.equal
                (stateIn firstId runtime.Model |> Option.map _.Heard)
                (Some [ "kept" ])
                "from the model the module kept"

            let denied = {
                runtime.Model with
                    AccessibleModules =
                        Some {
                            Managed = []
                            Accessible = []
                            VisibilityProfile =
                                Some {
                                    GovernedModuleIds = [ firstId ]
                                    SelectedModuleIds = []
                                    ExcludedEntryIds = []
                                    ContributingScopes = [ FlagScope.Platform ]
                                }
                            ServedApis = None
                        }
            }

            Expect.isEmpty
                (Client.resources config noBus modules denied
                 |> Map.filter (fun key _ -> isModuleKey [] key))
                "a module the caller may no longer reach lists nothing")

        testCase
            "a signed-out caller behind a sign-in gate: the module lists nothing until the token arrives"
            (fun () ->
                let tokens = installTokenStore ()
                atCaseEnd (fun () -> restoreTokens tokens)
                let log = Log()
                let reported = ResizeArray<ErrorContext>()
                let modules = [ listening log firstId [ "a", "one" ] ]
                let config = signedInConfig reported (CustomAuthUI { Wrap = fun _ -> Html.none })
                let listing = Client.resources config noBus modules

                let signedOut =
                    Client.update config noBus modules (Client.ModuleSelected firstId) (shellModel noneId)
                    |> fst

                Expect.isTrue (stateIn firstId signedOut).IsSome "the module was opened behind the gate"

                Expect.isEmpty
                    (moduleKeys (listing signedOut))
                    "the gate shows its sign-in screen, so it lists nothing"

                Expect.equal
                    (listing signedOut |> Map.toList |> List.map fst)
                    (Client.subscriptions config
                     |> List.map (_.Site >> ResourceKey.constant)
                     |> List.sort)
                    "the shell still lists its own"

                holdToken tokens "a-token"

                let signedIn =
                    Client.update config noBus modules Client.AuthTokenAcquired signedOut |> fst

                Expect.equal
                    (moduleKeys (listing signedIn))
                    [ ResourceKey [ firstId; "a" ] ]
                    "the token arriving shows the module, and it lists"

                holdToken tokens null

                Expect.isEmpty
                    (moduleKeys (
                        listing {
                            signedIn with
                                ShowAllModules = signedIn.ShowAllModules
                        }
                    ))
                    "signed out again, the next model lists nothing")

        testCase "a signed-out caller with no sign-in gate is shown the module, and it lists" (fun () ->
            let tokens = installTokenStore ()
            atCaseEnd (fun () -> restoreTokens tokens)
            let log = Log()
            let reported = ResizeArray<ErrorContext>()
            let modules = [ listening log firstId [ "a", "one" ] ]
            let config = signedInConfig reported NoAuthUI

            let signedOut =
                Client.update config noBus modules (Client.ModuleSelected firstId) (shellModel noneId)
                |> fst

            Expect.equal
                (moduleKeys (Client.resources config noBus modules signedOut))
                [ ResourceKey [ firstId; "a" ] ]
                "NoAuthUI passes the shell through, so the module is on screen")

        testCase "a refused app stops every module's subscriptions" (fun () ->
            let log = Log()
            let reported = ResizeArray<ErrorContext>()

            let runtime =
                shell [ listening log firstId [ "a", "one" ] ] reported (shellModel noneId)

            send runtime (Client.ModuleSelected firstId)
            Expect.equal (log.Count(firstId + ":one start")) 1 "the module listens"

            send runtime Client.PublicationReaderRefused

            Expect.equal
                (log.Count(firstId + ":one stop"))
                1
                "the refusal replaces the whole shell, so the module stops")

        testCase "the shell's own resources are unaffected" (fun () ->
            let log = Log()
            let reported = ResizeArray<ErrorContext>()
            let modules = [ listening log firstId [ "a", "one" ] ]
            let config = configWith reported
            let listing = Client.resources config noBus modules
            let runtime = shell modules reported (shellModel noneId)
            let before = listing (shellModel noneId)

            send runtime (Client.ModuleSelected firstId)
            let after = listing runtime.Model

            Expect.equal
                (before |> Map.toList |> List.map fst)
                (Client.subscriptions config
                 |> List.map (_.Site >> ResourceKey.constant)
                 |> List.sort)
                "with no live module the listing is the shell's own"

            for KeyValue(key, own) in before do
                Expect.isTrue
                    (after |> Map.tryFind key |> Option.exists (fun s -> obj.ReferenceEquals(s, own)))
                    ("the shell's own subscription is listed unchanged beside the module's: "
                     + String.concat "/" (ResourceKey.segments key))

            Expect.isTrue (after |> Map.containsKey (ResourceKey [ firstId; "a" ])) "beside the module's")

        testCase
            "a module whose listing throws lists nothing, and the shell's own and the error sink are kept"
            (fun () ->
                let log = Log()
                let reported = ResizeArray<ErrorContext>()
                let modules = [ listening log firstId [ "a", "one" ] ]
                let config = configWith reported
                let runtime = shell modules reported (shellModel noneId)

                send runtime (Client.ModuleSelected firstId)
                send runtime (act firstId "break" "")

                Expect.equal (log.Count(firstId + ":one stop")) 1 "the broken module's subscription stopped"

                Expect.equal
                    (reported |> Seq.map (fun r -> r.ModuleId, r.Phase) |> List.ofSeq)
                    [ Some firstId, ErrorPhase.Subscription firstId ]
                    "the throw was reported once, against the module"

                Expect.equal
                    (Client.resources config noBus modules runtime.Model
                     |> Map.toList
                     |> List.map fst)
                    (Client.subscriptions config
                     |> List.map (_.Site >> ResourceKey.constant)
                     |> List.sort)
                    "the shell still lists its own")

        testCase "a module's subscription starts when the shell is embedded in the chat composer" (fun () ->
            let log = Log()
            let reported = ResizeArray<ErrorContext>()
            let modules = [ listening log firstId [] ]
            let config = configWith reported

            let start: AIClientConfig.OuterModel = {
                Shell = shellModel firstId
                SidePanel = AIClientConfig.composerSidePanelInit ()
            }

            let listing =
                AIClientConfig.composerResources ToolUp.AI.AISlotFills.empty config noBus modules

            let program =
                Client.programOver
                    config
                    (fun () -> start, [])
                    (AIClientConfig.composerUpdate config noBus modules)
                    (listing >> Map.filter (fun key _ -> isModuleKey [ "shell" ] key))
                    ignore
                    (fun _ _ -> Html.none)

            let runtime = Runtime(program.Component, program.Interpreter, program.Host, ())
            runtime.Start()
            atCaseEnd (fun () -> runtime.Terminate())

            runtime.Dispatch(AIClientConfig.ShellMsg(act firstId "listen" "tick=every-second"), User "test")
            |> ignore

            Expect.isTrue
                (listing runtime.Model
                 |> Map.containsKey (ResourceKey [ "shell"; firstId; "tick" ]))
                "listed under the composer's prefix and the module's id"

            Expect.equal (List.ofSeq log.Events) [ firstId + ":every-second start" ] "and started, not refused"

            log.Emitters[firstId + ":every-second"]"through the composer"

            Expect.equal
                (stateIn firstId runtime.Model.Shell |> Option.map _.Heard)
                (Some [ "through the composer" ])
                "its event came back to the module, through the composer's message"

            Expect.equal reported.Count 0 "nothing was refused")
    ]