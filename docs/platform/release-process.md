# Release process — stable releases, release candidates, and the soak gate

Every `ToolUp.*` package is published to **nuget.org** by
[`publish-nuget.yml`](../../.github/workflows/publish-nuget.yml), and only by it: a tag push triggers
it, Trusted Publishing mints a one-hour key, and nothing else in this repository can publish. This page
is the operator's flow for the two channels that workflow serves.

| Channel | Tag | Packs as | Who resolves it |
|---|---|---|---|
| **Stable** | `vX.Y.Z` | `X.Y.Z` | every consumer |
| **Release candidate** — majors only | `vX.0.0-rc.N` (X ≥ 1, N ≥ 1) | `X.0.0-rc.N` (SemVer-2 prerelease) | only a consumer that names the prerelease or opts into prereleases |

**Release candidates exist only for major releases from 1.0 on** (operator decision 2026-09-22). The
first one is `1.0.0-rc.1`. Before 1.0 there is nothing to soak, and a minor or patch (`1.1.0`, `1.0.1`)
publishes stable directly — `v0.23.0-rc.1`, `v1.1.0-rc.1` and `v1.0.1-rc.1` are all refused.

**The tree always declares the bare version it is heading for** (`<Version>1.0.0</Version>` in
`Directory.Build.props`). The `-rc.N` label lives only on the tag. So there is never a commit in which
the tree claims to be a candidate, and promotion is a new tag — not a version edit.

A consumer that did not ask for a prerelease never resolves one: NuGet excludes prereleases from
floating and latest-stable resolution. That is what keeps the stable channel untouched by a candidate,
and it is standard NuGet behaviour, not something this repository enforces.

## Version groups — one lockstep core, a line per companion family

Every packable project is on exactly one **version group**, declared in
[`version-groups.json`](../../version-groups.json) by repo-relative project-file glob (`*` within one
path segment, `**` across segments).

- **The core** is the one `lockstep` group: `ToolUp.Platform.*`, `ToolUp.AI.*`, the feature tiers
  (Facts, Forms, RAG, KnowledgeBase, Scheduling, Reporting, …), the transport and wire packages, the
  Feliz bindings, `ToolUp.Sdk` and `ToolUp.Platform.Build`. Its version **is** the `<Version>` in
  `Directory.Build.props`, the number the release tag names. A new subsystem assembly under
  `src/ToolUp.Platform.*/` joins it by pattern.
- **Each companion family** (`audit-sinks`, `notification-channels`, `data-sources`, `storage`,
  `secrets`, `auth-providers`, …, and the lines that were already independent: `stripe`, `workflow`,
  `experiments`, `webhooks`, `feature-flag-providers`) is a group with its own version.

What follows from the file, all of it checked:

- **Packing.** `Directory.Build.props` carries a region generated from the file: one property per
  companion group and the per-project assignment, so each project packs at its group's version. A
  project-level `<Version>` (the `-alpha` and Stripe lines) still wins, and must equal its group's.
- **The bump check** (`VerifySemVerBump`) classifies each package as before and rolls the classes up
  **per group**. A group fails when its declared version implies a smaller bump than its own packages
  moved by; `--propose` reports per group. The core advances at every release. A companion group whose
  packages did not move, at the version it was released at, is not re-released, unless a group it
  depends on broke: its published packages were compiled against the surface that broke, so it ships
  again, at least as a patch. The first instance is 0.39.0: the core broke, so `stripe` (0.2.0 to 0.2.1)
  and `feature-flag-providers` (0.1.0-alpha to 0.1.1-alpha) each take a patch although their own
  surfaces did not move.
- **The manifest.** `ToolUp.Sdk.props` resolves every package through its group's property:
  `ToolUpSdkVersion` for the core, `ToolUp<Family>Version` for a family. Each family property defaults
  to the version that family shipped at beside the core release, so a consumer pinning only
  `ToolUpSdkVersion` restores everything. Setting a family's property moves that family alone
  ([`docs/migrations/1196-version-groups.md`](../migrations/1196-version-groups.md)).
- **The CHANGELOG** renders one subsection per group that moved, headed by the group and the version
  it shipped at. Releases from before groups render as they always did.
- **The invariants**, held by `SdkManifestTests` on every push and by `GenerateSdkManifest --check` at
  release: every packable project in exactly one group; no glob that claims nothing; the core group's
  version equal to `<Version>`; and no core package depending on a companion package. The last one is
  what lets a candidate run pack the core alone.

Edit a version or a glob in the file, then run
`dotnet run --project Build.fsproj -- GenerateSdkManifest` to rewrite both generated regions.

### The operator's rulings

Recorded 2026-11-01 under the operator's standing ruling for this work ("do what is best for the
long-term quality of the platform").

