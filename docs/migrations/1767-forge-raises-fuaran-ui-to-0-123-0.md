# Migration — Phase 1767: forge raises `Fuaran.UI` to 0.123.0, the compute core to 0.54.0 and `Fuaran.DB` to 0.10.1

> **Valid as of the release after SDK 0.54.0.** This page records the release it ships in; it is not rewritten as
> the API moves.

**Status:** breaking for a consumer, through the dependency floors. No `ToolUp.*` public surface moves (the API
baselines are unchanged), but forge's packages now floor `Fuaran.UI` and the compute core at a new `0.x` minor.

## Why

`Fuaran.UI` 0.123.0 adds two fields to `ChartSpec` (`Orientation`, `FacetField`), so its record constructor
changed. A consumer that composed forge (built on 0.120.0) beside `Fuaran.UI` 0.123.0 resolved the newer UI and
every chart forge draws (the fact presentation builders and the fit-diagnostic charts) threw
`MissingMethodException` on that constructor. Forge's source compiles unchanged: it builds every chart as
`Defaults.chart with …`, and the defaults reproduce today's output, which the chart-tree tests now hold byte for byte.

## The pins

| Property in `Directory.Packages.props` | Packages | From | To |
|---|---|---|---|
| `FuaranUIVersion` | `Fuaran.UI`, `Fuaran.UI.Charts` and the rest of that release | 0.120.0 | 0.123.0 |
| `FuaranCoreComputeVersion` (was `FuaranComputeVersion`) | the compute core: `Fuaran.Compute.DataFrame` and its repository's packages | 0.53.0 | 0.54.0 |
| `FuaranDbVersion` | `Fuaran.DB` | 0.10.0 | 0.10.1 |

`FuaranCoreVersion` stays at 0.48.0. `Fuaran.DB` 0.10.1 has 0.10.0's public surface, built on the compute core
0.54.0; 0.10.0 held `Fuaran.Compute.PipelineQuery` at 0.53.0 beside the rest of the compute core. The compute
mathematics (`Fuaran.Compute.Distributions`, `.Elementary`, `.LinearAlgebra`, `.Regression`, `.Solvers`) now ships
from its own repository on its own line and arrives at 0.55.0 through `Fuaran.UI` and the compute core; forge
references none of it directly, so it takes no pin.

## The one-version rule now counts a family as its producing repository

`VerifyFuaranOneVersionPerFamily` keyed a family on an id's first two dotted segments, so `Fuaran.Compute` was one
family and every graph holding the compute core at 0.54.0 beside the mathematics at 0.55.0 was refused. A family is
now the repository that produces the package, read from explicit data in `FuaranOneVersionPerFamily.fs`
(`Producers`), each entry from the package's nuspec repository url. Two repositories under one prefix may stand at
different versions; two versions inside one repository are still refused; and a `Fuaran.*` package the data does not
place is refused by name, never assigned to a family by its prefix. See
[open-core-boundary](../platform/open-core-boundary.md#resolving-beside-the-published-fuaran-ui-tier).

## What a consumer does

1. **Raise `Fuaran.UI` to 0.123.0, the compute core to 0.54.0 and `Fuaran.DB` to 0.10.1 with forge.** Pinned
   lower, NuGet lifts them to forge's floors anyway; a consumer left on `Fuaran.DB` 0.10.0 holds
   `Fuaran.Compute.PipelineQuery` 0.53.0 beside the rest of the compute core at 0.54.0.
2. **A match over `ChartRefusal` gains `TooManyFacets`** (0.123.0).

Behaviour that changes with no compile error (the producer's `STABILITY.md` has the full list): from 0.121.0 a
style is painted once and a section inside a wrapper with an appearance draws no automatic box, and below 768px a
screen keeps the layout the author declared; from 0.122.0 neutral inks in a solid section take the on-solid ink,
the light subdued ink is `#636b79`, code blocks use `--fuaran-font-mono`, and the four `.fuaran-card` emphasis
selectors are gone; from 0.123.0 a chart's read set includes its facet column. Each reaches a forge page drawn with
the reference stylesheets as appearance only; none changes a tree forge builds.

## Verification

- `dotnet run --project Build.fsproj -- VerifyFuaranOneVersionPerFamily` reads every floor aligned with the
  published `Fuaran.UI` 0.123.0 (`fuaran-ui-floors.json`).
- The consumer's restore graph holds each producing repository's packages at one version.
