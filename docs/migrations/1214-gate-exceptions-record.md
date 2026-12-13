# Phase 1214: the gate's held counts are a record, not build-script literals

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

A held count is how many sites of a named file a gate excuses, and why. Until this phase the scope-literal gate kept
its counts in a literal table in `Build.fs` (`scopeLiteralExceptions`). `Build.fs` is a forcing path of the
`affected` lane (`build-script`), so a commit that only lowered or deleted a row paid the full lane, however small the
rest of its diff was. The counts now live in a hand-kept record at the repository root,
[`gate-exceptions.json`](../../gate-exceptions.json), which no build compiles and which forces nothing.

## The record

```json
{
  "kind": "gateExceptions",
  "gates": {
    "VerifyScopeLiterals": [
      { "path": "src/ToolUp.Cli/Commands/Users.fs", "count": 1, "reason": "…" }
    ]
  }
}
```

- One section per gate, keyed by the gate's target name. Each row is `{ path, count, reason }`: the repo-relative
  file, how many of its sites the gate excuses, and why. Exactly `count` sites are excused, never more.
- `GateExceptions.fs` (repository root, FAKE-free, compiled into the build driver and source-linked into
  `ToolUp.Platform.Build.Tests`) holds the record's type and parser and the scope-literal scan. The
  `VerifyScopeLiterals` target and the `ScopeLiterals` leg of `VerifyAll` are a thin call into it.
- The verdicts are unchanged. Over this tree, before and after: `scope literals : 0 in 0 package(s)`,
  `excepted : 7 site(s) in 6 named file(s)`, OK. A planted `"_platform"` under `--root <dir>` is red before and after,
  with the same package line, site line and verdict. The diagnostics name the record where they named the table: a
  row its file has outgrown prints `lower its row in gate-exceptions.json (VerifyScopeLiterals)`.
- `--root <dir>` reads the record from `<dir>/gate-exceptions.json`, the tree it scans, because the rows are paths in
  that tree. A tree without a record excuses nothing and says so in its summary (`record : no gate-exceptions.json
  under <dir>; nothing is excused`); that can only make the gate stricter. A record that does not parse is red.
- `GateExceptionsTests` is the census: the committed record parses with every section the gates read and no other;
  a row naming a file that is gone is red; a count its file has outgrown is red (the gate itself only prints that
  line, as before, so a sibling change that removes a site never reddens the gate). Each arm is shown red over a
  fixture tree first, and the outgrown arm was also shown red over the real record by raising one count.
- `GateManifest.fs` declares the read on the two rows that open the record (`ScopeLiterals` and the `Build` pack),
  and `gate-reads.json` is re-rendered. The record is not a row of `projections.json`: that registry lists generated
  artefacts, each with a renderer and a regeneration, and this record is hand-kept data with neither.

## Inventory: the held tables in `Build.fs`

Every literal in `Build.fs` that a landing edits to admit or excuse something, with its gate, and whether it is a
rule (code: it changes when the design does) or data (a row: it changes when the tree does).

| Literal | Gate | Rule or data | Here |
|---|---|---|---|
| `scopeLiteralExceptions` | `VerifyScopeLiterals` (the `ScopeLiterals` leg) | data: a file, a count and a reason per row, edited by every sweep that removes a site | **moved**: the record's `VerifyScopeLiterals` section |
| `blobDownloadAllowList` | `VerifyBlobDownloads` (the `ScopeLiterals` leg) | data: the files not yet moved onto the document store; it only shrinks, and each move deletes its line | stays; a candidate for a section of its own (see below) |
| `tempLeakAllowance` | the temp-hygiene check (the `GateReconcile` leg) | data: fixture families a run may leave behind; empty, and it only shrinks | stays; a candidate for a section of its own (see below) |
| `blobDownloadHomes` | `VerifyBlobDownloads` | rule: the named homes that decide what an absent, unreadable or undecodable blob means, each a design decision with its reason | stays in code |
| `unrestrictedHomes` | `VerifyAccessFallbacks` (the `ScopeLiterals` leg) | rule: the three files where "every module" is decided | stays in code |
| `accessFallbackSpellers` | `VerifyAccessFallbacks` | rule: the codemod that spells the old and new forms as text | stays in code |

Not held tables, though they are lists in `Build.fs`: `bundledTemplateClients` (which template clients the template
gate bundles), `fuaranCoBuildRoots` (the co-build probe's roots) and `mergeDrivers` (the git merge drivers `Setup`
registers). Each is configuration that excuses nothing. Held lists outside `Build.fs` are out of this inventory's
scope but share the cost, because every repository-root `.fs` file is a `build-script` forcing path:
`GateManifest.exclusions` and `GateManifest.notRead` (`GateManifest.fs`) and `SampleGate.excluded` (`SampleGate.fs`).

## The replay, before and after

1210's method ([`1210-draft-note-ledger.md`](1210-draft-note-ledger.md), "The twenty-landing replay"), re-run on this
phase's tree for the two landings it named as forcing on the scope-literal gate's held list: the non-merge commits on
`main`'s first-parent history whose subject names the phase, the union of their paths, and
`dotnet run --project Build.fsproj -- Select --source graph --paths <file> --out <manifest>`. **Before** is 1210's
"after" (the draft note relocated to `DRAFT-NOTES.md`; the method again reproduces 1210's path counts, 208 and 130).
**After** also relocates the held-count edits: where every commit's `Build.fs` change is a row of the held table,
`Build.fs` is replaced by `gate-exceptions.json`; where a commit also changed the gate's code, `Build.fs` stays and
`gate-exceptions.json` is added.

| Phase | Commits | Paths | Before: rules fired, lane | After: rules fired, lane | Packs selected / skipped (both) |
|---|---|---|---|---|---|
| 1157 | 6, `1cf969b9` … `c43917ef` | 130 | `build-script` — full | none — **affected** | 44 / 4 |
| 1148 | 44, `9abc2994` … `b221be15` | 208 | `build-script` — full | `build-script` — full | 44 / 4 |

- **1157 moves.** Its one `Build.fs` commit, `c43917ef`, deletes a row of the exceptions table and nothing else
  (three lines). With the row in the record the landing fires no forcing rule, and the graph selects exactly what it
  selected before.
- **1148 does not, honestly.** 41 of its 43 `Build.fs` commits are rows: 39 lower a package's ceiling in the
  per-package ratchet the gate then was, and two edit exception rows (`9b66277a3`, `b221be155`). Under a record, a
  per-package ceiling is a row like any other, so those relocate. Two commits change the gate's code: `9abc2994`
  introduces the named-exception mechanism (the excusal in the scan and its summary lines) and `9c410172` retires the
  ratchet. Both still touch `Build.fs` (or `GateExceptions.fs`, which is also a root `.fs` and forces the same rule),
  so the landing still forces the full lane, and rightly: it changed what the gate does.

**Full-lane landings: 10 before, 9 after**, not the 8 the phase was filed against: the target assumed 1148's
`Build.fs` edits were all held counts, and two were the gate's own code. The nine that still force, and why each is
real, are 1210's table less 1157.

## Adopting it

- **A branch cut before this phase that edits `scopeLiteralExceptions`** conflicts in `Build.fs` when it merges
  `main`. Take `main`'s `Build.fs` and make the same edit to the row in `gate-exceptions.json`.
- **A new held count** for any gate is a section of the record, its reader in `GateExceptions.fs`, its name in
  `GateExceptions.sections` and its read on the gate's row in `GateManifest.rowReads`.
