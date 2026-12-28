# The open-core boundary — what a shipped file may name

<!-- OSS-BOUNDARY-EXEMPT-FILE: this note documents the guard; it names no private vocabulary, but the marker keeps future examples safe. -->

This repository is Apache-2.0 and public. Everything in it is searchable, indexable and
quotable — including the parts nobody reads on purpose: a doc comment, a sample, a
`README.md` packed into a nupkg. So the rule is narrow and absolute:

> **A publicly-shipped artefact must not name a private project, product, repository or
> internal planning command.**

It is not a secrecy rule so much as a positioning one. A cross-reference from here to a
commercial layer tells a reader what sits on top of this substrate — which is a thing to
state deliberately, not to have inferred from a stray comment.

## What the guard checks

`ToolUp.Platform.Tests` carries two neutrality packs, both reading one token source:

| Pack | Scans |
|---|---|
| `SecondBindingNeutrality` (Phase 202) | the `samples/ToyTreeBinding/` reference binding |
| `OpenCoreVocabularyNeutrality` (Phase 477) | the whole publishable surface |

The publishable surface is **derived, never listed**, from the metadata the pack and
publish paths already use — `Directory.Build.props` conditions every packed item on
`IsPackable != false`, and the publish workflow packs every such project without naming
one. Concretely:

- every `.fs` whose nearest enclosing `src/**/*.fsproj` does not set
  `<IsPackable>false</IsPackable>` (server-compiled and Fable-delivered alike);
- each such project's own `README.md`, which is packed into its nupkg;
- `docs/**/*.md`;
- `README.md`, `CONTRIBUTING.md` and `SECURITY.md` at the repo root;
- `samples/**`, both `.fs` and `.md`.

Add a packable project and it is covered by the commit that adds it. Nothing here needs
editing.

## The vocabulary is not in this repository

A public repository that lists its own banned words publishes exactly what the guard
exists to keep out of it. The list is therefore loaded at run time from a source outside
the repository — a gitignored `neutrality-tokens.local.txt` at the repo root, or the
`TOOLUP_NEUTRALITY_TOKENS` environment variable. When neither exists the guard enforces a
single hardcoded, public-safe canary token and then **skips loudly**: reported as ignored
with a message, never as a silent pass. The scanning mechanism stays provable in public
CI; the policy stays private.

## Where the list is looked for, and when its absence is red (Phase 1232)

The list lives in ONE untracked file, `neutrality-tokens.local.txt`, at the root of the
primary checkout of a clone. A linked worktree (`git worktree add`) has no copy of an
untracked file, so the guard looks in three places, in order, and takes the first that
supplies a token:

1. `neutrality-tokens.local.txt` at the root of the checkout running the tests;
2. the same file at the primary checkout's root, the parent of
   `git rev-parse --git-common-dir`, which every worktree of the clone shares;
3. the `TOOLUP_NEUTRALITY_TOKENS` environment variable, semicolon-separated.

So one file at the primary checkout serves every worktree, and there is nothing to copy.
When none of the three supplies a token, the message names all three places it looked.

What an absent list does depends on `TOOLUP_NEUTRALITY_REQUIRED`. Unset, the guard skips
loudly, as above. Set to `1` (or `true`), the same case **fails** with the same message.
The local gate (`VerifyAll` under `verify.ps1`) sets it for the packs it runs, so a landing
cannot pass a guard it did not run. It leaves an existing value alone, and it does not set
the flag on a CI runner (`CI` set), which holds no private list by construction and keeps
the canary-only skip. A developer's own run of a single pack keeps the skip. The
migration note: [`1232-neutrality-guard-under-the-gate.md`](../migrations/1232-neutrality-guard-under-the-gate.md).

## How a token is matched

Matching is case-insensitive. Beyond that:

- A token whose first (or last) character is alphanumeric must sit on a **word boundary**
  at that end. `Concord` does not fire inside `concordance`; a token still fires inside
  `vendor.token.model-spec`, because `.` and `-` are not word characters. This is what
  keeps ordinary English out of the report — a gate that cries wolf is a gate people
  learn to step over.
