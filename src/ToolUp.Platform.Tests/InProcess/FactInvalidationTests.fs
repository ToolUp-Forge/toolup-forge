module ToolUp.Platform.Tests.InProcess.FactInvalidationTests

open System
open System.Collections.Concurrent
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Grounding
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

// ─── Phase 561 — reactive fact recomputation ─────────────────────────
//
// Covers the four checklist items:
//   561.A — RecomputePolicy as registry data (default Manual).
//   561.B — the invalidation walk: lineage → facts whose InputHashes cite
//           superseded inputs; derived InputsChanged (never a stored flag).
//   561.C — per-policy execution (Eager schedules, OnQuery defers, Manual
//           surfaces) + UntilUpstreamChange freshness from invalidation.
//   561.D — idempotent re-assert on unchanged output; no-policy byte-
//           identical; invalidation never mutates a stored fact.

let private newScope () = "team-" + Guid.NewGuid().ToString("N")

/// Unwrap an `Async<Result<_, string>>` or fail the test with the error.
let private assertOk (a: Async<Result<'a, string>>) : Async<'a> = async {
    let! r = a

    return
        match r with
        | Ok v -> v
        | Error e -> failtestf "expected Ok, got Error: %s" e
}

let private noopLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

// A fresh blob-backed fact store + its lineage store (independent event
// stores — lineage is its own; the fact store audits to its own).
let private newStore () : IFactStore =
    BlobFactStore.create (InMemoryBlobStorage.InMemoryBlobStorage()) (InMemoryEventStore.InMemoryEventStore())

let private newLineage () : ILineageStore =
    LineageStore.EventStoreLineageStore(InMemoryEventStore.InMemoryEventStore() :> IEventStore) :> ILineageStore

let private q2: TemporalExtent =
    KernelFixtures.period
        (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "Q2-2026")

/// A computed scalar draft over one input hash, at metric `metricId`.
let private draftFor (metricId: string) (inputHash: string) (value: decimal) : FactDraft = {
    Subject = {
        Hierarchy = "geography"
        Path = [ "uk" ]
    }
    Metric = MetricRef metricId
    Value = KernelFixtures.scalar value
    Period = q2
    Method = Computed("rollup", "1", "p0")
    Evidence = {
        ResultRef = None
        InputHashes = [ inputHash ]
        TriggerRef = None
    }
    Confidence = None
    Disclosure = Disclosure.Surfaceable
}

let private lineageLink (fromId: string) (toId: string) : LineageLink = {
    LinkId = Guid.NewGuid()
    FromObjectId = fromId
    ToObjectId = toId
    ModuleName = "test"
    LinkType = Derived
    Timestamp = DateTime.UtcNow
}

/// A metric definition carrying a recompute policy + staleness.
let private metricDef (id: string) (staleness: StalenessPolicy) (policy: RecomputePolicy option) : MetricDefinition = {
    KernelFixtures.metric id id "GBP" "currency" "C0" with
        Direction = HigherIsBetter
        Staleness = staleness
        ProducingOperation = Some "rollup"
        RecomputePolicy = policy
}

let private registryWith (defs: MetricDefinition list) : IMetricRegistry =
    MetricRegistry.build (defs |> List.map (fun d -> { Module = "sales"; Definition = d })) []

// ─── Recording IJobScheduler (records Schedule + TriggerOnce) ─────────

type private RecordingScheduler(?refuseTrigger: TriggerError) =
    let scheduled = ConcurrentQueue<JobRegistration>()
    let triggered = ConcurrentQueue<JobId>()

    member _.Scheduled = scheduled |> List.ofSeq
    member _.Triggered = triggered |> List.ofSeq

    interface IJobScheduler with
        member _.RegisterHandler(_, _) = ()
        member _.RegisterHandlerAsync(_, _) = async { return Ok() }

        member this.Schedule(scope: ToolUp.Platform.ResolvedScope, registration: ToolUp.Platform.JobRegistration) =
            (this :> IJobScheduler).Schedule {
                registration with
                    ScopeId = scope.ScopeId
            }

        member _.Schedule(reg: JobRegistration) = async {
            let id = Guid.NewGuid()
            scheduled.Enqueue reg
            return Ok(Scheduled id)
        }

        member _.Cancel(_, _) = async { return Ok() }
        member _.Disable(_, _) = async { return Ok() }
        member _.Enable(_, _) = async { return Ok() }
        member _.Get(_, _) = async { return None }
        member _.ListJobs _ = async { return [] }
        member _.GetRecentRuns(_, _, _) = async { return [] }

        member _.TriggerOnce(_, jobId, _) = async {
            match refuseTrigger with
            | Some refusal -> return Error refusal
            | None ->
                triggered.Enqueue jobId
                return Ok()
        }

        member _.NotifyEventWritten(_, _, _) = async { return () }

// A recomputer that returns whatever draft the supplied function yields.
let private recomputerReturning (f: Fact -> Result<FactDraft option, string>) : IFactRecomputer =
    { new IFactRecomputer with
        member _.Recompute(_scopeId, fact) = async { return f fact }
    }

/// A recompute job under `scopeId` carrying `scope` — the scope the runner
/// re-minted for it, or the anonymous scope when it carries none.
let private jobCtxCarrying (scopeId: string) (scope: ResolvedScope) (payload: string) : JobContext = {
    JobId = Guid.NewGuid()
    ScopeId = scopeId
    AccessContext = AccessContexts.forSubject (AuthenticatedUser "system")
    Attempt = 1
    Trigger = Trigger.Manual
    Scope = scope
    TriggerSource = ScheduledManually(UserId "system")
    ScheduledAt = DateTime.UtcNow
    RunningAt = DateTime.UtcNow
    Payload = payload
    DeadLetterDestination = None
}

/// A recompute job under `scopeId`, carrying the scope the runner re-minted.
let private jobCtx (scopeId: string) (payload: string) : JobContext =
    jobCtxCarrying scopeId (TestScope.resolved scopeId) payload

let tests =
    testList "Phase 561 — reactive fact recomputation" [

        // ─── 561.A — RecomputePolicy as registry data ─────────────────

        test "RecomputePolicy.resolve defaults None to Manual" {
            Expect.equal (RecomputePolicy.resolve None) Manual "undeclared ⇒ Manual"
            Expect.equal (RecomputePolicy.resolve (Some Eager)) Eager "declared policy passes through"
            Expect.equal (RecomputePolicy.resolve (Some OnQuery)) OnQuery "declared policy passes through"
        }

        testCaseAsync "policyFor reads the metric's declared policy; Manual for undeclared / unregistered"
        <| async {
            let store = newStore ()
            let scope = newScope ()

            let! eager =
                store.Assert(TestScope.resolved scope, draftFor "eager_metric" "v1" 100m)
                |> TestScope.ok

            let! manual =
                store.Assert(TestScope.resolved scope, draftFor "undeclared_metric" "v1" 100m)
                |> TestScope.ok

            let registry =
                registryWith [
                    metricDef "eager_metric" UntilSuperseded (Some Eager)
                    metricDef "undeclared_metric" UntilSuperseded None
                ]

            Expect.equal (FactInvalidation.policyFor (Some registry) eager) Eager "declared Eager read back"
            Expect.equal (FactInvalidation.policyFor (Some registry) manual) Manual "None-declared ⇒ Manual"
            Expect.equal (FactInvalidation.policyFor None eager) Manual "no registry ⇒ Manual for every fact"
        }

        // ─── 561.B — the invalidation walk ────────────────────────────

        testCaseAsync "invalidatedHeads flags a current head citing a changed input; leaves others alone"
        <| async {
            let store = newStore ()
            let lineage = newLineage ()
            let scope = newScope ()

            let! _ = store.Assert(TestScope.resolved scope, draftFor "revenue" "v1" 100m)
            let! _ = store.Assert(TestScope.resolved scope, draftFor "cost" "other" 50m)

            let! set = FactInvalidation.invalidationSet lineage scope [ "v1" ]

            let! invalidated =
                FactInvalidation.invalidatedHeads store (TestScope.resolved scope) set
                |> TestScope.ok

            Expect.hasLength invalidated 1 "only the fact citing v1 is invalidated"
            Expect.equal invalidated.[0].Metric.Value "revenue" "the v1-citing revenue fact"
        }

        testCaseAsync "invalidation walk follows lineage descendants (derived-from is transitively invalidated)"
        <| async {
            let store = newStore ()
            let lineage = newLineage ()
            let scope = newScope ()

            // v2 was derived from v1 in lineage; a fact cites v2.
            do! lineage.Record(scope, lineageLink "v1" "v2") |> assertOk

            let! _ = store.Assert(TestScope.resolved scope, draftFor "revenue" "v2" 100m)

            let! set = FactInvalidation.invalidationSet lineage scope [ "v1" ]
            Expect.isTrue (Set.contains "v2" set) "v2 (descendant of changed v1) is in the invalidation set"

            let! invalidated =
                FactInvalidation.invalidatedHeads store (TestScope.resolved scope) set
                |> TestScope.ok

            Expect.hasLength invalidated 1 "the v2-citing fact is invalidated via lineage"
        }

        testCaseAsync "invalidation never mutates a stored fact (law L1)"
        <| async {
            let store = newStore ()
            let lineage = newLineage ()
            let scope = newScope ()

            let! asserted =
                store.Assert(TestScope.resolved scope, draftFor "revenue" "v1" 100m)
                |> TestScope.ok

            let! set = FactInvalidation.invalidationSet lineage scope [ "v1" ]

            let! _ =
                FactInvalidation.invalidatedHeads store (TestScope.resolved scope) set
                |> TestScope.ok

            let! reloaded = store.Get(TestScope.resolved scope, asserted.FactId) |> TestScope.ok
            Expect.equal reloaded (Some asserted) "the fact is byte-identical after invalidation — nothing was written"
        }

        // ─── 561.C — UntilUpstreamChange freshness from invalidation ───

        test "deriveFreshness: UntilUpstreamChange goes stale the moment its input changes" {
            let now = DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc)

            let fact =
                {
                    FactId = "f"
                    Subject = {
                        Hierarchy = "geography"
                        Path = [ "uk" ]
                    }
                    Metric = MetricRef "revenue"
                    Value = KernelFixtures.scalar 100m
                    Period = q2
                    AsOf = KernelFixtures.instant (now.AddDays -1.0)
                    Method = Computed("rollup", "1", "p0")
                    Evidence = {
                        ResultRef = None
                        InputHashes = [ "v1" ]
                        TriggerRef = None
                    }
                    Confidence = None
                    Supersedes = None
                    Disclosure = Disclosure.Surfaceable
                }
                : Fact

            // Current + inputs changed ⇒ stale now (the real trigger).
            Expect.equal
                (FactInvalidation.deriveFreshness UntilUpstreamChange fact true true now)
                (FactFreshness.Stale(KernelFixtures.instant now))
                "current fact with changed inputs is stale from now"

            // Current + inputs unchanged ⇒ Stage-0 behaviour (fresh).
            Expect.equal
                (FactInvalidation.deriveFreshness UntilUpstreamChange fact true false now)
                FactFreshness.Fresh
                "unchanged inputs ⇒ byte-for-byte the Stage-0 UntilSuperseded behaviour"

            // A different policy ignores the invalidation signal entirely.
            Expect.equal
                (FactInvalidation.deriveFreshness UntilSuperseded fact true true now)
                FactFreshness.Fresh
                "UntilSuperseded is unaffected by the upstream-change signal"
        }

        // ─── 561.C — per-policy execution ─────────────────────────────

        testCaseAsync "Eager schedules + fires a recompute job; OnQuery defers; Manual surfaces"
        <| async {
            let store = newStore ()
            let lineage = newLineage ()
            let scheduler = RecordingScheduler()
            let scope = newScope ()

            let! _ = store.Assert(TestScope.resolved scope, draftFor "eager_m" "v1" 1m)
            let! _ = store.Assert(TestScope.resolved scope, draftFor "onquery_m" "v1" 2m)
            let! _ = store.Assert(TestScope.resolved scope, draftFor "manual_m" "v1" 3m)

            let registry =
                registryWith [
                    metricDef "eager_m" UntilUpstreamChange (Some Eager)
                    metricDef "onquery_m" UntilUpstreamChange (Some OnQuery)
                    metricDef "manual_m" UntilUpstreamChange (Some Manual)
                ]

            let! outcomes =
                RecomputeJobHandler.reactToDataChange
                    lineage
                    store
                    (scheduler :> IJobScheduler)
                    (Some registry)
                    (TestScope.resolved scope)
                    [ "v1" ]

            let enqueued =
                outcomes
                |> List.choose (function
                    | Enqueued(fid, _) -> Some fid
                    | _ -> None)

            let deferred =
                outcomes
                |> List.choose (function
                    | DeferredToQuery fid -> Some fid
                    | _ -> None)

            let surfaced =
                outcomes
                |> List.choose (function
                    | SurfacedOnly fid -> Some fid
                    | _ -> None)

            Expect.hasLength enqueued 1 "one Eager fact enqueued"
            Expect.hasLength deferred 1 "one OnQuery fact deferred"
            Expect.hasLength surfaced 1 "one Manual fact surfaced"
            Expect.hasLength scheduler.Scheduled 1 "exactly one recompute job scheduled (Eager only)"
            Expect.hasLength scheduler.Triggered 1 "the Eager job was fired (TriggerOnce)"

            let reg = scheduler.Scheduled.[0]
            Expect.equal reg.Handler RecomputeJobHandler.HandlerName "scheduled against the recompute handler"
            Expect.equal reg.ScopeId scope "scheduled in the fact's scope"
        }

        // Phase 1105 — a `Manual` recompute job never fires on its own, so a
        // refused trigger is a recompute that did not start: never `Enqueued`.
        testCaseAsync "a refused recompute trigger is ScheduleFailed, never Enqueued"
        <| async {
            let store = newStore ()
            let lineage = newLineage ()
            let scheduler = RecordingScheduler(TriggerError.SchedulerStopping)
            let scope = newScope ()

            let! _ = store.Assert(TestScope.resolved scope, draftFor "eager_m" "v1" 1m)
            let registry = registryWith [ metricDef "eager_m" UntilUpstreamChange (Some Eager) ]

            let! outcomes =
                RecomputeJobHandler.reactToDataChange
                    lineage
                    store
                    (scheduler :> IJobScheduler)
                    (Some registry)
                    (TestScope.resolved scope)
                    [ "v1" ]

            match outcomes with
            | [ ScheduleFailed(_, error) ] ->
                Expect.stringContains error "trigger was refused" "the outcome says the job did not start"
            | other -> failtestf "expected one ScheduleFailed outcome, got %A" other

            Expect.hasLength scheduler.Scheduled 1 "the job was scheduled"
            Expect.isEmpty scheduler.Triggered "and nothing fired"
        }

        testCaseAsync "the recompute reaction raises a refused trigger, for the decorator to log"
        <| async {
            let store = newStore ()
            let lineage = newLineage ()
            let scheduler = RecordingScheduler(TriggerError.SchedulerStopping) :> IJobScheduler
            let scope = newScope ()

            let! _ = store.Assert(TestScope.resolved scope, draftFor "eager_m" "v1" 1m)
            let registry = registryWith [ metricDef "eager_m" UntilUpstreamChange (Some Eager) ]

            let react =
                ReactiveDataChange.reaction (fun () -> store) (fun () -> lineage) (fun () -> Some scheduler) (fun () ->
                    Some registry)

            let! outcome = react (TestScope.resolved scope) [ "v1" ] |> Async.Catch

            match outcome with
            | Choice2Of2 ex ->
                Expect.stringContains ex.Message "did not start" "the raise names the unstarted recompute"
            | Choice1Of2() -> failtest "a refused recompute trigger must not be dropped by the reaction"
        }

        testCaseAsync "no registry ⇒ every invalidated fact is Manual (surfaced only); nothing scheduled"
        <| async {
            let store = newStore ()
            let lineage = newLineage ()
            let scheduler = RecordingScheduler()
            let scope = newScope ()

            let! _ = store.Assert(TestScope.resolved scope, draftFor "revenue" "v1" 1m)
            let! _ = store.Assert(TestScope.resolved scope, draftFor "cost" "v1" 2m)

            let! outcomes =
                RecomputeJobHandler.reactToDataChange
                    lineage
                    store
                    (scheduler :> IJobScheduler)
                    None
                    (TestScope.resolved scope)
                    [ "v1" ]

            Expect.hasLength outcomes 2 "both invalidated facts classified"

            Expect.isTrue
                (outcomes
                 |> List.forall (function
                     | SurfacedOnly _ -> true
                     | _ -> false))
                "every outcome is SurfacedOnly (Manual default)"

            Expect.isEmpty scheduler.Scheduled "no-policy deployment schedules nothing (GP 11 byte-identical)"
        }

        testCaseAsync "no invalidated facts ⇒ no outcomes, nothing scheduled (GP 13 zero-weight)"
        <| async {
            let store = newStore ()
            let lineage = newLineage ()
            let scheduler = RecordingScheduler()
            let scope = newScope ()

            let! _ = store.Assert(TestScope.resolved scope, draftFor "revenue" "v1" 1m)

            let registry = registryWith [ metricDef "revenue" UntilUpstreamChange (Some Eager) ]

            // A change to an unrelated object invalidates nothing.
            let! outcomes =
                RecomputeJobHandler.reactToDataChange
                    lineage
                    store
                    (scheduler :> IJobScheduler)
                    (Some registry)
                    (TestScope.resolved scope)
                    [ "unrelated" ]

            Expect.isEmpty outcomes "no fact cited the unrelated input"
            Expect.isEmpty scheduler.Scheduled "nothing scheduled"
        }

        // ─── 561.C / 561.D — the recompute job handler ────────────────

        testCaseAsync "handler re-asserts a changed recompute output → supersedes the stale head"
        <| async {
            let store = newStore ()
            let scope = newScope ()

            let! stale =
                store.Assert(TestScope.resolved scope, draftFor "revenue" "v1" 100m)
                |> TestScope.ok

            // Recompute yields the same lineage (subject/metric/period/method)
            // over a NEW input version v2 with a new value → supersedes.
            let recomputer =
                recomputerReturning (fun _ -> Ok(Some(draftFor "revenue" "v2" 120m)))

            let handler = RecomputeJobHandler.create store recomputer noopLogger

            let! result = handler.Execute(jobCtx scope (RecomputeJobHandler.payloadFor stale.FactId))
            Expect.equal result JobResult.Success "recompute succeeds"

            let! heads = store.Query(TestScope.resolved scope, FactQuery.all) |> TestScope.ok
            Expect.hasLength heads 1 "one current head after recompute"
            Expect.equal heads.[0].Value (KernelFixtures.scalar 120m) "the head is the recomputed value"
            Expect.equal heads.[0].Supersedes (Some stale.FactId) "the new head supersedes the stale one (derived edge)"
        }

        testCaseAsync "handler idempotent on unchanged recompute output (content addressing)"
        <| async {
            let store = newStore ()
            let scope = newScope ()

            let! original =
                store.Assert(TestScope.resolved scope, draftFor "revenue" "v1" 100m)
                |> TestScope.ok

            // Recompute produces the identical tuple → Assert is a no-op.
            let recomputer =
                recomputerReturning (fun _ -> Ok(Some(draftFor "revenue" "v1" 100m)))

            let handler = RecomputeJobHandler.create store recomputer noopLogger

            let! result = handler.Execute(jobCtx scope (RecomputeJobHandler.payloadFor original.FactId))
            Expect.equal result JobResult.Success "recompute succeeds"

            let! heads = store.Query(TestScope.resolved scope, FactQuery.all) |> TestScope.ok
            Expect.hasLength heads 1 "still exactly one head — no churn"
            Expect.equal heads.[0].FactId original.FactId "same content-addressed id; no supersession written"
            Expect.equal heads.[0].Supersedes None "no supersession edge for an unchanged re-assert"
        }

        testCaseAsync "handler treats no-recompute-path (Ok None) as a success no-op"
        <| async {
            let store = newStore ()
            let scope = newScope ()

            let! original =
                store.Assert(TestScope.resolved scope, draftFor "revenue" "v1" 100m)
                |> TestScope.ok

            // The default recomputer (no engine) — Ok None for every fact.
            let handler = RecomputeJobHandler.create store (NoFactRecomputer()) noopLogger

            let! result = handler.Execute(jobCtx scope (RecomputeJobHandler.payloadFor original.FactId))
            Expect.equal result JobResult.Success "no recompute path is a success no-op, not a failure"

            let! heads = store.Query(TestScope.resolved scope, FactQuery.all) |> TestScope.ok
            Expect.hasLength heads 1 "the stale fact stands; nothing recomputed"
        }

        testCaseAsync "handler transient-fails when the recomputer errors"
        <| async {
            let store = newStore ()
            let scope = newScope ()

            let! original =
                store.Assert(TestScope.resolved scope, draftFor "revenue" "v1" 100m)
                |> TestScope.ok

            let recomputer = recomputerReturning (fun _ -> Error "engine busy")
            let handler = RecomputeJobHandler.create store recomputer noopLogger

            let! result = handler.Execute(jobCtx scope (RecomputeJobHandler.payloadFor original.FactId))

            match result with
            | JobResult.TransientFailure _ -> ()
            | other -> failtestf "expected TransientFailure, got %A" other
        }

        testCaseAsync "Phase 1554 — a damaged stored fact ends the recompute once, naming the fact"
        <| async {
            let storage =
                InMemoryBlobStorage.InMemoryBlobStorage() :> ToolUp.Platform.BlobStorage.IBlobStorage

            let store = BlobFactStore.create storage (InMemoryEventStore.InMemoryEventStore())

            let scope = newScope ()

            let! original =
                store.Assert(TestScope.resolved scope, draftFor "revenue" IFactStoreContract.IntegritySeedInput 100m)
                |> TestScope.ok

            let name = sprintf "_facts/%s.json" original.FactId

            match! storage.Download(scope, name) with
            | Ok bytes ->
                let damaged = IFactStoreContract.tamper (Text.Encoding.UTF8.GetString bytes)
                let! _ = storage.Upload(scope, name, Text.Encoding.UTF8.GetBytes damaged)
                ()
            | Error e -> failtestf "the fact blob did not download: %s" e

            let recomputer =
                recomputerReturning (fun _ -> Ok(Some(draftFor "revenue" "v2" 120m)))

            let handler = RecomputeJobHandler.create store recomputer noopLogger
            let! result = handler.Execute(jobCtx scope (RecomputeJobHandler.payloadFor original.FactId))

            match result with
            | JobResult.PermanentFailure reason ->
                Expect.stringContains reason original.FactId "the job record names the fact"
                Expect.stringContains reason "fact-id-mismatch" "and what was found"
            | other -> failtestf "expected a permanent failure (one attempt), got %A" other
        }

        testCaseAsync "Phase 1554 — a recompute over a store that cannot be reached is retried"
        <| async {
            let storage =
                IFactStoreContract.FaultableBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())

            let store =
                BlobFactStore.create
                    (storage :> ToolUp.Platform.BlobStorage.IBlobStorage)
                    (InMemoryEventStore.InMemoryEventStore())

            let scope = newScope ()

            let! original =
                store.Assert(TestScope.resolved scope, draftFor "revenue" "v1" 100m)
                |> TestScope.ok

            storage.Fault()
            let handler = RecomputeJobHandler.create store (NoFactRecomputer()) noopLogger
            let! result = handler.Execute(jobCtx scope (RecomputeJobHandler.payloadFor original.FactId))

            match result with
            | JobResult.TransientFailure reason -> Expect.stringContains reason "injected" "the storage's reason"
            | other -> failtestf "expected a transient failure (retried), got %A" other
        }

        testCaseAsync "handler refuses by name a job that carries no resolver-minted scope"
        <| async {
            let store = newStore ()
            let scope = newScope ()

            let! original =
                store.Assert(TestScope.resolved scope, draftFor "revenue" "v1" 100m)
                |> TestScope.ok

            let recomputer =
                recomputerReturning (fun _ -> Ok(Some(draftFor "revenue" "v2" 120m)))

            let handler = RecomputeJobHandler.create store recomputer noopLogger

            let! result =
                handler.Execute(
                    jobCtxCarrying scope ResolvedScope.anonymous (RecomputeJobHandler.payloadFor original.FactId)
                )

            match result with
            | JobResult.PermanentFailure reason ->
                Expect.stringContains reason "carries no resolver-minted scope" "the refusal names why"
            | other -> failtestf "expected a refusal by name, got %A" other

            let! heads = store.Query(TestScope.resolved scope, FactQuery.all) |> TestScope.ok
            Expect.equal (heads |> List.map _.FactId) [ original.FactId ] "nothing was recomputed under a string scope"
        }

        testCaseAsync "handler no-ops (success) when the target fact is gone"
        <| async {
            let store = newStore ()
            let scope = newScope ()

            let handler = RecomputeJobHandler.create store (NoFactRecomputer()) noopLogger
            let! result = handler.Execute(jobCtx scope (RecomputeJobHandler.payloadFor "nonexistent-fact"))
            Expect.equal result JobResult.Success "a missing fact is a no-op success (retry won't help, not a failure)"
        }

        test "handler rejects a malformed payload as PermanentFailure" {
            let store = newStore ()
            let scope = newScope ()
            let handler = RecomputeJobHandler.create store (NoFactRecomputer()) noopLogger

            let result =
                handler.Execute(jobCtx scope "not json at all") |> Async.RunSynchronously

            match result with
            | JobResult.PermanentFailure _ -> ()
            | other -> failtestf "expected PermanentFailure, got %A" other
        }
    ]