1. **Soak scope: the core group only.** The release-candidate soak (below) applies to the core. A
   companion group publishes without a soak of its own, riding the core's release act: on a candidate
   run every companion group is made non-packable, and the soak's "no breaking change since the
   candidate" rule reads core packages only. A companion family that needs a soak later gets it as a
   declared property of its group, not as a second ladder.
2. **Tag model: one `v*` tag per release, named by the core version.** The publish workflow packs every
   project at its group's version; there are no group tags. A release in which only a companion group
   moved still takes a core PATCH, so a tag exists and the release has a number to be recorded under.
3. **Ledger act: unchanged.** A release is recorded against this repository's core property
   (`<Version>` / `ToolUpSdkVersion`), one version declaration per repository, exactly as before; the
   group lines are recorded in `version-groups.json` and the CHANGELOG, and recording a group's own
   release act is a change to the release tooling, not to this repository.

## What the workflow checks, in order, before any key exists

1. **`VerifyReleaseChannel`** (Phase 263) — reads the tag and refuses:
   - any tag shape other than `vX.Y.Z` / `vX.0.0-rc.N` with X ≥ 1 (`-rc1`, `-rc.0`, `-beta.1`, `+meta`,
     and a candidate of a 0.x, minor or patch version are all refused — the `v*.*.*` trigger matches
     them, and before this check every such tag published the tree's `<Version>` as a *stable*
     release);
   - a tag whose `X.Y.Z` is not the tree's `<Version>`, and a `<Version>` carrying any suffix;
   - a candidate of a version already released stable, or numbered behind an existing candidate;
   - a stable **major** that must be promoted (below) when its candidate has not soaked;
   - a published Fuaran.UI release newer than the one `fuaran-ui-floors.json` names, or a run in which
     nuget.org does not say which release is the newest (Phase 1771). The remedy for a newer release is to
     raise the Fuaran pins in `Directory.Packages.props` to it and to the substrate it is built on, run
     `dotnet run --project Build.fsproj -- RefreshFuaranUiFloors`, and commit both. A landing is not refused
     for this: the gate probes beside the release the snapshot names and prints `UNVERIFIED`
     ([Resolving beside the published Fuaran-UI tier](open-core-boundary.md#resolving-beside-the-published-fuaran-ui-tier)).
     A run that finds nuget.org already serving a package at this version is finishing a release that is
     out, and does not check this again.

   For a candidate it exports `TOOLUP_RELEASE_CORE` / `TOOLUP_RELEASE_PRERELEASE` to the rest of the
   job, and [`Directory.Build.targets`](../../Directory.Build.targets) stamps `-rc.N` onto every
   core package. Every package on a companion version group is **skipped** for a candidate run (ruling 1
   above): an RC must never be the run that first publishes a stable version of anything, and a
   companion line has no candidate of its own.
2. **`GenerateSdkManifest --check`** (Phase 326) — the manifest lists every package, and both generated
   regions are the render of `version-groups.json` — and **`VerifySemVerBump`** (Phase 260), per group.
3. **`Changelog`** — renders `CHANGELOG.md` on the tag and keeps it as the run's `changelog` artefact
   (see [The CHANGELOG is rendered at release](#the-changelog-is-rendered-at-release)).
4. Login, pack, push, provenance attestation — unchanged.
5. **`published-package-smoke`** (Phase 184) — restores the just-published version from nuget.org
   **anonymously**, outside the checkout, and compiles against it. On a candidate tag it probes
   `X.0.0-rc.N`, so every candidate publish carries its own restore proof.

The trigger block is tag-only plus manual dispatch, and the Build test pack lints that on every push
(`ReleaseChannel.publishWorkflowFindings`): a branch, pull-request, schedule, `workflow_run` or
`release` trigger would turn an ordinary push into a release.

## The CHANGELOG is rendered at release

[`CHANGELOG.md`](../../CHANGELOG.md) is generated (`dotnet run --project Build.fsproj -- Changelog`)
from the release tags, each tag's API baselines and the migration notes under `docs/migrations/`. The
tracked file holds the **released** sections only, and it changes once per release, never per change.
A change that moves a public surface regenerates its baselines and adds its release note as one file under
[`release-notes/`](../../release-notes/README.md); it does not touch `CHANGELOG.md`. When every such change
regenerated the file, two of them landing concurrently always conflicted in the same unreleased section,
and a text merge of a generated file is the one resolution that can silently drop a side.

**A release note is a file of its own: `release-notes/<phase>.md`, one line.** Two changes that each write one have
no file in common, so they never wait for each other or merge. The render puts the notes a release adds, word for
word, in that release's section, ahead of the surface movement, and the `Changelog` run that writes the section
removes their files. It reads them at the tag, so the section renders the same after they are gone. They are listed
by the number their file name starts with, then by name; not by when they landed, which a shallow clone cannot say
and a merge can tie.

A note goes neither in `Directory.Build.props` nor in the list of `DRAFT-NOTES.md`. The props are imported by every
project, so the affected lane's `msbuild-import` rule runs every test for any change to them, and rightly: the
project graph cannot see past an import. The props keep the `<Version>` itself, which is a real build input.
`DRAFT-NOTES.md` was the notes' home up to 0.54.0, one appended line per change, and is closed.

The render is the same function wherever it runs, so where it runs is a matter of having the inputs:

- **At the tag**, `publish-nuget.yml` renders the file before the pack and keeps it as the run's
  `changelog` artefact. The section it adds for the tag is the section the draft showed, under the tag's
  date.
- **After the run**, carry it to `main` in one commit. Download the artefact, or render it locally; both
  give the same bytes, because both read the same tags, baselines and notes. The local run also removes the
  release-note files the tag carried, which the artefact alone does not do:

  ```powershell
  git fetch --tags
  git checkout main
  git pull --ff-only
  dotnet run --project Build.fsproj -- Changelog          # adds the new release's section, removes the notes it folded in
  dotnet run --project Build.fsproj -- Changelog --check  # exit 0: the file is the released render, and no folded note is left
  git add CHANGELOG.md release-notes
  git commit -s -m "docs(changelog): render vX.Y.Z"
  ```

- **Ahead of a release**, `dotnet run --project Build.fsproj -- Changelog --draft` prints the unreleased
  section (the notes written and the declared `<Version>`'s movement since the newest tag, over the working tree)
  to stdout and writes nothing.

`--check` exits 1 when the committed file is not the released render of the tree, or when a note a release already
folded is still in `release-notes/`. Between a tag and its
follow-up commit a red check is expected: the new section exists only once the tag does.

## Cutting a release candidate

All commands are PowerShell, run from the repository root on an up-to-date `main`.

```powershell
git pull --ff-only
dotnet run --project Build.fsproj -- VerifySemVerBump             # the declared <Version> covers the surface diff

# Dry-run the channel check exactly as the workflow will run it:
$env:TOOLUP_RELEASE_REF = 'v1.0.0-rc.1'
dotnet run --project Build.fsproj -- VerifyReleaseChannel
Remove-Item Env:TOOLUP_RELEASE_REF

git tag -a v1.0.0-rc.1 -m "v1.0.0-rc.1"
git push origin v1.0.0-rc.1                                        # this push publishes — it cannot be taken back
gh run watch (gh run list --workflow publish-nuget.yml --limit 1 --json databaseId --jq '.[0].databaseId')
```

The next candidate number is whatever `VerifyRcPromotion` names when it refuses; it never goes
backwards.

## How a consumer validates a candidate

Pin the candidate explicitly. With the `ToolUp.Sdk` meta-manifest that is one property:

```xml
<ToolUpSdkVersion>1.0.0-rc.1</ToolUpSdkVersion>
```

Without it, pin each package: `<PackageVersion Include="ToolUp.Platform.Core" Version="1.0.0-rc.1" />`.
No feed credential is involved — nuget.org serves candidates anonymously, like everything else. A
consumer that wants to track "the newest candidate" can float `1.0.0-rc.*`; one that does nothing
keeps resolving the stable line.

Packages on their own version line are not re-published under a candidate: keep their existing pins
(`VersionOverride` where the meta-manifest is in use).

Report what you find against the candidate before the soak window closes — a defect whose fix
BREAKS the public surface re-rolls the candidate (below), and the window restarts.

## The soak gate — when a major may be promoted

A major's candidate is **promotion-eligible** only when all of these hold:

| Rule | Measured by |
|---|---|
| nuget.org has served it for **≥ the soak window** (14 days by default) | the registration leaf's `published` time for every package the smoke job probes — the latest of them starts the clock; unlisted or unreadable is *not* soaked |
| **no BREAKING public-surface change** since it | the api-baselines at the candidate tag vs. the promoting tree, classified by the same comparer `VerifySemVerBump` uses (the doc-coverage sidecar excluded), over the CORE packages only — a companion line is not held to the candidate (ruling 1). Additive growth does not block — a consumer who validated the candidate loses nothing to it — and is printed in the run log; a break forces a new candidate |
| the promoting commit **descends** from it | `git merge-base --is-ancestor` |
| the Phase 257 **scorecard is all-green** | `V1Readiness`, every row `pass` |

**The soak window** is configured in [`release-channel.json`](../../release-channel.json) at the repo
root — committed, because the workflow re-checks the window on the stable tag and sees only what the
tagged commit carries:

```json
{
  "soakDays": 14,
  "overrides": [
    { "version": "2.0.0", "soakDays": 28, "reason": "the storage-seam redesign needs a longer field test" }
  ]
}
```

`soakDays` is the default (absent file or key: 14). An override applies to one major and **must carry
a non-blank reason**; the file is refused otherwise, as it is for an unknown key, a day count below 1,
an override for a version that is not a major, or two overrides for one version. Both targets print the
window in force and where it came from — the override's reason included — so the reason is in every
run's log as well as in the commit that introduced it.

**Which stable releases the gate applies to.** Only majors from 1.0 on (`X.0.0`, X ≥ 1) — and a major
cannot be tagged without a soaked candidate. Every 0.x release, and every minor and patch, publishes
stable with no soak check.

**Where each rule is enforced.** The workflow enforces the window, the no-break rule and the lineage on the
stable tag itself, before a key exists. The scorecard is enforced by the operator before tagging,
because its adoption row reads consumer facts the public workflow has no business reaching.

**Behaviour-only changes are not surface.** A fix that moves no public signature does not re-roll the
candidate under the gate, but it does ship in the stable release un-soaked. Promote from the
candidate's own commit where you can; re-roll for any substantive fix.

## Promoting

```powershell
git fetch --tags
git checkout v1.0.0-rc.3                          # or a descendant with no breaking change since it
$env:TOOLUP_ADOPTION_MATRIX = '<path to the generated adoption matrix>'   # the scorecard's adoption row
$env:TOOLUP_ADOPTION_CONSUMERS = '<consumer names, comma-separated>'
dotnet run --project Build.fsproj -- VerifyRcPromotion   # exit 0 and "ELIGIBLE", or the list of what is missing
git tag -a v1.0.0 -m "v1.0.0"
git push origin v1.0.0
git checkout main
```

The workflow re-checks window, surface and lineage on the `v1.0.0` tag and refuses the publish if any
has changed since you ran `VerifyRcPromotion`. The environment-variable names the scorecard reads are
`V1Readiness.matrixEnvVar` / `consumersEnvVar`; `dotnet run --project Build.fsproj -- V1Readiness`
writes `docs/reference/v1-readiness.md`, which names every row's input.

## What re-rolls a candidate

Tag the next candidate (`vX.0.0-rc.N+1`) from the commit you now want to promote, and the soak
restarts, when:

- a breaking public-surface change landed since the candidate (additive changes do not re-roll);
- the commit you want to promote does not descend from the candidate;
- a defect found during the soak needs a fix you are not willing to ship un-soaked.

A candidate is never re-published under the same number — nuget.org versions are immutable — and a
candidate you want withdrawn from consideration should be **unlisted** on nuget.org, which also makes
it ineligible for promotion.

## Healing a failed run

A run that failed after the push (a transient index or network failure) is re-run **on the tag**, so a
candidate is healed as a candidate:

```powershell
gh workflow run publish-nuget.yml --ref v1.0.0-rc.1
```

A dispatch from a branch packs the tree's `<Version>` on the stable channel — never use one to publish
ahead of a tag. `--skip-duplicate` makes a re-run skip what already landed.

A slow or cancelled upload rarely needs a re-run now. The `Publish` target gives every
`dotnet nuget push` a `--timeout` of `TOOLUP_PUBLISH_PUSH_TIMEOUT_SECONDS` (default 900). It retries a
package whose push fails, symbol package included, `TOOLUP_PUBLISH_PUSH_RETRIES` times (default 3, with
15 / 30 / 60 s backoff) before it gives up. When a package fails on every attempt, the target stops and
names every package still unpushed: the failed one and every one after it. That set is what a re-run
pushes. The re-run stays safe because the packages already pushed are skipped by `--skip-duplicate`.

## Smoke-testing the channel end to end

The offline rules are proven on every push; the one thing only a real publish shows is that a
candidate lands on nuget.org and restores anonymously while the stable channel stays put. Because
candidates exist only for majors, **the end-to-end smoke test IS the `1.0.0-rc.1` publish** — there is
no smaller candidate to rehearse on. Cut it as above (`<Version>1.0.0</Version>` on `main`, tag
`v1.0.0-rc.1`); the workflow's `published-package-smoke` job is the first half of the proof. Then, for
the consumer-side half:

```powershell
$probe = Join-Path ([IO.Path]::GetTempPath()) "rc-probe-$(Get-Random)"   # OUTSIDE any repository
dotnet new console -lang F# -o $probe
Push-Location $probe
dotnet add package ToolUp.Platform.Core --version 1.0.0-rc.1    # the candidate restores, no credential
dotnet add package ToolUp.Platform.Core                          # no version: resolves the latest STABLE (the 0.x line)
Select-String -Path *.fsproj -Pattern 'ToolUp.Platform.Core'    # shows the stable version, not the candidate
Pop-Location; Remove-Item -Recurse -Force $probe
```