- Internal whitespace in a **multi-word** token matches any run of whitespace, so a phrase
  wrapped across two comment lines is still caught. Prefer the multi-word phrase form
  whenever the bare verb is also ordinary English.
- A token beginning `re:` is a raw .NET regex — the escape hatch for a boundary the
  default rule gets wrong.

## When a citation is legitimate

Two cases are sanctioned, and both are declared **in the tree** by a marker comment rather
than by a path list that the next rename silently breaks:

```text
OSS-BOUNDARY-EXEMPT: <reason>        this block only
OSS-BOUNDARY-EXEMPT-FILE: <reason>   the whole file
```

A **block** is a run of consecutive non-blank lines — a doc comment and the declaration under
it, a markdown paragraph, the rows of a table. The marker may sit anywhere in the block, so
it can go on a line that will hold a comment even when the offending line will not (a table
row is the case this exists for). A blank line ends the block, so the scope stays visible and
a block marker can never quietly cover a file.

1. **The guard's own data.** The token module and the neutrality packs hold the vocabulary
   as assertion data.
2. **A citation of a public, Apache-licensed specification** this repository conforms to,
   by name and URL — including where that specification's repository slug happens to share
   a name with a private layer. The token ban protects a private ecosystem, not conformance
   to a public contract.

Always give a reason. An exemption without one is indistinguishable from a leak somebody
silenced.

## Fixing a failure

The failure names the file, the 1-based line and the token that fired. Three remedies, in
order of preference:

1. **Neutralise the wording.** Most hits are a comment that names something by its
   internal name when a generic one would read better anyway — "a downstream consumer",
   "the commercial composition root".
2. **Move the citation.** Planning context belongs in a private-side planning document;
   refer to it by number from here, if at all.
3. **Mark it exempt, with a reason** — only for the two sanctioned cases above.

## The published Fuaran libraries (Phase 1127)

**Ruling (2026-10-27).** This repository may depend on, and name in any shipped file, the
published Apache-2.0 Fuaran libraries — the `Fuaran.Core.*`, `Fuaran.Compute.*` and
`Fuaran.UI.*` packages (and, from 2026-11-11, the `Fuaran.DB.*` packages, and the
published `Fuaran.MVU.*` packages), their public
repositories and their public specifications. The bare
`Fuaran` token is therefore not a banned word here. The first adopter is the fact browse's
view slice, which carries a `Fuaran.Core.Column` table and refines it with
`Fuaran.Compute.DataFrame` (see [Facts](facts.md)).

**The licence line.** The permission reaches exactly as far as a reader can follow it: a
library that is BOTH Apache-2.0 AND published on nuget.org with a public repository. A
Fuaran repository that is private — even one destined to be public — is still not cited,
because a public file pointing at it names something a reader cannot open. Nothing else in
the rule above changes: commercial layers and private repositories stay out of every
shipped file.

**Why the direction is allowed.** The dependency runs one way, from this SDK to a public
library, the way it runs to FSharp.Core or Feliz. Those libraries take no dependency on this
repository and know nothing of it, so no reader learns from the reference what sits above
this substrate. Three mechanics keep it that way:

- **nuget.org only.** Each pin names a version nuget.org serves, so a released ToolUp
  package restores anonymously with its Fuaran dependencies. A version built on one machine
  is never pinned.
- **One version property per producing repository** in `Directory.Packages.props`
  (`FuaranCoreVersion`, `FuaranCoreComputeVersion`), because the core and compute-core
  repositories release independently. One property spanning both could never be right for
  long. An id prefix is not a repository: `Fuaran.Compute.*` ships from three (the compute
  core, the compute mathematics and the geometric algebra), each on its own version line,
  and a pin is added only for a repository a project here references.
- **Through the package graph, never by source.** No project here references Fuaran
  sources, so the published contract is the only thing consumed.

