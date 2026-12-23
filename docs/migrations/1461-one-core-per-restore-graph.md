# Migration — Phase 1461: one Fuaran.Core version in every restore graph

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for a consumer, through the dependency floors and one removed union case. Forge's own public
surface does not move. Its packages now floor `Fuaran.DB`, `Fuaran.Facts` and `Fuaran.MVU` at releases built on
`Fuaran.Core` 0.46.0, so every forge restore graph holds each `Fuaran.Core` package, and each `Fuaran.Compute`
package, at one version.

## The pins

| Property in `Directory.Packages.props` | Packages | From | To |
|---|---|---|---|
| `FuaranDbVersion` | `Fuaran.DB` | 0.5.0 | 0.6.0 |
| `FuaranFactsVersion` | `Fuaran.Facts` | 0.2.2 | 0.3.0 |
| `FuaranMvuVersion` | `Fuaran.MVU`, `Fuaran.MVU.React` (and `Fuaran.MVU.Kernel` through them) | 0.1.1 | 0.2.0 |

Core (0.46.0), Compute (0.50.1) and UI (0.112.0) stay. Each new release floors every `Fuaran.Core` package it
depends on at 0.46.0 (and `Fuaran.DB` its `Fuaran.Compute.DataFrame` at 0.50.1), where 0.5.0, 0.2.2 and 0.1.1 floored
`Fuaran.Core` 0.45.0, 0.40.3 and 0.44.1.

## What a consumer does

1. **Raise its own `Fuaran.DB`, `Fuaran.Facts` and `Fuaran.MVU` pins to the same set.** A consumer pinning one
   lower resolves to forge's floors anyway. A consumer pinning them higher, or adding a Fuaran package of its own,
   keeps its graph on one Core version only if each package it adds is built on the Core it resolves.
2. **A match over `Fuaran.DB.PipelineRefusal` loses `StepNotAdmitted`** (DB 0.6.0), and
   `Fuaran.DB.PipelineCheck.notAdmitted` is gone. The pipeline check no longer refuses a `kmeans` or `bootstrap`
   step by name: the model's own rules decide it (`Fuaran.DB.Policy`). Delete the arm.
3. **Forge's behaviour does not change.** Forge still offers neither step. A view declared over a dataset model
   that carries one is refused at registration as `ViewRefusal.ModelCheck` with the code `StepNotAdmitted`, now
   decided by forge (`PipelineProfile.notOffered`) rather than by `Fuaran.DB`, and `evaluate_pipeline` refuses one
   as `PipelineRefusal.OutsideProfile`, as before.

`Fuaran.Facts` 0.3.0 and `Fuaran.MVU` 0.2.0 raise their floors only: their public surface and their `fable/`
sources are those of 0.2.2 and 0.1.1.

## Verification

- `dotnet build` of the consumer's solution shows no match naming `StepNotAdmitted`.
- The consumer's `obj/project.assets.json` lists every `Fuaran.Core.*` package at one version, and every
  `Fuaran.Compute.*` package at one version. In this repository `dotnet run --project Build.fsproj --
  VerifyFuaranOneVersionPerFamily` refuses a graph that does not, naming the project, the package and both versions.

## Rollback

Pin the previous ToolUp release, and with it the previous set (DB 0.5.0, Facts 0.2.2, MVU 0.1.1). Raising these
pins alone while staying on a ToolUp release built on the older set is not supported.
