# Module convention

A **module** is the unit of domain composition in a ToolUp app. The shell handles routing, persistence, scope resolution, auth, AI tool registration; modules handle the data and the UI for one capability.

This page covers the 4-file pattern, how to register a module, how to replace one of the SDK's built-in modules, multi-page modules, data type registration, and how modules expose AI tools.

## The 4-file pattern

Every module under `src/Modules/<MyModule>/` follows this structure:

| File | Purpose | Compiled by |
|---|---|---|
| `SharedTypes.fs` | API record, DTOs, domain types | Server + Client |
| `Server.fs` | Server-side routines, data processing, `DataType` records, AI tool executors | Server |
| `ClientModel.fs` | Elmish `Model`, `Msg`, `init`, `update` | Client (Fable) |
| `ClientView.fs` | Feliz view + `register()` returning `ErasedModule` | Client (Fable) |

Plus:
- `MyModule.fsproj` — lists `SharedTypes` + `Server` as `<Compile>`, the two client files as `<None>` so Fable doesn't see them in the server graph.
- `MyModule.Client.props` — MSBuild props injecting the client files into the consumer's Client project via `<_ToolUpPlatformClientSources>`. Hidden from Solution Explorer.

This is the canonical convention. The cross-tier (Core / Server / Client) split that applies to **SDK companions** (because they ship as publishable NuGet packages) does **not** apply to modules. Modules are deployment-specific domain code; they don't get NuGet-packaged; the single-fsproj + `.Client.props` source-injection pattern is deliberate.

## Minimum module — Hello World

```fsharp skip=fragment
// SharedTypes.fs
module HelloWorld.SharedTypes

type HelloApi = { DoThing: string -> Async<string> }
```

```fsharp skip=fragment
// Server.fs
module HelloWorld.Server

let routine (input: string) : string = sprintf "did: %s" input
```

```fsharp skip=fragment
// ClientModel.fs
module HelloWorld.ClientModel
open Fuaran.MVU
open ToolUp.Platform

type Model = { Text: string }
type Msg = NoOp

let init () : Model * Step<Msg, RemoteEffect<Msg>> list = { Text = "" }, []
let update (_: Msg) (m: Model) : Model * Step<Msg, RemoteEffect<Msg>> list = m, []
```

```fsharp skip=fragment
// ClientView.fs
module HelloWorld.ClientView
open Feliz
open ToolUp.Platform
open HelloWorld.ClientModel

let view (model: Model) (ctx: RenderContext<Msg>) : PageContent =
    PageContent.SplitPanel(
        Html.div [],                                // left panel
        Html.div [ Html.text model.Text ]           // right panel
    )

let register () : ErasedModule =
    ClientModule.create {
        Init = init
        Update = update
        Name = "Hello World"
        Icon = Icon.ofUrl "/svg/chart.svg"
    }
    |> ClientModule.withView view
    |> ClientModule.register
```

