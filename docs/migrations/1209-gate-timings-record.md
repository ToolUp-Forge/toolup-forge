# The gate's cost is a committed record: `gate-timings.json`

> **Valid as of SDK 0.39.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** the repository's own gate (`VerifyGate.fs`, `GateManifest.fs`, `Build.fs`'s `GateTimings` target and
`GateReconcile` row, the `ToolUp.Platform.Build.Tests` pack). No package surface moves and no consumer action is needed.

**Affected:** contributors and automated workers who run the gate, plan work against its cost, or edit the gate
manifest.

## What changed

`VerifyGate` has appended one admission record per gated run to `<common git dir>/fuaran-gate/verify-runs.jsonl` since
Phase 735, and `dotnet run --project Build.fsproj -- GateTimings` folded those lines into medians. Both lived in a
gitignored journal on one machine. So the gate's cost was a number someone remembered, and each row's `Budget` was
whatever was last typed into `GateManifest.fs`.

Now:

- **`GateTimings --record` writes `gate-timings.json`** at the repository root (kind `gateTimings`): the window
  (`since`, `until`), the number of runs in it, the machines that ran them, per lane `{ median, p90, runs }` and per
  row `{ median, runs }` in seconds, and `foldedAt`, the commit it was folded at. Without `--record` the target prints
  the table as before.
- **A row's `Budget` in `GateManifest.rows` is now its seed.** `GateManifest.withRecordedBudgets` replaces every seed
  the record measures. `GateManifest.budgetSource` says whether a row's budget is `Measured`, a `Seed`, or
  `Unbudgeted`. `VerifyGate`'s stale-holder bound and its set of gated targets read the derived budgets, so the bound
  sums the figures the planning tooling reads.
- **`GateReconcile` and `Gate --check` hold the record against the manifest.** They are red when the record measures a
  row `VerifyAll` does not run in the full lane, or when a row it runs has neither a median in the record nor a seed.
  They warn, without failing, when the record's window ended more than 14 days ago.
- **The record is gate-inert.** It is in `gate-reads.json`'s `notRead`. `GateReconcile` reads it only to hold it
  against the manifest, and `--record` refuses to write a record that check would fail, so committing a fold cannot
  change a verdict. The stale-holder bound decides how long a run waits, never whether it passes.
- **The close-out of every series of landings on this repository runs `GateTimings --record` and commits
  `gate-timings.json` by name.** A commit carrying only the record crosses a held landing without a re-gate.

## The fold's rules

- **The window is the given width ending at the newest recorded run.** Seven days by default, and `--since <days>`
  widens it. It is anchored at the journal's newest run, not at the clock, so the same journal folds to the same record
  whenever it is folded.
- **A run is green when its exit code is 0 and no leg failed.** Lanes fold the green `VerifyAll` runs of each lane.
  Rows fold the passing legs of the green full-lane `VerifyAll` runs, for the rows the manifest runs in the full lane;
  a leg naming a row the manifest no longer has is dropped. A standalone `Verify<Row>` run is counted in `runs` but
  folds into no row, because its wall clock includes a build the leg inside `VerifyAll` does not pay.
- **A re-fold of the same journal is a no-op diff.** `foldedAt` is the commit `HEAD` named when the record was written,
  and it is the one field a re-fold does not compare: a fold that differs only there leaves the file alone. So the
  first record keeps the commit it was folded at, and `GateTimings --record` run again over the same journal prints
  `already holds this fold; not rewritten`.
- **Seconds are written to one decimal, keys in a fixed order, lanes and rows sorted ordinally.**
  `VerifyGateTests` folds a known journal and compares the record byte for byte.
- **A journal with no runs writes nothing and says so.**

## Two defects in the journal, fixed on the way

- **Every record said `exit 0`.** The driver reports a failed target by returning 1, not by throwing, and the gate
  recorded the exit as "did the body throw". Three runs in this machine's journal recorded `exit 0` over a failed leg.
  The gate now records the code the driver returned, and the fold reads a line as green only when no leg failed as
  well, so the older lines are judged correctly.
- **No record named its machine.** The phase was written on the assumption that the journal recorded the machine; it
  did not. Each line now carries `machine`. A line written before this carries none, and the fold reads it as the
  folding machine's, since the journal lives in one clone's git directory.

## Machines are hashed labels

The journal is gitignored and machine-local, and it records the host name. The committed record is published, so it
never carries one: the fold writes each machine as a label, the first eight hex digits of the SHA-256 of the
upper-cased host name (`GateManifest.machineLabel`). A label is stable per machine and says nothing about it. The
fold applies it to every line, so an older line carrying a raw host name folds to the label as well.

## The first record

