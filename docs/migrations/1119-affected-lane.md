# The `affected` lane reads a coverage map, and says what it skipped

> **Valid as of SDK 0.46.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** the repository's own build and test tooling (`Build.fsproj`, `ToolUp.Platform.Tests.Support`,
`ToolUp.Platform.Build.Tests`, the `checks` workflow). No package changes and no consumer action.

**Affected:** contributors and automated workers who run the `affected` lane before the full gate. The default lane
(`TOOLUP_TEST_LANE` unset, which is `full`) is unchanged byte for byte. It is still the only lane a ship or a release
may cite.

## What changed

- `dotnet run --project Build.fsproj -- Coverage` records `test-coverage-map.json`: for every registered list of every
  Platform-family pack, the sources its run executed, the commit it was recorded over, and a digest of its content.
- `Select` reads the map by default and adds a fourth source, **derived**: every family list whose recorded run executed
  a changed source. A change to a source a pack's start-up executed keeps that pack whole.
- Three forcing rules cover what the map cannot see: `stale-map`, `unmapped-path` and `inline-definition`. A shared test
  helper the map saw is derived instead of forced by `unpinned-test-source`.
- The manifest and every family pack's print name the map: its path, digest, recorded commit and age against its bound.
- The weekly `checks` run on `main` re-records the map, and the `coverage-map` job commits it when it moved.

How to run it, the rules and what the map cannot see: [`docs/platform/testing-conventions.md`](../platform/testing-conventions.md),
"The coverage map: the derived source".

## The measurements

**These are not quiet-machine numbers,** except the first. The machine was shared with other workers' gates throughout
(CPU 62% to 100%, 16 to 31 `dotnet` processes, sampled before each run).

| Figure | Tree | Full lane | Platform family |
|---|---|---|---|
| Quiet machine, 2026-10-25 ([`1121-affected-lane-v0.md`](1121-affected-lane-v0.md)) | `6b0d7280` | 25m46s | 9m15s, the Platform pack before its partition |
| Phase 762's measurement, 2026-09-12 | | 967 s, as that phase recorded it | |
| CI `verify-all`, 2026-12-04 | `582e67c1` | 56m04s: build 12m55s, `VerifyAll` 42m42s | about 10m (residue 8m33s, Remoting 48s, the other five 41s) |
| CI `verify-all`, 2026-10-25 | `6b0d7280` | 33 min | |
| Busy machine, `gate-timings.json`, 14 runs to 2026-12-03 | | median 69m51s, p90 2h0m | residue 23m10s median |
| Busy machine, one run, 2026-12-04 01:08 | | 59m46s | 12m52s (residue 10m43s) |

The CI job grew from 33 to 56 minutes in six weeks. Today the family is about a fifth of it; most of the job is the
build (12m55s) and the legs outside the family (Samples, Fable, FuaranCoBuild). The selection
this phase adds can save at most the family's share: about 10 of CI's 56 minutes, and about 13 of a busy local run's
60. A quiet-machine re-run of the full lane on today's tree was not possible on this machine and is not here.

**What the map costs to record.** 1h02m on the busy machine, four lists at a time: 1,048 lists in eight packs, each in
its own process (about ten seconds of start-up apiece), plus the packs' builds. The lists' own run time, summed, was
1,821 s. The map is 500 KB and names 2,267 sources. The weekly CI recording runs two at a time.

**What the lane costs, by example.** One KnowledgeBase server file (`Server/Api/Documents.fs`) selects 17 of the
residue's 679 lists. The residue ran them, 265 cases, in 17 s, against 10m43s for the whole residue in the busy run
above.

## The replay: the last twenty phases

`Select --paths` over each phase's own commits (the union of their changed paths), with the map recorded over this
phase's tree, so every phase is read by the same map. The last twenty phases on `main` that cite a phase number in a
commit subject, newest first. *Lists* counts the family lists the lane keeps (of 1,048), and *share* their recorded run
time against all 1,821 s.

