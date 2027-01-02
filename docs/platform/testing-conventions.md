# Testing conventions

Conventions for keeping the SDK's Expecto test suite reliable under default parallel-within-testList execution. The rules below exist because shared mutable state under parallel test execution is one of the few production-shape patterns that flakes deterministically when sibling tests collide on it.

## The "module-level mutable cache" pattern

A handful of SDK substrate files carry a `let mutable private <name>` (or `let mutable internal <name>`) at module scope — a process-local cache or registration list populated lazily on first use and read on every call. For example:

- [`PendingInviteStore.cache`](../../src/ToolUp.Platform.Server/Server/Teams/PendingInviteStore.fs) — 30-second TTL cache of the pending-invite blob, populated on first read and invalidated on every write.

In production this is the right shape: process-lifetime singletons at hot paths, no DI overhead per call. In tests the same shape is a flake source — sibling tests in the same `testList` mutate the shared cache concurrently and observe each other's writes.

**When module-level mutable is OK.**

- Process-lifetime singletons at hot paths where DI resolution per call is measurable.
- One-shot init guards (`registered = false`).
- Compose-time registration lists drained on application start.

**When it's not OK.**

- Anywhere DI resolution per call is cheap enough that the cache buys nothing.
- New code on the SDK boundary. Prefer a record-shaped runtime threaded through `compose` (see how `FileManagementRuntime` retired `FileManagement.fs`'s registration mutables — the last, the post-save hook list, went when hooks became DI registrations the runtime folds in).

**Client-tier consolidation rule (Phase 496).** A client-tier concern (`ToolUp.Platform.Client/`, `ToolUp.AI.Client/`) with **more than one** ambient module-level mutable consolidates them into a **single mutable state record** — one `type private <Concern>State = { … }` carrying the per-field justification as doc comments, plus one `let mutable private state = { … }` binding updated via copy-and-update (`state <- { state with … }`). One documented exception per concern instead of N, and the related fields cannot be updated inconsistently. Reference shapes: `NotificationClient.NotificationClientState`, `UserSession.SubjectAndBridgeState` / `TokenStorageState` (split by lifetime), `CsrfClient.CsrfClientState`. New **lone** flags (one-shot init guards, warn-once latches, single pluggable-reporter slots) stay as plain `let mutable private` bindings and keep the one-line justification comment — a record wrapper adds nothing to a lone boolean.

## Test-isolation strategies

Tests that touch a module-level cache MUST pick one of the following:

### Strategy A — per-module `__internal_resetForTests` + `CacheReset.invalidateAll`

The module exposes an `internal` reset function. Tests call [`CacheReset.invalidateAll`](../../src/ToolUp.Platform.Tests/Support/CacheReset.fs) at the top of any `testCaseAsync` that mutates the shared cache. The registry knows the small finite set of cache-bearing modules; adding a new (b)-class module means appending one line to `CacheReset.fs`.

```fsharp skip=fragment
testCaseAsync "exercises sweepExpired against a real blob"
<| async {
    do! CacheReset.invalidateAll ()
    let storage = InMemoryBlobStorage() :> IBlobStorage
    // … rest of the test
}
```

The reset function lives in the same source file as the mutable, gated by `internal` accessibility — `ToolUp.Platform.Server` already declares `<InternalsVisibleTo Include="ToolUp.Platform.Tests" />`, so the helper is invisible to external consumers.

```fsharp
// In InMemoryPendingInviteStore.fs, inside `module PendingInviteStore`
type private CacheEntry = {
    Map: Map<string, PendingInviteByEmail>
    LoadedAt: DateTime
}

let mutable private cache: CacheEntry option = None

/// Test-only: drop the in-memory cache so a subsequent test starts
/// from a clean slate. Registered via `CacheReset.invalidateAll`.
/// Never called from production code paths.
let internal __internal_resetForTests () = cache <- None
```

### Strategy B — `testSequencedGroup`

When a whole `testList` exercises the same shared cache and per-test isolation is cheaper to express by serialising, wrap the list:

```fsharp skip=fragment
testSequencedGroup "uses shared PendingInviteStore cache" (
    testList "TeamInvitation cache-sensitive tests" [
        // tests in here run sequentially with respect to each other
    ]
)
```

Strategy A is the default for new test work — it scales as test count grows. Strategy B is the right tool when a single `testList` is the only consumer of the cache and the parallel speedup isn't material.

### Strategy A caveat — mid-test cache freshness

Strategy A's reset gives the test a clean starting state, but it does NOT prevent sibling parallel tests from overwriting the cache MID-TEST. Concretely: a test that calls `CacheReset.invalidateAll` then issues `upsert` then reads via `listAll` (which goes through `cachedRead`) can still observe a sibling's cache write between the upsert and the listAll. The window is shorter than without the reset, but not zero.

Two ways to handle this:

- **Prefer cache-bypass verification.** If the substrate exposes a path that reads via `loadFromStore` (cache-bypass) rather than `cachedRead`, use that path for assertions. The restored `sweepExpired` test in [`TeamInvitationTests.fs`](../../src/ToolUp.Platform.Tests/InProcess/TeamInvitationTests.fs) verifies via `sweepExpired` return values — `sweepExpired` reads through `loadFromStore`, so its return value reflects MY storage's blob regardless of what's in the shared cache.
- **Escalate to Strategy B.** When the assertion genuinely requires a cache-going read (`listAll` is the canonical case for `PendingInviteStore`), wrap the test or testList in `testSequencedGroup` to remove the concurrency window entirely.

## The doubles the suite uses are the ones the Testing package ships

`ToolUp.Platform.Testing` ships the test doubles and helpers a consumer's tests need, and the SDK's own
packs use the same ones: **a double the Testing package ships is not re-declared in a test file.** A
pack that writes its own `InMemorySecretStore`, `RecordingAuditLog`, `SilentLogger`, `CapturingLogger`,
`RecordingLogger` or `RecordingMetricsSink` has forked the convention a consumer reads; the Build pack's
`TestDoubleCensusTests` holds the Platform pack to it.

| Need | Shipped | Where |
|---|---|---|
| a secret store | `TestSecretStore()` (`.Seed`; also reached as `Fakes.TestSecretStore`) | `Testing/CoreFakes.fs` |
| an audit log that records | `TestAuditLog()` (`.Records`, `.Events`, `.Recording`) | `Testing/Recording.fs` |
| a metrics sink that records | `Fakes.TestMetricsSink()` (`.Increments`, `.Observations`, `.Gauges`) | `Testing/Fakes.fs` |
| a logger | `Logger.silent`, `Logger.recording ()` (`.Lines`, `.MessagesAt`, `.Contains`) | `Testing/Loggers.fs` |
| any other double that records | `Recording<'T>` | `Testing/Recording.fs` |
| a fixture directory | `TempDir.create "<family>"`, `TempDir.withDir`, `TempDir.forRun` (owned by the run) | `Testing/TempDir.fs` |
| the time, or a wait | `Clock.system`, `Clock.fixedAt`, `Clock.waitUntil` | `Testing/Clock.fs` |
| the four server fakes together | `ServerHarness.createDefaultFakes ()` | `Testing/ServerHarness.fs` |

A test whose assertion reads a double differently adapts the snapshot at the call site; the shipped
double is not widened for one pack. A double that does something the shipped one does not (a store
that fails writes, a log that refuses) stays local under a name that says so (`FailingSecretStore`),
never under the shipped double's name. A part pack (`ToolUp.Platform.Tests.Infra` and the rest of the
family) may not reference the Testing package, which reaches the umbrella; it compiles the Core-only
helper files by source link (`Recording.fs`, `Clock.fs`, `TempDir.fs`, `Loggers.fs`, `CoreFakes.fs`, and
`Fakes.fs` in a pack that reaches the Scope part), never by copy; a companion pack links the ones it uses the same way.

**A double the code under test writes from another thread records into a `Recording<'T>`.** A bare
`ResizeArray` read while a background job, a timer or a callback appends to it throws "Collection was
modified" or answers a torn count, so every read takes a snapshot under the lock the writes take; a list
written and read only on the test's own thread may stay a plain list.

**A fixture that creates a directory owns its deletion: use `TempDir`.** `use dir = TempDir.create
"<family>"` makes `%TEMP%/toolup-<family>-<guid>` and deletes it on dispose; nothing in a test pack calls
`Path.GetTempPath()` itself. The rule, the families and the census are in
[`docs/testing/temp-directories.md`](../testing/temp-directories.md).

**A wait waits on the event, not on the wall clock.** A test that needs the code under test to have done
something waits on the double it writes (`Recording.WaitUntil`, which wakes on the write); a condition
no write signals is polled through a `Clock` (`Clock.waitUntil`). A timeout is a hang backstop, sized so
a loaded machine never reaches it, never the mechanism the assertion relies on: a longer deadline only
widens a race, it does not remove it.

### A timing-sensitive test is proved under load

A test that waits passes on a quiet machine whether it waits on the right thing or not, so a green run says
nothing about the wait. Four tests went red on a busy developer machine with every other test green (Phase
1374), and each was the same mistake: the test waited on the FIRST sign that the work happened and then
read a state the work writes LAST.

- **Wait on the end, not the start.** A fired job writes its run row and only then folds the outcome into
  its definition; an assistant turn writes the conversation back and only then reports its terminal
  status. Wait on the last write, or on the producer's own signal that it finished (Quartz's
  `JobWasExecuted`, the turn's terminal status through `GetTaskStatus`), never on an earlier one.
- **A fixture stops what writes before it deletes what is written to.** A scheduler fixture stops its
  scheduler, which waits for the dispatches in flight; a store with a background flush is disposed, and
  waits for a flush already writing. See [`docs/testing/temp-directories.md`](../testing/temp-directories.md).
- **A fixed sleep proves only a negative.** A quiet window before asserting that something did NOT happen
  is a sleep by design. A sleep followed by an assertion that something DID happen stands in for a signal:
  wait on the signal instead.

**The method.** Before fixing such a test, make it fail on demand: put the delay the loaded machine would
have caused at the point the test races (a store whose definition write lags, a blob store whose writes
stay visible before the call returns, a disk write that takes half a second, a handler that is still
running when the case ends), and watch the unfixed test go red. Then fix the wait and run the same
reproduction again. Keep the delay in the test as a double (`LaggingFoldStore`, the `writeLag` of
`ReadRecordingStorage`, `SlowWriteStorage`): a test that runs over the pessimal double on every run cannot
quietly regress to the early wait. Then run the fixed tests repeatedly while the machine is busy (a
parallel solution build beside them), enough times that a race losing one run in ten would have shown.

## Audit checklist

Every `let mutable` at module scope in `toolup-forge/src/` MUST fall into one of two classes:

**Class (a) — documented exception.** Acceptable when the mutable is:
- A warn-once advisory flag (`OidcAuthProvider.unmappedRolesWarned`) — written-once, read-only-by-observers, no per-test reset hazard because the test surface doesn't observe it.
- Fable-tier client-side state (`ToolUp.Platform.Client/`, `ToolUp.AI.Client/`, `AuthProviders/OidcClient/`, `Feliz.AgGrid.Enterprise/`) — the .NET test runner doesn't compile these modules' browser-only branches and doesn't poison the cache through the test entry points.

Each (a) site MUST carry a comment naming its classification: `// (a) — process-lifetime warn-once flag, no Expecto reset hazard` (or similar).

**Class (b) — exposes `__internal_resetForTests`.** Required when the mutable is:
- A read-on-every-call cache populated lazily (`PendingInviteStore.cache`).

Each (b) site MUST be registered in `CacheReset.invalidateAll`.

## Running the audit

```powershell
Set-Location C:\repos\ToolUp\toolup-forge
& "C:\Program Files\Git\usr\bin\grep.exe" -rn "^let mutable " src/
```

Filter to server-tier paths under `src/ToolUp.Platform.Server/` and `src/AuthProviders/Oidc/` — client-tier paths fall under the Fable-tier (a)-class by construction.

## Every Expecto pack runs sequenced by default

Each pack's `Program.fs` passes `CLIArguments.Sequenced` as the default:

```fsharp skip=fragment
[<EntryPoint>]
let main argv = runTestsWithCLIArgs [ CLIArguments.Sequenced ] argv allTests
```

It is a *default*, not a hard `testSequenced` wrapper, so `--parallel` on the command line still overrides it. Prefer the default; reach for `--parallel` only to reproduce a concurrency-specific problem, and expect it to hang (see below).

### Why: Expecto deadlocks when parallel tests write to the console

Expecto replaces `Console.Out` / `Console.Error` with a synchronized `FuncTextWriter` so it can attribute a test's output to that test. A test thread writing through it takes that writer's monitor and descends into `ANSIOutputWriter.prettyPrintInner` → `flushInner`, which fires the `ProgressIndicator`, which writes to the **real** console stream and blocks in `ConsolePal.WriteFromConsoleStream` — while sibling threads sit on the writer's monitor it still holds. Two locks, acquired in two orders, with no timeout on either. The process hangs forever.