### The second instance: the fact presentation builders (Phase 1129)

`ToolUp.Facts.Presentation` draws a fact series as a Fuaran-UI node, so it depends on
`Fuaran.UI` (the node vocabulary and its pre-emit validator) and `Fuaran.UI.Charts` (the
chart lowering a built chart is checked against). It is the ruling's second adopter, under
the same licence line: both packages are Apache-2.0, published on nuget.org, with a public
repository, and a released ToolUp package that carries them restores anonymously.

- **One pin for the producing repository.** `Fuaran.UI` and `Fuaran.UI.Charts` release
  together from the Fuaran-UI repository, so both ride one property, `FuaranUIVersion`,
  beside the Core and Compute pins. A later Fuaran-UI package joins that property, never a
  new one.
- **The pin agrees with the Core pin.** The Fuaran-UI release depends on Fuaran.Core and
  Fuaran.Compute packages; the pinned release is one built against the Fuaran.Core version
  pinned above, so the graph resolves to one Core version and nothing runs against a
  Core release it was not compiled against.
- **Fable-clean.** Both packages ship their sources under `fable/`, so the builders compile
  in a browser as well as on a server.

**A second consumer of the pin: InterPlatform's fit-diagnostic charts (Phase 1385).**
`ToolUp.InterPlatform` draws a released fit diagnostic as a Fuaran-UI `Chart` node on the
modeller's side (`FitDiagnosticCharts.toChart`), so it references `Fuaran.UI`,
`Fuaran.UI.Charts` and `Fuaran.Core.Column` at the same `FuaranUIVersion` and
`FuaranCoreVersion` pins. No new pin and no new producing repository: `Fuaran.UI` and
`Fuaran.Core.Column` already reached InterPlatform through `ToolUp.Platform.Server`'s
`Fuaran.UI.Ops*` references, and the chart lowering adds `Fuaran.UI.Charts`,
`Fuaran.UI.Renderer.Core` and `Fuaran.UI.Operability` from the same release. The drawing reads only the released answer,
so the disclosure control stays on the clean-room gate's release, never on the chart.

### The third instance: the dataset model (Phase 1348)

`ToolUp.Facts.Server` checks a module's dataset model and its views with `Fuaran.DB`, the
dataset model of the Fuaran-DB repository (`Fuaran-Data/fuaran-db`): tables, typed columns,
declared relations and measures, the check of a `Fuaran.Compute` pipeline against a model,
`ModelProjection` and its AI-tools surface. It is the ruling's third adopter (extended
2026-11-11 to `Fuaran.DB.*`), under the same licence line: Apache-2.0, published on nuget.org
from a public repository, so a released ToolUp package that carries it restores anonymously.

- **The core package only.** `Fuaran.DB` holds the model, its rules and the pipeline check.
  Its provider, session record and SQL dialects are not referenced: nothing here lowers a
  pipeline to a statement or opens a connection.
- **One pin for the producing repository**, `FuaranDbVersion`, beside the Core, Compute and
  UI pins. The pinned release (`Fuaran.DB` 0.7.0) is built on the pins above: every
  `Fuaran.Core` package it depends on floors at 0.46.0, including those no pin here names
  (`AiSurface`, `Conformance`, `Idl`, `Observer`, `OpStream.Dag`, `Projection`, `Query`), and
  `Fuaran.Compute.DataFrame` at 0.50.1, so its graph holds one Core and one Compute version.
- **The policy is the library's; forge does not run it.** From 0.7.0 `Policy.admit` refuses a
  derivation that branches on an aggregate-only or key-only column; forge registers models,
  checks views and projects under row-level grants, and calls neither the policy nor the
  provider. See [the migration](../migrations/1626-fuaran-db-0-7-0-and-fuaran-facts-0-4-1.md).
