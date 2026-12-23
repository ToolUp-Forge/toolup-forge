# Migration — Phase 1459: the Fuaran pins move to UI 0.112.0, Core 0.46.0 and Compute 0.50.1

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for a consumer, through the dependency floors. Forge's own public surface does not move: no
`ToolUp.*` signature changes, and none names the renderer's element type. Its packages now floor three Fuaran families
at a new `0.x` minor, and those minors break.

## The pins

| Property in `Directory.Packages.props` | Packages | From | To |
|---|---|---|---|
| `FuaranUIVersion` | `Fuaran.UI`, `Fuaran.UI.Charts`, `Fuaran.UI.Renderer` and the rest of that release | 0.107.0 | 0.112.0 |
| `FuaranCoreVersion` | `Fuaran.Core.*` | 0.45.0 | 0.46.0 |
| `FuaranComputeVersion` | `Fuaran.Compute.*` | 0.47.0 | 0.50.1 |

`Fuaran.DB` 0.5.0, `Fuaran.Facts` 0.2.2 and `Fuaran.MVU` 0.1.1 stay. Each is built on an older Core (0.45.0, 0.40.3
and 0.44.1) and every reference each makes binds beside Core 0.46.0 (`VerifyFuaranReferences`). The `Fuaran.Core`
packages only they depend on, which forge pins none of, resolve at their floors until each releases on 0.46.0.

`ToolUp.Platform.Client` and `ToolUp.AI.Client` gain a dependency on `Fuaran.UI.Renderer.Feliz` at the UI pin.

## What a consumer does

1. **Raise its own Fuaran pins to the same set.** A consumer that pins any of these families lower resolves to
   forge's floors anyway, and a package built on the older line can fail at run time.
2. **Convert the renderer's element where it calls the renderer itself.** Since `Fuaran.UI` 0.110.0 every public
   renderer entry point (`Render.render`, `Render.renderWithSources`, `Render.themeStyleElement`, …) returns
   `RenderedElement`, not a Feliz `ReactElement`. Reference `Fuaran.UI.Renderer.Feliz`, open it, and pipe the
   result through `Rendered.toReact` where it becomes a Feliz child. A Custom renderer written in Feliz is handed
   to the renderer through `Rendered.ofReact`, or registered with `RegisterReact`. Both are identity at run time.
   A consumer that draws trees only through forge's lowering (`TreeLowering`, the toolkit, a block part) changes
   nothing: forge converts at that boundary.
3. **A match over `ColExpr` gains `InterpolateParam` and `InterpolateBound`** (Compute). An exhaustive match adds
   the arms; both read one operand, as `Interpolate` does.
4. **A match over `FormFieldKind` gains `Curve`** (UI 0.111.0), and `Render.gridCellCommit` takes source-indexed
   rows. A full record literal of `RenderPolicy` gains fields (UI 0.108.0); start from `RenderPolicy.defaults`
   and change fields with `with`.
5. **Behaviour.** A lowered chart's HTML now carries its data table (`RenderPolicy.ChartTable` is `Offer` by
   default; set it `Off` for the previous output). A fragment reference's slot arguments are validated in the
   document's one id space (UI 0.111.0), so a tree that reused an id across a fragment boundary is refused before
   emit. A `Custom` node's refusal names its reason (UI 0.112.0).

Read the producers' `STABILITY.md` entries for the full list: UI 0.108.0 to 0.112.0, Core 0.46.0, Compute 0.48.0 to
0.50.1.

## Verification

- `dotnet build` of the consumer's solution shows no incomplete match and no `RenderedElement` / `ReactElement`
  mismatch.
- `dotnet run --project Build.fsproj -- VerifyFuaranOneVersionPerFamily` reads both families aligned with the published
  `Fuaran.UI` 0.112.0 (`fuaran-ui-floors.json`), with no lead.

## Rollback

Pin the previous ToolUp release, and with it the previous Fuaran set (UI 0.107.0, Core 0.45.0, Compute 0.47.0).
Raising the Fuaran pins alone while staying on a ToolUp release built on the older set is not supported.
