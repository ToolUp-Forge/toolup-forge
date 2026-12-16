# A module lists resources

> **Valid as of SDK 0.52.0.** This page records the release it shipped in; it is not rewritten as the API moves.

## What changes

A module can declare what it listens to (a timer, a browser listener, a stream) as a function of its
model, `ClientModule.withResources`, and the shell starts and stops each `Subscription` as the model lists
it while the module is live: the module the shell shows, which is the active module, ready and one the
caller may reach, with neither the sign-in UI nor the app refusal in front of the shell and no
no-active-team surface in its place. Its events reach the module's `update` in order
with every other message, a reset restarts them from the fresh state, and a test drives them without a
browser. A module built with `ClientModule.create` and the `with…` functions compiles unchanged and
listens to nothing.

## One effect hook, rewritten as a resource

Before, a timer in the view, outside the loop:

```fsharp
let view (model: Model) (ctx: RenderContext<Msg>) : PageContent =
    React.useEffect (
        (fun () ->
            let timer = Fable.Core.JS.setInterval (fun () -> ctx.Dispatch Tick) 1000
            React.createDisposable (fun () -> Fable.Core.JS.clearInterval timer)),
        [||]
    )

    PageContent.FullWidth(Html.p (sprintf "Open for %d s" model.SecondsOpen))
```

After, the same timer listed by the model (the HelloWorld sample's module holds it):

```fsharp
let clock: Subscription<Msg> =
    Subscription(
        "hello-world.clock",
        fun dispatch ->
            let timer = Fable.Core.JS.setInterval (fun () -> dispatch Tick) 1000

            { new System.IDisposable with
                member _.Dispose() = Fable.Core.JS.clearInterval timer
            }
    )

let view (model: Model) (_: RenderContext<Msg>) : PageContent =
    PageContent.FullWidth(Html.p (sprintf "Open for %d s" model.SecondsOpen))

ClientModule.create { … }
|> ClientModule.withView view
|> ClientModule.withResources (fun _ -> Map.ofList [ ResourceKey.constant "clock", clock ])
|> ClientModule.register
```

A subscription is compared by its label: one relisted under the same key with the same label keeps
running, and a changed label restarts it. Put everything it depends on in the label
(`"prices." + symbol`). Read a value the subscription needs from the model, never from a closure the label
does not name.

## For a composer that embeds the shell

| Was | Now |
|---|---|
| `Client.resources config` (a map) | `Client.resources config queryBus modules` (a function of the shell's model). Apply it once, `let shell = Client.resources config queryBus modules`, and list from your model with `fun outer -> shell outer.Shell`, lifted with `Subscription.map` under your prefix; applied inside that function it builds the shell's own map again on every message |
| `Component.plain … (fun _ -> resources) …` over the shell | the function above, so the live module's subscriptions start and stop with your model |
| `ClientModule.toComponent` resources `NoResource` | `Subscription<'Msg>`; `register` erases through `ChildBody.erase` |
| `Subscription` inherits `LegacySite` | it inherits `SubscriptionSite` (itself a `LegacySite`), which adds `Child`: the module, incarnation and module subscription a shell-listed module subscription carries |