Folded from one machine's journal: the 18 runs between 2026-11-02 01:36 UTC and 2026-11-03 00:51 UTC, which are the
runs between 1193 and 1205 that this machine gated. The other machines that worked in that window keep their journals
in their own clones and were not reachable from here, so this record covers one machine. Another machine's
`GateTimings --record` now adds its own section beside it (see [One section per machine](#one-section-per-machine)); at
the time, it replaced the record.

| Window | Runs | Machines |
|---|---|---|
| 2026-10-27 00:51 to 2026-11-03 00:51 UTC (the runs fall on 2026-11-02 and 03) | 18 | one, labelled `bc424cbe` |

| Lane | Median | p90 | Green runs |
|---|---|---|---|
| `full` | 1717.0 s (28.6 min) | 2099.2 s (35.0 min) | 7 |
| `fast` | 1093.8 s (18.2 min) | 1249.2 s (20.8 min) | 2 |
| `pure` | 38.5 s | 72.4 s | 3 |

The rows that dominate the full lane:

| Row | Median | Runs |
|---|---|---|
| `Platform` | 599.4 s | 7 |
| `Samples` | 441.2 s | 7 |
| `FuaranCoBuild` | 278.3 s | 7 |
| `Fable` | 157.2 s | 7 |
| `Platform.Remoting` | 70.1 s | 2 |
| `Platform.PublicApi` | 58.6 s | 2 |

The row medians sum to 1866.6 s, so the stale-holder bound (twice the sum) is 62.2 minutes. The seeds gave 62.5.

Two readings of the table:

- **The `Platform` median spans the pack's partition.** Phase 1194 moved most of the residue pack's lists into the
  `Platform.*` packs inside this window. The two runs after the partition recorded 496.8 s and 471.6 s, and the five
  before it 594 s to 650 s. The median is the window's figure; the next weekly fold will be all post-partition runs.
  The `Platform.*` rows have two runs each for the same reason.
- **`FuaranCoBuild` now takes the gate when run on its own.** Its measured median (278.3 s) is over a minute and it
  reads the tree, so `VerifyFuaranCoBuild` joins `VerifyAll`, `VerifyFable` and `VerifySamples` in the gated set. That
  is the derivation working as designed: a row's measured budget is what admits it.

The `fast` lane has two green runs. Three other fast runs in the window had a failed leg and are not green.

## A lane's wall clock beside its body

Until this change a lane's `median` and `p90` were labelled wall clock and were not. They folded `elapsedSeconds`, which
a Stopwatch measures from the moment the gate is acquired to the moment the body returns: the admission wait is not in
it, nor is anything that ran before the `VerifyAll` process. `GateTimings`' printed table called the same figure "median
wall clock".

Now:

- **The journal line gains `startedAt`, `endedAt` (ISO-8601 UTC, to the second) and `wallSeconds` (seconds, one
  decimal)**, the difference between the two instants measured before rounding. `at` is still written, equal to
  `endedAt`, as an alias for one release. `elapsedSeconds` is unchanged. A line written before this carries none of the
  three, and nothing reads a wall clock from it: never zero, never `at` less `at`.
- **What `wallSeconds` covers.** `endedAt` is taken when the record is appended. `startedAt` is the instant a launcher
  stamped in `TOOLUP_VERIFY_STARTED_AT` (ISO-8601) when it set one, no later than the `VerifyAll` process started and
  no more than an hour before; otherwise it is the `VerifyAll` process's own start. From the process's start, the wall
  clock holds the admission wait and every leg, and not the steps `verify.ps1` runs before that process: tool restore,
  the format check, the SPDX headers and the solution build. `verify.ps1` now sets the stamp before its first step, so
  a line it writes reads from the launcher's start; a bare `dotnet run -- VerifyAll` still reads from the process's
  start.
- **Per lane the record carries both figures.** `median` and `p90` are the wall clock, what a landing waits, folded over
  the green runs whose line records one; `body: { median, p90 }` is `elapsedSeconds` over every green run, which is what
  the rows sum to; `runs` counts the green runs. A lane none of whose runs records a wall clock carries no `body`, and
  its `median` and `p90` are the body, as before. (The counts were split since: see
  [One section per machine](#one-section-per-machine).) So a wall figure is never written without `body`, and a reader that
  finds no `body` reads `median` as the body. The record's `_` note says the same. A planner wants the wall clock.
- **`until` is the newest run's `endedAt`.** `since`, `runs`, `machines`, `foldedAt` and `rows` are unchanged.
- **Budgets stay body figures.** A row's budget is its median over the green full-lane runs, as before, and the
  stale-holder bound sums those. No lane figure reaches a row budget, and `VerifyGateTests` holds that.
- **`GateTimings --record` compares the text it would write, not the parsed figures**, so a change to how the record is
  written (its note, a member) rewrites a record whose figures did not move. A second `--record` over the same journal
  is still a no-op.

### Wall against body for the window

No journal line in the current record's window carries a wall clock yet, so the table below pairs each landing's own
gate record (the elapsed time of the whole `verify.ps1` run) with the journal line its `VerifyAll` wrote. These are
the 16 green full-lane landings this machine gated between 2026-11-30 and 2026-12-06, the window the current record
folds.

| Figure | Median | p90 |
|---|---|---|
| Whole `verify.ps1` run, what a landing waits | 1730.1 s (28.8 min) | 1836.8 s (30.6 min) |
| `VerifyAll` body (`elapsedSeconds`) | 1587.3 s (26.5 min) | 1799.7 s (30.0 min) |
| Before the `VerifyAll` process: restore, format check, headers, solution build | 148.0 s | 33.3 s to 198.4 s (range) |

No run in the window waited for admission (`waitedSeconds` 0 on every line). So the wall clock the journal records from
the process's start reads close to the body on this machine today, and lies about 2 to 10 per cent below what a landing
waits, until `verify.ps1` stamps its own start, which it now does.

## One section per machine

The journal lives under one clone's git directory, and a median over two machines' journals is the median of
neither, so a fold on a second machine used to replace the record with its own window. Now the record keeps one
section per machine, and each machine's fold writes only its own.

- **The map.** `sections` is an object keyed by machine label (the hash above), sorted ordinally. Each section is
  `{ since, until, runs, foldedAt, lanes, rows }`, the members the record carried before, with the same shapes.
  `machines` lists the sections' labels.
- **The primary.** The top-level `since`, `until`, `runs`, `foldedAt`, `lanes` and `rows` are a copy of one section,
  named by the top-level `primary`, so a reader that knows nothing of sections still reads one machine's full-lane
  figure. The primary is the section with the most green full-lane runs, then the newest `until`, then the ordinally
  first label. The rule reads the sections, never the order they were folded in.
- **The merge.** `GateTimings --record` folds only the runs whose line names the folding machine; a line naming no
  machine is the folder's. Lines of other machines in the journal are left out and counted in the printed line. The
  folded section replaces the machine's own, and every other section is written back exactly as it parsed, which
  `VerifyGateTests` holds byte for byte over a two-section record. `foldedAt` is per section: the commit that section
  was folded at. A re-fold of the same journal is a no-op diff, and two machines folding in either order write the same
  bytes.
- **Age-out.** After the merge, a section whose `until` is more than 60 days (`GateManifest.SectionAgeOut`) before the
  newest `until` in the record is dropped, with one printed line naming it. The newest `until`, not the clock, so the
  rule is order-free and never drops every section.
- **The fallback.** A reader on a machine reads its own section, and otherwise the primary: a CI runner, or a machine
  that has never folded, reads the primary. `GateManifest.chooseSection` makes the choice;
  `withRecordedBudgets` and `budgetSource` read the chosen section, so `VerifyGate`'s stale-holder bound uses the
  machine's own measured budgets. `GateReconcile` and `Gate --check` hold the chosen section's rows against the
  manifest and its age against 14 days, and every finding names the section: "section 22eb0586, this machine's" or
  "section 22eb0586, the primary; this machine has none". Another section measuring a row the manifest no longer runs
  is a warning naming that section, never red: only a fold on its machine refreshes it, so one machine is never
  refused for another's section.
- **The counts.** Each figure says how many runs it covers. A lane's `runs` counts the runs its `median` and `p90`
  fold: with `body`, the green runs whose line recorded a wall clock; without it, every green run. `body.runs` counts
  the green runs the body folds. So a reader quoting a lane's wall median "of N runs" quotes the right N. A `body`
  written before it carried its own count is read with the lane's count, which is what that count meant then.
- **Older records.** A record without `sections` reads as one section, keyed by its sole `machines` label, and its next
  `--record` rewrites it in the new shape. One whose `machines` names several labels, or none, folded runs that no one
  section can hold: it reads as no record (`GateReconcile` is red until a fold), and a `--record` over it keeps none of
  it, saying so.

### Rollback

Revert the change to `GateManifest.fs`, `VerifyGate.fs`, `Build.fs` and the two test files. The older code ignores
`sections`, `primary` and `body.runs` and reads the top-level copy, the primary's figures, beside a `machines` list that
may name several labels; its next `GateTimings --record` replaces the whole file with the folding machine's window,
which is the state before this change.

## Rollback

Delete `gate-timings.json` and its `notRead` entry, and drop the `timingsFindings` call from `GateReconcile` and
`Gate --check`. The budgets then fall back to their seeds, which is the state before this phase.