- **A verb forge does not yet offer is refused by forge.** From 0.6.0 the pipeline check no
  longer refuses a `kmeans` or `bootstrap` step by name; the model's own rules decide it. forge
  still offers neither, so a view carrying one is refused at registration by its wire spelling
  (code `StepNotAdmitted`), exactly as `evaluate_pipeline` refuses one.
- **The fact gate stays the disclosure authority.** A dataset model decides the shape and
  cost of a read: which tables and columns exist, which joins are declared, how many rows,
  joins and grouping keys a pipeline may use. It never decides disclosure. A module's model
  declares no column grant, row policy or group floor; every cell a view or a pipeline reads
  is judged by the fact gate exactly as any other read, and withholding propagates through
  lineage. A pipeline must pass both the model check and the gate, and neither admits what
  the other refuses. See [Fact tables](fact-tables.md#a-dataset-model-over-the-tables).

### The fourth instance: the model-update-view runtime

`ToolUp.Platform.Client` references `Fuaran.MVU`, the published Apache-2.0 model-update-view
runtime whose effects are values. A client module names its remote calls as effect values in
the runtime's step list (`Step`), and the shell, mounted on the runtime through its React adapter
`Fuaran.MVU.React`, performs them (`Client/RemoteEffect.fs`). The package is published on
nuget.org with its sources under `fable/`, as is its kernel, `Fuaran.MVU.Kernel`, so a released
ToolUp client restores anonymously and compiles in a browser.

- **One pin for the producing repository**, `FuaranMvuVersion`, beside the Core, Compute, UI
  and DB pins.
- **The pin agrees with the Core pin.** `Fuaran.MVU` 0.2.0 floors `Fuaran.Core.Function` and
  `Fuaran.Core.AiSurface` at 0.46.0, the Core pin, and `FSharp.Core` at 10.1.300, so taking it
  moved no other pin and every graph it is in holds one Core version.

### The fifth instance: the method card

`ToolUp.Facts.Core` references `Fuaran.MethodCards`, the .NET reference implementation of the
method card specification (`Fuaran-Data/fuaran-method-cards`): the card's eight parts
(`Card`), its codec (`CardCodec`), its rules (`Rules.check`) and its content hash
(`CardHash`). The method registry reads every card as the package's type, so a card a
deployment registers is a card any other implementation of the specification reads the same
way, and the hash a generated tool definition cites is the specification's. It is published
on nuget.org under Apache-2.0 from a public repository, so a released ToolUp package that
carries it restores anonymously.

- **One pin for the producing repository**, `FuaranMethodCardsVersion`, beside the Core,
  Compute, UI, DB, Facts and MVU pins.
- **The pin agrees with the Core and Facts pins.** `Fuaran.MethodCards` 0.1.0 floors
  `Fuaran.Core.Wire` and `Fuaran.Core.ContentAddress` at 0.46.0, the Core pin, `Fuaran.Facts`
  at 0.3.0, which the Facts pin (0.4.1) satisfies, and `FSharp.Core` at 10.1.300, so taking it moved no other pin and
  every graph it is in holds one Core version.
- **The specification decides a card's validity; forge decides what it serves.** Registration
  runs the package's rules and refuses a card they refuse, by the path of each rule it breaks.
  The refusals that remain forge's are about the tool list it composes: a repeated tool name,
  a parameter named like a slice argument, a definition hash the binding does not implement,
  and a condition the fact door already refuses with.

## Resolving beside the published Fuaran-UI tier

**The hazard.** A consumer composing the ToolUp packages with Fuaran-UI pages resolves ONE
version of each Fuaran substrate package for its whole graph: the highest floor any package
declares. When a floor here (`FuaranCoreVersion`, `FuaranCoreComputeVersion`) is ahead of the floor
the newest published Fuaran.UI release was built against, NuGet lifts every such consumer onto a
substrate its UI tier was not compiled for. Below 1.0 a substrate minor may remove what the UI
tier calls, and the consumer fails to build or run: FS0193 or a `TypeLoadException` on .NET, and
the UI tier's own sources failing in its Fable client. This repository's own build cannot see it,
because it compiles its Fuaran consumption only against itself.

**The rule** (`FuaranOneVersionPerFamily.fs`) is run by one body from two entry points: the
`FuaranOneVersionPerFamily` row of the gate, a `VerifyAll` leg in the fast, affected, full,
preflight and prose lanes (`dotnet run --project Build.fsproj -- Gate --run FuaranOneVersionPerFamily`
on its own), and the `dotnet run --project Build.fsproj -- VerifyFuaranOneVersionPerFamily` target.
Both run the two halves below, the floors and every restore graph, and both refuse what either
half refuses. Fuaran repositories release their packages in lockstep, so a family is a PRODUCING REPOSITORY (`fuaran-core`, `fuaran-core-compute`,
`fuaran-compute-math`, …), never an id prefix: `Fuaran.Compute.DataFrame` and
`Fuaran.Compute.Solvers` share a prefix and ship from two repositories on separate version lines.
Each id's repository is explicit data in the rule (`Producers`), read from the package's nuspec
repository url on nuget.org; a prefix stands for a repository only where every published id under
it comes from that one repository, and the rule says which. A `Fuaran.*` id the data does not place
is **refused** by name, as a pin, as a snapshot floor or in a restore graph: add it to `Producers`
from its nuspec. The rule compares, per family, the floor pinned here against the lowest floor any
package of the snapshotted Fuaran.UI release declares in that family.

| Verdict | When | Effect |
|---|---|---|
| aligned | at or behind the UI tier's floor | passes |
| ahead, compatible | ahead within one compatibility range (a patch below 1.0, a minor from 1.0) | warns |
| ahead, breaking | ahead across a minor below 1.0, or a major from 1.0 | **refused**, naming both versions |
| ahead, declared | ahead, breaking, with an open lead below for exactly that family and floor | passes, and prints the lead |
| behind | the UI tier ahead of this repository across a breaking boundary | warns; the co-build probe decides |
| lead not needed | an open lead no comparison used (the UI tier caught up, or the floor moved) | **refused**: record it closed |
| snapshot behind a pin | a `Fuaran.UI*` pin newer than the snapshotted release | **refused**: refresh the snapshot |
| unplaced | a `Fuaran.*` pin or snapshot floor whose producing repository the rule does not record | **refused**, naming the id |

A family the UI tier does not depend on is out of scope.

**One substrate version per restore graph** (the second half of the same body). NuGet resolves
one version per package id, never per family, so one graph can hold `Fuaran.Core.Column` 0.46.0
beside `Fuaran.Core.AiSurface` 0.44.1 when a dependency was built on an older Core: a combination
neither release was tested as. The leg reads the `obj/project.assets.json` of every project in
`ToolUp.Forge.sln` (every lane that runs the leg builds the solution first, so each is the graph
that build restored; a project with no assets file is refused, never skipped) and refuses any
graph, per target framework, holding a package of a substrate repository (the core, the compute
core, the compute mathematics, the geometric algebra) at a second version,
naming the project, the older package and its version, and the version the rest of the family
resolves at. Two substrate repositories may stand at different versions in one graph (the compute
core at 0.54.0 beside the mathematics at 0.55.0 is two families, each at one version). It also
refuses any `Fuaran.*` package in a graph whose producing repository the rule does not record,
naming the project and the id. The remedy for a second version is a release of whatever depends
on the older version built on the pinned substrate, never a direct pin that lifts the older
package by hand and hides which dependency lags. Other Fuaran families are out of the
one-version scope: it holds the substrate every Fuaran release is built on, which is where a
dependency built on an older release lands.

**The snapshot.** `fuaran-ui-floors.json` at the repository root records the newest published
Fuaran.UI release and every `Fuaran.*` floor its tier packages declare (`Fuaran.UI`,
`Fuaran.UI.Charts`, `Fuaran.UI.Renderer`, `Fuaran.UI.Renderer.Server`). The rule above reads it and
never fetches. Its one writer is `dotnet run --project Build.fsproj -- RefreshFuaranUiFloors`
(`--release <v>` for a named release), which reads nuget.org and refuses a version nuget.org does
not serve. Refresh it when a Fuaran.UI release ships, and commit the file.

**The co-build probe** (`dotnet run --project Build.fsproj -- VerifyFuaranPublishedConsumerBuild`, a `VerifyAll`
leg in the full lane). A scratch consumer composes the fact tier and every package that builds a
chart (`ToolUp.Facts.Presentation.Server`, which brings `ToolUp.Facts.Server`,
`ToolUp.InterPlatform`, and `ToolUp.Facts.Client` in the client) beside the snapshotted `Fuaran.UI`
and `Fuaran.UI.Renderer.Server` on the server and `Fuaran.UI.Renderer` in the client. It packs this
tree's closure at a throwaway version, restores into a package folder private to the checkout, and
clears every inherited package source, so it sees this tree's packs and nuget.org and nothing else.
The probe then:

- restores and builds both halves on .NET;
- **runs the packed code**: it renders and encodes a page, and has the packed assemblies build and
  encode a chart of each kind they emit (bar, line, scatter). .NET binds a member at its first call,
  so an assembly built on an older Fuaran.UI compiles here and fails only when it runs. A
  `MissingMethodException` is a refusal that names the type;
- Fable-compiles the client, and checks that every on-demand import it emits names a file;
- holds each half's restore graph to one version per substrate repository, by the rule above;
- binds every type and member reference that every ToolUp and Fuaran assembly of each graph makes
  into a Fuaran assembly, with the scan of the next section, so a call the run does not reach is
  judged too.

A Build test holds the chart kinds the probe runs to the kinds the sources under `src/` name. The
probe runs on every full lane rather than on a release tag, because the hazard is introduced by the
commit that moves a floor. `--ui-version <v>` probes another published Fuaran.UI; `--toolup-version <v>`
restores a published ToolUp release instead of this tree.

**A newer Fuaran.UI refuses a release, never a landing.** The snapshot falls behind when Fuaran.UI
releases, which no commit here causes. So the two questions are asked apart:

| Asked by | Probes beside | A newer published Fuaran.UI | nuget.org did not answer |
|---|---|---|---|
| a landing: the gate's leg, and the target with no option | the snapshot's release | passes, and prints `UNVERIFIED` naming both releases and the remedy | passes, and prints `UNVERIFIED` with the reason |
| a release: `VerifyReleaseChannel`, the publish workflow's first check, and `--ui-version newest` | the snapshot's release, which must be the newest | **refused** within seconds | **refused** |

A landing on a machine with no network still needs every published package in its private folder
already, and is red if the restore cannot find one. The remedy for a refused release is to raise the
Fuaran pins to the newest Fuaran.UI and the substrate it is built on, run `RefreshFuaranUiFloors`,
and commit both; the landing of that commit runs the probe beside the new release. Run
`VerifyReleaseChannel` before the tag is pushed (`TOOLUP_RELEASE_REF` names the tag), since it asks
exactly what the workflow will. A release run that was cut short is finished by running it again on
its tag, whose snapshot cannot be refreshed, so once nuget.org serves any lockstep package at that
version the question is not asked again.

### Declared leads

A lead is a decision to stay ahead of the published UI tier, recorded here, never a silent pass.
Each row names the family, the floor declared ahead, the Fuaran.UI release it was declared
against and that release's floor, its status (`open`, or `closed by Fuaran.UI <version>`), and the
consumer shapes that break until it closes. The rule reads this table: an open row excuses
exactly its family at exactly its floor, a closed row excuses nothing, and an open row no
comparison needs is refused until it is recorded closed. A new floor is a new row, and a new row
names its family by producing repository (`fuaran-core-compute`); the closed rows below predate
that and name the id prefix, which then coincided with one repository. An open lead
reaches the release notes through the migration note of the release that declares it, which the
CHANGELOG generator links (for the first row below,
[1133-fuaran-co-resolution](../migrations/1133-fuaran-co-resolution.md)).

| Family | Floor here | Fuaran.UI release | Its floor | Status | Broken until closed |
|---|---|---|---|---|---|
| `Fuaran.Core` | `0.40.2` | `0.97.0` | `0.38.1` | closed by Fuaran.UI 0.98.1 | Every consumer composing the fact tier beside Fuaran-UI pages on Fuaran.UI 0.97.0 or older: the Core minors after 0.38 removed entities the UI tier calls (`Fuaran.Core.Canon` among them), so the server failed with FS0193 or a `TypeLoadException` for `Fuaran.Core.Canon`, and the Fable client failed compiling the UI tier's own sources. Recorded after the fact: this pin shipped in 0.35.0 before the rule existed. |
| `Fuaran.Compute` | `0.43.0` | `0.99.1` | `0.41.0` | closed by Fuaran.UI 0.102.0 | None observed: the co-build probe passes beside Fuaran.UI 0.99.1. `Fuaran.Compute.DataFrame` 0.43.0 widens the `Transform`, `ColExpr` and `EvalError` unions the UI tier's sources were compiled without, so a UI tier match over them that is not total is the shape to watch. This row supersedes the lead declared at `0.42.0` (the floor moved; no Fuaran.UI release closed it). Closed by Fuaran.UI 0.102.0, the first release built on `Fuaran.Compute.DataFrame` 0.43.0; Phase 1348 raised both floors to the line Fuaran.UI 0.104.0 is built on (Core 0.42.0, Compute 0.44.0), and Phase 1411 to the line Fuaran.UI 0.106.0 is built on (Core 0.45.0, Compute 0.46.0), so no lead is open. |
| `Fuaran.Compute` | `0.47.0` | `0.106.0` | `0.46.0` | closed by Fuaran.UI 0.107.0 | None observed: the co-build probe passes beside Fuaran.UI 0.106.0. Compute 0.47.0 is additive over 0.46.0 and built on the same `Fuaran.Core` 0.45.0: its public surface moves only in `Fuaran.Compute.Elementary`, which gains nine functions (sine, cosine, the two arc tangents and their tables), and in two new geometric-algebra packages the UI tier does not reference; `Fuaran.Compute.DataFrame`'s surface and every wire spelling are unchanged, so no union the UI tier's sources match over is widened. Closed by Fuaran.UI 0.107.0, the first release built on `Fuaran.Compute` 0.47.0, which this repository pins, so no lead is open. |

The first row is the worked example. The 0.35.0 release pinned `Fuaran.Core.Column` 0.40.2 while
every published Fuaran.UI was built on Core 0.38.1, and Fuaran.UI 0.98.1, built on Core 0.40.2,
closed it. Both ends are pinned in `ToolUp.Platform.Build.Tests` (the rule). The run-time hazard has
its own example: the 0.54.0 release was built on Fuaran.UI 0.120.0 while 0.123.0, which added two
fields to `ChartSpec`, was public. Every chart it built threw in a consumer that resolved 0.123.0, and
the probe reproduces it: `--toolup-version 0.54.0 --ui-version 0.123.0` is refused, naming `ChartSpec`.
(A release older than 0.38.0 has no `ToolUp.Facts.Presentation.Server`, so the probe cannot restore it.)

## Running on the Fuaran assemblies the pins resolve

**The hazard.** A Fuaran package forge pins is compiled against the substrate it declared as its
floor, and runs against the substrate the graph resolves, which is the highest floor any package
declares. When a pin moves a substrate past a package's floor across a breaking boundary, the
solution still compiles, because forge's own code never calls what changed, and the package fails
when it runs: a `MissingMethodException`, `MissingFieldException` or `TypeLoadException`, often in
a type initialiser. `Fuaran.DB` 0.2.0, built on `Fuaran.Core` 0.42.0, calls a `RuleFamily`
constructor that `Fuaran.Core` 0.45.0 no longer has. Neither gate above decides it for every pin: the
co-resolution rule compares floors with the UI tier's, and the co-build probe judges only the packages
its consumer's two graphs resolve.

**The rule** (`dotnet run --project Build.fsproj -- VerifyFuaranRuntimeBinding`, a `VerifyAll` leg in
the full lane; `FuaranRuntimeBinding.fs`). A scratch project outside the repository references every Fuaran pin of
`Directory.Packages.props` and restores from nuget.org alone into a package folder private to the
checkout, so NuGet resolves the graph a consumer composing the pins resolves. Every Fuaran package
in that graph, pinned or transitive, is scanned: each type and member reference its assemblies make
into a Fuaran assembly is resolved against the Fuaran assemblies the graph resolved, the way the
runtime binds it. The rule refuses, naming it:

- a member reference no resolved type has with that name and that whole signature (return type,
  static or instance, generic arity, every parameter), after the walk up the type's base types a
  method or field lookup makes (a constructor binds only on the type it names);
- a type reference the named assembly neither defines nor forwards to an assembly that does;
- a type or member that still exists and is no longer accessible to the package (internal without
  `InternalsVisibleTo` naming it, or private);
- a reference to a Fuaran assembly the graph does not resolve at all.

A package built on an older substrate is not refused for that alone: `Fuaran.Facts` 0.2.2, built
on `Fuaran.Core` 0.40.3, bound every reference beside `Fuaran.Core` 0.46.0 before the pin moved to
0.3.0, built on 0.46.0. Every Fuaran package of
the graph is scanned, not only those built on an older minor, because a scan costs milliseconds and
a patch release can break a package as surely as a minor can.

**What it cannot see.** The scan reads metadata and never runs the package, so these are still
found only by running it: changed behaviour behind an unchanged signature; a type named in a string
(reflection, or a `typeof` argument of an attribute, which metadata stores as text); an assembly
version above the one resolved; a member reached only through a base type outside the Fuaran
assemblies that the runtime doing the scan cannot load (reported as `unverified`, never as a
refusal); and a reference made only by a package that is not a Fuaran package.

**Reading a refusal.** Each Fuaran package gets one verdict line, `ok` or `REFUSED`, naming its
version and the substrate floors it was built on. A refused package is followed by one line per
reference that does not bind: the referencing assembly, the member spelt as the runtime's own
exception spells it, why it does not bind, the package and version that lacks it, and the floor the
refused package was built on for that package. The refusal for `Fuaran.DB` 0.2.0 beside
`Fuaran.Core` 0.45.0 reads:

```text
REFUSED Fuaran.DB 0.2.0 (built on Fuaran.Compute 0.44.0, Fuaran.Core 0.42.0): 1 of 382 Fuaran reference(s) do not bind
        Fuaran.DB references `Void Fuaran.Core.RuleFamily`2..ctor(System.String, Microsoft.FSharp.Core.FSharpFunc`2<Fuaran.Core.NodeWitness`2<!0,!1>,Microsoft.FSharp.Core.FSharpFunc`2<!0,Microsoft.FSharp.Collections.FSharpList`1<Fuaran.Core.Defect`1<!1>>>>)`, a member it does not have in Fuaran.Core.Validator 0.45.0; Fuaran.DB 0.2.0 was built on Fuaran.Core.Validator 0.42.0
```

The remedy is the package's, never this repository's: a release of the refused package built on
the substrate the pins resolve, or a pin that waits for one. To try a set of versions without moving
a pin, name them: `dotnet run --project Build.fsproj -- VerifyFuaranRuntimeBinding Fuaran.DB=0.2.0
Fuaran.Core.*=0.45.0` restores `Fuaran.DB` 0.2.0, then re-pins every `Fuaran.Core` package it
resolved at 0.45.0 (`Family.*=<version>` lifts a family), and judges that graph.

