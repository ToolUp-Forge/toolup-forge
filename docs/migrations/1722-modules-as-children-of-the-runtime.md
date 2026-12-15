# The shell holds its modules as children of the runtime's composition

> **Valid as of SDK 0.52.0.** This page records the release it shipped in; it is not rewritten as the API moves.

## What changes

The shell no longer routes a module's messages to its state itself. Each registered module is a child of
the `Fuaran.MVU` runtime's composition, and the shell's model holds the runtime's `ChildrenState`. A module's
own source does not change: `ClientModule.create … |> ClientModule.register` builds the same module, and
`init`, `update` and the view keep their types.

- **A message names the incarnation it is for.** `Client.ModuleMsg` carries the runtime's `ChildValue`
  (`Id`, `Incarnation`, `Value`). A module's view dispatches to the incarnation that rendered it, and an
  answer to an effect the module started comes back to the incarnation that started it. A reset (a team
  switch, a locale switch, the error boundary's Reload) starts a new incarnation, so an answer to the old
  one is dropped. It is not an error and is not reported.
- **A message the module cannot read is refused.** The runtime's erasure tests a message against the
  module's `'Msg`. A message of another type is refused as mis-addressed and reported through
  `Composition.OnElmishError`, where it was cast blindly.
- **Two modules that start the same effect start two effects.** A module's effect travels as the new
  `RemoteEffect.Child` case, which carries the module's id and incarnation, so equal effects from two
  modules no longer compare equal.
- **`ClientModule.register` and `ShellSlots.builtIn` are inline.** The erasure needs the module's concrete
  message type under Fable. A helper of your own that is generic over a module's `'Model` / `'Msg` and
  calls either must be inline as well; otherwise the Fable compile warns "Cannot type test" and every
  message is refused.

## Search and replace

| Was | Now |
|---|---|
| `Model.Hosts` (`Map<string, ModuleHost>`) | `Model.Children` (`Fuaran.MVU.ChildrenState`); read a module's state with `Client.moduleState id model` |
| `ModuleHost`, `{ State = s; Generation = g }` | a slot, `{ Incarnation = n; Status = ChildStatus.Ready s }` |
| `Client.ModuleMsg(id, msg)` | `Client.ModuleMsg(Composition.toIncarnation id incarnation (box msg))`; read the incarnation with `ChildrenState.incarnation id model.Children` |
| `match … with Client.ModuleMsg(id, payload)` | `Client.ModuleMsg { Id = id; Value = payload }` |
| `dispatchers.ForModule id` | `dispatchers.ForModule(id, incarnation)` |
| `ErasedModule.Init` / `Update` / `View` | `ErasedModule.Child`, the runtime's `ChildBody` |
| `ErasedModule.PageViews` | `ErasedModule.PageRoutes` for the routes; the page itself through `(m.Child.View state).Page` |
| `ErasedModule.ProvidesProcessedData`, `ProvidesNarrative`, `InspectState` | `(m.Child.View state).ProcessedData ()`, `.Narrative route`, `.InspectState` (the `ModuleView` record) |
| `ModuleStateObserver.publishState (Some(fun (model: obj) -> report)) id model` | `ModuleStateObserver.publishState (Some(fun () -> report)) id model` |

A `match` over `RemoteEffect` names the new case: `| Child child -> …` (`child.Child` is the
`ChildValue`). An `ErasedModule` record literal (a test double, say) replaces the seven fields with
`Child` and `PageRoutes`.

The module surface descriptor (`ModuleSurface.describeWith`) now classifies the client fields `Child`
(opaque) and `PageRoutes` (the same `page-view` entries `PageViews` gave), and no longer reports opaque
rows for processed data and narrative.