That's it. A view is `'Model -> RenderContext<'Msg> -> PageContent`: it takes the model and the context the
shell hands it on every render — `ctx.Dispatch` (the module's dispatch), `ctx.Messages` (the catalog resolved for
the session) and `ctx.Locale` (for the toolkit's number formatters) — and returns its page's layout:
`SplitPanel(left, right)` for a controls pane beside an output pane, `FullWidth body` for a single pane, or
`Stacked` / `Dashboard` / `Custom`. A view reads its strings from `ctx.Messages`; it needs no
`[<ReactComponent>]` hook site to reach the catalog.

The runnable version of this minimum module lives at `samples/HelloWorld/`.

## Why API factories live in the composition root

The minimum module above doesn't ship an HTTP API — it's pure routine. When a module needs an HTTP API, the API record is **assembled in the composition root**, not in the module's own `Server.fs`.

```fsharp skip=fragment
// Server.fs (in the module)
module HelloWorld.Server

let echoRoutine (input: string) : string = sprintf "echo: %s" input

// Server.fs (in the app's server composition root)
open HelloWorld

let helloApiFactory (ctx: HttpContext) : HelloApi = {
    DoThing =
        fun input -> async {
            // `ctx` is what makes per-request substrate reachable —
            // e.g. `ScopeResolution.forRequest ctx` for the scope
            // the platform resolved for the caller.
            return HelloWorld.Server.echoRoutine input
        }
}

let helloModule =
    ServerModule.create "HelloWorld"
    |> ServerModule.withGuardedApi helloApiFactory
```

Why? The factory takes `HttpContext` and calls things like `FileManagement.getFileContents` or `ServerModule.withGuardedApi` — both server-only, injected into the consuming server project via `ToolUp.Platform.Server.props`. Module fsprojs don't import that; they only see shared types. So modules stay framework-agnostic, and the composition root assembles them into the framework-bound API records.

## Registering a module

A module registers itself via `ClientModule.register` (client) and is added to the server composition via `ServerModule.create ... |> ServerApp.addModules` (server).

The full server-side registration:

```fsharp
let helloModule =
    ServerModule.create "HelloWorld"
    |> ServerModule.withGuardedApi helloApiFactory       // ToolUp.Remoting API
    |> ServerModule.withDataTypes [ helloDataType ]      // data type detection + processing
    |> ServerModule.withConfig helloConfigSchema         // per-module config
    |> ServerModule.withAITools [ helloTool, helloToolExecutor ]   // AI-callable tools
    |> ServerModule.withDefaultSurfaceRequirement
           SurfaceRequirement.userOrTeam                 // default per-route requirement
    |> ServerModule.withRoutePrefix "/api/hello/"        // optional — required only when
                                                         // other modules in the deployment
                                                         // share a path prefix
    |> ServerModule.withRouteSurfaceRequirement
           "POST"
           "/api/hello/public/submit"
           SurfaceRequirement.claimBearerOnly            // per-route override
```

Only `create` is mandatory. Each `with*` helper adds a facet; the order doesn't matter. The composition root assembles every module's `ServerModule` record into the running `ServerApp`.

## Surface requirements per route

Every server route declares which subject kinds may reach it via `SurfaceRequirement`. The module-level `DefaultSurfaceRequirement` covers the common case; `withRouteSurfaceRequirement` overrides per route when one endpoint diverges from the module default. The six named helpers cover the common shapes — `SurfaceRequirement.public_`, `.authenticated`, `.userOrTeam`, `.teamScoped`, `.anonymousOnly`, `.claimBearerOnly` — see [`surfaces.md`](surfaces.md#per-route-surfacerequirements) for the helper table and the request-resolution flow.

The strict global default (when no module or route declaration applies) is `userOrTeam`. Fail-closed is the rule — a forgotten declaration produces a 403 the operator notices, not a silent public exposure. The compose-time `SurfaceCoherenceValidator` raises an error when a module's declared default or a per-route override is unreachable under the deployment's `Surfaces` list, so misconfiguration surfaces at startup rather than at first traffic.

## Declare your route's envelope

A module's `Handlers` are Giraffe closures, so the platform cannot see what a route does. By default a route is **effect-labelled, not contained**: whatever it reaches, it reaches. A route that declares its effects with `ServerModule.withRouteEffect` is held to the declaration on two axes:

```fsharp skip=fragment
ServerModule.create "reports"
|> ServerModule.withHandlers [ reportRoutes ]
// Computes over data it was handed: no host capability, no outbound call.
|> ServerModule.withRouteEffect "GET" "/api/reports/summary" (RouteEffectDeclaration.envelope CompanionCapability.pure')
// Calls exactly one origin.
|> ServerModule.withRouteEffect
    "POST"
    "/api/reports/publish"
    (RouteEffectDeclaration.egress (EgressGrant.ofOrigins [ "https://api.example.com" ]))
```

- **Host capabilities.** An invocation through a registry built by `HostCapabilityRegistry.create` is checked against the route's `EffectEnvelope` by the composition capability gate (`CompositionCapabilityGate.guardInvoke`) before the registry's authorizer is reached. Every invocation counts as effecting, so a `Pure` route may invoke none. A refusal comes back as `HostCapabilityOutcome.Denied`, naming the route, and is written as a `CompositionCapabilityRefused` audit row. A verified composition registers its own `RouteEffectObserver` so the row carries its profile.
- **Outbound calls.** A call through a platform client (`PlatformHttpClient`, or the named `IHttpClientFactory` client) to an origin outside the route's `EgressGrant` raises `EgressDeniedException` before any socket opens, with an `EgressDenied` audit row. The grant narrows the deployment's egress policy and never widens it. A `Pure` envelope permits no outbound call, with or without a grant beside it. While the route runs, its outbound calls are attributed to the owning module rather than to the platform.

Routes are matched exactly on `(method, path)`, case-insensitively, the same way `withRouteSurfaceRequirement` matches. Undeclared routes, including other methods on the same path, run exactly as before. A module that declares nothing is not wrapped at all. Each declared route appears on the module's label as a `route-effect` entry.

**The claim is narrow.** A route that declared `Pure` cannot invoke a host capability or make an outbound call *through the platform*. A route that opens its own socket, constructs its own `HttpClient`, or invokes a capability through a registry it built some other way is outside both checks. Containment covers declared routes on the effect and egress axes and nothing more; it does not sandbox handlers.

## Client-side `Visibility`

The client module registration carries a `Visibility: SubjectKind -> bool` predicate. The shell's sidebar filter hides modules whose predicate returns `false` for the current `Subject`. Four smart constructors cover the common shapes:

`ClientModuleSpec.Init` is nullary (`unit -> 'Model * Step<'Msg, RemoteEffect<'Msg>> list`) — `create` adapts it to the `ClientModuleContext -> 'Model * Step<'Msg, RemoteEffect<'Msg>> list` shape the shell calls, so the common case carries no ceremony. A module that *does* need the context (its resolved config plus the platform config) chains `ClientModule.withContextInit` after `create`.

```fsharp
let registerSalesAnalysis () : ErasedModule =
    ClientModule.create {
        Init = init
        Update = update
        Name = "Sales Analysis"
        Icon = Icon.ofUrl "/svg/sales.svg"
    }
    |> ClientModule.withView view
    |> ClientModule.withVisibility Visibility.visibleToAuthenticated
    |> ClientModule.register
```

- `Visibility.visibleToAll` — every subject kind (default; matches pre-66 behaviour).
- `Visibility.visibleToAuthenticated` — `UserKind` + `TeamMemberKind` + `ClaimBearerKind`. The right shape for any admin-shaped module in a mixed-mode deployment.
- `Visibility.visibleToAnonymous` — `AnonymousKind` only. Use for sign-up flows that should disappear once the visitor has signed in.
- `Visibility.visibleTo [kinds]` — explicit list of admitted kinds. The escape hatch when the three named helpers don't fit.

`Visibility` controls **discovery** — what appears in the sidebar — not authorisation. The server-side `SurfaceRequirement` is the gate; the client predicate removes the surface from the menu for subjects that wouldn't be allowed to reach it anyway. The two declarations move together: a module whose server declares `DefaultSurfaceRequirement = SurfaceRequirement.userOrTeam` carries `Visibility = visibleToAuthenticated` client-side, and so on.

## Replacing a built-in — shell slots

The SDK's own modules that a deployment can switch off, relabel or replace — the data manager, the
team manager, the Home landing and the administration built-ins — each fill a **shell slot**
(Phase 879). `ClientConfig.Slots` says what fills each one:

| Fill | Means |
|---|---|
| `SlotFill.Empty` | Nothing: no module, no sidebar entry, no tile, no calls (GP 13). |
| `SlotFill.Default` | The SDK's module under its own name and icon. |
| `SlotFill.Configured cfg` | The SDK's module configured: a `ModuleLabel` relabels it; for the data manager, a `DataManagerChoice` picks the file-upload or the column-mapping manager, each with the same `DataManagerConfig` (an optional label and a sidebar group; `DataManagerConfig.unlabelled` keeps the manager's own). |
| `SlotFill.External myModule` | Your module, in place of the SDK's. |

```fsharp
let withMyTeams (myTeams: ErasedModule) = {
    ClientConfig.defaults with
        Surfaces = Surfaces.team
        Slots.TeamManager = SlotFill.External myTeams
        Slots.UsageDashboard = SlotFill.Empty
}
```

The shell places, gates and tiles the **slot**, not the module, so whatever fills it inherits all
three: it sits where the SDK's module sat (`ShellSlot.Position`), it is admitted in the same
deployments (`ShellSlot.Gate` — the team manager only on a `Team` surface, most admin built-ins only
on an authenticated one), and it carries the slot's administration tile, pointed at your module. The
full table — each slot's field, default, gate and built-in — is in
[`docs/migrations/879-shell-slots.md`](../migrations/879-shell-slots.md#the-mode-to-slot-table), and
`ShellSlots.all` is the same table as data.

**Re-filing a built-in under another sidebar group** needs no replacement: create the SDK's own
module and move it with `ErasedModule.withGroup`, then hand it to the slot as `External`. The slot's
position, gate and tile are unchanged, and the module keeps its `_sdk.` id, so it still sorts with the
SDK's support tooling rather than with your application's modules.

```fsharp skip=fragment
let config = {
    ClientConfig.defaults with
        Slots.DataIngestionAdmin =
            SlotFill.External(ShellSlots.builtIn DataIngestionUI.builtIn None |> ErasedModule.withGroup "Operations")
}
```

**Where the groups render.** Your application's modules lead the sidebar: a module of yours that
declares no group sits in an untitled, always-open section at the top of the grouped list, and a
group holding any module of yours renders before the SDK's own groups ("Team Management", "Data
Management", the platform-administration groups). The SDK tells its built-ins from your modules by
the `_sdk.` id prefix every built-in registers under, which is one more reason rule 3 below asks a
replacement to carry its own id.

**The contract a replacement honours:**

1. **The server API behind the slot does not change.** Filling the team-manager slot with your module
   replaces the client module and nothing else: the SDK's team API is still mounted, still enforces
   its own authorisation, and is what your module calls (or not — but nothing server-side moves with
   the client).
2. **Declare the built-in's session gates if you want its audience.** The slot supplies the position
   and the configuration gate; the nav role, the visibility over subject kinds and the sidebar group
   are the module's own, read from what your module declares. To sit in "Team Management" and hide
   from members who are not owners or admins, declare what the built-in declares
   (`ClientModule.withGroup "Team Management"`, `withNavRole NavRole.TeamOwnerAdmin`,
   `withVisibility Visibility.visibleToAuthenticated`) — the migration doc's table lists each
   built-in's.
3. **Use your own module id**, never `_sdk.*`. The slot's tile, and the shell's lookups, follow the id
   of whatever fills the slot. To give your module its own tile rather than the slot's, contribute a
   tile whose `OwnerModuleId` is your module's id through `ClientConfig.Composition.Handlers.AdminTileContributors`;
   the slot then adds none.
4. **The data-manager slot is the boot-time data source.** When it is filled, the shell prefetches
   the file snapshot at boot and serves it to data modules until the filling module mounts; from then
   on the filling module's own processed data is authoritative. A replacement data manager therefore
   declares `ClientModule.withProcessedData`, or data modules see nothing once it has mounted.
5. **A team-manager replacement** calls `ctx.OnTeamSwitched` after a successful switch or create, as
   the built-in does — otherwise the server-side switch persists while the client keeps the previous
   team's data.

### The data-manager slot contract — a checklist for a replacement

Clause 4 above states the rule; this is the checklist a replacement is held to (Phase 901). The
`platformsdk-datamanager` template meets every point below, and its own gate (in
`src/ToolUp.AI.Client.Tests`, run through `VerifyClientTier`) re-checks the template against it on every
push — see the template's `ClientView.fs` for what "meeting it" looks like in code.

1. **Declare `ClientModule.withProcessedData`.** Its extractor is a plain `'Model -> ProcessedFileEntry
   list` function — `_.Processed` is enough when the model keeps its own list, as the template does.
   Omitting it is silent: nothing refuses a data-manager replacement that skips this, the slot fills,
   the shell mounts it, and every other data module reads an empty list forever after (clause 4).
2. **Build the `ProcessedData` envelope on the SERVER, never the client.** The shared/client tier
   carries no JSON codec by design (the `ModuleQueryCodec` precedent) — encode with
   `ProcessedDataCodec.encode<'T>` (`ToolUp.Platform.Server`) and hand the resulting `ProcessedFileEntry`
   to the client over your own API record, exactly as `FileUploadResponse.Processed` does for the
   built-in. A client-fabricated envelope cannot be decoded by `DataTypeDisplay.tryDecode`, because
   nothing on the server ever produced it the way a consumer's decode expects.
3. **Never reset the published list to `[]` on a single ingest.** The extractor runs against whatever
   the model currently holds, so a manager that keeps only "the last file" silently drops every entry
   a data module elsewhere in the shell still depends on. Append; do not replace.
4. **Use a stable `DataTypeId`** your data modules can query for with `ClientModule.withNeedsDataKeys`
   / `withRequiredDataTypes` — the connector's own `IDataSource.Kind` is a reasonable default when a
   deployment has exactly one source kind.
5. **This is ADVICE, not an enforced gate on a deployment's module** (operator decision, Phase 901): a
   slot enforces no behaviour. Nothing in the shell refuses, hides, or re-gates a data manager that
   fills the slot without meeting the checklist above — the SDK holds its own template to it because
   the template is the SDK's contract to keep, not a deployment's.

### Companion slots — the AI assistant family

A companion package declares slots of its own beside the shell's through
`ShellSlotFills.Extensions` (a `SlotExtension` list). The AI companion's assistant family is three:
the assistant page, the AI settings page and the platform-admin keys page, filled by `AISlotFills`
(`ToolUp.AI.Client`) and composed by `AIClientConfig.run` / `program`. Each takes the same four fills
as a built-in slot, so a deployment empties or replaces any of them:

```fsharp skip=fragment
let aiSlots = {
    AISlotFills.defaults with
        AIAssistant = SlotFill.External myAssistant
        PlatformAIKeys = SlotFill.Empty
}

AIClientConfig.run aiSlots config modules
```

`AISlotFills.defaults` is the whole built-in family, `AISlotFills.empty` none of it (and no side
panel), and `AISlotFills.configured branding` the built-in family with the assistant rebranded. A
companion slot's module sits after your application's own modules and ahead of the administration
built-ins, where the AI pages always sat; the boot validators count it with your modules.

### Shell chrome — `ClientConfig.Chrome`

Six built-ins are shell chrome rather than slots: none accepts your module. They interleave with the
slots in the sidebar's order, and each is filled through `ClientConfig.Chrome` as
`ChromeFill.Off` or `ChromeFill.On cfg`:

| Row | Payload | Default |
|---|---|---|
| `AdminArea` — the Administration area and its landing | `unit` | `Off` (inline admin groups) |
| `NoActiveTeamLanding` — where a team-less caller lands | `NoActiveTeamLandingFill.BuiltIn copy` or `.Module id` | `Off` |
| `DatadogReadback` | the server's `DatadogReadbackConfig` | `Off` |
| `Observability` | `unit` | `Off` |
| `PlatformUsers` | `unit` | `Off` |
| `TenantLifecycle` | `unit` | `On ()` |

The rest of the shell's own settings — the toast centre, loading indicator, not-authorised view,
command palette, browser history, offline mode — sit on `ClientConfig.Shell`, sign-in on
`ClientConfig.Auth`, and an on/off setting is a `FeatureMode` (Phase 1074; the field map is in
[`docs/migrations/1074-redesign-e-clientconfig-by-concern-and-the-ai-family-as-slots.md`](../migrations/1074-redesign-e-clientconfig-by-concern-and-the-ai-family-as-slots.md)).


### How a built-in is declared — `BuiltIn`

Each SDK module is one `BuiltIn<'Model, 'Msg>` value: its reserved `Id`, its `Defaults` label, its own gates
(`Group`, `NavRole`, `Area`, `Visibility` — a slot places and tiles whatever fills it but enforces no behaviour,
so the module declares them), its `Init` / `Update`, its `View` (`BuiltInView.Page view` or
`BuiltInView.Pages [ page, view; … ]`) and `Extend` for anything further (processed data, a sidebar placement).
`ShellSlots.builtIn b label` is the one place the construction is written: it builds the `ErasedModule` under the
slot's label (`None` keeps the module's defaults). To place a built-in yourself — in another group, say — build it
the same way: `ShellSlots.builtIn DataIngestionUI.builtIn None |> ErasedModule.withGroup "Operations"`.

## Modules vs pages

A **module** is one Elmish MVU (one `Model` / `Msg` / `init` / `update`). A **page** is a sidebar-visible entry rendered against that MVU.

Single-page modules (the default) set one view with `ClientModule.withView`; its `PageContent` picks the layout.

Multi-page modules opt in with `ClientModule.withPages`, which takes one `(PageConfig, view)` pair per page — the `PageConfig` supplies the sidebar `Route` / `Title` / `Icon`, and the view returns a `PageContent` value directly (`SplitPanel | Stacked | FullWidth | Dashboard | Custom`), picking its own layout shape:

```fsharp
let datasetView model (ctx: RenderContext<Msg>) : PageContent =
    SplitPanel(leftPanel model ctx.Dispatch, rightPanel model ctx.Dispatch)

let analyseView model (ctx: RenderContext<Msg>) : PageContent =
    FullWidth(analysisGrid model ctx.Dispatch)

let registerSalesAnalysis () : ErasedModule =
    let icon = Icon.ofUrl "/svg/sales.svg"

    ClientModule.create {
        Init = init
        Update = update
        Name = "Sales Analysis"
        Icon = icon
    }
    |> ClientModule.withPages [
        { Route = "/dataset"; Title = "Dataset"; Icon = icon }, datasetView
        { Route = "/analyse"; Title = "Analyse"; Icon = icon }, analyseView
    ]
    |> ClientModule.register
```

- Sidebar Id: single-page modules use the module Id; multi-page modules use `"{moduleId}{pageRoute}"` (routes start with `/`, which acts as the separator).
- `Model.Children` is keyed by module Id, NOT by page. Navigation between pages of the same module does not re-initialise; all pages share the same `Model`.
- Page-level layout (`SplitPanel | Stacked | FullWidth | Dashboard | Custom`) is the page's choice. Use `Custom` only when the built-in shapes genuinely don't fit, since it bypasses the shell's gutter conventions.

Adding pages doesn't change storage, event, or notification wiring — pages are a presentation concern, not a persistence concern.

## How the shell hosts a module

Each module is a child of the `Fuaran.MVU` runtime's composition. The shell's `Model.Children` (the
runtime's `ChildrenState`) holds one slot per module it has started, keyed by module id: the
module's status (ready with your `'Model`, or failed) and its incarnation. `ClientModule.register`
erases your module through the runtime's own erasure, so a message is delivered to your `Update` only
when it is one of your `'Msg`; any other message is refused as mis-addressed and reported. A module
with no ready slot has not been initialised. `Client.moduleState id model` reads one module's state.

Every message your view dispatches, and every answer to an effect your module started, names the
incarnation it belongs to. A reset starts a new incarnation, so an answer to an effect the previous
incarnation started is dropped rather than delivered to the fresh state. That is not an error and is
not reported. Two modules that start the same effect start two effects, each answered to its own
module.

**When your `Init` runs.** One function in the shell calls it, so every path answers the same way:

- **Not before the boot loads.** On a signed-in boot the shell waits for the boot sources your
  context is built from (the persisted configs and the resolved flags) before it initialises the
  active module, so `Init` sees real values rather than an empty seed. A failed load counts as an
  answer: the module is initialised with the empty default and the degradation banner names the
  failure.
- **Only where the caller may navigate.** The navigation decision the sidebar and the router use
  (`SidebarVisibility.decide`) refuses a module the caller may not reach, and a refused module is not
  initialised, so none of its boot calls go out. A guard input still loading (the platform role, the
  team role, the access response) reads as refused; when it arrives, the active module is
  initialised if it became reachable.
- **On first use.** Selecting a module initialises it if it is not ready. So does an action or a
  subscribed event delivered to it while another module is active: its `Init` command and its
  `Update` command both run.
- **Again after a reset.** A team switch and a locale switch reset every module and re-initialise the
  active module once the boot loads answer again. A sign-in after a signed-out boot re-initialises
  it only if its configs, flags or surface changed. `ResetModule` (the error boundary's Reload)
  re-initialises one module as a new incarnation, which remounts the boundary.

An `Init` that throws leaves the module failed, with no state, and is reported through
`ClientConfig.Composition.OnError`. The next selection or inbound message tries `Init` again.

**Where your steps go.** Every step your `Init` or `Update` returns, and every dispatch from
your view, is addressed to your module by id and incarnation (`Client.ModuleMsg`, carrying the
runtime's `ChildValue`) and reaches your `Update` whichever module is active. A reply that lands
after the reader navigated away updates your module, not the one on screen. A message for an
incarnation that is no longer ready (a team switch or a reset replaced it) is dropped.

## What a module listens to — resources

A timer, a browser listener or a stream is a `Subscription` your model lists, never a React effect hook
in your view. Declare the listing with `ClientModule.withResources`, a function from your `'Model` to a
map of your own keys:

```fsharp skip=fragment
let clock: Subscription<Msg> =
    Subscription(
        "hello-world.clock",
        fun dispatch ->
            let timer = Fable.Core.JS.setInterval (fun () -> dispatch Tick) 1000

            { new System.IDisposable with
                member _.Dispose() = Fable.Core.JS.clearInterval timer
            }
    )

let resources (_: Model) : Map<ResourceKey, Subscription<Msg>> =
    Map.ofList [ ResourceKey.constant "clock", clock ]

ClientModule.create { … } |> ClientModule.withView view |> ClientModule.withResources resources
```

The HelloWorld sample's module (`samples/HelloWorld/HelloWorld.Module`) holds exactly this clock. The
shell lists your subscriptions beside its own and the runtime starts and stops them:

- **While your module is live.** A module is live while it is the one the shell shows: the active
  module, past the boot prefetch, with the shell itself on screen (not a signed-out caller behind the
  sign-in UI, which `NoAuthUI`, anonymous and claim-bearer callers never meet, and not the app refusal),
  not replaced by the no-active-team surface, one the caller may reach, and ready. A token arriving
  shows the module and starts its subscriptions; a sign-out stops them at the next message. The shell
  mounts no other module's view, so a subscription runs while your page is the one on screen, as an
  effect hook in your view did. One case differs: if your view throws, the error panel takes its place
  and your subscriptions keep running behind it until the user presses Reload, which resets the module,
  or leaves. A module that is left keeps its state and stops listening; on return its listing starts
  again from that state.
- **As your model lists them.** A key that appears starts its subscription and a key that goes stops
  it. A subscription is compared by its label, so a subscription relisted under the same key with the
  same label keeps running, and one whose label changed under a key is restarted. **The label is the
  identity: put everything the subscription depends on in it** (`"prices." + symbol`, not `"prices"`).
- **Per incarnation.** A reset (a team switch, a locale switch, the error boundary's Reload) stops
  everything the old state listed and starts what the fresh state lists. An event from a subscription
  reaches the incarnation that listed it, through your `Update`, in order with every other message.
- **Under your module's id.** The shell lists your keys under your module's id, so two modules that use
  the same key hold two subscriptions. A composer that embeds the shell lists them too, under its own
  prefix, and they still start through your module.

A listener for notices is one call beside the clock. `NotificationClient.listen` takes the label and a
function from each delivered notice to your message, `None` for a notice it does not want;
`NotificationClient.listenCustom` takes the label, a custom notice's key and a function from its decoded
payload, never decodes a notice under another key, and drops one whose payload does not decode:

```fsharp skip=fragment
let refreshed: Subscription<Msg> =
    NotificationClient.listen "orders.refreshed" (fun envelope ->
        match envelope.Notification with
        | Notification.DataRefreshed("Orders", _) -> Some Reload
        | _ -> None)

let shipped: Subscription<Msg> =
    NotificationClient.listenCustom "orders.shipped" "Orders.Shipped" (fun (notice: ShippedNotice) ->
        Shipped notice.OrderId)
```

Write a `Subscription` by hand instead when starting it does more than listen: a timer, a browser
listener, or a listener that sends a message as it starts, as the next paragraph does.

**A module with pages listens while any of its pages is open.** Which page is on screen is the shell's,
not your model's, so a listing cannot say "only on this page": a listener one page needs is listed for
the module, and runs while any of its pages is open. A page that re-read its data each time it was drawn
does that read when the listener starts instead: send the reload from the subscription's start
(`fun dispatch -> dispatch Reload; …`). The shell starts it each time the module becomes live, so it
covers an opening, a return to the module and a reset alike. A timer that belongs to one tab, where the
tab is in your model, is listed under exactly the condition your view draws that tab under; read both
from one predicate. The Knowledge Base, the fact browse module and the two metrics tabs of the
observability modules are written this way.

A listing function that throws lists nothing for your module (so what it was running stops) and is
reported through `ClientConfig.Composition.OnElmishError` with your module's id; the shell's own
subscriptions and every other module's are kept. `EventSubscriptions` is unchanged: it is the event
bus's routing table, not a resource. A module that needs no listener writes nothing; its listing is
empty.

## Data type registration

Modules that handle file data declare `DataType` records in `Server.fs`. Each `DataType` has:

- **`Info`** — `DataTypeInfo` with `Id` (string constant), `DisplayName`, and optional `Schema`.
- **`Detect: string -> Async<bool>`** — given file contents, returns true if this `DataType` applies.
- **`Process: string * string -> Async<ProcessedData * ProcessedFileEntry>`** — given `(fileName, contents)`, returns the tagged JSON payload (`ProcessedData` = `TypeName` + serialised `Payload`) plus a `ProcessedFileEntry` for the file manager.
- **`SchemaVersion` / `Migrations`** — the module-owned schema version this type reads and writes, and the forward migrators it ships. A type that has never evolved declares `DataTypes.initialSchemaVersion` and `[]`.

Both `Detect` and `Process` are async so an implementation may be I/O-bound (a classifier service, remote parsing); in-process logic wraps itself in `async { return … }`.

```fsharp skip=fragment
module MyModule.DataType

open ToolUp.Platform
open ToolUp.Platform.FileProcessor

[<Literal>]
let MyDataTypeId = "MyDataType"

let myDataTypeInfo : DataTypeInfo = {
    Id = MyDataTypeId
    DisplayName = "My Data"
    Schema = None
}

let myDataType : DataType = {
    Info = myDataTypeInfo
    Id = MyDataTypeId
    Detect = fun contents -> async {
        let headers = CsvHeaders.parse contents
        return headers |> CsvHeaders.containsAll ["required"; "headers"]
    }
    Process = fun (fileName, contents) -> async {
        // parse, then return (ProcessedData, ProcessedFileEntry)
        ...
    }
    SchemaVersion = DataTypes.initialSchemaVersion
    Migrations = []
}
```

The composition root wraps each `DataType` in a `ServerModule.withDataTypes [...]` declaration. Multiple modules can declare data types; the first-match-wins order is the registration order in the composition root's module list.

Client-side, modules render summaries of their processed data through a `DataTypeDisplay`. The shell collects every entry of a given `DataType` and hands the list to the registered display.

**The summary is a typed envelope (Phase 817).** `Process` puts the module's own summary record on the entry as a `ProcessedData` — the summary type's name and its JSON — built by the server codec, and the client display decodes it back to that type before rendering. Construct the entry through the builder and the display through `typed`:

```fsharp skip=fragment
// Server.fs — inside Process
let summary = ProcessedDataCodec.encode { Rows = rows.Length; Header = header }
return data, ProcessedFileEntry.summarised fileName MyDataTypeId DateTime.UtcNow summary

// ClientView.fs — the display the shell renders under the data type's heading
let display =
    DataTypeDisplay.typed myDataTypeInfo (fun (summaries: MySummary list) ->
        Html.ul [ for s in summaries -> Html.li $"{s.Header}: {s.Rows} rows" ])
```

`ProcessedDataCodec.encode` (server, System.Text.Json + `FableConverters`) and `DataTypeDisplay.typed`'s decoder (browser, `Fable.SimpleJson`) are the two halves of one codec, held to a pinned envelope from both sides in the SDK's own packs. The shared tier carries no JSON stack, so a client running on a host with a codec of its own supplies it through `DataTypeDisplay.typedWith`.

Until Phase 817 the summary crossed the wire boxed — `ProcessedFileEntry.Info: obj option`, rendered by `DataTypeDisplay.RenderSummary: obj list -> ReactElement`, each side casting to a type only the module knew. Both are gone (removed outright rather than deprecated — an operator decision of 2026-09-22 overriding the deprecation window, so that `FileManagementApi`, the last platform API record on the reflection decode path, joins the proved one now). A module that boxed its summary moves in two lines: `ProcessedDataCodec.encode` in `Process`, `DataTypeDisplay.typed` in the display; a sidecar persisted with the old shape loads with no summary until the file is reprocessed.

`CsvHeaders` helpers are optional — detection can use any predicate (CSV headers, JSON shape, byte-level signature, etc.).

## Consuming processed data in a view

Modules consume processed data from upstream modules via the `ProcessedDataContext`:

```fsharp
[<ReactComponent>]
let private SalesCount () =
    let salesEntries = ProcessedDataContext.ProcessedData.forType "SalesData"
    let summaries = salesEntries |> List.choose _.Summary // the ProcessedData envelopes (Phase 817)
    Html.div [ Html.text $"{summaries.Length} sales files" ]

let view (model: Model) (ctx: RenderContext<Msg>) : PageContent = PageContent.FullWidth(SalesCount())
```

`ProcessedDataContext.Context` is a React context carrying the shell's aggregated `ProcessedFileEntry list`; `ProcessedData.forType` is the hook over it, filtering to one `DataTypeId` and dropping entries whose processing failed. Each entry's `Summary` is the producing module's summary as a `ProcessedData` envelope (Phase 817), which a consumer decodes with `DataTypeDisplay.tryDecode<TheirSummary>` — the producing module's shared types name it. (Before 817 this was `Info: obj option`, a boxed record the consumer cast to the producer's known type — the symmetric same-module erasure boundary, now closed.) This is the only sanctioned cross-module data flow — modules consume what other modules produce, declared via `ClientModule.withNeedsData` and `ClientModule.withProcessedData`.

Modules NEVER reach into another module's namespace or call another module's `update` function directly.

## AI tool exposure

Modules can declare AI tools that the LLM can call. The declaration lives in `Server.fs` and is registered via `ServerModule.withAITools`:

`AIToolDefinition` is **metadata only** — it lives in `ToolUp.Platform.Core` so a module can declare tools without referencing the AI companion at all. `Parameters` is one record per parameter:

```fsharp
open ToolUp.AI

let myTool: AIToolDefinition = {
    Name = "my_module.analyse"
    Description = "Run sales analysis over selected SKUs."
    Parameters = [
        {
            Name = "skus"
            Type = "array"
            Description = "List of SKU IDs to analyse."
            Required = true
            Default = None
        }
        {
            Name = "weeks"
            Type = "number"
            Description = "Number of weeks of history."
            Required = false
            Default = Some "12"
        }
    ]
    SourceModule = "MyModule"
    EmitsActions = None
    Location = ServerResident   // or ClientResident for UI-control tools
    Surface = Both
    IsLiveInterface = false
    ResultBudget = DefaultResultBudget
    Effects = ToolEffectDeclaration.readFacts
}
```

The executor is a separate `HttpContext -> string -> Async<string>` function, registered **as a pair** with the definition:

```fsharp
ServerModule.create "MyModule"
|> ServerModule.withAITools [ myTool, myToolExecutor ]
```

The agent loop (in `ToolUp.AI.Server`) picks up registered tools, builds the LLM's tool schema, and routes tool calls to the right executor. See the [AI companion docs](../ai/) for the full tool-authoring guide.

## Module-private AI context

Modules can also export a `ModuleAIContext` that gets injected into the system prompt when the user chats from that module's view:

```fsharp
let moduleContext: ModuleAIContext = {
    ModuleName = "MyModule"
    SystemPrompt = "You are helping the user analyse sales data. The active dataset has columns X, Y, Z..."
}
```

`ModuleName` must match the module's `ModuleDefinition.Id` — the stable permission-key identifier, not the display name — because that is the value the client sends as `AIMessageRequest.ActiveModule` and the key the server looks up. Registered via `AIOptions.withModuleAIContexts`. See the AI companion docs for the layered system-prompt composition (platform + team + module).

## Text inputs use local React state, not Elmish model

Inputs where the user types freely (AI chat, budget fields, search boxes) use `React.useState` for local display state. Only dispatch an Elmish message when the user explicitly submits (Enter / button click). Do **not** add `UpdateInput`-style messages that fire `prop.onChange` on every keystroke.

```fsharp
let view (model: Model) (dispatch: Msg -> unit) =
    let inputValue, setInputValue = React.useState ""
    Html.input [
        prop.value inputValue
        prop.onChange (setInputValue : string -> unit)
        prop.onKeyDown (fun e ->
            if e.key = "Enter" then
                dispatch (Submit inputValue)
                setInputValue "")
    ]
```

This isn't a style preference, and it is worth knowing exactly what the runtime does with a dispatch so the rule is applied where it earns its keep rather than everywhere.

**How the shell schedules a dispatch.** The shell runs on the `Fuaran.MVU` runtime. A dispatch that arrives while the runtime is idle opens a *drain* synchronously: the message runs through `update`, then each `Then` follow-up its steps name, in order, inside the same chain; the chain commits as one step, and its effects are then performed once each, in the order they were emitted. A reply — a remote call's answer, a subscription's message — is a new message queued behind whatever is already queued, and the drain runs until the queue is empty. The view is rendered **once per drain, with the model the drain ended on** — however many messages it processed. A remote call starts as soon as its chain commits; there is no timer hop before it begins. The dispatch the shell hands your module's view is the **same function on every render** for the life of the mount, so a `React.memo` or `[<ReactComponent>]` boundary around a module view that keys on its props is not defeated by the shell.

So the cost of a dispatch is `update` plus one view construction per drain — not one per message. What that does **not** change is why free-typing inputs stay in local state: every keystroke is its own browser task, so per-keystroke dispatch still costs one `update` and one whole-module view build per character, on the input's critical path, where `React.useState` costs a re-render of the input alone. Reach for the model when the value is *meaning* the rest of the module reacts to (a committed filter, a submitted query); keep it local while it is *typing*. Where a module genuinely wants to dispatch per keystroke — a live search that must round-trip through `update` — the shell's scheduling means it pays one drain and one paint per keystroke, which is the floor, and the cost that remains is the module's own `update` and `view`.

## Return the same state when nothing changed

**The rule.** When `update` handles a message that leaves the module's state as it was, return the
state it was handed — the same object — not a copy of it:

```fsharp
open Fuaran.MVU

type Model = { Selected: string option }

type Msg =
    | Select of string
    | Refresh

let update (msg: Msg) (model: Model) : Model * Step<Msg, RemoteEffect<Msg>> list =
    match msg with
    | Select id when model.Selected = Some id -> model, [] // unchanged: the SAME model
    | Select id -> { model with Selected = Some id }, [] // changed: a new one
    | Refresh -> model, [] // an effect would go here; the state did not change
```

Most modules already do this by construction — `model, []` and `model, someSteps` return
the input — and the ones that do not usually rebuild a record with `{ model with X = model.X }` or
re-map a list that did not change. The rule costs nothing to follow and it is what the next
paragraph relies on.

**What it buys (since Phase 852).** `Client.run` mounts the shell on a model store
(a `Fuaran.MVU.React.ModelStore` the mount publishes to): the shell's chrome and the active module are two separate React
boundaries, and each re-renders only when the slice it reads changes **by reference**. The active
module's boundary reads your module's slot from `Model.Children`; the runtime stores exactly what your
`update` returned there (`Map.add` leaves every other module's slot the same object). So:

- a message that changes your state re-renders **your module and nothing else** — the sidebar,
  header, overlays and providers are not rebuilt;
- a message that changes only the shell (the command palette, a sidebar toggle, a team switch that
  does not reset you) re-renders **the chrome and not your module**;
- a message your `update` answers with the same state object re-renders **nothing below the store's
  root** (the root re-reads the store and stops at both boundaries). One that
  answers with an equal *copy* re-renders your whole view for no visible change — correct, but the
  cost the store exists to remove.

The comparison is reference identity, never structural equality: it is one pointer compare per
publish however large your state is, and it cannot be fooled by a field that compares equal but
changed identity (a callback, a mutable array a child component holds).

**The shell renders behind three boundaries (since Phase 883).** Each re-renders only when what it
reads changes, so a message costs the part of the screen it moved:

1. **The chrome** — header, overlays, providers — reads every shell field except the module states,
   compared field by field by reference. A module message does not render it.
2. **The sidebar** — the navigation rail inside the chrome — reads its sections, the active entry
   and its six callbacks (`Layout.SidebarProps`), compared **by value**: the rail is re-derived on
   every chrome render and redrawn only when something on it differs. A chrome message that leaves
   the rail alone (a toast, a theme flip, a header badge, the command palette) does not render it;
   a navigation, a pin, a hide or a collapse does. The rail is still derived from each module's own
   declarations — group, placement, navigation role, visibility — exactly as before; the boundary
   decides only whether the derived rail changed.
3. **The active module** — your view — reads your module's host by reference, as above.

The sidebar boundary is part of the shell view itself, so unlike the other two it holds on **every**
render path, including the whole-tree composers below. What keeps it holding is that its inputs
are stable: the shell builds the sidebar's callbacks once per mount, and a row's icon is the
element your module declared — so declare icons once (`Icon = myIcon`, a value), not with a
function that builds a fresh element per call. A fresh element is never wrong, only a rail redrawn
on every chrome render. A custom shell composed over `Layout.AppShell` gets the same boundary if it
passes the same callback functions from render to render.

**Your view must read only its arguments.** Under the store, a module's view runs when its own state
changes — not whenever the shell happens to re-render. A view that reads anything else — a
module-level mutable, a value some callback writes outside `update` — used to be refreshed by the
next unrelated message and now is not. Put that value in your model (or read it through a React
context or hook, which re-render their readers on their own). The shell's own shared data already
arrives that way: `ProcessedData.forType`, feature flags, branding and the message catalog are React
contexts, and a change to any of them re-renders the components that read it, boundary or not.

**Module-level state is policed by the architecture-fitness suite.** Every module-level `let mutable`
or global mutable collection in client-tier SDK code must be justified in the house form (what it
holds, who writes it, and why it is per-tab rather than per-model) and listed in
`ArchitectureFitness.clientMutableAllowList` (`src/ToolUp.Platform.Tests/Contracts/ArchitectureFitness.fs`),
enforced by `ArchitectureFitnessTests.fs`. Server-tier module-level `let mutable` bindings are
enforced in the same suite against the `(a)` / `(b)` contract in
[`testing-conventions.md`](testing-conventions.md). Adding an unlisted client global or an
unclassified server mutable fails the fitness check.

**Which entry points render this way (since Phase 910).** Every SDK entry point that mounts the
shell mounts it on a store: `Client.run`, `Bootstrap.Hydration.run` (its prerendered branch hydrates
the server's tree from the store's first model, then re-renders by slice) and
`AIClientConfig.run` (the AI assistant's composer publishes its own model to a store and the shell
reads its slices of `OuterModel.Shell` from it). The composer's side panel is part of the chrome: a
side-panel message re-renders the chrome and not your module. Every mount carries a hot-reload key
(the container's id), so a store-bound app keeps hot reload: the reloaded build resumes from the
model it left and re-renders by slice.

The *program builders* still render the whole tree per message, because they hand you a program to
mount where you choose: `Client.program`, `AIClientConfig.program` / `withSidePanel`, and a custom
composition root over `Client.view` / `Client.viewWithSignIn` (GP 11) — apart from the sidebar
boundary above, which holds there too. A custom composer that wraps the shell in a model of its own
opts in the way the AI composer does: create a `Fuaran.MVU.React.ModelStore` per run, build
`Client.shellStore store _.Shell`, render the shell with `Client.viewSlicedOver shell config modules
chrome model.Shell shellDispatchers`, list the shell's resources as its own, read from its model
(apply `Client.resources config queryBus modules` once, outside the per-model function, as `let shell
= Client.resources config queryBus modules`, then list `fun outer -> shell outer.Shell`, each lifted
with `Subscription.map` under a prefix of yours; it lists the live module's subscriptions as well as the
shell's, and applied inside the per-model function it builds the shell's own map again on every
message), and mount with `Client.mountAt
"elmish-app" Fresh store`. Pass a `chrome` record and a `Client.Dispatchers` set that keep their
identity from render to render: build the program with `Client.programOver`, whose `build` makes the
set once per mount — `Client.dispatchers (ShellMsg >> dispatch)` there, never inline in the view —
and rebuild the chrome only when what it shows changed. A fresh one per render is correct output, but it re-renders the
chrome, and a fresh set defeats the module's and the sidebar's boundaries as well.

**Shared context values keep their identity.** The shell's React contexts — feature flags,
branding, administration tiles, the message catalog — hand every reader the same value object while
the value's inputs are unchanged (a chrome render rebuilds none of them). A reader re-renders when
its context's value actually changed, through any boundary, and not merely because the chrome did.

Components you write yourself can use the same mechanism under any store-bound program:
`ModelStore.useSelector store selector ModelStore.refEquals` reads a slice and re-renders only when
it changes. Migration notes and the measurement:
[`docs/migrations/852-sliced-model-store.md`](../migrations/852-sliced-model-store.md).

## Delivery-completed hooks

A module that runs work after data arrives (a briefing, a change narrative, a notification) registers it on the
**delivery-completed hook** instead of observing its own ingestion routes:

```fsharp skip=fragment
ServerModule.create "Trading"
|> ServerModule.withDeliveryCompleted ("briefing", fun services delivery -> async {
    if DeliveryCompleted.Delivery.isComplete delivery then
        let scheduler = services.GetRequiredService<IJobScheduler>()
        do! enqueueBriefing scheduler delivery.Scope })
```

A **delivery** is the ingestion one unit of work performs: every `IDataIngestor.RunIngestion` call one request
makes (an upload, a derivation), or every call one ingestion job attempt makes (a declared scheduled pull, a
watched location's poll, a refresh queued through `IDataIngestionApi.TriggerRefresh`). The hook is called **once**
per delivery that recorded at least one run:

- **when** the unit completes: after the request's response is written, or after the job attempt returns. Every
  table of the delivery has settled by then.
- **with** the delivery's runs (`Delivery.Runs`, in settling order), one per table: its data source, table, run id,
  where its payload landed, and its outcome, `Committed` or `Failed` with the reason. A table that failed is
  reported, so the hook decides whether a partial delivery is worth acting on (`Delivery.committed`,
  `Delivery.failed`, `Delivery.isComplete`).
- **under** the scope the platform resolved for the delivery (`Delivery.Scope`): the request's resolved scope, or
  the scope the job carried. The hook never mints one. A delivery that resolved no scope (an anonymous request, a
  job scheduled through the string `Schedule` overload) calls no hook, and the log says so. A run recorded for a
  scope other than the delivery's is not reported to it.

A hook that throws, synchronously or asynchronously, is caught. The failure is logged at `Warn` and audited as a
`DeliveryCallbackFailed` event under the `_platform.delivery` source in the delivery's scope. It never reaches the
response, the job's result or the other hooks, which still run. A composition root registers a hook with
`ServerApp.withDeliveryCompleted (name, callback)`; a module's hooks are registered when the module is added.
Registering none decorates nothing and mounts nothing.

The hook sees the runs the platform's ingestor records. Rows a module writes some other way within the same
request (a fact-table run, say) have committed by the time the hook runs, but they are not listed among
`Delivery.Runs`.

## Module independence

Modules:
- **Have no compile-time dependencies on each other.** Shared domain types live in a separate "shared types" project consumed by every module that needs them.
- **Communicate via persisted data, events, or AI tools.** Never via imports.
- **Don't reach into SDK internals.** Use the public `register()` surface only.
- **Don't `open` another module's namespace** in production code.

If two modules need to coordinate, the right shape is one emits events / publishes processed data; the other subscribes / consumes. Direct cross-module imports are a red flag for the design.

## Cross-module queries — declare a contract

When one module needs to *ask* another something (rather than react to what it published), the
channel is `IModuleQueryBus`. The bus routes on `(TargetModule, QueryKey)` and carries a JSON
`Payload` string, so a hand-written call site makes the caller and the handler agree on three
things by hand — the module name, the key, and the payload's shape. None of the three is checked
until the request runs; a typo is a `NoHandler` and a shape drift is a deserialisation failure,
both at request time and both on whichever deployment happens to exercise that path.

**A `ModuleQueryContract<'Req,'Resp>` is one value that carries all three.** Declare it once in
the *providing* module's shared tier — the file both the server and the Fable client compile —
and reference that value from both ends:

```fsharp skip=fragment
// Reports/SharedTypes.fs — the providing module's shared tier
module Reports.SharedTypes

open ToolUp.Platform

type LatestReq = { DatasetId: string; Top: int }
type LatestResp = { Label: string; Score: decimal }

let latest = ModuleQueryBus.contract<LatestReq, LatestResp> "Reports" "latest"
```

```fsharp
// Reports/Server.fs — the provider answers it
let serverModule =
    ServerModule.create "Reports"
    |> ServerModule.withQueryContract Reports.SharedTypes.latest (fun _ req -> async {
        return { Label = req.DatasetId; Score = 1.5m }
    })
```

```fsharp
// any other module — the caller asks it
let latestForDataset (bus: IModuleQueryBus) (access: AccessContext) (datasetId: string) = async {
    let! result =
        ModuleQueryBus.askContract bus access Reports.SharedTypes.latest { DatasetId = datasetId; Top = 5 }
    // result : Result<LatestResp, ModuleQueryError> option
    return result
}
```

The caller never spells the key, and `handle`'s parameter and return types come from the contract
— so a renamed key, a reordered field, or a changed response record breaks the **build** at
whichever end stopped matching, which is the whole point.

The client tier mirrors it exactly: `ModuleQueryClient.contract` declares one against
`Fable.SimpleJson`, `ClientModule.withQueryContract` registers a client-side handler, and
`ModuleQueryClient.askContract` asks. The two tiers differ only in which serialiser is baked into
the contract's codecs; the wire shape they produce is the same, which is why a client-declared
contract and a server-declared one on the same key interoperate.

**Nothing changes underneath.** `withQueryContract` lowers the contract onto the ordinary
`QueryHandlers` / `ClientQueryHandlers` list, and `askContract` builds the ordinary
`ModuleQueryRequest`. The registry, the RBAC check, the compose-time duplicate-key rejection, the
`ModuleSurface` label and the tracing spans all see exactly what the stringly path produces, and
the bytes on the wire are unchanged (GP 11). Registering a contract on a module whose `Name` is
not the contract's `TargetModule` is the one *new* rejection — the bus routes on the registering
module's name, so a mismatch would answer under a key no caller of that contract ever asks for.
That fails at compose time, naming both.

**The stringly path stays — as the interop fallback.** `ModuleQueryHandler.typed` /
`ModuleQueryBus.ask` (and their client twins) are unchanged and still correct. Reach for them
when the other end cannot reference the contract value: a caller in another deployment, a script
or admin tool poking the bus by name, a non-F# peer. Both registration styles coexist on one
module, and a contract-registered handler answers a stringly ask (and vice versa) as long as the
payload shape matches — which is exactly the drift the contract removes between two F# call sites
and cannot remove from a hand-written one.

When a payload does not decode — either direction — the failure comes back as
`Error (HandlerFailed …)` whose message names the contract (`"Reports.latest"`) and which side
failed, rather than as an opaque exception message. No new error case: the typed error channel is
the `ModuleQueryError` the bus already returns.

## When to split a module into pages, vs new modules

A page is part of one MVU; a new module is its own MVU. Use pages when:
- The pages share state (selected SKU is visible on both the "Dataset" and "Analyse" pages).
- The pages share data flow (loading the dataset on page A makes it available on page B).
- The pages are different presentation modes of the same underlying domain operation.

Use a new module when:
- The state is unrelated.
- The MVU lifecycle is independent.
- The data contracts differ enough that sharing a `Model` would be a Frankenstein.

When unsure, start with pages; split into a separate module if the `Model` / `Msg` start sprouting cases that only one page cares about.

## The module's label — `ModuleSurface`

Every module registration already says what the module contributes; `ModuleSurface.describe`
gathers that into one read-only descriptor — **the module's label.** It is what a composition
(an admin dashboard, a scaffolding tool, a conformance check, a composition-time graph rule)
can rely on without reading the module's source.

```fsharp
open ToolUp.Platform

let surface = ModuleSurface.describe MyModule.Server.serverModule

// or, with the client registration too — pages, flag keys and event
// topics only exist on the client side:
let full =
    ModuleSurface.describeWith (MyModule.Server.serverModule, Some (box (MyModule.ClientView.register ())))
```

`Provides` is what the module offers a composition: its registered data types (each keyed by
the wire `TypeName` its `Process` stamps onto the emitted `ProcessedData`), the query-bus keys
it answers, the AI tools it exposes, the route prefixes and exact-match routes it owns with the
`SurfaceRequirement` guarding each, the background jobs it schedules, the observability signals
and grounding metrics / subject hierarchies it declares, the config fields it publishes, and
its pages. `Needs` is what it requires back: the substrate interfaces its own registrations
imply, plus the feature-flag keys and cross-module event topics it reads. Every entry carries
the registration field it came from, and — where the kind has one — its Phase 279 `ComponentId`,
so a surface joins directly against the composition manifest and the platform-level
`ComposableSurface` descriptor (what forge *can* compose — this is the same idea one level
down, for one module).

**Derived, never hand-listed.** Every value comes out of the module's own `ServerModule` /
`ErasedModule`; every registration-field name comes out of `nameof`, so a rename breaks the
build. The descriptor also reports its own coverage — `Coverage` names every registration field
it classifies, `Unclassified` names every field the live record carries that it does not, and
`Stale` the reverse. Both lists are empty on a healthy build, and a drift-guard test asserts
that: **add a field to a registration record without teaching the descriptor and the test
fails**, rather than the label silently going short.

**Honest about what a registration cannot expose.** Some fields carry a *function*, so there
are no keys to enumerate, and those are reported in `Opaque` — named, counted, with the reason
— instead of being guessed at or quietly dropped:

| Field | Why it is opaque |
|---|---|
| `ServerModule.Handlers` | a Giraffe `HttpHandler` is a closure; its routes are unreachable. The declared route surface is `RoutePrefixes` / `RouteSurfaceRequirements` — a module that wants its routes on its label declares them. |
| `ErasedModule.NeedsData` | a predicate `(DataTypeId -> bool) -> bool`, not a declared key set — the ids it accepts are not enumerable. Declare the ids beside it with `withNeedsDataKeys` / `withRequiredDataTypes` (below). |
| `ErasedModule.ActionDecoder` | a `(actionKey, payloadJson) -> Msg option` function — the action keys it accepts are not enumerable. Declare them beside it with `withActionKeys` (below). |
| outbound queries | no `ServerModule` field declares the `(TargetModule, QueryKey)` pairs a server-side module *asks* for; those are ordinary `IModuleQueryBus.Ask` calls. The client registration can declare its own with `withQueryTargets` (below). |

### Declaring the enumerable half

A registration may declare, **beside** each of those functions, the key set it works over. The
function stays authoritative — the shell's activation gate still reads `NeedsData`, the action
router still calls `ActionDecoder`, and nothing gates an `Ask` — so declaring changes no runtime
behaviour at all. What it changes is what a composition can *read*.

| Builder | Declares | Reported as |
|---|---|---|
| `ClientModule.withNeedsDataKeys [ "SalesData" ]` | `NeedsDataKeys` — the ids the gate needs | a `datatype-need` **need**, keyed against the same `ComponentId` slot space as the `datatype` provide that satisfies it |
| `ClientModule.withRequiredDataTypes [ "SalesData" ]` | both halves from one list: the `NeedsData` conjunction *and* `NeedsDataKeys` | as above — and the two cannot drift, which is why this is the preferred form when the gate is "every one of these" |
| `ClientModule.withActionKeys [ "apply-budget" ]` | `ActionKeys` — the keys the decoder handles | an `action-key` **provide** (the module offers to *receive* those actions) |
| `ClientModule.withQueryTargets [ ModuleQueryTarget.ofContract myContract ]` | `QueryTargets` — the outbound queries the module asks for | a `query-target` **need**, keyed `<TargetModule>.<QueryKey>` |

Three properties are load-bearing, and reading the fields any other way will mislead you:

- **Absent means unchanged.** All three default to `None`, and a module that declares nothing
  produces byte-for-byte the descriptor it produced before these fields existed (GP 11) — no
  entries, and the `Opaque` note without so much as a "declares nothing" clause.
- **`Some []` is a claim, not an absence.** It says *this set is empty*, and reads differently
  from having made no declaration. Do not collapse the two with `Option.defaultValue []`.
- **A declaration is "at least these", never a closed set.** The predicate may accept an id the
  list omits and the decoder a key it omits, so the `Opaque` note **survives** the declaration —
  it says how many keys were declared beside the function rather than disappearing and implying
  the surface is now fully enumerated. `QueryTargets` is the same for a sharper reason: nothing
  observes an `Ask`. No compose-time pass can enumerate a module's call sites, and
  `IModuleQueryBus.Ask` carries no caller identity to attribute one to, so an undeclared ask is
  neither rejected nor reportable — which is precisely why the field must not be read as
  exhaustive. Same posture as `ActionDeclaration` on the emitting side: an inspection surface,
  not an enforcement contract. The direction that *is* provable — a declared target or data type
  no composed module answers or registers — is the one worth checking.

`ModuleSurface.toJson` (and the `describeJson` shorthand) projects the descriptor through the
SDK's canonical JSON converter set, deterministically — the same registration always yields
byte-identical output — so an external tool can snapshot a module's label without linking the
server assembly.

Nothing is built until a caller asks (GP 13), and the SDK names no module anywhere in the
derivation (GP 9) — the shape carries only `ComponentId`s, companion-interface names, and
strings drawn from the module's own registrations.

## Authoring against a deployment — `HostEnvelope`

`ModuleSurface` answers *what does my module offer*. Writing a module **into an application that
already exists** raises the mirror question first: *what can my module rely on here?* Which
substrate is actually composed, which data-type wire names and query keys are already taken,
which route prefixes are occupied, which config knobs this deployment resolved to what.

`HostEnvelope.describe` is that answer — one read-only descriptor of a specific composition's
**offer surface**. It is the type of the module-shaped hole.

```fsharp
open ToolUp.Platform

let modules = [ Orders.Server.serverModule; Inventory.Server.serverModule ]
let app = ServerApp.empty |> ServerApp.addModules modules |> ServerApp.withAuditSink mySink

let envelope = HostEnvelope.describe (app, modules)
```

The modules are passed alongside the app because `addModule` *fans* a `ServerModule` into the
app's accumulators and keeps no registration record — the same reason the other derived lenses
take a `ServerModule list`. Everything else comes from the app. Pass each module's erased client
registration too (`HostEnvelope.describeWith (app, [ m, Some (box (MyModule.ClientView.register ())) ])`)
when the pages / feature-flag / event-topic side of each module surface matters.

| Field | What it answers |
|---|---|
| `EnvelopeCapabilities` | how much of each kind this deployment composed — modules, companions, data types, tools, grounding metrics, subject hierarchies — with their `ComponentId`s. A kind with nothing composed still appears, count `0`. |
| `EnvelopeSlots` | every companion slot forge can compose, each marked `FilledSlot` (with the impl sub-ids for a multi-impl slot) or `OpenSlot`. **The open slots are the load-bearing half** — they are exactly what a module may *not* rely on here. |
| `EnvelopeModules` | each composed module's `ModuleSurface`, unchanged. The data-type ids (each *is* the wire `TypeName`), query-bus keys already answered, tool names already taken, and the substrate each module implies. |
| `EnvelopeKnobs` | each composition-shaping `ServerConfig` knob with both its admissible value set *and* the value this deployment resolved. |
| `EnvelopeRoutes` | the occupied route prefixes and exact routes, attributed to their declaring module, with the admit set guarding each — the prefix space a new module must not collide with. |
| `EnvelopePlatform` | the platform assembly + version the envelope was derived under. |

**Derived, never hand-listed.** Every axis is a projection of a derivation that already exists:
the layers group the composition manifest and are *seeded* from the `ComponentKind` union; the
slot universe is `ComposableSurface.slots ()` reflected off the `ServerApp` record, joined
against the manifest's composed slots; the knob schemas are reflected off `ServerConfig`'s
enum-like fields with the value read off the live config; the routes are *filtered from the
module surfaces*, not re-derived. A drift-guard test re-derives each axis independently and
asserts set-equality — **a composition that gains a companion slot, a config knob, a component
kind, a module or a route, and an envelope that misses it, fails that test.**

### Regenerating and diffing envelopes

`HostEnvelope.toJson` (and the `describeJson` shorthand) projects the whole envelope to canonical
JSON, so an external authoring tool consumes it as a pinned snapshot **without linking the server
assembly**. Every list is emitted in a stable sort order and record fields serialise in
declaration order, so the same composition always yields byte-identical output.

```fsharp
// In the deployment (an admin endpoint, a CLI target, a test):
System.IO.File.WriteAllText("envelope.staging.json", HostEnvelope.describeJson (app, modules))
```

Pin the stamp beside whatever you generated from it:

```fsharp
let stamp = HostEnvelope.stampOf envelope
// { StampSchemaVersion = 1; StampPlatformVersion = "0.9.4.0"; StampContentHash = "8f3c…" }
```

Later, against a live app, ask whether the snapshot is still true:

```fsharp
match HostEnvelope.staleness pinnedStamp (HostEnvelope.describe (app, modules)) with
| [] -> () // still exactly true of this deployment
| reasons -> printfn "envelope stale: %s" (String.concat ", " reasons)
```

The reasons are stable codes, one per axis that moved, so a consumer can tell the two cases
apart: `HostEnvelope.ContentChangedReason` means *regenerate — the deployment changed*;
`HostEnvelope.SchemaVersionMovedReason` means *the envelope shape itself changed, upgrade the
tool*; `HostEnvelope.PlatformVersionMovedReason` means the forge build moved underneath.
`HostEnvelope.isCurrent` is the boolean shorthand.

Diffing two deployments is the same operation across environments rather than across time: derive
an envelope per environment, write both JSON files, and diff them. Because the projection is
canonical, the diff is the *composition* difference and nothing else — a slot that is filled in
production and open in staging shows up as exactly that line.

Nothing is built until a caller asks (GP 13), and the SDK names no module or vendor anywhere in
the derivation (GP 9) — the shape carries only `ComponentId`s, companion-interface names, and
strings drawn from the deployment's own registrations.

## The module's conformance pack — `ModuleContract`

A module is registered **twice** — once server-side as a `ServerModule`, once client-side as an
`ErasedModule` — through two composition roots that never see each other. Nothing in the SDK checks
that the two halves agree. `ModuleContract` is that check: a reusable law set, parameterised over a
witness, that a module binds in **one test file**.

```fsharp
open ToolUp.Platform.Tests.Contracts

let myModuleWitness =
    ModuleContract.witness (
        MyModule.Server.serverModule,       // the ServerModule registration
        MyModule.ClientView.register (),    // the ErasedModule registration
        "Contoso.Orders"                    // the declared top-level namespace root
    )
    |> ModuleContract.withExportedTypes (
        ModuleContract.exportedTypesOf typeof<MyModule.SharedTypes.Order>.Assembly)

let tests = ModuleContract.laws "Contoso.Orders module" myModuleWitness
```

The five laws:

| Law | What it asserts | Why it matters |
|---|---|---|
| **Server/client id parity** | `ServerModule.Name` and `ClientModule.Definition.Id` resolve to the same `ComponentId` (Phase 580's `ModuleIdentity.componentIdOf`) | `Name` is an **id token**, not a display name: it is the RBAC permission key, the `ServerConfig.ModuleNames` entry, and the client's `Model.Children` slot key. An id left unset on the client is derived from the display `Name` with spaces stripped — so a server module called `"Hello World"` and a client module called `"Hello World"` do **not** match. |
| **Wire-`TypeName` uniqueness** | no two of the module's `DataType` / `DataTypeDisplay` registrations share an id | `DataType.Id` *is* the wire `TypeName` its `Process` stamps onto the emitted `ProcessedData`; a repeat collides silently. |
| **NeedsData satisfiability** | the module's `NeedsData` gate is satisfied by the data types the composition advertises | a gate no composition can satisfy renders the module's empty state forever. |
| **Action emitter↔decoder coverage** | every `EmitsActions` declaration targeting this module is decoded by this module's `ActionDecoder` | `ActionDeclaration` is an inspection surface, not an enforcement contract — an undeclared decoder drops the action silently. |
| **Top-level-namespace convention** | every type the module package exports sits under one declared root | two packages each exporting a bare `DatasetView` cannot compose into one deployment. |

**Where the laws read from.** The first two read the module's [`ModuleSurface`](#the-modules-label--modulesurface)
descriptor, not ad-hoc reflection. The last three cannot fully: as the `Opaque` table above records,
`NeedsData` is a predicate and `ActionDecoder` is a function, so neither has an enumerable key set.
Those laws therefore **probe** what is observable — the predicate is *evaluated* against the
advertised ids, and the decoder is *called* with each declared action key. That is an honest
approximation rather than the full law, and the limits are explicit: behaviour outside the probed
inputs is not covered, and the reverse direction (a decoder key no tool emits) was not observable at
all until a module could declare `ActionKeys` — the laws still probe, but a module that declares its
key set now puts that direction within reach of a future law.

Three chainers widen the witness where a module legitimately needs it — each one a visible
declaration, not a silent loosening:

- `withExportedTypes` — **required.** The namespace law *fails* a witness that declares no exported
  types rather than passing vacuously. Use `exportedTypesOf myAssembly`, or an explicit `typeof<…>`
  list when the client tier is source-injected via `.Client.props` and has no assembly of its own.
- `withAvailableDataTypes` — when the module consumes a data type another module registers.
- `withActionProbePayload` — when the decoder validates payload shape and the default `"{}"` probe
  would misreport.

**Adoption.** The pack lives at `src/ToolUp.Platform.Tests/Contracts/ModuleContract.fs` beside the
other contract packs. That project is `IsPackable=false`, so — as with every existing contract pack —
an out-of-tree module repo copies the file into its own test project; it depends only on Expecto plus
the `ToolUp.Platform.*` packages the module already references, and the SDK names no module anywhere
in it (GP 9). The in-repo reference binding is `samples/HelloWorld`, and the pack's own self-test
binds deliberately non-conforming modules to prove each law fails. Full detail:
[`docs/migrations/582-module-contract-pack.md`](../migrations/582-module-contract-pack.md).

## Packaging a module for Fable consumers — the layout contract, checked

The 4-file pattern above assumes the module lives *inside* the deployment: the consumer's client
project imports `MyModule.Client.props` off disk, so the client compile list is a build-graph
detail nobody ships. A module distributed as a **NuGet package** cannot do that. Its client tier
has to travel *as source* — Fable compiles F#, not IL — so the `.fs` files and the project file
that orders them are packed into the nupkg under `fable/`, and the consumer's Fable package
loader extracts and compiles them alongside its own client code. That is the same
source-in-nupkg convention every client-tier SDK package uses:

```xml
<Content Include="**\*.fsproj;**\*.fs;**\*.svg"
         Exclude="**\*.fs.js;**\bin\**;**\obj\**"
         PackagePath="fable\" />
```

The project file packed under `fable/` is the module's **shadow project** — the compile list the
consumer's Fable build actually reads. For a single-project packaged module it is literally the
module's own `.fsproj`, packed by the glob above; for a module that keeps the 4-file split (server
files `<Compile>`d, client files `<None>`d) it is a second project file carrying just the client
compile list. Either shape works. What neither shape has, on its own, is a guard.

**Four ways the layout drifts, all silent, all discovered by the consumer:**

| Drift | What the consumer sees |
|---|---|
| A client file the shadow project doesn't list | Fable fails on an unresolved module — in *their* build, naming *your* namespace |
| A server-only file inside the Fable-compiled set | Fable chokes on a server-only API (`System.Data`, Giraffe, an `IBlobStorage` call) |
| Compile-order drift between the two projects | F# compile order is semantic; a swap is a hard compile error downstream |
| An asset (or the shadow project itself) with no `PackagePath` entry | A missing icon at runtime, or Fable never finding the source at all |

None of these fail the module's own build, its own tests, or `dotnet pack`. The module ships,
and the first person to find out is someone else.

### The check

`ToolUp.Platform.Build` states the contract as four **laws** and checks them over two parsed
project files plus a pack manifest. It is a pure comparison — no MSBuild evaluation, no Fable
invocation, no consumer app — so it runs in milliseconds, **before** `Pack`, in the module's own
pipeline:

| Law | Id in the failure message | What it requires |
|---|---|---|
| `ShadowSubsetLaw` | `shadow-subset` | The shadow's `Compile` set corresponds to the main project's declared client files — nothing extra, nothing missing |
| `ShadowExclusionLaw` | `server-exclusion` | No file the module declares server-only is Fable-compiled *or* packed under `fable/` |
| `ShadowCompileOrderLaw` | `compile-order` | Files common to both projects appear in the same relative order |
| `ShadowAssetPathLaw` | `asset-path` | The shadow project file, every file it compiles, and every declared asset are present in the packed layout |

Every failure renders as `[law-id] subject — explanation`, so a failed build says which law broke
over which file, not just that something is wrong.

**What the module declares** is a `PackagedModuleContract`: which files are server-only (by name or
by directory prefix), which assets must ship, where the Fable root is (`fable` by convention), and
what the shadow project file is called. Nothing is inferred — the laws check the projects and the
pack against what the author declared, which is what keeps the check from being tautological.

### Wiring it

In the packaged module repo's own `Build.fs`, before `Pack`:

```fsharp
open ToolUp.Platform
open ToolUp.Platform.Build

let layout =
    { PackagedModuleCheckOptions.forProject "src/My.Module/My.Module.fsproj" with
        ShadowProject = "src/My.Module/My.Module.Fable.fsproj"   // omit for the single-project shape
        Contract =
            { PackagedModuleContract.create "My.Module" "My.Module.Fable.fsproj" with
                ServerOnlyFiles = [ "Server.fs" ]
                ServerOnlyDirectories = [ "Server/" ]
                RequiredAssets = [ "icons/chart.svg" ] } }

init args
registerTargets config
PackagedModuleConformance.registerTarget layout
execute args
```

`dotnet run -- VerifyPackagedModule` then fails on any of the four laws.

**Where the pack manifest comes from** is the `ManifestSource`, and the default is the interesting
one:

- `FromPackDeclarations` (the default) derives the manifest from the main project's own
  `PackagePath`-bearing items, expanded against the project directory — *what the project says it
  will pack*. Nothing has been packed yet, which is exactly why this is the pre-`Pack` gate.
- `FromNupkg path` reads a produced `.nupkg`'s entry list — the post-`Pack` confirmation that what
  shipped matches what was declared.
- `FromStagedDirectory dir` reads a staged folder mirroring the package root.

### Binding it as a test instead

The same check binds in the module's own test project. `assertConformant` raises with the full
report on any violation and is silent when conformant, so it needs no test-framework dependency
(the Build package carries none):

```fsharp
test "the packaged layout is conformant" {
    PackagedModuleConformance.assertConformant layout
}
```

`verify layout` returns the `ShadowLayoutViolation list` when a test wants to assert on a specific
law rather than on the whole report.

### Wildcards

Includes are expanded against the project directory, so the `**\*.fs` pack glob every client-tier
package uses resolves to concrete files and the laws are decided on real paths. When a source list
is built from XML *without* a root directory (`Load.sourceListFromXml label None xml`), wildcard
includes stay unexpanded and the subset law reports each one as **undecidable** rather than
passing on an empty comparison — a check that cannot see the files says so.

### Starting from a scaffold instead of by hand

Everything above — the shadow project, the pack declarations, the layout contract, the two
conformance layers and the target chain that puts them ahead of `Pack` — is what
`dotnet new platformsdk-module-packaged` produces:

```powershell
dotnet new platformsdk-module-packaged -n Contoso.Orders --datatype OrderExport
cd Contoso.Orders
pwsh ./run.ps1
```

The generated repository is a working packaged module: a packable project and its `fable/` shadow,
a `Pack` target writing to a configurable folder feed, `run.ps1`, central package management, a
tool manifest, a package README and a licence placeholder. `--namespace-root` feeds the
namespace-root law, `--datatype` names the registered `DataTypeId`, and `--feed` is the only
machine-shaped path in the output.

Two things are worth knowing about the scaffold, because both are choices the generated comments
explain and a hand-rolled module will hit too:

- **The module id and the data-type id are `[<Literal>]`s in `SharedTypes.fs`**, referenced by both
  registrations. The id-parity and `TypeName`-uniqueness laws are then satisfied by construction
  rather than by vigilance — which is the right shape for a law whose failure mode is two
  composition roots quietly disagreeing.
- **The client registration is split into `registerWith icon` and `register ()`.** The module's own
  test binds the real chain on .NET, and `importDefault` is Fable-only, so the icon is the one
  value that cannot be built in a test process. None of the five laws reads it. The same reasoning
  puts the remoting proxy behind a `lazy` and the icon behind a function: anything Fable-only in a
  file that is *also* compiled into the .NET assembly must not run at module initialisation.

The conformance pack ships vendored in the scaffold's test project, for the packaging reason given
above — the SDK's test project is not packable. The template's own gate
(`dotnet run --project Build.fsproj -- VerifyPackagedModuleTemplate`, in the forge repo) checks
that copy against this repo's source, so a scaffold is never generated against a stale law set.
