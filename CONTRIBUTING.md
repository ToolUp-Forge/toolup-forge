# Contributing to ToolUp

ToolUp welcomes contributions — bug reports, fixes, features,
documentation, translations, new companion packages, and new modules.
This document covers how to contribute, what's covered by what level of
maintenance commitment, and how to sign your work.

## Table of contents

1. [Quick start](#quick-start)
2. [What CI checks](#what-ci-checks)
3. [Developer Certificate of Origin (DCO)](#developer-certificate-of-origin-dco)
4. [Three-tier maintenance model](#three-tier-maintenance-model)
5. [Contribution flow by type](#contribution-flow-by-type)
6. [Promotion from community to first-party](#promotion-from-community-to-first-party)
7. [Style and conventions](#style-and-conventions)
8. [Generated baselines and their merge driver](#generated-baselines-and-their-merge-driver)
9. [Security-affecting changes](#security-affecting-changes)
10. [Maintainer setup](#maintainer-setup)
11. [Where to ask questions](#where-to-ask-questions)

---

## Quick start

1. **Fork the repository** on GitHub.
2. **Clone your fork** and create a branch off `main` for your change.
3. **Make your change.** Follow the [Style and conventions](#style-and-conventions) guidance.
4. **Sign each commit** with `Signed-off-by:` — see [DCO](#developer-certificate-of-origin-dco).
   Unsigned commits will be rejected at review time and by the
   [`checks.yml`](.github/workflows/checks.yml) CI workflow, which scans every PR
   commit for a `Signed-off-by:` trailer matching the commit author.
5. **Run `dotnet run --project Build.fsproj -- Setup` once per clone.** It registers the
   three-way merge drivers for the generated `api-baselines/` projections and the append-only
   draft notes in `DRAFT-NOTES.md` — see
   [Generated baselines and their merge driver](#generated-baselines-and-their-merge-driver).
6. **Run the gates** locally — the same commands CI runs, so a green run here
   predicts a green run there:
   ```
   dotnet build ToolUp.Forge.sln
   dotnet run --project Build.fsproj -- VerifyAll
   dotnet fantomas --check .
   ```
   **Do not run `dotnet test`.** The test projects are Expecto console runners
   (`<OutputType>Exe</OutputType>` with their own `Program.fs`), so `dotnet test`
   discovers nothing, runs nothing, and exits 0 — a silent false green.
   `VerifyAll` is the aggregator that actually runs every pack. If your change
   touches client-tier F#, add `dotnet run --project Build.fsproj -- VerifyClientTier`;
   see [What CI checks](#what-ci-checks) for the rest.
7. **Open a pull request** against `main` with a clear description of the
   change and the rationale. Reference any related issues.
8. A maintainer will review per the [contribution-flow timelines](#contribution-flow-by-type).

## What CI checks

Every push to `main` and every pull request against it runs
[`.github/workflows/checks.yml`](.github/workflows/checks.yml). It compiles the
solution and runs the tests — a PR that breaks either goes red before a
maintainer reads it.

| Check | What it verifies | Run it locally |
|---|---|---|
| `verify-all` | `dotnet build ToolUp.Forge.sln`, then **every Expecto pack** via `VerifyAll` | `dotnet run --project Build.fsproj -- VerifyAll` |
| `fable-tier` | the AI client tier transpiles under Fable and its `node:test` cases pass | `dotnet run --project Build.fsproj -- VerifyClientTier` |
| `browser-smoke` | eight real-browser scenarios; the compile behind them is the only CI transpile of the Offline client tier | `dotnet run --project Build.fsproj -- VerifyBrowserSmoke` |
| `fable-wire-smoke` | `ToolUp.AI.Wire` compiles and round-trips on both the .NET and Fable hosts | `dotnet run --project src/ToolUp.AI.Wire.Tests/ToolUp.AI.Wire.Tests.fsproj` |
| `ai-wire-conformance` | the connector mappers produce identical output on both hosts, over one corpus | `dotnet run --project src/ToolUp.AI.Wire.Conformance/ToolUp.AI.Wire.Conformance.fsproj` |
| `cloud-parity` | the cloud-parity pack with the Azurite emulator leg armed | `docker compose -f compose.parity.yml up -d --wait azurite`, then run `src/ToolUp.Cloud.Parity.Tests` with `TOOLUP_PARITY_AZURITE=UseDevelopmentStorage=true` |
| `templates` | the `dotnet new` scaffolds under `templates/` compile, and the packaged-module template scaffolds/builds/packs | `dotnet run --project Build.fsproj -- VerifyTemplates` and `-- VerifyPackagedModuleTemplate` |
| `doc-snippets` | every in-scope `fsharp` block under `docs/**` compiles | `dotnet run --project Build.fsproj -- VerifyDocSnippets` |
| `source-citations` | every backticked API name in a comment still resolves | `dotnet run --project Build.fsproj -- VerifySourceCitations` |
| `fantomas` | formatting, repo-wide | `dotnet fantomas --check .` |
| `spdx-headers` | the Apache-2.0 SPDX header on every Fable-packed source file | `dotnet run --project Build.fsproj -- AddHeaders --check` |
| `dco` | a `Signed-off-by:` trailer on every commit — **pull requests only** | `git commit -s` |

Two of these cannot pass vacuously by design, which is worth knowing if you are
adding a gate of your own: `verify-all` reads the pack count out of `VerifyAll`'s
summary and fails below a floor, because the target legitimately exits 0 with an
empty pack list; `fable-tier` and `browser-smoke` assert their pass counts for
the same reason (`node --test` exits 0 having matched no file, and a runner with
no browser would skip every scenario).

Fork PRs pass without any repository secrets. The live-API provider arms are
env-gated and report **Pending**, not Failed, when their API keys are absent.

### Required checks on `main` (maintainer setup)

Branch protection is a repository setting, not a file in this tree, so it is
recorded here rather than configured here.

**`main` requires all twelve checks below (applied 2026-09-12).** Until that date the
required set was only the five cheap ones — `spdx-headers`, `fantomas`, `dco`,
`fable-wire-smoke` and `ai-wire-conformance` — and every gate that compiles the solution
or runs a test (`verify-all`, `fable-tier`, `browser-smoke`, `cloud-parity`, `templates`,
`doc-snippets`, `source-citations`) ran on every push and PR without being enforced.
`enforce_admins` is still off, so a maintainer's direct push lands regardless; requiring a
pull request is not yet switched on.

The intended rule for `main` is **require a pull request, and require these
status checks to pass** — the twelve, as currently configured:

```
verify-all
fable-tier
browser-smoke
fable-wire-smoke
ai-wire-conformance
cloud-parity
templates
doc-snippets
source-citations
fantomas
spdx-headers
dco
```

Those strings are the **job ids** in `checks.yml`; no job overrides its display
name, so they are also the check names GitHub matches against. Renaming a job
therefore silently drops its protection — a required check that no longer
reports is not enforced, it is absent — so a rename updates this list and the
branch-protection rule in the same change.

**One job runs and is not yet required: `perf-budget`** (the Phase 192
cold-start / hot-path budget gate). It runs on every push and PR, goes red when
it should, and is absent from the rule above — the same state the seven test
gates were in before 2026-09-12. It is listed here rather than added to the
block because that block records what is *configured*, and writing an
unconfigured entry into it would be the drift this section exists to prevent.
Adding it is a maintainer action against the branch-protection rule, after
which it joins the list above.

`dco` is the one entry that is PR-only (`if: github.event_name ==
'pull_request'`), which is exactly why requiring a PR matters: direct pushes to
`main` skip it, and today the local commit template is all that stands behind
sign-off on that path.

**`published-package-smoke` is deliberately NOT on this list and must never be added
(Phase 184).** It lives in `publish-nuget.yml` and runs on a `v*.*.*` **tag** push, so
it never reports a status against a branch. Branch protection would then wait forever
for a check that cannot arrive — the same "a required check that no longer reports is
absent, not enforced" hazard as a renamed job, but permanent. Its enforcement is on the
release run itself: a red probe is a red tag. Only jobs in `checks.yml` belong above.

## Developer Certificate of Origin (DCO)

ToolUp uses the **Developer Certificate of Origin (DCO)** — not a
contributor licence agreement (CLA). DCO sign-off is the same mechanism
used by the Linux kernel, Docker, and many other large open-source
projects. It's a low-friction way for you to certify that you have the
right to submit your contribution.

By signing off your commit, you certify that you wrote the patch (or
otherwise have the right to submit it) and that you accept the DCO terms,
reproduced here for reference: <https://developercertificate.org>.

### How to sign your commits

Add a `Signed-off-by:` trailer to every commit message. The simplest way
is to use `git commit -s`:

```
git commit -s -m "Fix authentication bug in OidcAuthProvider"
```

This adds a trailer like:

```
Signed-off-by: Your Name <your.email@example.com>
```

The name and email must match your `git config user.name` and
`git config user.email`. Anonymous or pseudonymous sign-offs are not
accepted.

### Configuring `git` to sign automatically

To avoid forgetting `-s`, you can install the project commit template:

```
git config commit.template ./.github/dco-template
```

…or set `format.signoff = true` globally:

```
git config --global format.signoff true
```

### Fixing missed sign-offs

If you forgot to sign a commit, amend with `git commit --amend -s` (most
recent only) or rebase with `git rebase --signoff <base>` to retroactively
sign every commit since `<base>`.

### Why DCO and not CLA?

A CLA would grant the project's maintainer entity broader rights — typically
including the right to relicense future versions. DCO is a statement of
authorship under the existing licence; it's lower-friction for contributors
and sufficient for everything Apache 2.0 allows. The trade-off is that
relicensing is harder later — but pre-emptive CLA isn't worth the
contribution friction.

## Three-tier maintenance model

ToolUp covers different surfaces with different maintenance commitments.
The tier of a package determines how quickly issues are addressed and
whom the contribution flow involves.

| Tier | Surface | Maintainer commitment |
|---|---|---|
| **Tier 1** | SDK core (`ToolUp.Platform`) plus canonical companions: Claude AI provider, OpenAI AI provider, Local + OpenAI embedding providers, Redis NotificationChannel, LocalFileStorage, OIDC AuthProvider | Guaranteed support during the SDK's lifetime; security patches within **7 days**; major release within current SemVer major; design reviewed by maintainers |
| **Tier 2** | Other first-party companions (additional storage backends, additional providers, additional notification channels, additional audit sinks, etc.) | Best-effort with **6-month deprecation policy**; security patches; community-led feature work welcomed |
| **Tier 3** | Community-maintained companions and modules | Listed in the registry; **no commitment** from project maintainers; community ownership; self-merged PRs by community maintainers |

If you're unsure which tier a package belongs to, check
[`MAINTAINERS.md`](MAINTAINERS.md) or open an issue and ask.

## Contribution flow by type

| Contribution | Process | Typical review time |
|---|---|---|
| Bug fix (Tier 1 / 2) | PR with regression test; reviewed by a maintainer | within 1 week |
| Bug fix (Tier 3) | Self-merged by the community maintainer | per the maintainer's cadence |
| New feature (Tier 1) | Open a design issue first; reviewed by maintainers; PR after design approval | design review ~2 weeks; PR review ~1 week post-approval |
| New feature (Tier 2) | PR direct; reviewed if it touches public surface | ~2 weeks |
| New feature (Tier 3) | PR direct; reviewed only if it touches public surface | per maintainer cadence |
| New companion package | Open a pre-PR design issue; the package lives in `community/` (Tier 3) on first merge; promotion path is below | design ~2 weeks; merge ~1 week |
| Documentation | PR direct; lower review bar | ~1 week |
| i18n / translations | Community-led; native-speaker review encouraged | per reviewer availability |
| Security issues | **Do not open a public issue** — see [SECURITY.md](SECURITY.md) | per the SLA in SECURITY.md |

## Promotion from community to first-party

Tier 3 (community-maintained) companion packages can be promoted to
Tier 2 (first-party best-effort) when all of the following are met:

- The companion has been **stable in production** at **≥ 5 deployments**
  for **≥ 6 months**.
- It has **comprehensive tests** — meeting the relevant contract test
  pack where one exists (e.g., `IBlobStorageContract`,
  `IJobSchedulerContract`).
- It has **documentation** — at minimum a `README.md`,
  `getting-started.md`, and `api-reference.md` covering the public
  surface.
- It has an **identified maintainer** willing to commit to the Tier 2
  response SLA on issues and PRs.
- It passes a **maintainer security review** focused on the package's
  threat model (cross-tenant data, secrets handling, network surface,
  etc.).
- Project maintainers commit to **Tier 2 maintenance going forward**.

Promotion is initiated by opening an issue tagged `promotion-request`.
Promotion from Tier 2 to Tier 1 is reserved for packages that become
load-bearing for the SDK's reference implementation; it requires
maintainer-board approval and is rare.

## Style and conventions

The SDK is written in F# with full-stack discipline (Giraffe over
ASP.NET Core on the server; Fable + Elmish + Feliz on the client; FAKE
for build). Detailed conventions live in `CLAUDE.md` at the repo root —
the AI-assistant context file doubles as the contributor style guide.
Highlights:

- **Formatter:** Fantomas. Run `dotnet fantomas <changed-files>` before
  committing. CI rejects unformatted code.
- **F# idioms:** Use `_.Property` shorthand instead of
  `(fun x -> x.Property)`; avoid the indexer-ambiguity pattern
  (`map[k] x y` — extract to a `let`-bound name first).
- **A test name built with `sprintf` is bound to a `let` first:**
  `let title = sprintf "replays %s" name` and then `test title { … }`,
  never `test (sprintf "…" name) { … }`. The pinned Fantomas (7.0.5)
  wraps a long parenthesised name into a shape the compiler rejects, so
  a file that compiled before formatting fails after it. The pin stays
  until a Fantomas release fixes the wrap.
- **Elmish MVU purity:** `update` functions are pure; side-effects flow
  through `Cmd`; no module-level mutables.
- **Module discipline:** No cross-module `open` statements; modules
  declare what they need via `NeedsData` and what they provide via
  `ProvidesProcessedData`; the shell wires everything.
- **Comments:** Default to no comments. Add a comment only when the
  *why* is non-obvious — a hidden constraint, subtle invariant, or
  workaround for a specific bug.
- **Tests:** Server-side tests run on Expecto. Each public-surface
  interface should have a contract test pack that companion
  implementations can run against themselves.

### Citing APIs in comments

A comment ships inside the code it describes, so a reader — human or AI
assistant — takes it as the local authority and follows it without a
second thought. That makes a stale citation in source more expensive
than a stale one in the docs, and it is why
`dotnet run --project Build.fsproj -- VerifySourceCitations` checks
every one it mechanically can.

Two rules, and the gate enforces both:

- **Cite an API by NAME, in backticks: `` `Container.member` ``.** A
  name is checkable — the gate resolves it against the rendered public
  surface in `api-baselines/`, against everything the tree declares, and
  against the namespaces it opens. Backticks are the claim: a
  backticked `Container.member` asserts that it exists *today*. A name
  that has been renamed, retired, or has not shipped yet is written in
  ordinary prose without them ("the legacy setApiOrigin seam", "a future
  ServerApp.withForms builder"), so the sentence still teaches the
  history without asserting the API.

- **Do not point at a line number.** `Foo.fs:342` rots the moment
  anything above line 342 moves, and it rots silently: the file still
  exists, the line still has content, and the comment now sends the
  reader somewhere arbitrary. One such pointer was copied verbatim into
  fourteen files while the binding it named drifted four hundred lines
  down. Name the binding instead; cite the file alone (`Foo.fs`) when
  the file is the useful unit. The gate holds any surviving
  `file.fs:NNN` pointer to two claims — the file must still be that
  long, and where the same comment names the binding as
  `` `Foo.member` ``, that name must still occur near the cited line.

Neither rule asks for more comments. The house style is still to write
one only when the *why* is non-obvious; these say what a comment must
be true about once you have written it.

## Generated baselines and their merge driver

Two files under `api-baselines/` are **projections** — pure functions of the
built tree, written by the approval gate itself and never by hand:

- `api-baselines/<Assembly>.approved.txt` — the tracked public surface of each
  packable assembly (Phase 175), one line per type and member.
- `api-baselines/doc-coverage.approved.txt` — one row per assembly,
  `<assembly> <documented>/<total>` (Phase 261).

Both are regenerated with `TOOLUP_APPROVE_API`, scoped to the assemblies you
actually changed:

```powershell
$env:TOOLUP_APPROVE_API = "ToolUp.Platform.Core,ToolUp.Platform.Server"
dotnet run --project src/ToolUp.Platform.Tests/ToolUp.Platform.Tests.fsproj
$env:TOOLUP_APPROVE_API = $null
```

### Run `Setup` once per clone

```
dotnet run --project Build.fsproj -- Setup
```

This registers a three-way **merge driver** for those two paths, and for the
draft notes in `DRAFT-NOTES.md` (below), in your clone's `.git/config`. It
is a one-time, per-clone step, and it is not optional if you work on more than
one branch at a time.

Why it cannot be automatic: `.gitattributes` (which this repo does commit) can
name a driver per path, but git reads the driver's **command** from
`.git/config` only — a repository must not be able to hand an arbitrary command
to everyone who clones it. So the name is in the tree and the command is not,
and a clone that has not run `Setup` simply gets git's built-in text merge.
Nothing breaks; you just see the conflict the driver would have resolved.

**The registration names the PRIMARY checkout's script, whichever checkout runs
`Setup`.** A clone's `.git/config` is shared by every worktree of that clone, so a
command naming one worktree's copy of the script stops working the moment that
worktree is removed, and from then on git reports every merge of these files, in
every worktree, as a conflict. That happened on 2026-10-29: `Setup` had been run
from a worktree that was later removed, and a landing was refused for files the
driver exists to merge. `Setup` now resolves the script through the clone's common
directory (`git rev-parse --git-common-dir`, whose parent is the primary checkout),
so it is safe to run from any checkout; keep the primary checkout current, because
every worktree runs its copy of the script, and `Setup` warns when that copy
differs from the one in the checkout you ran it from.

```
dotnet run --project Build.fsproj -- Setup --check
```

writes nothing and fails naming each driver that is unregistered, or registered
to a shell or script that does not exist. `VerifyAll` prints one warning for a
driver registered to a missing path, and the merge-driver tests in the Platform
pack fail on one.

### What the driver resolves, and what it refuses

The driver is [`dev-scripts/merge-baselines.ps1`](dev-scripts/merge-baselines.ps1)
(PowerShell 7, no other dependency — it runs inside `git merge`, in a tree that
may not build).

It resolves the case git's line merge cannot: two branches that each **added**
to the same sorted region. For the member lists it takes the union of both
sides' additions and re-emits them in the generator's own order; for the
coverage rows it computes `base + (ours − base) + (theirs − base)` on both
numbers, and takes a row that exists on only one side as-is. A member line
removed on one side while the other side left it untouched is taken as
removed: that side's own baseline already carried the removal, so the breaking
change reached its reviewer on the branch that made it (a retype is such a
removal plus an addition).

It refuses, leaving ordinary conflict markers and a reason on stderr, when:

- a row was removed on **both** sides and the two sides replaced it
  differently — deleted on one and retyped on the other, or retyped two ways;
- a coverage row's arithmetic goes negative, or would leave more documented
  members than members;
- both sides rewrote the generated header differently;
- a line in either file cannot be parsed at all.

### The draft note is append-only, and the CHANGELOG is not yours to regenerate

A change that moves a public surface records it in two places, and neither is
`CHANGELOG.md`:

- its regenerated baselines, above;
- **one line** appended at the end of
  [`DRAFT-NOTES.md`](DRAFT-NOTES.md), below its marker line, in the form
  `- <phase> (<version>): <class> — <one sentence>`, where `<version>` is the
  `<Version>` in `Directory.Build.props` the change rides. Never insert a
  paragraph, and never edit or reorder a line already there. Two branches that
  each append a line still collide under git's line merge (both insert at one
  point), so `Setup` registers a third mode of the same driver for that file. It
  runs an ordinary three-way merge and resolves only a conflict that is a pure
  insertion on both sides inside the list, ours first; anything else in the
  file is left with its markers.

Not in `Directory.Build.props`: every project imports it, so any edit to it runs
the full test lane, and a note there sent almost every versioned change to it.

`CHANGELOG.md` is rendered from the release tags at release time and changes
once per release — see
[the release process](docs/platform/release-process.md#the-changelog-is-rendered-at-release).
To read what the next release will say, print the unreleased section:
`dotnet run --project Build.fsproj -- Changelog --draft`.

### Never resolve a baseline conflict by picking a side

`git checkout --ours` / `--theirs`, or reaching for one side in a merge tool,
**silently discards everything the other branch added**. On 2026-09-16 six of
nine landings conflicted on `doc-coverage.approved.txt` alone and two lost a
sibling's row exactly this way — and because the result is a well-formed file,
nothing complains until someone else's assembly reads as having regressed.

When the driver refuses, regenerate from the merged tree instead:

```
dotnet run --project Build.fsproj -- MergeBaselines --assemblies ToolUp.AI.Core,ToolUp.AI.Server
```

That builds the merged tree, regenerates exactly the assemblies you name
through the scoped path above, and then re-checks each regenerated file against
the driver, so the merge commit carries the bytes a clean regeneration would.
If you prefer to do it by hand, that is fine — but do it by *regenerating*,
never by choosing.

## Security-affecting changes

The SDK publishes a versioned, evidence-cited statement of what it
enforces:
[`docs/security/PLATFORM-SECURITY-RULES.md`](docs/security/PLATFORM-SECURITY-RULES.md).
Compliance officers and vendor-risk assessors cite it directly, and every
rule in it carries an `Evidence:` line pointing at real paths in this
repository. That only stays true if contributors keep it true.

**If your change touches a rule documented there, refresh that rule's
cited evidence in the same commit.** Concretely:

- **Moving or renaming a cited file** — update every `Evidence:` line
  naming it.
- **Changing what a cited mechanism enforces** — update the rule text.
  If the guarantee got *weaker*, say so explicitly and name the version.
- **Adding a new structurally-enforced guarantee** (a new fail-closed
  default, a new preflight refusal, a new always-on middleware) — add the
  rule, with evidence, in the commit that ships the guarantee.
- **Removing a guarantee** — move the rule into the out-of-scope section
  rather than deleting it, so a reviewer comparing two ruleset versions
  can see what changed.
- **Bumping `<ToolUpSdkVersion>`** — restamp the `RulesetVersion` header.

An evidence pointer that no longer resolves turns a compliance artefact
into a liability, so treat a stale one as a defect rather than a
documentation nit. The full versioning policy and the reasoning behind
this cadence are in
[`docs/security/README.md`](docs/security/README.md).

Reporting a suspected vulnerability is a different path — do **not** open
a public issue or PR. See [`SECURITY.md`](SECURITY.md).

## Maintainer setup

These steps apply only when publishing NuGet packages — most
contributors never need this.

### Publishing NuGet packages

CI publishes via [`publish-nuget.yml`](.github/workflows/publish-nuget.yml)
on every `v*.*.*` tag push, to [nuget.org](https://www.nuget.org) (the
consumer source — anonymous restore, no feed wiring), using
[Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)
— no long-lived API key exists: the workflow exchanges its GitHub OIDC
token for a one-hour key, validated against a Trusted Publishing policy
registered on nuget.org (Repository Owner `ToolUp-Forge`, Repository
`toolup-forge`, Workflow File `publish-nuget.yml`). No repo secret is
needed: the login names the nuget.org profile owning the policy,
which is public. No contributor-side setup is needed. (The old `ToolUp-Forge` GitHub
Packages feed is frozen — historical versions only, no longer pushed
to.)

For a **local manual publish** (the exception path — Trusted Publishing
is CI-only), the FAKE `Publish` target reads `NUGET_API_KEY` from the
environment — a classic [api key](https://www.nuget.org/account/apikeys)
with push scope on the `ToolUp.*` glob (only mint one if you genuinely
need a local push; the CI lane never uses one):

    $env:NUGET_API_KEY = "<your-key>"
    dotnet run --project Build.fsproj -- Publish

The target is idempotent (`--skip-duplicate`) — re-running after a
transient failure cleanly skips versions already published.

## Where to ask questions

- **General questions and discussion:** GitHub Discussions on the
  Forge repository (post-OSS launch).
- **Bug reports:** GitHub Issues. Include the SDK version, your
  deployment mode (`Anonymous` / `Individual` / `Team` / `MultiTeam`),
  reproduction steps, and any relevant logs (sanitised of secrets).
- **Security issues:** Follow [SECURITY.md](SECURITY.md). Do **not**
  open a public issue.
- **Trademark or licensing questions:** trademark@toolup.pro for
  trademark; otherwise the LICENSE / NOTICE / TRADEMARK files cover
  most cases.

Welcome aboard.