| Phase | Paths | Lane | Forcing rules fired | Lists | Share |
|---|---|---|---|---|---|
| 1383 | 4 | full | `build-script` | 1048 | 100% |
| 1262 | 9 | affected | — | 14 | 6% |
| 1465 | 12 | affected | — | 821 | 93% |
| 1466 | 5 | affected | — | 4 | 1% |
| 1467 | 3 | affected | — | 2 | 1% |
| 1263 | 14 | affected | — | 892 | 95% |
| 1261 | 14 | affected | — | 813 | 92% |
| 1265 | 8 | affected | — | 923 | 97% |
| 1267 | 16 | full | `composition-root`, `test-project`, `unmapped-path` | 1048 | 100% |
| 1264 | 3 | affected | — | 22 | 2% |
| 1464 | 7 | affected | — | 5 | 1% |
| 1249 | 45 | full | `module-registry`, `test-project`, `unmapped-path` | 1048 | 100% |
| 1463 | 34 | full | `test-project`, `test-support` | 1048 | 100% |
| 1247 | 53 | affected | — | 857 | 94% |
| 1266 | 7 | affected | — | 680 | 84% |
| 1462 | 16 | full | `msbuild-import`, `unmapped-path` | 1048 | 100% |
| 1228 | 16 | full | `test-project`, `unmapped-path` | 1048 | 100% |
| 1373 | 5 | affected | — | 1 | 1% |
| 1371 | 20 | full | `unmapped-path` | 1048 | 100% |
| 1170 | 16 | affected | — | 813 | 92% |

Over the twenty, the lane would have run **68% of the family's list time**: seven phases forced the full lane, seven
kept the residue whole because they changed an SDK source the residue's start-up executes, and six ran under 10%.
Every full lane but one fired a rule the lane already had (`build-script`, `msbuild-import`, `composition-root`,
`module-registry`, `test-project`, `test-support`). `unmapped-path` fired on five: on project files, on a source that
declares only types (no method of it is ever compiled), and on a text file the Build project holds, which alone forced
1371's full lane.

**No failing list was skipped.** The runs on record that went red on a Platform-family list during a phase's work, and
what the phase's diff selects:

| Phase or fix | The list that failed | Selected |
|---|---|---|
| 1228 | `Model line monitoring` (residue) | full lane (`test-project`, `unmapped-path`) |
| 1411 (outside the twenty) | `Pipeline profile` (residue) | full lane (`msbuild-import`, `unmapped-path`) |
| 1463 | `Method registry` (residue) | full lane (`test-project`, `test-support`) |
| the DSR erasure confirm fix | `DSR erasure preview and confirm through the mounted route` | full lane (`composition-root`), and its four lists diffed |
| the host API baselines fix | `Phase 175 — Public-API approval baseline` | always on |

That is thin evidence. The gate's run journal records a pack's verdict but not its tree or its failing lists, so the
reds above are the ones a worker's log kept. The replay does not test the lane's soundness on the phases it narrowed.

**The start-up set is the limit.** An F# executable initialises every file's top-level values before `main`, so a
pack's start-up runs every test file's module-level code, and the module-level fixtures in those files call into the
SDK. The residue's start-up is 926 files, 375 of them SDK sources, and a change to any of them keeps the residue whole.
The first replay, before a changed test source was exempted from that, kept the residue whole for 14 of the twenty.

## What it does not protect against

The lane is unsound by construction, as it was without a map. The map sees what each list's run compiled, so it is
blind to a source whose code runs without being compiled there: an F# `inline` body and a `[<Literal>]` are copied into
their callers, a document or fixture is read rather than executed, and a child process is not recorded. The rules cover
the first (`inline-definition`) and a file the map has never seen (`unmapped-path`). A changed literal in a file the map
has seen is not covered: the lists that use it may be skipped. A runtime-read file is the declared source's job. The full
lane is still the gate.