Almost every pack here drives a subject that logs (`ConsoleLogger`, compose-time warnings, the `toolup` CLI's own output), so this is not an exotic case.

Measured on a Linux host under Expecto 10.2.3, `ToolUp.Cli.Tests` (36 cases, every one of which runs a real `toolup` command, and every command prints):

| configuration | completed |
|---|---|
| parallel (default before this change) | 3/6 |
| parallel, `--no-spinner` | 4/6 |
| parallel, `--colours 0` | 0/6 |
| parallel, `--parallel-workers 2` | 4/6 |
| **sequenced** | **6/6, and 10/10 on a repeat run** |

**No CLI flag helps**: `--no-spinner` still hangs, and `--colours 0` makes it worse. Expecto 11.1.0 did not help either; it completed 1/6 against 10.2.3's 3/6 on the same pack.

**Sequencing alone was not a complete fix, and Expecto 11.1.1 is the version that has one.** Off Windows, every raw console write takes `lock (Console.Out)` inside .NET. Before 11.1.1 a write to `Console.Error` took Expecto's buffer lock and then that one, while a write to `Console.Out` took the same two in the other order. Any two threads are enough, and a sequenced test that starts a host has two: its own `eprintfn` and ASP.NET Core's console logger thread. The Platform pack hung this way in CI from time to time, its output stopping in the middle of a request log or a stack trace until the job's time limit. 11.1.1 takes `Console.Out`'s lock first everywhere ([haf/expecto#519](https://github.com/haf/expecto/issues/519)). `ConsoleLockTests` in the Build pack runs that race in a child process and is red on Linux under an older Expecto; do not pin below 11.1.1. The packs stay sequenced: the table above has not been measured again under 11.1.1.

`--parallel-workers 2` still hanging is the important row: a 2-core CI runner is exposed too, not just a big dev box. `ToolUp.Platform.Tests` hangs reliably on a 16-core host and had merely been getting away with it on a 2-core runner.

**Sequencing is not the performance cost it looks like.** `ToolUp.Platform.Tests` (5,214 cases) runs in 4m28s sequenced — these packs are dominated by I/O and compose-time work, not by parallelisable CPU. It also makes the CI log readable, since output stops interleaving mid-line between tests.

**If you add a pack**, copy the entry point above. **If you are tempted to make a pack parallel again**, the bar is that its subject writes nothing to the console — not that it currently happens to pass.

## A case has fifteen minutes, and a hung one fails its pack by name

Every pack the gate runs is under one time limit per case: `GateManifest.caseLimit`, fifteen minutes, on a workstation
and in CI. A case that runs past it ends its pack, and the pack fails with the case's name. The slowest honest case
measured 290 seconds, on a workstation at full load (2026-12-23); it was a browser render that takes 5 on an idle one.

**The process that started the pack applies it, not the pack.** The gate starts every pack with Expecto's `--debug`,
which prints a line as each case starts and one when it ends. The gate reads those lines and leaves them out of the log
(`TOOLUP_TEST_ARGS=--debug` keeps them). When neither has come for the limit, it records the pack's threads and kills the
pack and everything it started. So a hang that holds the console, which could never print a report of its own, ends like
any other. It may have taken the console before its own start was printed; the gate then asks the pack for its list of
cases and names the one after the last that started. The clock counts no time the machine was asleep, and what a case
prints does not restart it.

The limit changes neither which cases run nor their order. A pack run by hand (`dotnet run --project <pack>`) is not
under it, so a debugger can sit in a case for as long as it likes; `dotnet run --project Build.fsproj -- Gate --run <row>` is.

**A case that needs longer says so in its name**, where it is defined:

```fsharp skip=fragment
testCase "the whole corpus folds [limit 25 min]" (fun () -> …)
```

The same words in the name of a list cover every case in it, and the innermost wins. A declaration below fifteen minutes
changes nothing. Do not raise `caseLimit` for one slow case.

**How to read the failure.** The summary, the driver's last line and the pack's own output carry the same sentence:

```text
HUNG: the case "Pack.list.case" had been running for 15 min 00 s and had not ended (limit 15 min 00 s)
```

- `was next, and nothing had been reported … not even its start` means the case took the console, or every thread, as it
  began.
- `begun before it and not reported ended` lists other cases, when several ran at once: any of them may hold the lock.
  Such a pack may also have a case whose start was not printed; `one not yet reported started` lists the likely ones, and
  the thread record settles which it is.
- `it was in no case` means the hang is outside one. After the last case it is usually a thread that keeps the process
  alive, and the last case to end is named; before the first it is the pack's start-up.
- `what its threads were doing` names a file, `obj/gate-hangs/<pack>.threads.txt`: the managed stack of every thread,
  taken by `dotnet-stack` just before the pack was ended. In CI it is the job's `hung-threads-…` artefact. The case's
  own frames are in the thread that names the test assembly. Two threads each inside `Monitor.Enter` are a deadlock.
- `its threads were not recorded` gives the reason, usually no network: the tool is fetched when a hang is found.
- `it ran N case(s) and named none` is not a hang. The pack's `Program.fs` does not pass its arguments to the runner,
  so the limit could not watch it.

The proof leg (`proofs/check.ps1`, the `proofs` job) starts its differential hosts by `Gate --run <row> "<list>"` too, so
they are under the limit. It also asks each host's pack for its list of cases (`--list-tests`), directly: that runs none.

A pack started any other way is outside the limit. `TestTimeLimitTests` in the Build pack is red when a job of
`checks.yml` or `proofs.yml`, or a script such a job runs as a row, starts a pack without the driver, or when anything
but the pack host starts one in `Build.fs`. A job's `timeout-minutes` stays as the last resort, for what is not a test
case.

## `VerifyAll` builds once, then runs each pack's dll — and the build is a precondition (Phase 731)

`dotnet run --project Build.fsproj -- VerifyAll` is still the canonical invocation, but what it does underneath changed in Phase 731, in two coupled ways worth knowing before you reach for either.

**It builds once, then invokes each pack's built test dll directly (`dotnet <dll>`), rather than shelling `dotnet run --project <pack>` per pack.** The reason is a hang, not a speed-up: the `dotnet run` launch path intermittently wedges *before the suite starts* — ~0% CPU, no output, indistinguishable from a slow pack until someone gives up waiting on it. That failure mode is worse than an ordinary red, because nothing about it says which it is. Invoking the built dll has no such step. Each pack's assembly is asked of MSBuild (`-getProperty:TargetPath`) rather than assembled from a `bin/<config>/<tfm>/<name>.dll` convention, so a project that sets `AssemblyName` or a custom output path stays correct instead of failing in a way that looks like a missing pack. The child's working directory is the caller's — measured, not assumed; `dotnet run` does *not* move the child into the project directory — so a pack resolving a relative path sees exactly what it saw before. **If you add a harness that shells a test pack, invoke the dll, not `dotnet run`.**

The per-pack `PASS` / `FAIL` summary block is unchanged, and deliberately so: CI parses it and fails the job unless at least `EXPECTED_PACKS` lines report `PASS` — a floor rendered from the gate manifest (below), so adding a row moves it through `Gate --render`, never by hand. A `PENDING` line (an arm whose named input is absent) is counted in neither. The up-front build sits **outside** that aggregate — a build failure means no pack can run, so it fails the target directly rather than producing a summary about a tree that does not compile.

**The Public-API approval gate's build precondition is now enforced, and it fails once.** `Phase 175 — Public-API approval baseline` renders each packable assembly's surface from its built DLL, so a pack run against a tree whose companion `bin/` directories are empty has nothing to compare. It used to answer that with one assertion failure per unbuilt assembly — 52 of them — which reads like a catastrophic surface break and has cost at least one session a wrong diagnosis. It now resolves each DLL **when the case runs** rather than snapshotting the answer at process start, and reports a missing build as a single `the solution is built` failure naming the count, a bounded sample, and the remedy; the per-assembly cases defer to it. The pack is still red — a precondition that let the run report green would be the vacuous shape the section below exists to end. **So: `dotnet build ToolUp.Forge.sln` before running the Platform pack on its own.** Running it through `VerifyAll` needs no such care, because the target now does that build itself.

### A pack that outlasts the rest runs as shards

`VerifyAll` runs packs side by side, up to `min 4 (cores / 2)` at once (`TOOLUP_GATE_JOBS` overrides it, and
`1` runs everything one after another). A pack longer than all the others then decides how long they take, however
many run beside it. The Platform pack was that pack, so the `full` and `fast` lanes run it as three processes.

**Cases still run one at a time in each process.** The deadlock described above is why, and sharding does not touch
it: only the number of processes changes. Two consequences to write tests by:

- A list keeps its cases in one process, in order, and a `testSequencedGroup` list goes whole to one shard.
- Two lists of the pack may now run at the same moment in different processes. A process has its own environment
  variables, its own statics and its own temp root, so what they must not share is what lies outside it: a fixed port, a
  file in the repository, a database a test names itself.

| Part | Where |
|---|---|
| How many shards a row runs as | `GateManifest.shardedRows` |
| Which shard a list is in | `TestLane.Shards.assign`: the dearest list first, each to the shard with the least so far, from the costs the pack's `Program.fs` records (`recordedCosts`) and the lists' names alone |
| The pack's side | `PackEntry.runSharded`, reading `TOOLUP_TEST_SHARD=<index>/<count>` |
| The driver's side | `TestPackHost.shardSteps`, one process, temp root and test summary per shard |
| CI's side | one `verify-platform` matrix leg per shard, each running `VerifyAll --subset platform --shard <index>/<count>` |

**A new list needs nothing.** One the record does not name is taken to cost what the unmeasured ones average, and
lands in some shard. A stale record makes the shards uneven, never incomplete; re-derive it when the shards' own times
drift apart.

**What stops a list from falling between the shards.** The registration guard reads the whole pack in every shard: the
first runs its cases, so the shards' counts sum to the unsharded pack's, and the others refuse to start when one is
red. Every process refuses a division that does not hold each registered list exactly once. Each shard also writes an
account of what it registers, holds and runs, and the driver holds them together: the row is red, naming the list,
when one is in no shard or in two, when a shard wrote no account, and when the cases do not sum. A CI leg sees only its
own account, and relies on every leg dividing the same tree the same way.

The summary block, the recorded run and the row's budget still see one row: its cases are the shards' summed, and its
time is from the first shard's start to the last one's end. `--shard` is refused without `--subset`, because a whole
lane over a third of a pack would read as a full run. To reproduce one shard by hand:

```powershell
$env:TOOLUP_TEST_SHARD = '2/3'
dotnet src/ToolUp.Platform.Tests/bin/Debug/net10.0/ToolUp.Platform.Tests.dll
Remove-Item Env:TOOLUP_TEST_SHARD
```

Variables the row declares keep its shards apart while they are set, as they keep two packs apart, except the ones
`shardedRows` lists as `Shared`, which every process only reads. The `affected` and `prose` lanes run the pack in one
process: they keep a few lists by name, and each shard pays the pack's start-up again.

### A leg runs beside the packs when what it writes lets it

A leg that is not a pack (a `Body` row of the gate manifest) builds, compiles or installs in the checkout, so running it
beside the packs is safe only while nothing else touches what it writes. Each body row therefore **declares what it
writes**, in `GateManifest.bodyRows`: the trees, as repository-relative paths, outside its own temp directory. `*` is
any one path segment and `**` any number of them. `GateReconcile` and `Gate --check` are red, naming the row, for a
body row with no declaration. A row that writes nothing says so with an empty list.

The declaration also says when the row runs:

| Turn | When it runs |
|---|---|
| `beside` | Beside the packs, ahead of them, the longest row first |
| `alone` | On its own, once everything that runs beside something else has finished. For a leg of a few seconds, which a process of its own would not make shorter |
| `last` | On its own, after every other row. For a leg that reads what the others left: `GateReconcile`, whose temp check looks for the directories the run left behind |

**What keeps two rows apart.** Never at the same time: two rows whose trees overlap, and a row that writes a tree beside
a pack that reads it. A pack that reads files as they lie on disk, compiled or transpiled output included, fails when one
is rewritten or deleted under it, so it is in `GateManifest.treeWalkers` with the trees it reads. A row held back does
not hold back the rows after it.

**What a `beside` row gets.** A process of its own (`Gate --run <row>`, which writes its verdict and case count to a
file for the driver), with its own temp root, MSBuild node reuse off and the build server off. Its output is printed
whole, in the row's place, when it and every row before it have finished. What it leaves in its temp root is moved to
the run's, where the temp check reads it.

**Restore and build output.** A restore writes `obj/project.assets.json` beside every project it reaches, so a leg that
restores or builds the projects under `src/` in its own way writes a tree the other builds read. The three `beside` rows
send the output of their restores and Fable compiles to a directory of their own under `obj/`, with `ArtifactsPath`.
Only `Samples` builds on the solution build's output, and it declares that output project by project.

`TOOLUP_GATE_JOBS=1` runs every row in the manifest's order, one after another, on the console. Use it to tell a red
row from one that fails only beside another.

## The gate manifest: a new gate is a row

`GateManifest.rows` (repo root, `GateManifest.fs`, source-linked into the Build test pack) is the one statement of what the forge gate runs. A row is a `GateLeg`: its `Name` (the token in the `VerifyAll summary:` block), its `Kind` (an `ExpectoPack` project, a `Body` returning a `Verdict`, or a `Script` path), its `Lanes` (`TestLane.Lane` — a pack whose own test sources read nothing is in `pure`; every pack is in `fast`, `affected` and `full`; a row joins `preflight` only by opting in), its `Where` (`Local` under `VerifyAll`, `Ci <job>` for a `checks.yml` / `proofs.yml` job, `Release` for `publish-nuget.yml`), its `Reads` (`Tree`, `Git`, `Node`, `Browser`, `Docker`, `Network`, `Env <name>`), its measured `Budget` and its `Floor`.

Everything that used to restate the list is a render of the rows, and each render is held by a test or a `--check`:

- `BuildConfig.TestPacks` is `Gate.packs` over the `Local` pack rows; `GateReconcile` holds every test project (`*.Tests.fsproj`, or a `.Tests.` segment in the file name) to a pack row or a named exclusion (`GateReconcileTests`).
- The `pure` lane is the pack rows with `Reads = []`; `PureLaneTests` re-runs the recorded grep over each such row's sources and is red when one reads the tree.
- CI's `EXPECTED_PACKS` is `Gate.ciFloor`, the count of rows whose `Where` carries `Ci "verify-all"`; `dotnet run --project Build.fsproj -- Gate --check` refuses a drift and `Gate --render` writes it. The CI table in `CLAUDE.md` is rendered from `Where` the same way, and `GateManifestTests` holds every `checks.yml` job to a row or a named CI-only reason, and every row's job to a step that runs it.
- Each pack is launched under a scrubbed environment: every `Env` variable some other row declares and this row does not is cleared, so a pack cannot read a credential it did not name (`Gate.scrubbedFor`).
- What each `Body` row writes is `bodyRows`, and when it runs follows from it (above).
- `VerifyGate` serialises `VerifyAll` and every `Body` row that reads the tree for over a minute; its stale-holder bound is twice the full lane's summed `Budget`, never a literal. Each budget is read from `gate-timings.json` (below), or is the row's declared seed where the record has no median for it.
- `VerifyAll` prints the lane's measured duration once at the end of a run and a trailer naming the rows it did not run (`Where` without `Local`) with their reads; `VerifyGate` appends one admission record per run to `.git/fuaran-gate/verify-runs.jsonl`, and `dotnet run --project Build.fsproj -- GateTimings [--since <days>]` folds them into per-lane and per-row medians. With `--record` the fold is written to `gate-timings.json`.
- **A held count is a row in [`gate-exceptions.json`](../../gate-exceptions.json), never a literal in the build script.** When a check excuses a named number of sites in a file (the scope-literal scan's exceptions), the file, the count and the reason are a row `{ path, count, reason }` in the record's section for that gate, which `GateExceptions.fs` reads. Editing a row touches no file a build compiles, so it forces no lane: the `affected` lane selects by the graph. `GateExceptionsTests` is red for a row whose file is gone and for a count the file has outgrown; lower or delete the row in the commit that removes the sites.
- A `Floor` is applied by the fold, not the body: `AtLeast n` / `Exactly n` against the `Pass` count, `HighWater <file>` against the committed mark, `FromRegistry proofs.json` by `proofs/check.ps1`, which reads each differential host's case names from the claims registry and fails by name on a case that stops running.

`dotnet run --project Build.fsproj -- Gate --run <row>` runs one row on its own (building what it names), which is how the CI-only jobs invoke theirs and the command `gate-reads.json` gives each `ciOnly` leg. A consumer's `Build.fs` that sets `TestPacks` and calls `VerifyLeg.register` is unchanged: both are derived views onto `Gate.register`.

### Checks that run only in CI, and what to run before you push

`verify.ps1` runs the `Local` rows. A row whose `Where` names a CI job and not `Local` is not in it, so a landing gated
green locally can still turn a CI job red on `main`. Those rows are the `ciOnly` legs of
[`gate-reads.json`](../../gate-reads.json), and that list is THE list: `Gate --render` writes one leg per such row,
with the command that runs it locally (`dotnet run --project Build.fsproj -- Gate --run <leg>`) and the files it reads
beyond what every gate compiles (`ciOnlyReads` in `GateManifest.fs`). A new row of that shape appears there with no
other edit, reading `**` until its list is declared; the trailer `VerifyAll` prints at the end of every run names the
same rows. A release-only row (`SemVerBump`, `ReleaseChannel`, `PublishedPackages`) and a row with no site
(`CoreWebVitals`) are not legs, because no CI job runs them. A leg's reads let a landing say which of them a change
could have reached: a change under none of a leg's reads cannot have turned that leg red.

Before pushing, run the legs whose reads the change touches, with the leg's own command. What each needs beyond the
.NET SDK:

- `DocSnippets` compiles every in-scope documentation block, in minutes: run it when a change moves a public signature
  a block may call or edits a fenced block.
- `AI.Wire`, `AI.Wire.Fable`, `AI.Wire.Conformance` and `AI.Wire.Conformance.Fable` are the wire layer on both hosts; the Fable
  twins need Node.
- `Templates`, `PackagedModuleTemplate` and `DataPlatformTemplate` need the network, and `Templates` Node too: run
  them when a change touches the templates, the client tier or the package closure the scaffolds restore.
- `BrowserSmoke` needs Node and a browser: run it when a change touches the client tier or the HelloWorld sample.
- `PerfBudget` measures before it decides, and `Proofs` needs the pinned prover.

`spdx-headers`, `dco` and `coverage-map` have no row (`ciOnlyJobs` in `GateManifest.fs` says why): the first lints the
Fable-packed sources' headers, the second the commit messages of a PR, the third commits the coverage map on the weekly
schedule. `fantomas` runs in `verify.ps1` too. The `source-citations` job's two rows, `SourceCitations` and
`BlobResultsChecked`, are not legs: they are `Local` rows of every reading lane and of `preflight`, and the job runs them
again for its early red.

The `postgres-live` job is the other way round: its rows are `Local`, but some of their lists are armed only where a
connection variable names a PostgreSQL server (`TOOLUP_TEST_POSTGRES`, `TOOLUP_PGVECTOR_CONNECTION_STRING` and
`TOOLUP_PG_FULLTEXT_CONNECTION_STRING`). Without it each is one Pending case, so `verify.ps1` on a machine without
PostgreSQL passes them without running them. The job starts a PostgreSQL 17 service with pgvector, sets the variables
and runs every pack that reads one of them, whole, by `Gate --run <row>`. An unarmed list exits 0, so what gates is a
count for each list ([below](#a-list-that-needs-a-live-postgresql)). The job runs on every push and is not yet a
required check. Before pushing a change to a store it covers, run the same packs against a local database
(`src/FactStores/Postgres/README.md`, "Testing"). It is not a `ciOnly` leg, and neither is `cloud-parity` over the
`Cloud.Parity` row: each arms, on a row the local lane runs, what that lane leaves Pending without its variable, and
the manifest holds no mark that tells such a job from one that merely repeats a `Local` row.

### A list that needs a live PostgreSQL

Register it so that the `postgres-live` job runs it:

1. **Leave one Pending case where the list would be**, in a list of the same name, and name the variable in it:

   ```fsharp skip=fragment
   match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
   | null
   | "" -> testList "my store (live)" [ ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> () ]
   | conn -> liveTests conn // testList "my store (live)" [ … ]
   ```

   That case is how the list is found. Building the armed list must open no connection: a case does that, or a `lazy`
   the cases share.
2. **Declare the variable on the pack's row** in `GateManifest.fs`. A pack new to the job also takes
   `also (Site.Ci PostgresLiveJob)`, an `Invoke-LivePack Gate --run <row>` line in the job, and a `Gate --render`.
3. **Add the list's line to `LIVE_LISTS`** in the job: its floor, the row, and the list's full name as
   `dotnet <the pack's dll> --list-tests` prints it. The floor is the number of cases the list holds when armed.

`GateManifestTests` asks each built pack for its cases, unarmed and armed, and is red when a list the job's variables
arm has no line, when the job does not run a pack that reads one or runs only part of it, and when a floor is over the
list's count or more than a tenth of it (rounded up) below. So a growing list asks for its floor to be raised, and
removing cases asks for it to be lowered in the same change. A list that also names a variable the job does not set is a
measurement run by hand, and needs no line.

## The citable gate: a `checks` run on the head that lands

A landing cites ONE full gate run, over the exact head that lands. A run over an earlier head, or over `main` before
the branch was merged into it, is not evidence about the tree being pushed. Two runs qualify.

1. **The `checks` workflow, dispatched on the branch about to land**, with every job green on that head:

   ```powershell
   gh workflow run checks.yml --ref <branch>
   gh run list --workflow checks.yml --branch <branch> --limit 1   # the run whose head is the branch's head
   ```

   This is the first choice. Four parallel jobs (`verify-platform`, itself one matrix leg per shard, `verify-packs`,
   `verify-samples`, and `verify-cobuild`) run `VerifyAll --subset <name>` over a partition of every `Local` row of the full lane,
   aggregated under the single required `verify-all` check, and the jobs beside them run the record's `ciOnly` legs,
   so a green run covers more than the local full lane does. It runs on hosted runners, not on the machine that does
   the work, so it holds no local gate, and the workflow's concurrency group keys on the ref, so two branches gated at
   once run side by side and never cancel each other. A newer run on the SAME branch cancels the older one, and a
   cancelled run is red, never green. A run on `main` is never cancelled by a later push: each runs to completion, so
   every landed commit has its own verdict. When a landing pushes to `main` with the exact git tree (`HEAD^{tree}`)
   already covered by a green branch run whose required gating jobs all executed and passed, `gate-check` skips the
   duplicate jobs on the `push` run so a landing pays for the checks once; unmatched trees, `pull_request`,
   `workflow_dispatch`, `schedule`, and API lookup errors fail closed and run every job. A dispatched run deploys and
   publishes nothing; the trigger's comment in `checks.yml` pins why.
2. **The local full lane**, `pwsh ./verify.ps1` with `TOOLUP_TEST_LANE` unset. It is the fallback, for three cases:
   - **CI cannot be asked**: an Actions outage, a runner queue that does not move, or a branch the workflow cannot
     be dispatched on.
   - **The change edits `.github/workflows/**`.** A dispatched run executes the branch's own copy of the workflow,
     so a change to the workflow would be judged by the workflow it changes. Run the local full lane, and the
     dispatched run too.
   - **The change's subject is Windows-specific behaviour** (below). Run the local full lane on Windows as well as
     the dispatched run.

A landing on the local full lane did not run the record's `ciOnly` legs, and says so: it names each leg as not gated,
and the legs whose reads cover a path the change touches as not gated and touched. A dispatched `checks` run did run
them. Neither selected lane (`fast`, `affected`, `preflight`, `prose`) is citable, whichever machine runs it.

**What it costs.** Before the split, the monolithic `verify-all` job was the long pole of every run: measured over
the 88 green non-schedule runs from 2026-12-12 to 2026-12-20 (`gh run list --workflow checks.yml`, then each run's
jobs), its median was 54.0 minutes, 95th percentile 66.3, longest 67.0, and three more runs were killed even at the
90-minute timeout (`Samples` ~15.6m, `Platform` ~14.5m, `FuaranPublishedConsumerBuild` ~7.3m, `ClientTier` ~5.0m, plus
a 14.1m solution build on a slow runner). Splitting `VerifyAll` into four parallel subset jobs puts each job well
inside a 30-minute median target: `verify-platform` (~23m expected median as one leg, before it became one leg per
shard of the pack, each with the same build and a share of the lists; 60m timeout), `verify-packs` (~18m expected
median, 60m timeout), `verify-samples` (~13m expected median, 45m timeout, no solution build), and `verify-cobuild`
(~10m expected median, 45m timeout, no solution build), with the remaining jobs all under 15 minutes at the median
(`templates` 14.8m, `perf-budget` 10.3m, `postgres-live` 9.8m, `doc-snippets` 9.6m, `browser-smoke` 8.2m, `fable-tier`
5.1m). The local full lane's figure is in `gate-timings.json`, and it holds the machine for all of it. Every job keeps
a finite `timeout-minutes` bound so a hang still fails loudly.

### CI runs on Linux only: what the citable gate does not cover

Every job in `checks.yml` runs on `ubuntu-latest`. No `windows-latest` leg is added for the citable gate, for three
reasons:

- **Time.** The citable run's wall clock is the landing's wait. A hosted Windows runner takes roughly twice as long,
  so a Windows `verify-all` would be near two hours, past the job's timeout, and would double every landing's wait.
- **The job is not portable as written.** Its `run:` steps are written for `bash`, and it pre-pulls a Linux
  container image; the `cloud-parity` job boots a Linux emulator with `docker compose`. Hosted Windows runners run
  neither. A Windows leg is its own
  piece of work, not a `runs-on` line.
- **Linux is where the shipped defects were found.** Running the suite on Linux exposed two defects in shipped SDK
  code that the Windows machines had never shown (a blob listing that returned the OS path separator, and a missing
  native asset for `linux-x64`), and Linux is what a deployed container runs.

What the citable gate therefore no longer covers, and what still does:

| Windows-only behaviour | Example | Still covered by |
|---|---|---|
| Path shape | `\` separators, drive letters, case-insensitive names, the 260-character path limit (past it `fsc` writes no assembly and reports no error) | the author's own build and lanes on Windows before the push |
| File semantics | a rename or delete over a file another process holds open; locked `bin/` directories | the same, and the local full lane where the change is about it |
| Line endings | a working copy checked out with CRLF | `.gitattributes` pins `eol=lf`, so a Windows checkout holds the bytes CI tests; a file written at run time is the gap |
| The PowerShell scripts | `verify.ps1` and the `dev-scripts/*.ps1` launchers under Windows | running them, which every local lane does |

So a change whose subject is one of these rows runs the local full lane on Windows before it lands, in addition to
the dispatched run. A Windows leg, if one is ever added, belongs on the weekly schedule, off the landing's path.

## The `preflight` lane: the gate's cheap reds, in minutes

`TOOLUP_TEST_LANE=preflight` runs the checks that make a full lane red in seconds to minutes, and no behavioural
test pack. It is for two moments: before a push, and before a landing claims the full lane. A full lane is the
better part of an hour and holds the machine's gate for all of it, so a red the pre-flight would have named in
minutes costs that hour and every run queued behind it.

```powershell
$env:TOOLUP_TEST_LANE='preflight'; pwsh ./verify.ps1
Remove-Item Env:TOOLUP_TEST_LANE
```

What it runs, in order:

1. `verify.ps1`'s own steps, which every lane runs: the tool restore, `fantomas --check`, the SPDX header check and
   the solution build.
2. The rows of `GateManifest.rows` that carry `preflight`: `Platform.PublicApi` (the public-API baseline check, a
   one-list pack over every packable project's built surface), `Platform.Build` (the gate-manifest, doc-gate,
   release-note, and architecture-lint checks), `GateReconcile` (with the temp hygiene check),
   `ClientTier` (the client tier's Fable compile and its `node:test` run), `Analyzers`, `ScopeLiterals`,
   `ServiceConfigFold`, `DeprecatedNavGroupFallback`, `FuaranOneVersionPerFamily`, `SourceCitations` (every comment's API citation
   resolves against `api-baselines/`) and `BlobResultsChecked` (no production line discards a blob write's or delete's
   result; the rule: [`storage-write-results.md`](storage-write-results.md)).

A row joins the lane by `preflight` in the manifest, and only when it is minutes or less on its own, reads nothing
beyond the tree, git and the Node toolchain, and is a check rather than a behavioural suite. `Samples` stays out
(about ten minutes on its own), and so does `FuaranPublishedConsumerBuild` (it restores from the network). Every row in the lane is a
row the full lane and CI's `verify-all` job already run, so the lane cannot drift from them: it selects rows, it
does not restate them. The packs it runs (`Platform.PublicApi` and `Platform.Build`) run whole.

**It is never citable as the gate.** A green pre-flight says the cheap checks pass; it says nothing about the
behavioural packs, which are where most of the full lane's time goes. A ship cites `full`, run through the queue on
the folded tree, as before. The pre-flight is advisory in the way `fast` is: it saves a lane, it does not replace
one.

Like every lane, it runs under `VerifyGate`'s mutex, so on a machine where a full lane is running it waits for that
lane. The measurements the lane was sized from, and the share of past reds it would have caught:
[`docs/migrations/1394-preflight-lane.md`](../migrations/1394-preflight-lane.md).

## The `prose` lane: a change to the documents, in minutes

`TOOLUP_TEST_LANE=prose` runs what a commit that changes only forge's prose can turn red, and nothing else. The
paths it covers are `GateManifest.proseCovers`: `docs/**`, `release-notes/**` and the root `README.md`,
`CHANGELOG.md`, `CLAUDE.md`, `CONTRIBUTING.md`, `SECURITY.md` and `DRAFT-NOTES.md`. `samples/**` is not one, because the `Samples` leg builds
every sample from it.

```powershell
$env:TOOLUP_TEST_LANE='prose'; pwsh ./verify.ps1
Remove-Item Env:TOOLUP_TEST_LANE
```

What it runs:

1. `verify.ps1`'s own steps, which every lane runs. The build packs the root `README.md` beside every project.
2. The rows that carry `prose` in the manifest. `Platform.Build` and the `FuaranOneVersionPerFamily` leg run whole. `Platform` and
   `Platform.Remoting` run only their lists in `TestLane.Lists.proseNames`, selected the way the `affected` lane
   selects: the generated-reference checks (`AuditEventRegistryTests`, `ConfigReferenceTests`,
   `TrustBoundaryTests`), the cross-runtime drivers under `docs/interplatform/cross-runtime/`, the RAG API reference
   (`SparseIndexCompositionTests`) and the publication-boundary
   sweep (`OpenCoreVocabularyNeutralityTests`), which reads every file it reads in the full lane.

**It refuses a change it does not cover.** Before any row runs, `VerifyAll` reads the change since the merge base
with `TOOLUP_PROSE_BASE` (`origin/main` when unset), committed or not, and exits 2 naming each path that is a .NET
default input (any `.fs`, project or build file, wherever it sits) or that sits under a `reads` entry the lane does
not cover. A path under nothing the gate reads is gate-inert and does not refuse it. So a green `prose` run is a
claim about a documents-only change, and never about code.

**The lane is sound only while its declarations are true, and the gate checks them.** `GateManifest.proseFindings`
(in `GateReconcile` and `Gate --check`) is red when a row outside the lane, or a list of a Platform pack the lane
does not keep, reads a path the lane covers. `GateReadsCensusTests` runs the census at list level: a source of the
Platform family that names a covered file must belong to a list the lane keeps, or be a reviewed non-reader with
its reason. A test that opens a document through a path held in data is outside what the census sees, as it is for
`reads`.

**What it costs.** Measured once: about four and a half minutes on a built tree (`VerifyAll` two and a half), and
about 25 minutes on the first run after a commit, because the SDK stamps the commit's hash into every assembly and
the build step rebuilds the solution in every lane. The full lane's median is 57 minutes.

**It is not citable as the gate yet.** It becomes the citable gate for a prose-only commit only when the landing
tooling admits a selected lane under a declared policy. Until then a ship cites `full`. `gate-reads.json` already
says what the lane covers and runs (`lanes`), in the field that policy will read — and `tools/select-tests.ps1` reads
that same rendered `lanes` entry so any selected-lane run over a change touching a covered document runs every unit of
the `prose` lane (`source: "lane"`). The measured cost, the table of
what opens each prose path and the move: [`docs/migrations/1395-prose-lane.md`](../migrations/1395-prose-lane.md).

## What the gate costs: `gate-timings.json`

How long the gate takes is a committed record, not a figure to quote: read `gate-timings.json` at the repository root.
It is the fold of the admission journal, one section per machine under `sections`, keyed by the machine's label. A
section states its window (`since`, `until`) and the runs it folds. Per lane it gives, over the green `VerifyAll` runs,
the median and p90 wall clock and beside them `body`, the median and p90 of the run under the gate, each with the
number of runs it covers (`runs`, `body.runs`). Per row it gives the median seconds over the green full-lane runs. A
run is green when its exit code is 0 and no leg failed. The top-level `since`, `until`, `runs`, `lanes` and `rows` copy
the section `primary` names: the one with the most green full-lane runs, then the newest `until`, then the first
label.

Which figure to read:

- **To plan how long a landing holds the machine, read a lane's `median` and `p90` when the lane carries `body`.** They
  are `wallSeconds`, from the run's `startedAt` to its `endedAt`: the admission wait and every leg, and, when the
  launcher set `TOOLUP_VERIFY_STARTED_AT`, its restore, format check and solution build too. Without the stamp the
  clock starts with the `VerifyAll` process, so those earlier steps are not in it. They fold only the runs whose
  journal line records a wall clock.
- **To compare a lane with its rows, read `body`.** It is `elapsedSeconds`, which is what the row medians sum to.
- **A lane without `body` has no run that recorded a wall clock**, and its `median` and `p90` are the body.
- **A row's budget is always a body figure.** The stale-holder bound sums row medians and never a lane figure.

- **CI median beside the local one.** `gate-timings.json` folds local machine runs only (on the primary recorded
  machine `5f242ccc`, the full lane's median is 42.5 minutes wall / 37.4 minutes body; on `22eb0586`, 37.8 minutes
  wall / 34.4 minutes body). Read CI job medians from `gh run list --workflow checks.yml` beside it: over the 88 green
  non-schedule runs from 2026-12-12 to 2026-12-20, the pre-split monolithic `verify-all` job had a CI median of
  54.0 minutes (p95 66.3 minutes) and the other long CI jobs had medians of 14.8m (`templates`), 10.3m (`perf-budget`),
  9.8m (`postgres-live`), 9.6m (`doc-snippets`), 8.2m (`browser-smoke`), and 5.1m (`fable-tier`). With `VerifyAll`
  split into four parallel subset jobs (`verify-platform`, `verify-packs`, `verify-samples`, `verify-cobuild`), the
  critical-path CI median drops to ~23 minutes (`verify-platform`, before it ran one leg per shard) while the local full lane runs all 64 rows
  unchanged in one `VerifyAll` pass.
- `dotnet run --project Build.fsproj -- GateTimings --record` writes it. The window is seven days (`--since <days>`
  widens it) ending at the newest recorded run, so the same journal folds to the same record whenever it is folded. A
  re-fold that would change nothing but `foldedAt` leaves the file alone, which makes a second `--record` over the same
  journal a no-op diff. A journal with no runs writes nothing and says so.
- **A run of part of a lane is in no median.** `VerifyAll --subset <name>`, with `--shard` or without, is journalled
  with a `subset` (and `shard`) field beside its lane. `--record` folds no lane or row from such a line, and
  `GateTimings` lists it under a lane name of its own.
- A row's `Budget` in `GateManifest.rows` is its seed. `GateManifest.withRecordedBudgets` replaces it with the median of
  the section the machine reads (its own, else the primary), and `budgetSource` says which one a row carries. `VerifyGate` reads the derived budgets, so the stale-holder
  bound sums the same figures the planning tooling reads.
- `GateReconcile` and `Gate --check` are red when the chosen section measures a row `VerifyAll` does not run in the
  full lane, or when a row it runs has neither a median there nor a seed. They warn when that section's window ended
  more than 14 days ago, and when another section measures a row the manifest no longer runs. Every finding names the
  section it read. `--record` refuses to write a record that would fail that check.
- The record is in `gate-reads.json`'s `notRead`, so a commit carrying only it is gate-inert. The close-out of a series
  of landings runs `GateTimings --record` and commits `gate-timings.json` by name.
- Never edit it by hand. A row added to the manifest needs a seed until a recorded run measures it.

The journal lives under one clone's git directory, so a fold reads one machine's runs. `--record` rewrites only the
folding machine's section and keeps every other byte for byte, and drops a section whose window ended more than 60
days before the newest section's, saying so. `machines` lists the sections. Machines are hashed
labels (the first eight hex digits of the SHA-256 of the upper-cased host name), never host names: the journal is
machine-local, the record is published.

A change to the journal line is tested through `VerifyGate.journalled`, the seam `VerifyGate.around` runs every gated
target through. It takes the journal directory, the legs the run recorded and the lock's name: the driver passes the
clone's common git directory, `Gate.lastRun` and the named mutex; a test passes a scratch directory, legs of its own
and a minted name, so it never contends for the gate the `VerifyAll` running it holds. The driver also passes the
run's start, and a test passes a start of its own. The record is built in that one place, and `VerifyGateTests` asserts
on the line it journals (the exit a returned or thrown failure records, a failed leg under `exit 0` that is not green at
fold, the admission names the fold reads, a wall clock never below the body), never on a hand-written fixture.

## What the gate reads: `gate-reads.json`, and what belongs in `reads` versus `notRead`

`gate-reads.json` at the repository root says which NON-CODE files the gate reads. The landing tooling treats the
.NET default (sources, tests, proofs, every build and project file, the solution's project directories, the
formatter's configuration and `verify.ps1`) plus the record's `reads` as the gate's inputs, and everything outside the
union as gate-inert: a commit on `main` touching only gate-inert files is crossed by a landing without a re-gate.
The record is **generated**. `GateManifest.fs` declares it (`stepReads` for `verify.ps1`'s own steps, `rowReads` per
row, `ciOnlyReads` per CI-only leg), with `notRead` and `notBuilt` read from `gate-exceptions.json` (see the gate's held
lists, below), `dotnet run --project Build.fsproj -- Gate --render` writes it, and `Gate --check` and the
`GateReconcile` row are red when the committed file is not the render. Never edit the JSON by hand.

**A path belongs in `reads` when the gate `verify.ps1` runs opens it.** That means one of its own steps (the root
`dotnet-tools.json` for the tool restore), a project item the build copies or embeds (`perf-budgets.json`, which the
Build pack copies into its output), or a file a row's sources open from the real repository (`api-baselines/**`,
`CHANGELOG.md`, the docs and samples the publication-boundary sweep reads). Declare it on the row whose sources open
it. That row must read the tree (`Input.Tree` in its `Reads`) and must be a row `VerifyAll` runs in the full lane.
Name a directory with `**` when the row walks it. Do not list files one by one under a directory the row walks.
Count an existence check as a read. Deleting the file changes the verdict.

**A path belongs in `notRead` only when the census names it and the gate does not open it**, each with its reason:
a fixture literal that shares the file's name (a test writing `README.md` into a temp directory), a file a target
writes but no leg reads (`THIRD_PARTY_NOTICES.md`), or a file only a CI-only row reads (`docs-snippets/corpus-floor.txt`,
the `doc-snippets` job). A CI-only row is not the gate a landing re-runs, so its reads never go in `reads`: they go in
`notRead` for the census, and in the row's `ciOnlyReads` entry, which the record renders as that `ciOnly` leg's
`reads`. A `notRead` entry whose reason says a CI job reads the path (the word `CI`, as a word, in its reason) must be
covered by some leg's `reads`, or a landing could not say which check it did not run; `GateReadsCensusTests` holds
that over the committed record. A `notRead` entry never widens the inert set. It only settles a census finding, and an
entry that settles nothing is itself red.

**A `ciOnly` leg's reads are its own inputs**: the files only that leg opens (its project and what the project
includes, its harness, corpus, floor file, script, and the documents or scaffolds it walks), not the SDK sources
every gate compiles. The census sees a pack leg's project file and the files it includes, and a script leg's script,
and fails for one its reads omit. A `Body` leg's code sits in `Build.fs` among every other target's, so the census
cannot attribute a literal to it, and its list is reviewed by hand. A key of `ciOnlyReads` that names no leg is a
finding of `Gate --check`.

**The census is static and over-reports on purpose** (`GateReadsCensusTests`, registered under the `Gate.reconcile`
list). It names a tracked file outside the default in two cases. A source that reaches the repository (it mentions a
root locator, or is a root driver file or a `ToolUp.Platform.Build` source) carries a literal equal to the file's name
or path, or a `Path.Combine(<locator>, ...)` prefix of it. Or a project, props or targets file outside `templates/`
carries an item that resolves to it. Every named file must be covered by `reads` or `notRead`. The census cannot see
a path assembled with no literal naming it, or a reference held in data. When a test opens such a file, add it to
`reads` by hand. That is what the record exists to say.

**No row sweeps the whole tracked set.** A row that did would record `**`, which leaves nothing inert. The
publication-boundary sweep (`OpenCoreVocabularyNeutralityTests`) reads a declared surface: `docs/**`, `samples/**`,
the root README, CONTRIBUTING and SECURITY, and the packable projects' sources and READMEs under `src/`. So `docs/**` is
a gate input, and a docs-only commit still re-gates. That is the honest answer while the sweep scans docs. The fitness
sweeps enumerate the checkout with `git ls-files --exclude-standard` and open only code-shaped files. They read every
`.gitignore`, which is why `.gitignore` and `**/.gitignore` are in `reads`. Background and the census's red run:
[`docs/migrations/1208-gate-reads.md`](../migrations/1208-gate-reads.md).

## The gate's held lists: `gate-exceptions.json` and `sample-exclusions.json`

Every list the gate holds as an allowance or an exclusion is a hand-kept record at the repository root, never a
literal in a gate source. Adding or removing a row is a commit that touches no `.fs` file, and the record's
`records` entry in `gate-reads.json` names the legs that read the file, which are what such a commit costs.
`GateExceptions.fs` reads both records. Each has a `kind`, an optional `_` note and a `gates` object of sections, and
each row takes its section's shape (`GateExceptions.shapes`). Paths are repo-relative with forward slashes.

| Record | Section | Row | What a row says |
|---|---|---|---|
| `gate-exceptions.json` | `VerifyScopeLiterals` | `{ path, count, reason }` | the file may hold `count` scope-container literals |
| `gate-exceptions.json` | `VerifyBlobDownloads` | `{ path, role, reason }` | the server-tier file calls `IBlobStorage.Download`: `role` is `home` (it reads blobs by design) or `allowed` (still to move onto the document store) |
| `gate-exceptions.json` | `TempHygiene` | `{ family, reason }` | a full run may leave this fixture family's directories behind |
| `gate-exceptions.json` | `GateReconcile` | `{ path, reason }` | the test project is deliberately not a pack row (read as `GateManifest.exclusions`) |
| `gate-exceptions.json` | `notRead` | `{ path, reason }` | the reads census names the file and the gate does not open it |
| `gate-exceptions.json` | `notBuilt` | `{ path, reason }` | the gate deliberately does not build the project; a row naming a `GateReconcile` project leaves `reason` out and takes that one |
| `sample-exclusions.json` | `VerifySamples` | `{ path, reason }` | the sample is deliberately not built (read as `SampleGate.excluded`) |

`gate-exceptions.json` is read by the `GateReconcile` and `ScopeLiterals` legs and the `Platform.Build` pack, about
twenty seconds together. The sample exclusions are a record of their own because the `Samples` leg alone reads them,
and it is the costliest local leg: kept in `gate-exceptions.json`, every row there would cost it too.

**To add a row**, add it to its section and commit. A row with a member its shape does not have, a missing `reason`,
a `role` outside the section's roles, a key named twice, or a section the reader does not know is refused, and the
refusal names the file, the section and the row (`gate-exceptions.json: VerifyBlobDownloads row 3 has no reason`).
A record that is missing or does not parse is red at the `GateReconcile` leg and at `Gate --check`, and each check
that reads it fails rather than reading an empty list. After a `notRead` or `notBuilt` edit, run
`dotnet run --project Build.fsproj -- Gate --render`, because `gate-reads.json` renders those two sections. The
allowances only shrink. A `VerifyBlobDownloads` row whose file no longer calls `Download`, and a `TempHygiene` row
whose family a full run did not leave behind, are red until the row is deleted. `GateExceptionsTests` holds each
record's round trip through `GateExceptions.render`, the refusals, and the red of a row removed while a check still
needs it.

**A new held list** is a new section: add its name and shape to `GateExceptions.shapes` (a section a new gate alone
reads, and that costs a slow leg, may be a sibling record instead, as the sample exclusions are), add the record to
the reading row's `rowReads` in `GateManifest.fs`, and add a sibling record's file to `GateManifest.records`.

## The Platform family: one pack per server part

The Platform test pack is partitioned the way the server tier is: one pack per part, each a row of the gate manifest,
each referencing only its part's closure.

| Row | Project | Holds |
|---|---|---|
| `Platform.Remoting` | `src/ToolUp.Platform.Tests.Remoting/` | the lists that reach the Remoting part and no later one, and the lists that reach no server part |
| `Platform.Infra` | `src/ToolUp.Platform.Tests.Infra/` | the lists that reach the Infra part and no later one |
| `Platform.Config` | `src/ToolUp.Platform.Tests.Config/` | the lists that reach the Config part and no later one |
| `Platform.Scope` | `src/ToolUp.Platform.Tests.Scope/` | the lists that reach the Scope part and no later one |
| `Platform.Jobs` | `src/ToolUp.Platform.Tests.Jobs/` | the lists that reach the Jobs part and no later one |
| `Platform.Audit` | `src/ToolUp.Platform.Tests.Audit/` | the lists that reach the Audit part and no later one |
| `Platform` | `src/ToolUp.Platform.Tests/` | the residue: the lists that reach the umbrella (Compose, Lifecycle, Files) or a core tier built on it |
| `Platform.PublicApi` | `src/ToolUp.Platform.Tests.PublicApi/` | the public-API approval gate, built over every packable project |

**What the `Platform.PublicApi` pack prints while it runs.** One line per packable assembly, as that assembly's case
starts, on the pack's console output (written with `eprintfn`; a scoped run showed it among the console lines): `[public-api 17/192] ToolUp.Platform.Core` reads "the 17th case to start, of 192 packable
assemblies". The index is the START order, so a run whose cases overlap can print the lines out of numeric
order, and a line says a case began, not that it passed. A pack that has printed no new line for several minutes is
stuck or starved; one that is still printing lines is working, and a full run takes tens of minutes when the
machine is contended. A case whose assembly is not built still announces itself and then defers to the solution-built
precondition. The gate's tally never reads these lines: it comes from the structured JUnit summary, so the lines
cannot move a count.

**Why `Platform.PublicApi` indexes primary project outputs rather than scanning every `bin/` copy.** After a full
solution build, `Exe` and test projects leave more than six thousand copied `.dll` files (including satellite
`*.resources.dll` folders and `runtimes/` native binaries) across `src/**/bin/<config>/net10.0/`. Opening those freshly
written copies serially with `AssemblyName.GetAssemblyName` blocks the single test thread in real-time antivirus
scanning on Windows (`165.8 s` cold versus `9.6 s` warm in `Platform.PublicApi`, and `255.8 s` cold versus `25.8 s` warm
in `Platform` under `prose` via `BaselineMergeDriverTests`). `src/ToolUp.Platform.Tests/Contracts/PublicApiApproval.fs`
therefore builds its shared resolver pool from each `src/` project's single primary output path
(`<projDir>/bin/<config>/net10.0/<AssemblyName>.dll`, checked with `File.Exists` without reading PE headers) and resolves
third-party NuGet assemblies per target from `<name>.deps.json` against the warm NuGet package cache, cutting cold
post-rebuild runs to `6.6 s` for `Platform.PublicApi` (`4.7 s` warm) and `29.4 s` for `Platform` under `prose` (`23.3 s`
warm).

**What the residue pack's startup set costs.** Launching `src/ToolUp.Platform.Tests/` takes about `2.1 s` warm (`7.7 s`
cold) to initialise its registered test tree before lane filtering, so pack startup itself is not a multi-minute cost.
Its `test-coverage-map.json` startup set is still wide (`971` files, `392` of them non-test SDK sources) because an F#
executable initialises top-level module bindings when `src/ToolUp.Platform.Tests/Program.fs` and the physical-identity
registration guard evaluate every `[<Tests>]` list. Narrowing that startup set — to shrink `Select`'s derived blast
radius rather than process startup time — requires lazy list thunks (`unit -> Test`), metadata-only registration
checking, and moving module-level SDK fixtures inside test bodies across the residue pack's modules.

`src/ToolUp.Platform.Tests.Support/` is the harness every member references (the lane filter, the registration guard,
the corpus anchor, the shared entry point `PackEntry.run`). It holds no cases and is a named exclusion. The suite
consuming `ToolUp.Platform.Testing` (Phase 1100) absorbs it.

The rules for a new list or a new test file:

- **The test sources stay under `src/ToolUp.Platform.Tests/`.** Each member compiles its files from there, as each
  server part compiles its sources from the umbrella's folder. Which pack a file is in is read from the project files,
  not its folder. Companion packs and `Build.fsproj` source-link files from there, so the paths do not move.
- **A list goes to the latest part its test file reaches.** That is the latest part whose assembly it uses a symbol
  of, or names in a string literal (a runtime load, or a scan of that part's sources). A file that uses another test
  file's symbols reaches what that file reaches. A `[<Tests>]`-bearing file used by a file of a later pack moves to
  that pack. A file without bindings that two packs use is compiled by both. A list that reaches the umbrella or a
  core tier built on it stays in the residue. No member references a companion: that is the next section.
- **In the residue, `ToolUp.Platform.Tests`, a new test file is the whole change.** The project file finds sources by
  glob and `Program.fs` finds the lists they hold (`PackEntry.withDiscovered`): every public `Test` value the assembly
  has, in name order, that is not part of another. So write the file, bind its list at the top level of its module
  (`let tests = testList …`), and touch neither shared file. Two changes that each add a test file have no file in
  common. Three cases do need a row, and the comments beside the rows say so:
  - a source **another** file uses is named in the project file, above the glob, because F# compiles in order;
  - a list that must share a lock with others, or a contract applied to arguments in `Program.fs`, is named there. Bind
    a contract in the file that tests the implementation instead (`let tests = IWidgetContract.tests "MyWidget" create`)
    and nothing is named;
  - a test file compiled here only for its fixtures, whose lists another pack runs, is in `runElsewhere`.
- **In a part pack, name the file in its project and the list in its `Program.fs`.** The residue's glob leaves out every
  source a part pack's project file names, so the lists run once. The registration guard sweeps the part pack's
  assembly, so a list registered in the wrong member is red in the right one.
- **Name or annotate a list so that text shows it is one.** The affected-lane selector reads the residue's lists off the
  sources, before anything is built: a binding annotated `: Test`, attributed `[<Tests>]`, starting with a `testList`
  expression, or named `…tests`. The `discovered lists` case is red when that reading and the pack's own discovery
  differ, and names the binding.
- **An `open` of a part the file does not use does not compile** in a pack that does not reference the part. Remove
  it: the partition removed every such open it exposed.
- **Internals.** A member that reads a part's internals needs that part to grant `InternalsVisibleTo` to the member's
  assembly. Build the part clean once after adding the grant.

The map of every list to its pack, with the reach that placed it:
[`docs/migrations/1194-platform-pack-partition.md`](../migrations/1194-platform-pack-partition.md).

## `[<Tests>]` alone does not run a test list — register it (Phase 722)

`ToolUp.Platform.Tests` finds its own lists, attributed or not (above), and carries this guard as a check on that. Every other pack registers: these packs do **not** use Expecto's `[<Tests>]` auto-discovery. Each `Program.fs` calls `runTestsWithCLIArgs` over an explicitly-enumerated list, so the attribute is decoration: a new `[<Tests>]`-attributed binding that is not appended to that list **compiles, is attributed exactly like every other, and silently never runs** — and the pack reports its usual green with a total nobody reads as suspicious. Phase 634 hit this: its first full-pack run reported `7,045 passed / 0 failed` having executed none of its seven new cases, and it was caught only by probing `--list-tests`. **So: append every new list to the pack's own list in `Program.fs`, and confirm with `--list-tests` (or the run's case count) before trusting a green.** A filtered run is worse, not better — Expecto's `--filter` joins the test path with `.` and reports `Success!` when it matched nothing.

Since Phase 722 the omission is loud rather than silent. Every pack with this shape appends `TestRegistrationGuard` (source-linked from `src/ToolUp.Platform.Tests/Support/TestRegistrationGuard.fs`) to its own list:

```fsharp skip=fragment
let private registeredTests =
    testList "ToolUp.Example.Tests" [ FooTests.tests; BarTests.tests ]

let allTests =
    TestRegistrationGuard.withGuard (Assembly.GetExecutingAssembly()) 2 registeredTests
```

The guard adds three cases: the **subset check** (every `[<Tests>]`-attributed binding reflection finds in the assembly appears somewhere in the registered tree, failing by name), a **non-vacuity floor** on how many bindings the sweep found (so a sweep that has gone blind cannot satisfy the subset check over the empty set — the same reason `VerifyClientTier` asserts a TAP case floor rather than reading `node --test`'s exit code), and a **falsifier** that runs the comparison over a deliberately-omitted binding and asserts it goes red, paired with the control that it falls silent once that binding is registered. Comparison is by physical identity, not by label, so an unrelated nested test name cannot silence a real omission; wrapping a registered list (`testSequencedGroup`, `testList`) keeps its children's references and is fine.

A binding that genuinely must not run in the .NET pack — the standing case is a client-tier list whose module body touches Fable `importDefault` dummy code — is declared as a `TestRegistrationGuard.Exemption` with its reason and passed to `withGuardExempting`. The declaration is data the guard reads, not prose beside the list: an exemption naming a binding the assembly no longer carries, or one the pack has since registered, **fails the guard** rather than quietly excusing something.

Three packs (`ToolUp.Stripe.Tests`, `ToolUp.Voice.Tests`, `ToolUp.Cloud.Parity.Tests`) call `runTestsInAssemblyWithCLIArgs` instead — real auto-discovery, where `[<Tests>]` **is** sufficient and this whole class cannot arise. They carry no guard, deliberately. The client-tier Fable harness is a different runner again; its floor lives in `VerifyClientTier`.

## A companion's tests live in its own pack

A case belongs in a **companion pack** (`src/<Family>/ToolUp.<Family>.Tests/`, one per companion family of `version-groups.json`) when
the companion's own assembly is what it exercises. Examples are a sink's wire format, a backend's binding of the SDK
contract pack, a provider's configuration parsing, and a live arm against the real service. A case stays in
**`ToolUp.Platform.Tests`** when its subject is the core. That covers the SDK's contract packs themselves (the laws, under
`Contracts/`, with their self-tests against the in-tree defaults), the cases over the core's own implementations, and
an integration whose subject is a core tier, over a fake (the next section). No source under `src/ToolUp.Platform.Tests/`
opens a companion's namespace, and no Platform pack references a companion project. The one exception is
`Platform.PublicApi`, which builds every packable project to render its surface and compiles against none of them. A
companion pack references its family, the substrate, and whatever the contract packs and harnesses it hosts need.

Mechanics, all held by a gate:

- **Contracts are source-linked, not copied.** `<Compile Include="..\..\ToolUp.Platform.Tests\Contracts\IXContract.fs"
  Link="Contracts\IXContract.fs" />` compiles the one copy of the laws into the companion pack. A copy under any
  `Contracts/` directory is compared with its source up to the self-test boundary by the Build pack's `vendored contract
  copies` list. A copy with no registered boundary fails it, and the remedy named is the link.
- **A source-linked file that carries a `[<Tests>]` binding is exempted by name** (`withGuardExempting`). It is linked
  for its fixtures, and its cases are the Platform pack's.
- **Internals.** A case that reads an `internal` needs the owning assembly to grant `InternalsVisibleTo` to the pack. The
  server tier's parts grant each companion pack that needs it, beside `ToolUp.DataSources.Tests`. A grant does not move
  the granting assembly's reference assembly, so build that assembly clean once after adding one.
- **Live backends are env-gated**: Pending (a `skiptest` naming the variable) without the variable, never Failed. The pack's
  gate-manifest row declares the variable, because `VerifyAll` clears every other row's variables for each pack.
- **One row per pack** in `GateManifest.fs`. `Gate --render` moves `EXPECTED_PACKS` and the CI table, and `GateReconcile`
  is red for a test project with no row.
- **The pack's directory ends in `.Tests`** (`src/<Family>/ToolUp.<Family>.Tests/`). The tree scans that hold production
  code to a rule exclude test code by that path segment: the analyzer inventory's `segmentSuffix` and
  `VerifyScopeLiterals`. A pack under a directory named plain `Tests` reads to them as production code, and both legs
  go red on the moved fixtures.

Where each file went: [`docs/migrations/1197-companion-test-packs.md`](../migrations/1197-companion-test-packs.md) for the
first eleven families, and
[`docs/migrations/1205-companion-packs-the-remainder.md`](../migrations/1205-companion-packs-the-remainder.md) for the rest.

### A core case that needs a backend takes a fake

A case whose subject is the core sometimes needs something a companion supplies: a signed-in reader, an embedder, an
audit ledger, a model fit. **It takes a fake, never the companion.** A companion reference in the Platform pack makes
every core change build that companion, and makes the companion's defect read as the core's.

- **Look for the fake first**: `ToolUp.Platform.Testing`'s doubles (the table above), then the Platform pack's own
  `Support/`. `FakeSignIn` signs in a declared person, `FakeAuditLedger` chains and signs rows, `FakeFitProvider` answers
  every fit, `FakeEmbedders` hold a vocabulary, and `ProviderOAuthTestSupport.vendor` is an OAuth vendor nobody runs. A
  fake one file needs stays in that file. One that two files need goes to `Support/`, and it is not added to a
  packable library until a consumer needs it.
- **The fake holds the seam's contract and no more.** It answers what the core reads. It does not copy the companion's
  behaviour, because a copy passes while the companion changes.
- **When the integration is the point, write both.** The case that proves the companion and the core meet, such as a
  real OIDC token reaching a gated page, goes to the companion's pack. The core keeps a twin over the fake, so a change to
  the core alone still goes red in the core's own pack.
- **Share the harness, not the reference.** A composition both cases drive is a file with no `[<Tests>]` binding under
  `src/ToolUp.Platform.Tests/`, which takes the backend as a parameter. The companion's pack source-links it.
- **Where two implementations answer the same questions, write a contract** under `Contracts/`. The core binds its own
  implementation in the Platform pack, and each companion binds its own in its family's pack.

## The `affected` lane: run the lists a change can reach

`TOOLUP_TEST_LANE=affected` with `TOOLUP_TEST_LISTS=<file>` runs the Platform family's lists named in the file and
every other pack whole. The file is written by `Select`. A name in it is `<row>/<list>` for a member of the family, or
an unqualified name for the residue (`Platform`), as before the partition; `<row>/*` keeps a member whole. Each member
reads its own share, and a member the file names nothing of runs its registration guard alone. The measurement the
lane was cut from is in [`docs/migrations/1121-affected-lane-v0.md`](../migrations/1121-affected-lane-v0.md), and the
coverage map's figures are in [`docs/migrations/1119-affected-lane.md`](../migrations/1119-affected-lane.md).

```powershell
dotnet run --project Build.fsproj -- Select --base origin/main --head HEAD --declared tests.txt --out .affected/selection.json
$env:TOOLUP_TEST_LANE = 'affected'; $env:TOOLUP_TEST_LISTS = "$PWD/.affected/selection.lists"; pwsh ./verify.ps1
```

**When it may be used.** It is a worker's fail-fast lane: run it on your own change, before the merge, to learn in
minutes whether the lists that change reaches are green. It is **not citable**. A ship cites the full lane, run on the
folded tree. A selected run becomes citable only once the gate runner accepts a selected record under a declared
selection policy for this repository, and until then nothing reads its manifest but a person. **A release always runs
`full`**, whatever any policy says.

**What `Select` selects.** It unions four sources and records which source admitted each unit:

- **declared** — the lists the change is known to reach, from `--declared` (one per line: `<pack>/<list>`, or a bare
  Platform list by its label or by the binding a member's `Program.fs` registers; a bare binding is placed in the member
  that registers it, a bare label in the residue). A list in another pack runs anyway, because that pack runs whole.
- **diffed** — every Platform-family list whose defining test file is in the diff, read off the members'
  registrations (for the residue, the lists it discovers) and the module the file defines. A new test file's lists are in by construction. An edited test file
  re-runs whole.
- **derived** — every Platform-family list whose recorded run executed a changed source, read off the coverage map
  (below). A change to a source a pack's start-up executed keeps that pack whole (`<row>/*`), except a test source:
  every test file of a pack is initialised at start-up, so a test source keeps the lists whose run executed it, and
  the whole pack only when no list's run did.
- **always** — each member's registration guard, `Phase 175 — Public-API approval baseline` (in `Platform.PublicApi`),
  every other pack (the `pure` packs among them) and the Analyzers leg.

### The coverage map: the derived source

`test-coverage-map.json` at the repo root records, for every registered list of every Platform-family pack, the
sources its run executed. `Select` reads it by default (`--map <file>` names another, `--map none` reads none). Without
one the derived source is empty and the manifest says `map: none`.

```powershell
dotnet run --project Build.fsproj -- Coverage --jobs 4     # writes test-coverage-map.json over HEAD
dotnet run --project Build.fsproj -- Coverage --run Platform.Scope --out .affected/scope-map.json   # one pack, a trial
```

**How it is recorded.** No coverage tool is involved. `Coverage` builds each family pack and runs each registered list
alone, in its own process, with `TOOLUP_COVERAGE_OUT` set; `PackEntry.run` then records instead of running the lane.
The process is started with `DOTNET_STARTUP_HOOKS` naming `ToolUp.Platform.Tests.Support.dll`, whose hook starts an
in-process listener on the runtime's method-compilation events before `main`. Each method compiled is mapped to its
source documents through the assembly's portable PDB. What compiled before the list started is the pack's start-up,
attributed to every list of the pack; what compiled during the list is the list's. A method compiles once per process,
so a method the start-up compiled is not seen again by the list that later calls it; that is why a start-up source
keeps its pack whole. A pack's start-up is wide, because an F# executable initialises every file's top-level values
before `main`, and module-level fixtures in test files call into the SDK: the residue's start-up is about 900 files,
about 375 of them SDK sources. A list that fails, or fails beside
others, is run again alone before its record stands, and a list with no record fails the target. The map names the
commit it was recorded over (`tree`, `treeTime`), so `Coverage` refuses a tree with tracked changes, and it carries a
digest of its own content: a hand-edited map fails to parse, and `Select` fails rather than reading it.

**What it costs.** A full recording runs every family list once, each in its own process (about ten seconds of start-up
apiece). The figure is in the migration note. It is not a gate step: nothing in the gate reads the map
(`gate-reads.json` names it under `notRead`), so a map-only commit is gate-inert.

**Who keeps it current.** The scheduled `coverage-map` workflow re-records it weekly on `main`, pushes the updated map
to `chore/coverage-map`, and opens or updates a pull request against `main` when it moved (rather than pushing directly
to protected `main`). A map stays usable for `maxAgeDays` (14) after the commit it was recorded over. **A stale map is a
finding**, not a skipped list: `Select` fires `stale-map` and runs the full lane until the map is re-recorded.

**What the map cannot see, and the rules that cover it.** Method-compilation events see a method the first time it
runs, so a map is blind to a source whose code runs without being compiled there: an F# `inline` body (copied into its
callers), a `[<Literal>]` (copied into its users at compile time), a file the run reads rather than executes, and code a
child process runs. Three rules force the full lane over the first two, and over anything the map has not seen:

| Rule | Fires on |
|---|---|
| `stale-map` | a map older than its bound, recorded over a commit not in the head's history, or missing a family pack |
| `unmapped-path` | a changed path the family's projects compile or hold that no recorded run executed: a new file, a file of only literals or types, a resource. A residue test source, a family `Program.fs` and a path another rule names are left to their own source or rule. |
| `inline-definition` | a changed non-test source in the family's projects that defines an `inline` member |

A runtime-read file outside the family's projects (a baseline, a fixture, a document) is still the declared source's
job, as under the graph source. A list that executes a changed source only through a background timer another list
started may be attributed to that other list as well: an over-selection, never a skip.

A shared test helper the map saw is no longer `unpinned-test-source`: the lists that ran it are derived instead. The
test-source exception above has the one gap `diffed` already had: a test helper method compiled during start-up (because
some file's module-level value called it) and then called by another file's list at run time is not attributed to that
list.

**Forcing paths run the full lane, and the manifest names the rule that fired:**

| Rule | Paths |
|---|---|
| `msbuild-import` | any `*.props` or `*.targets` |
| `solution` | `*.sln`, `*.slnx` |
| `build-script` | `Build.fs`, `Build.fsproj`, the repo-root sources the build script compiles, `verify.ps1` |
| `toolchain` | `global.json`, `nuget.config` |
| `composition-root` | `ToolUp.Platform.Server`'s `Compose/`, `ServerApp.fs`, `SDK.Server.fs` |
| `server-client-config` | `ServerConfig` (`SDK.Shared.fs`, `Shared/Config/`) and `ClientConfig` (`SDK.ClientTypes.fs`) |
| `module-registry` | a module's `*Compose.fs`, the client's `RegisteredModules.fs` |
| `test-support` | the Platform pack's `Support/`, `ToolUp.Platform.Testing`, a non-source file in the Platform pack |
| `test-project` | a `*.Tests.fsproj` |
| `unpinned-test-source` | a Platform test file whose lists cannot be named. Either it is registered only through an applied, argument-taking entry (a contract pack), or it defines no registered list at all (a helper other lists share), and the coverage map did not see it. |
| `stale-map`, `unmapped-path`, `inline-definition` | under a coverage map only: the table above |

Under a forcing rule the lists file holds `*`, so the Platform pack keeps every list and every leg runs. Each rule is
pinned in both directions in `ToolUp.Platform.Build.Tests/AffectedLaneTests.fs`. A rule added without a pinned row
fails that pack.

**A family pack's `Program.fs` is deliberately NOT a forcing path.** Every change that adds a list to a part pack
touches one, and the registration guard runs in every lane. The cost: a registration added without its test file changing is not
diffed. Declare it.

**The legs follow the diff.** The `ClientTier` leg runs only when client-tier code moved. Under `VerifySelected` (the
`affected` lane with a selection manifest), the `Samples` leg runs only when `samples/**`, `sample-exclusions.json`,
`SampleGate.fs`, an `api-baselines/*.approved.txt` public surface baseline, or a client-tier path moved (and transpiles
the Fable samples only when client-tier code moved); under `fast`, `full`, any forcing path, or a hand-written lists
file with no manifest beside it, `Samples` still builds every sample unconditionally. Analyzers always runs.
"Client-tier" is decided conservatively: anything under `samples/`, and any `src/` project not named as server-only,
build-only or .NET-test-only. A guess can only add minutes, never skip a leg that mattered. A lists file written by
hand, with no manifest beside it, runs every leg.

**What the run says about itself.** `Select` writes the manifest (`--out`) and the lists file beside it (`.lists`),
which points back at the manifest. Under `affected`, `VerifyAll` prints the manifest summary before anything runs:
units by source, every skipped list, the forcing rules checked and any that fired, the legs, and the map it read: its
path, its digest, the commit it was recorded over and its age in days against its bound (or `map: none`). The manifest
carries the same in its `map` block. Each Platform-family pack then prints the map line, each list it kept (with the
line that kept it) and each it skipped, with case counts. A log cannot be mistaken for a full run.

**The keep is the one name-keyed selection, and it fails closed.** Every other lane selects by physical identity.
`affected` reads names from a file, so it resolves each line to the registered lists it names: by label, or by
binding through reflection. A line that names no registered list makes the pack exit non-zero before running
anything, and so does a missing or empty lists file. This is the `--filter` lesson: a mistyped name must never become
a green run of nothing. The manifest's skipped list is exact when every declared Platform name is a binding. A declared
label, or a derived list whose binding the registration no longer spells (`unresolvedDerived`), is resolved only by the
pack, so the manifest marks its skipped list `skippedExact: false` and the pack's own print is the exact account.

**The graph source: whole packs by the project graph.** `Select --source graph` selects packs instead of lists. A
changed path belongs to the projects whose items name it; failing that, the projects whose wildcard items cover it;
failing that, the project whose directory holds it most closely. So a server part's source, which sits in the umbrella's
folder, is the part's, and a test file is the pack's that compiles it. A pack is selected when its closure (its project
and every project it references) holds a changed path's owner, and runs whole. Every other pack runs nothing and is
named as skipped, unless a declared or always-on unit names it. The manifest gains `"source": "graph"` and a `graph`
block with the selected and skipped packs, each with the case count of its newest recorded run, and the changed paths
no project owns (they select nothing). Only the graph-blind forcing rules apply (`msbuild-import`, `solution`,
`build-script`, `toolchain`): the graph places a composition-root file, a test project or a support file itself.

```powershell
dotnet run --project Build.fsproj -- Select --base origin/main --head HEAD --source graph --out .affected/selection.json
```

A change to one server part selects that part's pack, the packs of the parts after it, the residue and every
companion pack over the umbrella, because each of those compiles against the part. It skips the packs of the parts
before it. A change confined to the Audit part, the last, selects the Audit pack and the residue among the family.

**When the graph source may be cited: the same rule as the declared source.** It is a fail-fast lane and not
citable. A ship cites the full lane, run on the folded tree, until the gate runner accepts a selected record under a
declared selection policy. A release always runs `full`. The graph is the build's own and always current, so it is the
structural fallback for the declared source and a cross-check on a coverage map. It cannot see what a test reads at
run time outside its closure: a document, a baseline file, a fixture no project item names. A changed path no project
owns is listed as unowned for that reason, and a list that reads one runs only when it is declared.

**What it does not protect against.** A selected run is unsound by construction. A regression in a list nobody
declared, no diff touched and no forcing rule covers will pass it. Two things keep that cost bounded. The full lane is
still the gate, and the lane says what it skipped.

### The build floor under a selected run

A selected lane still builds the solution first. What that build costs depends on what the change touched, because
reference assemblies are on (`ProduceReferenceAssembly`, declared in `Directory.Build.props` and held by
`CompilerLeversTests.fs` in the Build pack):

- **Internal edit to an implementation.** The edited project recompiles. Its dependants do not, because they compile
  against its reference assembly and that did not change. On a warm worktree an internal Server edit took about 1.5
  minutes (2 projects) and an internal Core edit under a minute.
- **Public change.** Every dependant recompiles: 129 projects for Server and 193 for Core, close to a clean build.
- **A changed or added `[<Literal>]`.** The reference assembly does not move, so dependants are not recompiled and an
  incremental build keeps the old value. Build them clean (`--no-incremental`) before you trust a green over a literal
  change.

The gate itself is unaffected. The Public-API approval list renders the implementation DLLs in `bin/`, never a `ref/`
copy, so an internal edit leaves every baseline unchanged and a public addition still fails it by name. A clean solution
build, the floor for a fresh checkout, is still the 4m18s quiet-machine figure. The measurements are in
[`docs/migrations/1195-compiler-levers.md`](../migrations/1195-compiler-levers.md).

## The build census: what each project costs to build

[`build-census.json`](../../build-census.json) at the repository root records, for every project in
`ToolUp.Forge.sln`, its build seconds, its evaluation seconds, the lines in its `Compile` items, its fan-in (solution
projects that reference it) and its fan-out (solution projects it references). It also records the tree SHA, the
machine, the UTC time of the measurement, the wall clock of the build and the command that produced it. Rows are
sorted by build seconds, most expensive first. Read it before you plan a project split or size a gate's build budget,
so the plan follows measured cost rather than folder size.

**The figures are one machine's, and they are dated.** They come from a single clean graph build on the machine the
file names, at the time it names, and that machine may have been busy. Compare projects against each other within
one file, and prefer their ranking to an exact ratio. Contention moves the totals most, but a busy run also stretches
the projects that build in the wide middle of the graph more than the ones that build early. Do not compare a total
from one census with a total from another machine. A per-project figure is that project's own build time under
`-graph`, so it never includes time spent waiting for a reference. Because projects build in parallel, the per-project
seconds add up to several times the wall clock.

**Regenerate it** whenever the project set changes, and whenever you need current figures:

```powershell
dotnet run --project Build.fsproj -- Census
```

That target rebuilds the whole solution once from scratch (`dotnet build ToolUp.Forge.sln -graph --no-incremental`).
It takes as long as a clean build and leaves every project rebuilt. Commit the regenerated file.

**The file cannot go silently stale.** `dotnet run --project Build.fsproj -- Census --check` builds nothing. It is red
when the file's project set differs from the solution's, and it names each project added or removed. The Build pack
runs the same check over the committed file (`BuildCensusTests.fs`), so adding a project to the solution without
regenerating the census reddens `VerifyAll`. Timings are never compared, because they differ from machine to machine.
Why the census reads a graph build's performance summary, not a binary log or a plain solution build, is in
[`docs/migrations/1199-build-census.md`](../migrations/1199-build-census.md).

## Incremental non-pack source-revision stamping

Local non-pack, non-CI builds skip git commit-SHA stamping so a commit does not invalidate every project in
`ToolUp.Forge.sln`. By default, the .NET SDK enables two commit-sensitive compile inputs across every project:

1. `IncludeSourceRevisionInInformationalVersion` (`true` by default) appends `+<git-sha>` to
   `AssemblyInformationalVersionAttribute` inside generated `*.AssemblyInfo.fs`.
2. `EnableSourceLink` (`true` by default) writes `obj/.../*.sourcelink.json` containing the current commit URL and passes
   `--sourcelink:...` into `CoreCompile`.

When either is left enabled on local builds, moving `HEAD` rewrites every project's generated inputs from the bottom
tier upward and forces a full solution recompile even for a prose or leaf-test commit.

Root `Directory.Build.props` sets `_ToolUpStampSourceRevision` to `false` by default and flips it to `true` whenever
any of the following holds:

- `_IsPacking == true` (set globally by the `dotnet pack` CLI) or `IsPacking == true`
- `GeneratePackageOnBuild == true`
- `ContinuousIntegrationBuild == true`, `CI == true`, or `GITHUB_ACTIONS == true`
- `StampSourceRevision == true` or `IncludeSourceRevisionInInformationalVersion == true`

While the flag is `false`, `IncludeSourceRevisionInInformationalVersion`, `EnableSourceLink`, and
`EnableSourceControlManagerQueries` each default to `false` when unset. While it is `true` all three are left unset and
the SDK's own defaults apply. Root props never sets one to `true`: the SDK keeps SourceLink off in a design-time build,
Fable reads its compiler arguments from a design-time build, and an explicit `true` passes it `--embed:` arguments that
it takes for source files. Callers can still override any of them with `-p:...`.

- **Local dev and test builds:** `AssemblyInformationalVersionAttribute` carries the bare version (e.g. `0.51.0`) with
  no `+<git-sha>` suffix, and `CoreCompile` skips every unchanged project after a commit. Measured across an empty
  commit on `ToolUp.Forge.sln`, post-commit rebuilds dropped from 259/259 projects (`553.43 s`) to 0/256 root-props
  projects recompiled (only `proofs/oracle/ToolUp.Remoting.Proofs.Oracle` and its 2 test dependants recompiled at
  `111.11 s` because `proofs/oracle/Directory.Build.props` stops the walk to the root props).
- **Packed `.nupkg` and CI builds:** `dotnet pack` sets `_IsPacking=true` globally across the project and its
  `ProjectReference` closure, so packed `.nupkg` DLLs and CI release builds keep exact `+<git-sha>` provenance and
  SourceLink metadata. To opt in on a local non-pack build or isolated probe, pass `-p:StampSourceRevision=true` or
  `-p:IncludeSourceRevisionInInformationalVersion=true`.

## Testing client-tier MVU update functions

Client-tier modules (`ToolUp.Platform.Client`, `ToolUp.AI.Client`, etc.) cannot be exercised by the `.NET` Expecto runners. The blocker is module-level construction of ToolUp.Remoting proxies:

```fsharp
// PlatformAIKeysAdminUI.fs — typical AI.Client module shape
open ToolUp.AI

let private api =
    Api.makeProxy<PlatformAIKeysApi> (customOptions = UserSession.withRequestHeaders)
```

F# initialises module-level `let` bindings eagerly through the static constructor on first member access. ToolUp.Remoting's reflection-based proxy builder is shaped for Fable's runtime: `buildProxy` walks the API record and constructs a record of `FSharpFunc<_,Async<_>>` values via a closure (`normalize@…-1`) that the .NET reflection layer cannot bind back to the record's field types. The first call to `init ()` or `update msg model` triggers the static constructor, which throws `System.ArgumentException` before any test assertion runs.

The fix is to test through the same runtime the code actually deploys to: Fable transpile → Node test runner. The reference harness lives at [`src/ToolUp.AI.Client.Tests/`](../../src/ToolUp.AI.Client.Tests/).

### Runner choice: `node:test`, not Fable.Mocha

The harness uses Node's built-in test runner (`node:test`, stable in Node 20+) plus `node:assert/strict`, not `Fable.Mocha` + npm `mocha`. Both reach Fable-compiled F#; the differentiator is the supply-chain story.

`mocha` 11.7.x's transitive dep tree carries unaddressed audit findings on `serialize-javascript` (RCE via crafted `RegExp.flags` / `Date.toISOString`, CVSS 8.1) and `diff` (DoS in `parsePatch` / `applyPatch`). The [Mocha team's official position (#5690)](https://github.com/mochajs/mocha/issues/5690) is that neither is reachable through Mocha's actual surface — the test runner only processes developer-written test code, not untrusted input — but `npm audit` does not make that distinction. Every contributor running `npm audit` in the test project would see "3 vulnerabilities, 1 high," and no current `mocha` version clears them.

`node:test` sidesteps the noise entirely: it ships with Node itself, no transitive npm deps to audit. The thin `NodeTest.fs` shim ([source](../../src/ToolUp.AI.Client.Tests/NodeTest.fs)) gives the same Expecto-style API the rest of forge uses (`testCase` / `testList` / `Expect.equal` / `Expect.isTrue` / …) on top of `node:test` + `node:assert/strict`.

### How to add a new client-tier test pack

1. **Add a `.fs` file under [`src/ToolUp.AI.Client.Tests/`](../../src/ToolUp.AI.Client.Tests/)** alongside `PlatformAIKeysAdminUITests.fs`. The pack's top shape:

   ```fsharp skip=fragment
   module ToolUp.AI.Client.Tests.MyNewTests

   open ToolUp.AI.Client.Tests.NodeTest
   // open the modules under test

   let tests =
       testList "MyNewSuite" [
           testCase "describes what this verifies" <| fun _ ->
               let actual = subjectUnderTest input
               Expect.equal actual expected "what the assertion proves"
       ]
   ```

2. **Register the new file** in `ToolUp.AI.Client.Tests.fsproj` `<Compile>` list (after `NodeTest.fs`, before `Program.fs`).
3. **Register the suite** in `Program.fs`'s top-level `allTests` — append it to the `testList` argument list.
4. **Run the gate** from `src/ToolUp.AI.Client.Tests/`:

   ```powershell
   dotnet tool restore
   npm install --no-fund --no-audit
   dotnet fable -o output --noCache
   node --import ./register-loader.mjs --test output/Program.js
   ```

   The `--import ./register-loader.mjs` flag activates the asset-import loader hook (no-ops `.svg` / `.css` / `.png` etc. imports the Fable-emitted JS carries from Feliz components — see [`test-loader.mjs`](../../src/ToolUp.AI.Client.Tests/test-loader.mjs)). The `--test` flag puts Node into test-runner mode; exit code reflects pass/fail.

### What this harness does and does not exercise

- **Does exercise**: pure `update` functions, model transitions, the step lists `update` returns (`Do` / `Then`, `RemoteEffect` values), any pure F# code reachable from the Fable-transpiled output.
- **Does not exercise**: Feliz `view` rendering (no DOM), React `useState` interaction, browser-only APIs (SSE event sources, IndexedDB, `window.*`), `Cmd` execution (Cmds are constructed but not run).

Adding view-level tests is a follow-on once a concrete view-level case lands. That work would add JSDOM as a devDependency, plus a small `Feliz` mount helper, and would compose on top of the same `NodeTest.fs` facade.

### When to use this harness vs `Platform.Tests`

| If you want to test… | Use |
|---|---|
| Server-tier infrastructure (storage, queue, validators, dispatch) | `ToolUp.Platform.Tests` (`.NET` Expecto) |
| Client-tier source via textual analysis (analyser, presence check, anti-pattern audit) | `ToolUp.Platform.Tests` — see `SvgPropTests` / `SubjectWildcardAnalyzerTests` |
| Client-tier MVU `update` runtime behaviour | `ToolUp.AI.Client.Tests` (this harness) |
| Live AI provider response shape | `ToolUp.AIProviders.Tests` (env-gated `.NET` Expecto) |

### Which job transpiles which client tier (Phase 345)

The names mislead, so this is written down rather than left to be re-derived from
[`.github/workflows/checks.yml`](../../.github/workflows/checks.yml).

| Client tier | Transpiled in CI by | Via |
|---|---|---|
| `ToolUp.AI.Client`, `ToolUp.KnowledgeBase.Client` | `fable-tier` | `VerifyClientTier` → `src/ToolUp.AI.Client.Tests`, which references both |
| `ToolUp.Platform.Client` (+ `Platform.Core`) | `fable-tier` **and** `browser-smoke` | transitively through `ToolUp.AI.Client`; and directly by the browser-smoke fixture |
| **`ToolUp.Offline.Client`** | **`browser-smoke` only** | `VerifyBrowserSmoke` → `tests/BrowserSmoke/fixture` |

The tier with one point of coverage is the **offline** one. Exactly two projects in the tree
reference `ToolUp.Offline.Client` — the browser-smoke fixture and `samples/MinimalClient` — and no
CI job compiles the sample: `cd samples/MinimalClient && dotnet fable -o output` is the developer's
phase-boundary check, never a gate. `ToolUp.Platform.Client` is the better-covered case and is
easily misread as the exposed one, because the fixture's own header talks about the client tiers it
references; `VerifyClientTier` has driven Platform.Client transitively through
`ToolUp.AI.Client` since long before the browser gate existed.

Two consequences worth knowing before you change either job:

- **A dropped `<ProjectReference>` in the fixture would not go red — it would narrow the gate and
  stay green**, with eight browser scenarios still passing. `VerifyBrowserSmoke` therefore asserts
  the fixture's compile set before it installs anything, and its failure names this table. Changing
  what the gate covers means editing that list and this section in the same commit.
- **Widening `VerifyClientTier` to the offline tier was considered and rejected.** It would compile that
  tier a second time, in a second job, for a `node:test` pack holding no cases over it — wall-clock
  with no added signal. The sanctioned gate for offline-client transpilation is `browser-smoke`; if
  that job is ever removed or made non-gating, the transpile is re-homed in the same commit.

## What this convention does NOT do

- It does not force `testSequenced` everywhere. Expecto's parallel-within-testList execution is a real productivity feature.
- It does not migrate genuinely-load-bearing `mutable private` sites to DI-resolved alternatives — that's a separate refactor concern. The auth-pipeline `metricsSink` migration is the canonical shape: register the sink as a substrate dependency at compose time and pass it explicitly through the pipeline rather than carrying it in module-level mutable state, then retire the `let mutable private metricsSink = NoOpMetricsSink` site.
- It does not eliminate test-flake root causes other than shared-cache pollution. Wall-clock timing assertions (`Async.Sleep` budgets, scheduler-jitter-sensitive thresholds) are a separate concern with separate fixes.

## Reading the convention from a new module

1. Run the audit grep on your new module's source path.
2. For each `let mutable` site, decide (a) / (b) per the audit checklist.
3. Add the `// (a) — …` comment OR the `__internal_resetForTests` helper.
4. If (b), append a line to `CacheReset.invalidateAll`.
5. Write the test using Strategy A (`do! CacheReset.invalidateAll ()`) or Strategy B (`testSequencedGroup`).

The convention is enforced automatically by the architecture-fitness suite
(`src/ToolUp.Platform.Tests/Contracts/ArchitectureFitness.fs` and
`src/ToolUp.Platform.Tests/InProcess/ArchitectureFitnessTests.fs`): client-tier module-level
`let mutable` bindings and global mutable collections are checked against the committed allow-list
`ArchitectureFitness.clientMutableAllowList`, and every server-tier module-level `let mutable` under
`src/` (outside client, build, CLI, and test trees) must carry either an explicit `// (a)`
justification comment or a `__internal_resetForTests` helper registered in
`CacheReset.invalidateAll`. An unlisted client global, a stale allow-list entry, or an unclassified
or unregistered server mutable fails the fitness test.

## Documentation snippets are compiled (Phase 620)

Every `fsharp` block under `docs/**` and `src/ToolUp.Platform/technical-guide/**` is extracted and
compiled against the real SDK by the `doc-snippets` CI job. Run it exactly as CI does:

```
dotnet run --project Build.fsproj -- VerifyDocSnippets
```

This closes a class no test could see: a reader copies a fenced block verbatim, so a snippet naming
a renamed or removed API is a defect that ships to every reader while every suite stays green. It
is the mirror of the XML-doc coverage gate — that one asserts *docs exist on code*, this one asserts
*code in docs still resolves*; neither subsumes the other.

**Writing a block needs no ceremony.** Ambient `open`s are supplied by the harness, never by the
markdown, so what a reader copies stays exactly what an author meant to show. If a block genuinely
cannot compile, mark its fence with a reason from the closed set — `fragment`, `signature`, or
`anti-pattern`:

````markdown
```fsharp skip=fragment
ServerApp.empty
|> ServerApp.withStorage (LocalFileStorage("./data") :> IBlobStorage)
|> ...
```
````

The marker is invisible when rendered (every renderer takes the first info-string word as the
language). "It does not compile" is **not** a reason — `skip` claims a block is not *checkable*, and
a block that is checkable and wrong belongs in the shrink-only `docs-snippets/known-drift.txt`
baseline, or gets fixed.

Full convention, the baseline's ratchet, and how context is supplied:
[`docs-snippets/README.md`](../../docs-snippets/README.md).

## Generated documentation pages, and the one command that moves them (Phases 214 / 697 / 765)

Four committed artefacts are **projections of the config-key registry** (`ConfigKeys.keys` in
`src/ToolUp.Platform.Core/Shared/Types/ConfigKeyDescriptor.fs`), not hand-maintained documents:

| Artefact | What is generated | Projected by |
|---|---|---|
| `docs/reference/config-reference.md` | the whole file | `ReferenceDoc.render` |
| `docs/reference/toolup.config.schema.json` | the whole file | `ConfigSchema.render` |
| `docs/operations/env-vars.md` | the **`Description` column** of every table headed `Variable` | `OperationsDoc.render` |
| `DEPLOYMENT.md` | the region between the `BEGIN GENERATED` / `END GENERATED` markers: each key's direction, and the boot seal's coverage | `DeploymentDoc.render` |

One command refreshes all four:

```
dotnet run --project Build.fsproj -- GenerateConfigReference
```

(`pwsh dev-scripts/generate-config-reference.ps1` is the same target under a shorter name.) It
builds the Platform pack and runs its `ConfigReference` test list with
`TOOLUP_APPROVE=config-reference`, which flips those four arms from *comparing* to *writing*. Without
the variable they compare, and `VerifyAll` is red whenever a committed artefact disagrees with the
registry — so **a registry edit and its regenerated artefacts land in the same commit**, or the gate
says so.

**The operations page is the interesting one, because only a column of it is generated.** Whole-file
generation was rejected for it: it covers a curated subset of the registry and each row carries two
facts the registry does not hold — the `ServerConfig` field the value binds to, and the reader's
parse contract. So the projection rewrites one cell per registry-backed row and passes every other
byte through; the prose, the other columns, `SERVER_PORT` (no `TOOLUP_` prefix, so no descriptor)
and the client-side `define` tables all survive regeneration unchanged. **Never hand-edit a
`Description` cell** — the next regeneration overwrites it. If the page's wording is the better one,
move it into the `ConfigKeyDescriptor` and every projection gains it at once.

A byte-comparison quantifies over what the page HAS, so two things it cannot see are asserted
separately by `OperationsDoc.issues`: a table that dropped its `Description` column (the projection
would then have nothing to say about its keys, and the compare would pass), and a row naming a
`TOOLUP_*` variable the registry no longer describes (a rename leaves the page documenting a
variable nothing reads). Both fail by name and neither is regenerable — regenerating over them would
write a file that is still wrong.

## Certifying against an external conformance corpus (Phase 602)

Most fixture corpora in this repo are *emitted* from the code they certify — the federation-seam
corpus in the federation-seam specification home (a separate public repository — see
`docs/interplatform/FEDERATION_WIRE.md`) is regenerated by the live emitters and compared
byte-for-byte, so a shape change that did not regenerate it fails in the same commit. That catches
drift, but it cannot catch a *misreading of the specification*: whatever the emitter does becomes
"the format" by default.

A second kind of corpus exists for the wire surfaces that are governed by a specification this
repo does not own. There the corpus is **external**: neither authored nor vendored here, canonical
over this implementation rather than derived from it, and resolved at test time. The
model-execution wire face is the first surface certified this way
(`src/ToolUp.Platform.Tests/Conformance/ModelExecutionSpecConformance.fs`), against the
**model-execution wire specification** — `MODEL_EXECUTION_WIRE.md` and its conformance corpus,
published at <https://github.com/Fuaran-Data/fuaran-model-execution-spec> (Apache-2.0). <!-- OSS-BOUNDARY-EXEMPT: a citation of a public, Apache-2.0 specification by name and URL. --> This repo
conforms to that specification; it does not define the format, and where any in-repo description
of the wire disagrees with the specification, the specification wins.

Four rules apply to any family of this kind. They exist because a conformance suite is exactly the
kind of code that passes by doing nothing.

**1. An absent corpus fails loudly. It never skips.** A run that could not reach its corpus
certified nothing, and a skip makes that indistinguishable from a pass. The family resolves the
corpus from `TOOLUP_MODEL_EXECUTION_CORPUS`, or — with that unset — by a bounded search of the
enclosing directories for a corpus that identifies itself through its own manifest. Either way,
not finding one is a named test failure carrying what was tried.

**2. The corpus is pinned twice, because the two answer different questions.** The harness pins the
corpus *revision* (which CI checks out, so a corpus commit never breaks this build by surprise) and
a *digest over the corpus manifest* (which fails immediately when a local checkout has drifted from
that revision). The manifest is the corpus's own authoritative enumeration, so one digest covers
every vector in it. A specification's own version number cannot serve instead: a wire version
deliberately does not move for an additive change — a new fixture family, a new registry entry —
which is precisely the drift a pin has to catch.

**3. Bumping the pin is a deliberate commit with a diff review.** Read the corpus diff, then move
the revision in the workflow and both pin constants in the harness together, in one commit. Never
loosen a pin to make a red build green: a corpus that changed underneath a certification is telling
you something, and the something is usually that a shape moved.

**4. Both counters from the corpus's own guidance are asserted.** The number of vectors *executed*
must equal the number the manifest enumerates — not that they all passed, that the expected count
ran — and at least one mutation must be shown to make the harness go red. Both arms live in the
family's `non-vacuity` group.

A carry gap between the specification's shapes and this repo's wire records is normal and is
recorded rather than hidden: each family round-trips through the real record *plus* an explicit
residue naming exactly the members that record does not model, and the round-trip is byte-exact
overall, so anything left out of the residue fails. The `carry-gap-inventory` group additionally
pins each wire record's own field set by reflection — a record widened elsewhere fails there, and
its author decides deliberately whether the new field closes a gap.

**Running it.** Nothing extra: the family is part of `ToolUp.Platform.Tests`, so
`dotnet run --project Build.fsproj -- VerifyAll` covers it. CI fetches the corpus into the
`verify-all` job; a repository variable names the corpus repository and the job fails by name when
it is unset. The specification's home is public, so no read token is involved — the checkout uses
the job's default credentials, and fork PRs run the family like any other job.

### Which revision a machine certifies against, and the minting rules the corpus registers (Phase 1376)

**CI checks the specification out at the pinned revision, never at its head.** The `ref:` of the
corpus checkout in `checks.yml` is the same commit as the harness's `Pin.commit`, and the harness's
`pin` list fails when the two disagree, so a specification change cannot redden this repository's
CI before someone here has read it and moved the pin.

**A developer machine gets the pinned revision in one of three ways**, tried in this order:

1. `TOOLUP_MODEL_EXECUTION_CORPUS` names a corpus checkout, which is used exactly as found. Point it
   at a checkout at `Pin.commit`; a checkout beside the clone does it,
   `git -C <clone> worktree add ../fuaran-model-execution-spec-pin <Pin.commit>`, with the variable set
   to that worktree's `wire-fixtures` directory.
2. With the variable unset, the corpus the search finds is used as it stands when its manifest hashes
   to `Pin.manifestDigest`.
3. When it does not, and the clone it sits in CONTAINS `Pin.commit` (the usual case after a pull moves
   the clone past the pin), the harness reads the corpus at `Pin.commit` out of the clone's own history
   (one `git archive` into a temporary directory, removed when the run exits) and certifies against
   that. The run prints one line saying so, naming the clone and the revision. A clone that does not
   contain the pin, or a corpus whose bytes at the pin do not hash to `Pin.manifestDigest`, still fails
   the `pin` list by name, and the failure carries the remedy above.

Reading the pin from history is preferred to failing because a clone at the specification's head is the
normal state of a machine that syncs the workspace, and the failure it used to produce was the same four
tests every time, on every gate that machine ran, with a remedy each gate had to carry by hand.

**The spec-hash family is partitioned by the rule each vector names.** The specification registers two
minting rules (its §7.4): `canonical-json-sha256-v1`, its own §4.5, and `compute-pipeline-sha256-v1`,
the pipeline hash of the Compute pipeline wire specification. A vector is recomputed under the rule its
own submission's `specHashAlgorithm` names, and a vector naming a rule the harness has no recomputation
for fails by name; none is skipped and none is run under the other rule. The run prints how many vectors
fell under each rule, and the non-vacuity count covers every vector the manifest enumerates.

**This repository does not implement the pipeline hash.** It mints under neither rule in shipped code: an
executor stores the `specHash` it was handed and never re-derives it (§4.2), so a deployment accepts a
submission minted under the pipeline hash today and keys it by the hash as handed. The harness certifies
that rule's vectors as **carriage**, which is all the specification asks of them (§9.4): each payload is
already the canonical pipeline document, so its digest is the SHA-256 of its bytes, and the vectors prove
the submission names the rule and carries the hash of the document it travels with. Minting a pipeline
hash belongs to the Compute package (`Pipeline.hash`), which is not in the Compute release this
repository pins; the encoder is certified against the pipeline specification's own corpus, not here. The
rule lands where this repository first has to mint one, which is Phase 1279, when the composition
profile carries a Compute payload, and there it calls the package rather than writing a second encoder.

## The template gates use a PRIVATE packages folder, never a guessed shared one (Phase 903)

`VerifyTemplates` and `VerifyPackagedModuleTemplate` both restore scratch-fed `dotnet new` scaffolds
against a throwaway SDK version (`0.0.0-templategate`), packed fresh into a scratch feed on every
run — see the "WHY A THROWAWAY VERSION" note beside `templateGateVersion` in `Build.fs`. A throwaway
version only works if NuGet's own package cache cannot serve a *previous* run's extracted copy of
it, which means the gate must evict that version's cache entries before it restores.

**The rule: evict a folder the gate itself owns privately, never the machine's shared
`globalPackagesFolder`.** Both targets used to wipe the throwaway version's entries out of a
*guessed* shared folder — `NUGET_PACKAGES` if set, else `~/.nuget/packages`. That guess is narrower
than NuGet's own resolution: a `globalPackagesFolder` entry in *any* `nuget.config` on NuGet's
search path overrides both the env var and the default, so a machine that sets it points the gate's
eviction at a folder NuGet is not actually reading from. The eviction step then no-ops silently,
restore resolves the *previous* run's package from wherever NuGet is really caching, and the gate
reports green having verified nothing about the tree it was told to check.

**The multi-worktree reason it is a private folder, not merely a better-resolved shared one.** The
narrower fix — ask NuGet directly (`dotnet nuget locals global-packages --list`), honouring
`NUGET_PACKAGES` first exactly as NuGet does — closes the wrong-folder class but still points every
run at ONE folder shared by every worktree on the machine. Two worktrees running a template gate at
once pack and evict the same throwaway version in the same shared cache, and each run's eviction can
race a sibling's restore — precisely the contention a several-worker campaign produces when multiple
sessions each hold their own `wt/<phase>` checkout of this repository on one machine. `TemplateGatePackages.privatePackagesFolder`
(`TemplateGatePackages.fs`, source-linked into `ToolUp.Platform.Build.Tests`) instead scopes the
folder under the calling repository's own `obj/` — already the home of `template-gate-feed` /
`packaged-module-template-feed`, and per-worktree by construction, since a worktree has its own
`obj/` — and the gate points `NUGET_PACKAGES` at it for every child process it spawns for the
remainder of the target. A private folder needs no resolution logic at all, because there is
nothing ambient left to get wrong, and it structurally cannot read — or evict — a sibling worktree's
cache. `TemplateGatePackages.evict` therefore wipes the whole private folder unconditionally rather
than targeting individual cache entries by id and version the way the retired shared-folder logic
did: nothing but this gate's own restores ever writes there, so a targeted eviction would only add
ceremony. Both targets print the folder they evicted and every package id (top-level subfolder name)
that was present before the wipe, so a reader of the gate's own output can tell a cold run from one
that actually needed it.

## Selected test lane

The `selected` lane turns a change or a file-path prediction into a citable `SelectionManifest` and runs only the test units that selection requires alongside the always-on build, analyzer, and public-API surface checks.

### Selecting a manifest (`tools/select-tests.ps1`)

`tools/select-tests.ps1` wraps `dotnet run --project Build.fsproj -- Select` and parses arguments directly without `[CmdletBinding()]` so `--out` never collides with PowerShell's `-OutVariable`:

```powershell
# Commit range mode
pwsh -NoProfile -File tools/select-tests.ps1 --base <base-sha> --head <head-sha> --out selection.json

# Prediction mode over a newline-delimited path list (optional --declared <file>)
pwsh -NoProfile -File tools/select-tests.ps1 --paths changed-paths.txt --declared declared-units.txt --out selection.json
```

The emitted manifest is UTF-8 without a BOM and contains no JSON `null` values:

```json
{
  "base": "<sha-or-empty-string>",
  "head": "<sha-or-paths>",
  "units": [
    { "unit": "Platform.PublicApi/ToolUp.Platform.Tests.InProcess.PublicApiApprovalTests.tests", "source": "always" }
  ],
  "skipped": ["..."],
  "forcingChecked": ["build-script", "..."],
  "map": {
    "digest": "sha256:...",
    "ageHours": 232
  },
  "command": "dotnet run --project Build.fsproj -- Select ..."
}
```

- `"base"` and `"head"` are always strings (`""` and `"paths"` in `--paths` mode).
- `"units[].source"` uses `"declared"`, `"diffed"`, `"derived"`, `"lane"`, or `"always"` under the default declared/map selection source (`"lane"` marks units admitted because a changed path matched a narrower lane's `covers` in `gate-reads.json`).
- `"forcingChecked"` lists the forcing rules evaluated for the selection.
- `"forced"` (`{ "rule": "...", "path": "..." }`) is emitted only when a forcing rule fired and omitted otherwise.
- `"map"` (`{ "digest": "...", "ageHours": <non-negative-int>, ... }`) is emitted only when `test-coverage-map.json` was consulted and omitted otherwise.

### Documents changes in the selected lane

When any changed path matches a narrower lane's `covers` in the rendered `gate-reads.json` record — for `prose`, `docs/**`, `release-notes/**` and the root `CHANGELOG.md`, `CLAUDE.md`, `CONTRIBUTING.md`, `DRAFT-NOTES.md`, `README.md`, and `SECURITY.md` — the selector adds every unit declared in that lane's `units` with `"source": "lane"`:

- Qualified Platform-family lists (`<row>/<binding>`) are added to `units` and `lists` and removed from `skipped` (the six document-reading lists across `Platform` and `Platform.Remoting`).
- Pack rows are added as `<pack>/*` (`Platform.Build/*`), keeping them out of `graph.skipped` under `--source graph` as well as in the default source.
- Leg rows are recorded as `leg/<row>` (`leg/FuaranOneVersionPerFamily`); `VerifySelected` ignores `leg/` prefixes when filtering Expecto packs and runs `FuaranOneVersionPerFamily` because `GateManifest.fs` includes it in `affected` (`readingLanes`).

A diff that touches both a document and a source file keeps every unit the source diff selects and adds the narrower lane's units. A diff that touches no covered document admits zero `"lane"` units and selects identically to before. Because the selector reads `gate-reads.json` directly rather than keeping a second copy, adding a list or row to `prose` in `GateManifest.fs` and re-rendering `gate-reads.json` makes the selector select it with no edit to the selector.

### Executing the selected lane (`verify.ps1 -Lane selected`)

Run the selected manifest through the build driver's `VerifySelected` target:

```powershell
pwsh -NoProfile -File verify.ps1 -Lane selected -Manifest selection.json
```

`verify.ps1` also accepts `-Lane full` (default), `-Lane fast`, and `-Lane preflight`; when `-Lane` is omitted, `$env:TOOLUP_TEST_LANE` continues to select the lane as before.

- When the manifest's `forced` field is present, `VerifySelected` runs the full lane across every local row.
- When unforced, `VerifySelected` writes the manifest's `lists` to a run-scoped `.lists` file under `TOOLUP_TEST_LISTS` with `TOOLUP_TEST_LANE=affected`, restricts Expecto packs to the selected units, drops Fable client transpilation and sample transpilation when `legs.fable` is false, and still runs the always-on build, analyzer (`Analyzers`, `ScopeLiterals`, `ServiceConfigFold`, `DeprecatedNavGroupFallback`, `FuaranOneVersionPerFamily`, `MergeDrivers`, `SourceCitations`, `BlobResultsChecked`, `GateReconcile`), and `PublicApiApprovalTests` surface checks.
