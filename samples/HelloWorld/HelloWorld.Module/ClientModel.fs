module HelloWorld.Module.ClientModel

open Fuaran.MVU
open ToolUp.Platform
open HelloWorld.Module.SharedTypes

// ─── Elmish MVU ──────────────────────────────────────────────────

type Model = {
    Input: string
    LastResponse: string option
    /// Seconds the page has been open, counted by the module's clock.
    SecondsOpen: int
#if DEBUG
    /// Phase 12c verification — when true, the view throws during
    /// render. Toggled by a Debug-only button. The boundary should
    /// catch the exception and surface its localised error UI; clicking
    /// Reload re-runs `init ()` (which sets this back to false), proving
    /// containment + recovery.
    ShouldThrow: bool
#endif
}

type Msg =
    | SubmitEcho of string
    | EchoSucceeded of EchoResponse
    | EchoFailed of string
    | Tick
#if DEBUG
    | TriggerThrow
#endif

let init () : Model * Step<Msg, RemoteEffect<Msg>> list =
    {
        Input = ""
        LastResponse = None
        SecondsOpen = 0
#if DEBUG
        ShouldThrow = false
#endif
    },
    []

/// ToolUp.Remoting proxy. `UserSession.withRequestHeaders` attaches the
/// auth header (Bearer token in authenticated modes; X-User-Id in
/// Anonymous mode) so the server's per-request scope resolution works.
let private helloWorldApi: HelloWorldApi =
    Api.makeProxy<HelloWorldApi> (customOptions = UserSession.withRequestHeaders)

let update (msg: Msg) (model: Model) : Model * Step<Msg, RemoteEffect<Msg>> list =
    match msg with
    | SubmitEcho text ->
        { model with Input = text },
        [
            Do(
                RemoteEffect.call "HelloWorldApi.Echo" helloWorldApi.Echo { Text = text } (function
                    | Ok response -> EchoSucceeded response
                    | Error ex -> EchoFailed ex.Message)
            )
        ]
    | EchoSucceeded response ->
        {
            model with
                LastResponse = Some response.Echoed
        },
        []
    | EchoFailed err ->
        {
            model with
                LastResponse = Some(sprintf "Error: %s" err)
        },
        []
    | Tick ->
        {
            model with
                SecondsOpen = model.SecondsOpen + 1
        },
        []
#if DEBUG
    | TriggerThrow -> { model with ShouldThrow = true }, []
#endif

/// The module's clock, held as a resource: one `Tick` a second while the
/// page is open. The shell starts it when the page opens and stops it when
/// another module is opened or the module is reset; its ticks reach
/// `update` like any other message. The label is the subscription's
/// identity, so it names everything the clock depends on (here, nothing).
let clock: Subscription<Msg> =
    Subscription(
        "hello-world.clock",
        fun dispatch ->
            let timer = Fable.Core.JS.setInterval (fun () -> dispatch Tick) 1000

            { new System.IDisposable with
                member _.Dispose() = Fable.Core.JS.clearInterval timer
            }
    )

/// What the module listens to: its clock, always.
let resources (_: Model) : Map<ResourceKey, Subscription<Msg>> =
    Map.ofList [ ResourceKey.constant "clock", clock ]