module ToolUp.Platform.Tests.InProcess.FactStoreTests

// Phase 704 — batch fact assertion: the semantics ride the contract
// pack above (both read models); this is the summarised-audit half —
// one FactBatchAsserted row per batch, the per-fact shape kept for
// scalar Assert, and the deliberate audit of an all-idempotent batch.

// Phase 701 — population fact query: the registry-directed half of the
// IFactStore population contract (DirectionOfBetter ordering, the
// Neutral / unregistered refusals, D19 canonical-vs-all selection) plus
// the population pipeline measured at the requirement's cardinality.

// Phase 702 — the metric surface: the same IFactStore contract run a
// second time through the derived current-heads read model, the two
// paths' population results compared directly across a query matrix,
// the maintenance paths (supersession / competition / neighbouring
// metric / out-of-band write / flush-and-rebuild / AsOf bypass /
// fallback threshold), and the read measured at 100,000 heads.

// Phase 890 — the blob fact store's point-read index: the IFactStore
// contract with the index forced on, the indexed and enumerating reads
// compared across a query matrix, the read counts at two scope sizes,
// index deletion / failed writes / out-of-band facts / rebuild and
// consistency, the threshold, and the fan-out bound.

open System
open System.Text
open System.Text.Json
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Remoting.Json.SystemTextJson
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Jobs

// ─── BlobFactStore — IFactStore contract binding + audit / freshness ──
//
// Binds the `IFactStore` contract pack to the Phase 520 blob-backed
// default over an `InMemoryBlobStorage` + an `InMemoryEventStore`, then
// adds the impl-specific audit-emission and freshness-derivation tests
// the generic contract does not (audit capture is construction-specific).
// The fact store audits to `IEventStore` under the reserved `_facts`
// source module.

let private newScope () = "team-" + Guid.NewGuid().ToString("N")

let private factory () : IFactStore * string * string =
    let store =
        BlobFactStore.create (InMemoryBlobStorage.InMemoryBlobStorage()) (InMemoryEventStore.InMemoryEventStore())

    store, newScope (), newScope ()

/// The generic contract pack bound to BlobFactStore.
let tests = IFactStoreContract.tests "BlobFactStore" factory

/// A registry-backed BlobFactStore for the registry-directed half of the
/// population contract (Phase 701) — `RegistryDirection` ordering and the
/// D19 canonical selection are registry facts, so the registry-less
/// `factory` above cannot exhibit either.
let private registryFactory (registry: IMetricRegistry) : IFactStore * string * string =
    let store =
        BlobFactStore.createWithRegistry
            (InMemoryBlobStorage.InMemoryBlobStorage())
            (InMemoryEventStore.InMemoryEventStore())
            (Some registry)

    store, newScope (), newScope ()

/// The registry-directed population contract bound to BlobFactStore.
let populationRegistryTests =
    IFactStoreContract.populationRegistryTests "BlobFactStore" registryFactory

// ─── The same contract, through the metric surface (Phase 702) ───────
//
// The surface is only *worth* consulting above a size a test suite cannot
// reach, so a threshold-respecting binding would exercise none of it. Both
// bindings below therefore run at `FactSurfaceOptions.always`, which puts
// the entire `IFactStore` contract — every point read, every population
// case, both halves — through the indexed path against the same
// assertions the enumerating bindings above satisfy.
//
// That is the phase's equivalence claim stated as coverage rather than as
// prose: not "we checked the two agree on one seeded population", but "the
// contract that defines what an `IFactStore` means holds through either
// read model". The dedicated byte-for-byte comparison further down is the
// complementary evidence — it compares the two paths' *results* directly,
// on shapes the contract does not enumerate.

let private surfaceFactory () : IFactStore * string * string =
    let store =
        BlobFactStore.createWithSurface
            (InMemoryBlobStorage.InMemoryBlobStorage())
            (InMemoryEventStore.InMemoryEventStore())
            None
            (fun () -> DateTime.UtcNow)
            FactSurfaceOptions.always

    store, newScope (), newScope ()

/// The generic contract pack bound to a surface-backed BlobFactStore.
let surfaceTests =
    IFactStoreContract.tests "BlobFactStore (metric surface)" surfaceFactory

let private surfaceRegistryFactory (registry: IMetricRegistry) : IFactStore * string * string =
    let store =
        BlobFactStore.createWithSurface
            (InMemoryBlobStorage.InMemoryBlobStorage())
            (InMemoryEventStore.InMemoryEventStore())
            (Some registry)
            (fun () -> DateTime.UtcNow)
            FactSurfaceOptions.always

    store, newScope (), newScope ()

/// The registry-directed population contract bound to a surface-backed
/// BlobFactStore.
let surfacePopulationRegistryTests =
    IFactStoreContract.populationRegistryTests "BlobFactStore (metric surface)" surfaceRegistryFactory

let private q2: TemporalExtent =
    KernelFixtures.period
        (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "Q2-2026")

let private scalarDraft inputHash value : FactDraft = {
    Subject = {
        Hierarchy = "geography"
        Path = [ "uk" ]
    }
    Metric = MetricRef "revenue"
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

let private newStore () =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let store = BlobFactStore.create (InMemoryBlobStorage.InMemoryBlobStorage()) events
    store, events

// ─── Population read at the requirement's cardinality (Phase 701) ────
//
// The population tier exists for a deployment tracking ~300,000 subjects
// with one metric each, so "interactive at that cardinality" is a claim
// that has to be MEASURED rather than asserted — and measured on the two
// halves separately, because they scale differently and only one of them
// is Phase 701's job.
//
//   - The **decidable pipeline** (subject predicate → threshold →
//     ranking → statistics) is pure, lives in `PopulationQueryTypes`, and
//     is shared verbatim by every implementation. It is exercised here at
//     the full 300,000, so the indexed read model built on top of it
//     inherits a measured floor rather than a hoped-for one.
//   - The **blob enumeration** in `BlobFactStore` is one full head scan
//     per question. It is correct at any size and, as the phase says,
//     efficient only at small — the second test measures the per-head
//     cost so the extrapolation to 300,000 is a number rather than an
//     adjective.
//
// Neither test asserts a wall-clock bound. A timing assertion is a bomb
// with a date on it — it passes on the machine that wrote it and fails on
// whichever runner is busiest. They measure, print, and assert only
// correctness.

let private baseAsOf = DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc)

let private syntheticEvidence: Evidence = {
    ResultRef = None
    InputHashes = [ "h" ]
    TriggerRef = None
}

let private syntheticMethod = Computed("rollup", "1", "p0")

/// `fact` under its own content address (`Fact.computeFor`). A store reads a
/// fact only when its id is the digest of its members, so a fact built here
/// and then given a different subject, metric, period, method or evidence is
/// re-addressed before it is written or compared with one read back.
let private identified (fact: Fact) : Fact = {
    fact with
        FactId = Fact.computeFor fact
}

/// A head per index. Its evidence names the index, so two synthetic facts in
/// one lineage (a head and its successor) are two facts, not one.
let private syntheticFact (index: int) (value: FactValue) : Fact =
    identified {
        FactId = ""
        Subject = {
            Hierarchy = "geography"
            Path = [ "eu"; sprintf "sku-%06d" index ]
        }
        Metric = MetricRef "elasticity"
        Value = value
        Period = q2
        AsOf = KernelFixtures.instant baseAsOf
        Method = syntheticMethod
        Evidence = {
            syntheticEvidence with
                InputHashes = [ sprintf "h%d" index ]
        }
        Confidence = None
        Supersedes = None
        Disclosure = Disclosure.Surfaceable
    }

/// The stated cardinality of the operator requirement this tier exists
/// for. `(i * 7) % PopulationSize` is a bijection over `0 .. size - 1`
/// (7 is coprime with the size), so the seeded values are a scrambled
/// permutation with exactly known extremes and mean — a measured sort
/// over unsorted input, not a rehearsal over a pre-ordered one.
[<Literal>]
let private PopulationSize = 300_000

/// Members carrying a queryable data gap — counted in the summary, never
/// ranked, and present so the non-comparable path is measured too.
[<Literal>]
let private AbsentMembers = 1_000

let populationScaleTests =
    testList "Phase 701 population read at scale" [

        test "the population pipeline ranks and summarises 300,000 subjects" {
            let build = Diagnostics.Stopwatch.StartNew()

            let population = [
                for i in 0 .. PopulationSize - 1 do
                    syntheticFact i (KernelFixtures.scalar (decimal ((i * 7) % PopulationSize)))

                for i in PopulationSize .. PopulationSize + AbsentMembers - 1 do
                    syntheticFact i (Absent "no data loaded for this period")
            ]

            build.Stop()

            let stopwatch = Diagnostics.Stopwatch.StartNew()
            let ranked = PopulationRanking.rank HighestFirst population

            let stats =
                PopulationStats.ofPopulation
                    (fun f -> Freshness.derive UntilSuperseded f true (KernelFixtures.instant baseAsOf))
                    population

            let top = ranked |> List.truncate PopulationQuery.MaxTopK
            stopwatch.Stop()

            printfn
                "Phase 701 scale: %d members (%d comparable) — seed %dms, rank+summarise %dms (%.2f us/member)"
                stats.FactCount
                stats.ComparableCount
                build.ElapsedMilliseconds
                stopwatch.ElapsedMilliseconds
                (float stopwatch.ElapsedMilliseconds * 1000.0 / float stats.FactCount)

            Expect.equal stats.FactCount (PopulationSize + AbsentMembers) "every seeded member is in the population"
            Expect.equal stats.SubjectCount (PopulationSize + AbsentMembers) "one subject each"
            Expect.equal stats.ComparableCount PopulationSize "the Absent members carry no magnitude"
            Expect.equal stats.NonComparableCount AbsentMembers "and are counted rather than dropped"
            Expect.equal stats.Minimum (Some 0m) "smallest of the permutation"
            Expect.equal stats.Maximum (Some(decimal (PopulationSize - 1))) "largest of the permutation"
            Expect.equal stats.Mean (Some 149999.5m) "exact mean of 0 .. 299,999"

            Expect.equal
                (top |> List.truncate 3 |> List.map _.Value)
                [
                    KernelFixtures.scalar 299999m
                    KernelFixtures.scalar 299998m
                    KernelFixtures.scalar 299997m
                ]
                "the ceiling page is the true top of the population"

            Expect.equal (List.length top) PopulationQuery.MaxTopK "the ranking is bounded by the ceiling"

            Expect.equal
                stats.Freshness.FreshCount
                (PopulationSize + AbsentMembers)
                "current heads under UntilSuperseded are fresh"
        }

        testCaseAsync "a blob-backed population read is one enumeration over the scope's heads"
        <| async {
            // Deliberately modest: `Assert` re-enumerates the scope on
            // every call to derive the supersession edge, so SEEDING is
            // quadratic even though the READ is linear. The read is what
            // is being measured.
            let seedSize = 500
            let store, _ = newStore ()
            let scope = newScope ()

            let seeding = Diagnostics.Stopwatch.StartNew()

            for i in 0 .. seedSize - 1 do
                let! r =
                    store.Assert(
                        TestScope.resolved scope,
                        {
                            Subject = {
                                Hierarchy = "geography"
                                Path = [ "eu"; sprintf "sku-%06d" i ]
                            }
                            Metric = MetricRef "elasticity"
                            Value = KernelFixtures.scalar (decimal ((i * 7) % seedSize))
                            Period = q2
                            Method = syntheticMethod
                            Evidence = syntheticEvidence
                            Confidence = None
                            Disclosure = Disclosure.Surfaceable
                        }
                    )

                match r with
                | Ok _ -> ()
                | Error e -> failtestf "seed %d failed: %s" i (FactStoreError.describe e)

            seeding.Stop()

            let query = {
                PopulationQuery.create (MetricRef "elasticity") "geography" with
                    Level = Some 2
                    Ordering = Descending
                    TopK = 5
            }

            // Warm, then measure — the first read pays the deserialisation
            // of every blob for the first time.
            let! _ = store.QueryPopulation(TestScope.resolved scope, query)
            let reading = Diagnostics.Stopwatch.StartNew()
            let! r = store.QueryPopulation(TestScope.resolved scope, query)
            reading.Stop()

            match r with
            | Error e -> failtestf "population read refused: %s" (FactStoreError.describe e)
            | Ok population ->
                printfn
                    "Phase 701 blob read: %d heads — seed %dms, read %dms (%.3f ms/head; ~%.1fs extrapolated to 300,000)"
                    population.Stats.FactCount
                    seeding.ElapsedMilliseconds
                    reading.ElapsedMilliseconds
                    (float reading.ElapsedMilliseconds / float seedSize)
                    (float reading.ElapsedMilliseconds / float seedSize * 300000.0 / 1000.0)

                Expect.equal population.Stats.FactCount seedSize "the whole seeded population"
                Expect.equal population.Stats.SubjectCount seedSize "one head per subject"

                Expect.equal
                    (population.Ranked |> List.map _.Value)
                    [
                        KernelFixtures.scalar (decimal (seedSize - 1))
                        KernelFixtures.scalar (decimal (seedSize - 2))
                        KernelFixtures.scalar (decimal (seedSize - 3))
                        KernelFixtures.scalar (decimal (seedSize - 4))
                        KernelFixtures.scalar (decimal (seedSize - 5))
                    ]
                    "the top of the population, ordered"

                Expect.isTrue population.Truncated "the rest of the population stayed out of the answer"
        }
    ]

// ─── Batch assertion — the summarised audit (Phase 704) ──────────────
//
// The contract pack holds the *semantics* (idempotency, in-batch
// supersession, scalar equivalence, scope isolation, the malformed-batch
// refusal) against every implementation. What lives here is the half a
// generic contract cannot see: which audit rows a batch emits, and which
// it deliberately does not. Audit capture is construction-specific —
// these need the store's `IEventStore` in hand.

let private batchDrafts count =
    [ for i in 1..count -> scalarDraft (sprintf "hash-%d" i) (decimal (i * 10)) ]
    |> List.mapi (fun i d -> {
        d with
            Subject = {
                Hierarchy = "geography"
                Path = [ sprintf "m%d" i ]
            }
    })

let private factRows (rows: ModuleEvent list) =
    rows
    |> List.filter (fun e -> e.EventType = FactEvents.AssertedType || e.EventType = FactEvents.SupersededType)

let private batchRows (rows: ModuleEvent list) =
    rows |> List.filter (fun e -> e.EventType = FactEvents.BatchAssertedType)

/// The batch size the phase's acceptance names. Large enough that the
/// per-fact path's cost (one full log scan per assert) would be
/// quadratic, which is the whole reason this member exists.
[<Literal>]
let private AcceptanceBatchSize = 10_000

let batchAssertTests =
    testList "BlobFactStore batch assertion (Phase 704)" [

        // The acceptance sentence, run at the cardinality it names. The
        // "same store state as asserting each draft once" half is proved
        // by the contract pack's scalar/batch equivalence case at a size
        // where BOTH paths are runnable — 10,000 sequential `Assert`s each
        // re-scan the whole log, so the comparison at this size would
        // measure the enumeration, not the equivalence. What is measured
        // here is what only shows up at size: the counts, the census, and
        // that a re-run is genuinely a no-op rather than a cheap-looking
        // rewrite.
        testCaseAsync "a 10,000-draft batch asserted twice: 10,000 facts, two audit rows, 10,000 idempotent skips"
        <| async {
            let store, events = newStore ()
            let scope = newScope ()

            let drafts = [
                for i in 1..AcceptanceBatchSize ->
                    {
                        scalarDraft (sprintf "hash-%06d" i) (decimal i) with
                            Subject = {
                                Hierarchy = "geography"
                                Path = [ "eu"; sprintf "sku-%06d" i ]
                            }
                    }
            ]

            let firstRun = Diagnostics.Stopwatch.StartNew()
            let! r1 = store.AssertBatch(TestScope.resolved scope, drafts)
            firstRun.Stop()

            let secondRun = Diagnostics.Stopwatch.StartNew()
            let! r2 = store.AssertBatch(TestScope.resolved scope, drafts)
            secondRun.Stop()

            printfn
                "Phase 704: %d drafts asserted in %dms; the unchanged re-run in %dms"
                AcceptanceBatchSize
                firstRun.ElapsedMilliseconds
                secondRun.ElapsedMilliseconds

            match r1, r2 with
            | Ok first, Ok second ->
                Expect.equal first.AssertedCount AcceptanceBatchSize "every draft asserted the first time"
                Expect.equal first.IdempotentCount 0 "and none skipped"

                Expect.equal second.IdempotentCount AcceptanceBatchSize "the whole re-run is idempotent skips"
                Expect.equal second.AssertedCount 0 "no fact was written the second time"
                Expect.equal second.SupersedingCount 0 "and nothing superseded"

                let! stored = store.Query(TestScope.resolved scope, FactQuery.all) |> TestScope.ok
                Expect.equal stored.Length AcceptanceBatchSize "the store holds one fact per draft, not two"

                let! rows = events.ReadBySource(scope, FactEvents.SourceModule)
                Expect.equal (List.length (batchRows rows)) 2 "one summarised audit row per batch"

                Expect.isEmpty
                    (factRows rows)
                    "and not 10,000 per-fact rows — that is the audit cost this member removes"
            | Error e, _
            | _, Error e -> failtestf "expected Ok from both batches, got %s" (FactStoreError.describe e)
        }


        testCaseAsync "a batch emits ONE summarised row and no per-fact rows"
        <| async {
            let store, events = newStore ()
            let scope = newScope ()

            let! r = store.AssertBatch(TestScope.resolved scope, batchDrafts 20)

            match r with
            | Error e -> failtestf "expected Ok, got %s" (FactStoreError.describe e)
            | Ok receipt ->
                let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

                Expect.equal
                    (List.length (batchRows rows))
                    1
                    "one FactBatchAsserted row for the batch — not one per fact (GP 6, summarised)"

                Expect.isEmpty
                    (factRows rows)
                    "and none of the per-fact shape, which stays the scalar path's (task 704.C)"

                // The row carries the receipt the caller was told, so the
                // audit trail and the return value cannot disagree.
                let payload =
                    JsonSerializer.Deserialize<FactBatchAssertedEvent>(
                        (List.head (batchRows rows)).Payload,
                        PlatformJson.options
                    )

                Expect.equal payload.Receipt.Digest receipt.Digest "the audited digest is the receipt's digest"
                Expect.equal payload.Receipt.DraftCount 20 "over all twenty drafts"
                Expect.equal payload.Receipt.AssertedCount 20 "all newly asserted"
        }

        testCaseAsync "the scalar path keeps the per-fact shape beside it"
        <| async {
            let store, events = newStore ()
            let scope = newScope ()

            let! _ = store.Assert(TestScope.resolved scope, scalarDraft "hashA" 100m)
            let! _ = store.Assert(TestScope.resolved scope, scalarDraft "hashB" 110m)
            let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

            Expect.equal (List.length (factRows rows)) 3 "two FactAsserted plus the one FactSuperseded"
            Expect.isEmpty (batchRows rows) "and no batch row — Assert is a batch of one internally, not externally"
        }

        testCaseAsync "a superseding batch audits the supersession through the receipt, not through per-fact rows"
        <| async {
            let store, events = newStore ()
            let scope = newScope ()

            let first = batchDrafts 5
            let! _ = store.AssertBatch(TestScope.resolved scope, first)

            // Same subjects, changed inputs — every draft supersedes.
            let second =
                first
                |> List.mapi (fun i d -> {
                    d with
                        Evidence = {
                            d.Evidence with
                                InputHashes = [ sprintf "hash-%d-v2" i ]
                        }
                })

            let! r = store.AssertBatch(TestScope.resolved scope, second)

            match r with
            | Error e -> failtestf "expected Ok, got %s" (FactStoreError.describe e)
            | Ok receipt ->
                Expect.equal receipt.SupersedingCount 5 "every draft superseded its predecessor"
                Expect.equal receipt.AssertedCount 0 "none of them was new to its lineage"

                let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

                Expect.isEmpty
                    (factRows rows)
                    "no FactSuperseded rows — the supersession is attributable through the batch digest"

                Expect.equal (List.length (batchRows rows)) 2 "one summarised row per batch"
        }

        testCaseAsync "an all-idempotent batch still audits one row — 'it re-ran and nothing moved' is a claim"
        <| async {
            let store, events = newStore ()
            let scope = newScope ()

            let drafts = batchDrafts 4
            let! _ = store.AssertBatch(TestScope.resolved scope, drafts)
            let! r = store.AssertBatch(TestScope.resolved scope, drafts)

            match r with
            | Error e -> failtestf "expected Ok, got %s" (FactStoreError.describe e)
            | Ok receipt ->
                Expect.equal receipt.IdempotentCount 4 "nothing was written"

                let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

                // Deliberately UNLIKE the scalar idempotent re-assert,
                // which audits nothing: a scalar caller learns "no state
                // changed" from its own return value, while a
                // population-scale producer needs durable evidence that
                // the run happened and found nothing to do.
                Expect.equal (List.length (batchRows rows)) 2 "the second, empty-handed batch is audited too"
        }
    ]

let auditAndFreshnessTests =
    testList "BlobFactStore audit + freshness (Phase 520)" [

        testCaseAsync "a new assertion emits a FactAsserted event under _facts (and no FactSuperseded when first)"
        <| async {
            let store, events = newStore ()
            let scope = newScope ()

            let! _ = store.Assert(TestScope.resolved scope, scalarDraft "hashA" 100m)
            let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

            Expect.isTrue (rows |> List.exists (fun e -> e.EventType = FactEvents.AssertedType)) "FactAsserted emitted"

            Expect.isFalse
                (rows |> List.exists (fun e -> e.EventType = FactEvents.SupersededType))
                "no supersession on the first fact"
        }

        testCaseAsync "an idempotent re-assertion emits no further audit (no state change)"
        <| async {
            let store, events = newStore ()
            let scope = newScope ()

            let! _ = store.Assert(TestScope.resolved scope, scalarDraft "hashA" 100m)
            let! afterFirst = events.ReadBySource(scope, FactEvents.SourceModule)
            let! _ = store.Assert(TestScope.resolved scope, scalarDraft "hashA" 100m)
            let! afterSecond = events.ReadBySource(scope, FactEvents.SourceModule)

            Expect.equal afterSecond.Length afterFirst.Length "no new audit rows for an idempotent re-assert"
        }

        testCaseAsync "a superseding assertion emits FactSuperseded"
        <| async {
            let store, events = newStore ()
            let scope = newScope ()

            let! _ = store.Assert(TestScope.resolved scope, scalarDraft "hashA" 100m)
            let! _ = store.Assert(TestScope.resolved scope, scalarDraft "hashB" 110m)
            let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

            Expect.isTrue
                (rows |> List.exists (fun e -> e.EventType = FactEvents.SupersededType))
                "FactSuperseded emitted on supersession"
        }

        testCaseAsync
            "human-asserted fact: re-asserting a different value supersedes within the principal's lineage (D18)"
        <| async {
            let store, _ = newStore ()
            let scope = newScope ()

            let haDraft value : FactDraft = {
                scalarDraft "ignored" value with
                    Method = HumanAsserted "cfo"
                    Evidence = {
                        ResultRef = None
                        InputHashes = []
                        TriggerRef = None
                    }
            }

            let! f1 = store.Assert(TestScope.resolved scope, haDraft 100m)
            let! f2 = store.Assert(TestScope.resolved scope, haDraft 200m)

            match f1, f2 with
            | Ok a, Ok b ->
                Expect.notEqual b.FactId a.FactId "different asserted value → new id"
                Expect.equal b.Supersedes (Some a.FactId) "supersedes within the principal's lineage"
            | _ -> failtest "both asserts should succeed"
        }

        // ─── Freshness derivation (pure; no stored flag — L1/D2) ───────

        test "Freshness.derive honours FreshFor / UntilSuperseded without storing a flag" {
            let asOf = DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc)
            let at (d: DateTime) = KernelFixtures.instant d

            let fact: Fact = {
                FactId = "x"
                Subject = { Hierarchy = "h"; Path = [] }
                Metric = MetricRef "m"
                Value = KernelFixtures.scalar 1m
                Period = q2
                AsOf = at asOf
                Method = Computed("o", "1", "p")
                Evidence = {
                    ResultRef = None
                    InputHashes = []
                    TriggerRef = None
                }
                Confidence = None
                Supersedes = None
                Disclosure = Disclosure.Surfaceable
            }

            let policy = FreshFor 86_400 // one day

            Expect.equal
                (Freshness.derive policy fact true (at (asOf.AddHours 12.0)))
                FactFreshness.Fresh
                "within window → Fresh"

            match Freshness.derive policy fact true (at (asOf.AddDays 2.0)) with
            | FactFreshness.Stale _ -> ()
            | FactFreshness.Fresh -> failtest "past the window → Stale"

            // UntilSuperseded: fresh exactly while current.
            Expect.equal
                (Freshness.derive UntilSuperseded fact true (at (asOf.AddDays 999.0)))
                FactFreshness.Fresh
                "current → Fresh regardless of age"

            match Freshness.derive UntilSuperseded fact false (at (asOf.AddSeconds 1.0)) with
            | FactFreshness.Stale _ -> ()
            | FactFreshness.Fresh -> failtest "superseded → Stale"
        }
    ]

// ─── The metric surface (Phase 702) ──────────────────────────────────
//
// Phase 701 established the shape of the answer and measured the cost of
// producing it: 0.200 ms per head, one blob read and one JSON
// deserialisation each, which is a minute per question at the 300,000
// subjects the tier exists for. Phase 702's claim is that a derived
// current-heads projection answers the same questions with the same bytes
// and a bounded number of fact reads.
//
// "The same bytes" is checked three ways here, deliberately overlapping:
//
//   1. The whole `IFactStore` contract runs a second time through the
//      surface (`surfaceTests` / `surfacePopulationRegistryTests` above).
//   2. The two paths' `PopulationResult` values are compared directly,
//      over one seeded population and a matrix of query shapes — including
//      shapes the contract does not enumerate, and subject paths carrying
//      every character the projection's wire format escapes.
//   3. The projection's *maintenance* is exercised where it could silently
//      diverge: supersession, method competition, a neighbouring metric, a
//      fact written straight into the log behind the store's back, and a
//      flushed surface.
//
// Nothing below asserts a wall-clock bound. The scale test at the end
// measures and prints; a timing assertion is a bomb with a date on it.

/// An `IBlobStorage` decorator that counts the reads reaching the backing
/// store. The point of an indexed read model is that a question stops
/// costing one fact read per subject — a *structural* property, so it is
/// asserted structurally here rather than inferred from a clock. Internal
/// rather than private so the browse pack (Phase 1122) counts its handler's
/// reads with the same probe.
type internal CountingBlobStorage(inner: IBlobStorage) =
    let gate = obj ()
    let mutable downloads = 0
    let mutable lists = 0
    let mutable surfaceDownloads = 0
    let mutable surfaceUploads = 0

    member _.Downloads = lock gate (fun () -> downloads)

    /// Downloads of a metric-surface snapshot (Phase 891) — the read the
    /// parse cache exists to avoid. Also counted in `Downloads`.
    member _.SurfaceDownloads = lock gate (fun () -> surfaceDownloads)

    /// `List` calls since the last reset (Phase 890) — a listing returns
    /// names only, so it is counted apart from the reads that fetch a blob.
    member _.Lists = lock gate (fun () -> lists)

    /// Writes of a metric-surface snapshot (Phase 1134) — one per rebuild or
    /// incremental fold that lands, so concurrent readers of one cold metric
    /// are seen to share one rebuild.
    member _.SurfaceUploads = lock gate (fun () -> surfaceUploads)

    member _.Reset() =
        lock gate (fun () ->
            downloads <- 0
            lists <- 0
            surfaceDownloads <- 0
            surfaceUploads <- 0)

    interface IBlobStorage with
        // Phase 741 — no bounded multi-part commit primitive here; callers assemble through memory.
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            ToolUp.Platform.BlobStorage.composeNotSupported "test double"

        member _.Upload(container, blobName, content) =
            if blobName.StartsWith(FactSurface.Prefix, StringComparison.Ordinal) then
                lock gate (fun () -> surfaceUploads <- surfaceUploads + 1)

            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = async {
            lock gate (fun () ->
                downloads <- downloads + 1

                if blobName.StartsWith(FactSurface.Prefix, StringComparison.Ordinal) then
                    surfaceDownloads <- surfaceDownloads + 1)

            return! inner.Download(container, blobName)
        }

        member _.Delete(container, blobName) = inner.Delete(container, blobName)

        member _.List(container, prefix) = async {
            lock gate (fun () -> lists <- lists + 1)
            return! inner.List(container, prefix)
        }

        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)

/// The disclosure-taint index pack bound to BlobFactStore twice: over a
/// storage offering conditional writes (the index is maintained by the
/// writes under its ETag) and over one that does not (the index is
/// reconciled on read).
let taintIndexSourceTests =
    let harness (storage: unit -> IBlobStorage) () : IDisclosureTaintIndexSourceContract.TaintIndexHarness =
        let store =
            BlobFactStore(storage (), InMemoryEventStore.InMemoryEventStore(), (fun () -> DateTime.UtcNow))

        {
            Source = store
            Store = store
            ScopeA = newScope ()
            ScopeB = newScope ()
            Rebuilds = Some(fun () -> store.TaintIndexRebuilds)
        }

    testList "BlobFactStore — the disclosure-taint index" [
        IDisclosureTaintIndexSourceContract.tests
            "BlobFactStore (conditional storage)"
            (harness (fun () -> InMemoryBlobStorage.InMemoryBlobStorage()))
        IDisclosureTaintIndexSourceContract.tests
            "BlobFactStore (unconditional storage)"
            (harness (fun () -> CountingBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())))
    ]

/// A deterministic, strictly-increasing clock. Transaction times that
/// cannot collide keep the supersession edges — and therefore both read
/// paths' view of which head is current — free of any dependence on how
/// fast the machine happened to run the seed.
let private steppingClock (start: DateTime) : unit -> DateTime =
    let current = ref start

    fun () ->
        let value = current.Value
        current.Value <- value.AddSeconds 1.0
        value

let private elasticityMetric (canonical: string option) : MetricDefinition = {
    KernelFixtures.metric "elasticity" "Elasticity" "ratio" "ratio" "N2" with
        Direction = HigherIsBetter
        CanonicalMethod = canonical
}

let private surfaceRegistry: IMetricRegistry =
    MetricRegistry.build [
        {
            Module = "test"
            Definition = elasticityMetric (Some "computed:rollup")
        }
    ] []

let private draftAt
    (path: string list)
    (metric: string)
    (method': MethodRef)
    (value: FactValue)
    (inputHash: string)
    : FactDraft =
    {
        Subject = { Hierarchy = "geography"; Path = path }
        Metric = MetricRef metric
        Value = value
        Period = q2
        Method = method'
        Evidence = {
            ResultRef = None
            InputHashes = [ inputHash ]
            TriggerRef = None
        }
        Confidence = None
        Disclosure = Disclosure.Surfaceable
    }

let private rollup = Computed("rollup", "1", "p0")

let private elasticity = MetricRef "elasticity"

let private assertSeed (store: IFactStore) (scope: string) (d: FactDraft) = async {
    let! r = store.Assert(TestScope.resolved scope, d)

    match r with
    | Ok _ -> ()
    | Error e -> failtestf "seed failed: %s" (FactStoreError.describe e)
}

let private storeOver (storage: IBlobStorage) (clock: unit -> DateTime) (options: FactSurfaceOptions) : IFactStore =
    BlobFactStore.createWithSurface
        storage
        (InMemoryEventStore.InMemoryEventStore())
        (Some surfaceRegistry)
        clock
        options

/// Seed one population carrying every shape the projection has to survive:
/// a supersession, a competing method, non-comparable values, a subject at
/// a different depth, a fact belonging to a NEIGHBOURING metric (a scope's
/// facts share one blob prefix, so a surface has to account for its
/// neighbours), and subject paths containing each character the wire
/// format escapes — including the empty segment, which is the one shape a
/// naive join-and-split round-trips wrongly.
let private seed702 (storage: IBlobStorage) (clock: unit -> DateTime) (store: IFactStore) (scope: string) = async {
    for i in 0..5 do
        do!
            assertSeed
                store
                scope
                (draftAt
                    [ "eu"; sprintf "sku-%06d" i ]
                    "elasticity"
                    rollup
                    (KernelFixtures.scalar (decimal (10 * i)))
                    (sprintf "h%d" i))

    // A supersession: sku-000000's head is replaced, and the replaced fact
    // must never rank from either path.
    do! assertSeed store scope (draftAt [ "eu"; "sku-000000" ] "elasticity" rollup (KernelFixtures.scalar 95m) "h0-v2")

    // A competing method on sku-000001 — never merged (D19).
    do!
        assertSeed
            store
            scope
            (draftAt [ "eu"; "sku-000001" ] "elasticity" (HumanAsserted "cfo") (KernelFixtures.scalar 77m) "cfo-1")

    // Non-comparable shapes: counted in the summary, never ranked.
    do! assertSeed store scope (draftAt [ "eu"; "sku-000006" ] "elasticity" rollup (Absent "no data loaded") "h6")
    do! assertSeed store scope (draftAt [ "eu"; "sku-000007" ] "elasticity" rollup (Categorical "n/a") "h7")

    // A different depth — legal, rarely meaningful, and exactly what
    // `Level` exists to exclude.
    do! assertSeed store scope (draftAt [ "eu" ] "elasticity" rollup (KernelFixtures.scalar 500m) "hroot")

    // A neighbouring metric in the same scope.
    do! assertSeed store scope (draftAt [ "eu"; "sku-000000" ] "revenue" rollup (KernelFixtures.scalar 1234m) "rev0")

    // Every character the surface's wire format escapes, plus the empty
    // path segment. The kernel refuses both on write (`>` and the empty
    // member), so they are at rest, as an earlier store left them, each at
    // the next reading of the store's clock as an assert would have stamped.
    do!
        IFactStoreContract.AtRest.toBlob
            storage
            scope
            false
            (IFactStoreContract.AtRest.facts clock [
                draftAt [ "eu"; "we>ird\tta\\b\nnl" ] "elasticity" rollup (KernelFixtures.scalar 42m) "hodd"
                draftAt [ "eu"; "" ] "elasticity" rollup (KernelFixtures.scalar 43m) "hempty"
            ])
}

/// The query matrix the two read models are compared over. Every clause
/// the population shape carries appears at least once, and the ordering
/// resolution appears in all three forms.
let private queryMatrix: (string * PopulationQuery) list =
    let baseQuery = PopulationQuery.create elasticity "geography"

    [
        "registry-directed, default top-k", { baseQuery with Level = Some 2 }
        "explicit descending",
        {
            baseQuery with
                Level = Some 2
                Ordering = Descending
        }
        "explicit ascending",
        {
            baseQuery with
                Level = Some 2
                Ordering = Ascending
        }
        "every depth", { baseQuery with Ordering = Descending }
        "path prefix",
        {
            baseQuery with
                Level = Some 2
                Ordering = Descending
                PathPrefix = Some [ "eu" ]
        }
        "path prefix matching nothing",
        {
            baseQuery with
                Ordering = Descending
                PathPrefix = Some [ "apac" ]
        }
        "threshold AtLeast",
        {
            baseQuery with
                Level = Some 2
                Ordering = Descending
                Threshold = Some(AtLeast 30m)
        }
        "threshold Between",
        {
            baseQuery with
                Level = Some 2
                Ordering = Ascending
                Threshold = Some(Between(20m, 50m))
        }
        "threshold excluding everything",
        {
            baseQuery with
                Level = Some 2
                Ordering = Ascending
                Threshold = Some(AtMost -1m)
        }
        "top-k of one",
        {
            baseQuery with
                Level = Some 2
                Ordering = Descending
                TopK = 1
        }
        "top-k above the ceiling",
        {
            baseQuery with
                Level = Some 2
                Ordering = Descending
                TopK = PopulationQuery.MaxTopK * 4
        }
        "all competing methods",
        {
            baseQuery with
                Level = Some 2
                Ordering = Descending
                Methods = AllCompetingMethods
        }
        "one named method",
        {
            baseQuery with
                Level = Some 2
                Ordering = Descending
                Methods = OneMethod(HumanAsserted "cfo")
        }
        "period overlapping",
        {
            baseQuery with
                Level = Some 2
                Ordering = Descending
                PeriodOverlaps = Some q2
        }
        "period overlapping nothing",
        {
            baseQuery with
                Level = Some 2
                Ordering = Descending
                PeriodOverlaps =
                    Some(
                        KernelFixtures.period
                            (DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                            (DateTime(2020, 2, 1, 0, 0, 0, DateTimeKind.Utc))
                            None
                    )
        }
    ]

let private expectSameAnswers (label: string) (enumerating: IFactStore) (surfaced: IFactStore) (scope: string) = async {
    for name, query in queryMatrix do
        let! viaLog = enumerating.QueryPopulation(TestScope.resolved scope, query)
        let! viaSurface = surfaced.QueryPopulation(TestScope.resolved scope, query)

        Expect.equal
            viaSurface
            viaLog
            (sprintf "%s — '%s' must answer identically through either read model" label name)
}

// ─── Phase 891 — the surface stops growing with history ─────────────
//
// **Measured first**, before any change, at 100,000 heads of one metric
// seeded straight into the log (loaded machine, in-memory backend): the
// census listed 100,000 entries and the snapshot was 13,288,933 bytes;
// writing a second metric of 100,000 facts took the census to 200,000 and
// the elasticity snapshot to 14,288,938 bytes — a megabyte of absorbed ids
// for a metric whose rows had not changed (ten bytes an id here; a real
// content-addressed id is ~68). A superseding batch folded fact by fact
// over those 100,000 rows cost 3,986 / 7,986 / 16,297 / 33,490 ms for
// 500 / 1,000 / 2,000 / 4,000 facts: 8.2 ms a fact, linear in the rows per
// fact, so quadratic in a refresh — some fourteen minutes for a batch
// restating every subject.
//
// The cases below hold the after-shape structurally: row visits rather
// than a clock, blob sizes rather than an estimate, snapshot downloads
// rather than a latency.

let private emptySnapshot (width: int) : FactSurfaceSnapshot = {
    Metric = "elasticity"
    Stale = false
    Rows = []
    Census = FactCensus.empty width
}

/// A head per index, under `metric`, at a distinct transaction time.
let private headAt (metric: string) (index: int) : Fact =
    identified {
        syntheticFact index (KernelFixtures.scalar (decimal index)) with
            Metric = MetricRef metric
            AsOf = KernelFixtures.instant (baseAsOf.AddSeconds(float index))
    }

/// A fact superseding `prior`, later than it.
let private successorOf (index: int) (prior: Fact) : Fact =
    identified {
        syntheticFact index (KernelFixtures.scalar (decimal index)) with
            Subject = prior.Subject
            Metric = prior.Metric
            AsOf = KernelFixtures.instant ((Instant.toDateTime prior.AsOf).AddDays 1.0)
            Supersedes = Some prior.FactId
    }

let private surfaceBlobSize (storage: IBlobStorage) (scope: string) = async {
    let! r = storage.Download(scope, FactSurface.blobName "elasticity")

    return
        match r with
        | Ok bytes -> bytes.Length
        | Error e -> failtestf "no surface blob: %s" e
}

/// A fact as the store writes it: the specification's encoding.
let private factBytes (fact: Fact) : byte[] =
    match FactWire.writeFact fact with
    | Ok text -> Encoding.UTF8.GetBytes text
    | Error refusal -> failtestf "fact %s cannot be written: %s" fact.FactId (Refusal.describe refusal)

let private writeRaw (storage: IBlobStorage) (scope: string) (fact: Fact) = async {
    let payload = factBytes fact

    let! written = storage.Upload(scope, sprintf "_facts/%s.json" fact.FactId, payload)

    match written with
    | Error e -> failtestf "could not write %s: %s" fact.FactId e
    | Ok _ -> ()
}

let private levelTwo = {
    PopulationQuery.create elasticity "geography" with
        Level = Some 2
        Ordering = Descending
        TopK = 5
}


let metricSurfaceTests =
    testList "Phase 702 metric surface" [

        testCaseAsync "the surface answers every population shape identically to the enumeration"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let surfaced = storeOver storage clock FactSurfaceOptions.always
            let scope = newScope ()

            // Seeded through the DISABLED store, so no surface exists when
            // the surfaced store is first asked: the first comparison
            // therefore also exercises the cold build from the log.
            do! seed702 storage clock enumerating scope
            do! expectSameAnswers "cold build" enumerating surfaced scope

            let! surfaceBlobs = storage.List(scope, FactSurface.Prefix)
            Expect.isNonEmpty surfaceBlobs "the read built and persisted a surface"

            do! expectSameAnswers "warm surface" enumerating surfaced scope
        }

        testCaseAsync "incremental maintenance survives supersession, competition and a neighbouring metric"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let surfaced = storeOver storage clock FactSurfaceOptions.always
            let scope = newScope ()

            do! seed702 storage clock surfaced scope

            // Build the surface, then keep asserting THROUGH the surfaced
            // store so every subsequent write takes the incremental
            // maintenance path rather than a rebuild.
            do! expectSameAnswers "after seeding through the surface" enumerating surfaced scope

            // A supersession: the replaced head must leave the projection.
            do!
                assertSeed
                    surfaced
                    scope
                    (draftAt [ "eu"; "sku-000003" ] "elasticity" rollup (KernelFixtures.scalar 999m) "h3-v2")

            do! expectSameAnswers "after supersession" enumerating surfaced scope

            // A competing method: a second row under one subject, never a
            // replacement (D19).
            do!
                assertSeed
                    surfaced
                    scope
                    (draftAt
                        [ "eu"; "sku-000004" ]
                        "elasticity"
                        (HumanAsserted "cfo")
                        (KernelFixtures.scalar 61m)
                        "cfo-4")

            do! expectSameAnswers "after competition" enumerating surfaced scope

            // A neighbouring metric's fact: absorbed by the census, never a
            // row in this metric's population.
            do!
                assertSeed
                    surfaced
                    scope
                    (draftAt [ "eu"; "sku-000005" ] "revenue" rollup (KernelFixtures.scalar 7m) "rev5")

            do! expectSameAnswers "after a neighbouring metric" enumerating surfaced scope

            // And a brand-new subject.
            do!
                assertSeed
                    surfaced
                    scope
                    (draftAt [ "eu"; "sku-000009" ] "elasticity" rollup (KernelFixtures.scalar 88m) "h9")

            do! expectSameAnswers "after a new subject" enumerating surfaced scope
        }

        testCaseAsync "dropping the surface is a cache flush — the next read rebuilds and re-verifies"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let surfaced = storeOver storage clock FactSurfaceOptions.always
            let scope = newScope ()

            do! seed702 storage clock surfaced scope
            do! expectSameAnswers "before the flush" enumerating surfaced scope

            do! FactSurface.drop storage scope
            let! afterDrop = storage.List(scope, FactSurface.Prefix)
            Expect.isEmpty afterDrop "the flush removed every surface in the scope"

            do! expectSameAnswers "after the flush" enumerating surfaced scope

            let! rebuilt = storage.List(scope, FactSurface.Prefix)
            Expect.isNonEmpty rebuilt "the next read rebuilt it"
        }

        testCaseAsync "a fact written straight into the log is reconciled, not missed"
        <| async {
            // The guarantee that makes every maintenance failure cost a
            // slower read rather than a different answer: the read census
            // is taken from the log, so a head the surface never heard
            // about is folded in before the question is answered.
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let surfaced = storeOver storage clock FactSurfaceOptions.always
            let scope = newScope ()

            do! seed702 storage clock surfaced scope
            do! expectSameAnswers "converged" enumerating surfaced scope

            // A second replica's write, or a restore: the fact reaches the
            // log without ever reaching this store's surface. Its
            // transaction time is in the read's past, as a real assertion's
            // would be — the FUTURE-stamped case is its own test below,
            // because it exercises the opposite branch.
            let smuggled =
                identified {
                    syntheticFact 424242 (KernelFixtures.scalar 777m) with
                        Subject = {
                            Hierarchy = "geography"
                            Path = [ "eu"; "sku-424242" ]
                        }
                        AsOf = KernelFixtures.instant baseAsOf
                }

            let payload = factBytes smuggled

            let! written = storage.Upload(scope, sprintf "_facts/%s.json" smuggled.FactId, payload)

            match written with
            | Error e -> failtestf "could not write the out-of-band fact: %s" e
            | Ok _ -> ()

            // Verify the probe, not just the verdict: were the hand-written
            // blob not in the store's own format, the reconcile would have
            // nothing to find and this test would pass vacuously.
            let! readBack = enumerating.Get(TestScope.resolved scope, smuggled.FactId) |> TestScope.ok
            Expect.equal readBack (Some smuggled) "the out-of-band blob is readable as a fact by the store"

            do! expectSameAnswers "after an out-of-band write" enumerating surfaced scope

            let! r =
                surfaced.QueryPopulation(
                    TestScope.resolved scope,
                    {
                        PopulationQuery.create elasticity "geography" with
                            Level = Some 2
                    }
                )

            match r with
            | Error e -> failtestf "population read refused: %s" (FactStoreError.describe e)
            | Ok population ->
                Expect.isTrue
                    (population.Ranked |> List.exists (fun f -> f.FactId = smuggled.FactId))
                    "the smuggled head ranks — the reconcile folded it in"
        }

        testCaseAsync "a head stamped in the future makes the surface decline rather than answer differently"
        <| async {
            // Found by this suite rather than reasoned out in advance, and
            // worth its own case for that reason. A fact whose transaction
            // time is ahead of the read's instant has not happened yet
            // under law L4, so the enumeration hides it — while a
            // heads-only projection has no notion of "not yet". The
            // projection cannot reproduce the enumeration's answer here (it
            // would need the head this one superseded, which it has
            // dropped), so it must decline the question, not approximate
            // it. Clock skew between replicas produces exactly this.
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let surfaced = storeOver storage clock FactSurfaceOptions.always
            let scope = newScope ()

            do! seed702 storage clock surfaced scope
            do! expectSameAnswers "converged" enumerating surfaced scope

            let ahead =
                identified {
                    syntheticFact 999999 (KernelFixtures.scalar 888m) with
                        Subject = {
                            Hierarchy = "geography"
                            Path = [ "eu"; "sku-999999" ]
                        }
                        AsOf = KernelFixtures.instant (baseAsOf.AddDays 3650.0)
                }

            let payload = factBytes ahead

            let! written = storage.Upload(scope, sprintf "_facts/%s.json" ahead.FactId, payload)

            match written with
            | Error e -> failtestf "could not write the future-dated fact: %s" e
            | Ok _ -> ()

            let! readBack = enumerating.Get(TestScope.resolved scope, ahead.FactId) |> TestScope.ok
            Expect.equal readBack (Some ahead) "the future-dated blob is readable as a fact by the store"

            do! expectSameAnswers "with a future-dated head in the log" enumerating surfaced scope

            let! r =
                surfaced.QueryPopulation(
                    TestScope.resolved scope,
                    {
                        PopulationQuery.create elasticity "geography" with
                            Level = Some 2
                    }
                )

            match r with
            | Error e -> failtestf "population read refused: %s" (FactStoreError.describe e)
            | Ok population ->
                Expect.isFalse
                    (population.Ranked |> List.exists (fun f -> f.FactId = ahead.FactId))
                    "a head that has not happened yet does not rank, through either read model"
        }

        testCaseAsync "below the fallback threshold no surface is built and the answer is unchanged"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled

            // A threshold far above this population: GP 13 — a small
            // deployment pays nothing, including in its blob layout.
            let gated =
                storeOver storage clock {
                    FactSurfaceOptions.defaults with
                        MinimumHeads = 100_000
                }

            let scope = newScope ()
            do! seed702 storage clock gated scope
            do! expectSameAnswers "below the threshold" enumerating gated scope

            let! surfaceBlobs = storage.List(scope, FactSurface.Prefix)
            Expect.isEmpty surfaceBlobs "no surface blob was written below the threshold"
        }

        testCaseAsync "an AsOf population read bypasses the surface and replays from the log"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let surfaced = storeOver storage clock FactSurfaceOptions.always
            let scope = newScope ()

            let! first =
                surfaced.Assert(
                    TestScope.resolved scope,
                    draftAt [ "eu"; "sku-000000" ] "elasticity" rollup (KernelFixtures.scalar 5m) "v1"
                )

            let firstFact =
                match first with
                | Ok f -> f
                | Error e -> failtestf "seed failed: %s" (FactStoreError.describe e)

            do!
                assertSeed
                    surfaced
                    scope
                    (draftAt [ "eu"; "sku-000000" ] "elasticity" rollup (KernelFixtures.scalar 6m) "v2")

            // A replay instant between the two assertions: the head that
            // was current THEN is one the surface has already dropped, so
            // only the log can answer.
            let historical = {
                PopulationQuery.create elasticity "geography" with
                    Level = Some 2
                    Ordering = Descending
                    AsOf = Some((Instant.toDateTime firstFact.AsOf).AddMilliseconds 1.0)
            }

            let! viaLog = enumerating.QueryPopulation(TestScope.resolved scope, historical)
            let! viaSurface = surfaced.QueryPopulation(TestScope.resolved scope, historical)
            Expect.equal viaSurface viaLog "an AsOf read is the same replay through either store"

            match viaSurface with
            | Error e -> failtestf "replay refused: %s" (FactStoreError.describe e)
            | Ok population ->
                Expect.equal
                    (population.Ranked |> List.map _.Value)
                    [ KernelFixtures.scalar 5m ]
                    "the replay ranks the head that was current then, which the surface no longer holds"
        }

        testCaseAsync "a population question stops costing one fact read per subject"
        <| async {
            // The structural form of the phase's claim. Wall-clock is
            // measured in the scale test below; what is ASSERTED here is
            // the thing that makes the clock behave — the number of fact
            // blobs a question reads stops tracking the population's size.
            let counting = CountingBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())
            let storage = counting :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let surfaced = storeOver storage clock FactSurfaceOptions.always
            let scope = newScope ()
            let seedSize = 300

            for i in 0 .. seedSize - 1 do
                do!
                    assertSeed
                        enumerating
                        scope
                        (draftAt
                            [ "eu"; sprintf "sku-%06d" i ]
                            "elasticity"
                            rollup
                            (KernelFixtures.scalar (decimal ((i * 7) % seedSize)))
                            (sprintf "h%d" i))

            let query = {
                PopulationQuery.create elasticity "geography" with
                    Level = Some 2
                    Ordering = Descending
                    TopK = 5
            }

            // Warm the surface (the cold read is one enumeration plus a
            // write — the price of building it, paid once).
            let! _ = surfaced.QueryPopulation(TestScope.resolved scope, query)

            counting.Reset()
            let! viaSurface = surfaced.QueryPopulation(TestScope.resolved scope, query)
            let surfaceReads = counting.Downloads

            counting.Reset()
            let! viaLog = enumerating.QueryPopulation(TestScope.resolved scope, query)
            let logReads = counting.Downloads

            printfn
                "Phase 702 read cost: %d subjects — surface %d blob reads, enumeration %d blob reads (%.1fx fewer)"
                seedSize
                surfaceReads
                logReads
                (float logReads / float (max surfaceReads 1))

            Expect.equal viaSurface viaLog "and the cheaper read is the same answer"
            Expect.equal logReads seedSize "the enumeration reads every head"

            // One snapshot, plus the page the ranking returns. The bound is
            // the CONTRACT's ceiling, never the population's size.
            Expect.isLessThanOrEqual
                surfaceReads
                (1 + PopulationQuery.effectiveTopK query)
                "the surface reads one snapshot plus the returned page, and nothing else"
        }

        testCase "a superseding batch folds in row visits linear in the batch"
        <| fun () ->
            // 20,000 heads, then 20,000 facts superseding every one of
            // them. Folded fact by fact that is 20,000 walks of 20,000
            // rows — 400 million visits, and three times that counting the
            // two `List.length` calls the old fold made per supersession.
            let size = 20_000
            let heads = [ for i in 0 .. size - 1 -> headAt "elasticity" i ]

            let seeded, seedVisits =
                FactSurfaceFold.applyFacts "elasticity" heads (emptySnapshot 64)

            Expect.equal (List.length seeded.Rows) size "every head is a row"
            Expect.equal seedVisits size "adding heads visits each added row once"

            let successors = heads |> List.mapi (fun i h -> successorOf (size + i) h)

            let clock = Diagnostics.Stopwatch.StartNew()
            let refreshed, visits = FactSurfaceFold.applyFacts "elasticity" successors seeded
            clock.Stop()

            printfn
                "Phase 891 fold: %d superseding facts over %d rows — %d row visits in %dms (fact-by-fact: %d)"
                size
                size
                visits
                clock.ElapsedMilliseconds
                (3 * size * size)

            Expect.isLessThanOrEqual visits (3 * size) "row visits are linear in the batch, not quadratic"

            Expect.equal
                (refreshed.Rows |> List.map _.Member.FactId |> Set.ofList)
                (successors |> List.map _.FactId |> Set.ofList)
                "every superseded head left the rows and every successor joined them"

            Expect.equal refreshed.Census.Count (2 * size) "the census counts the superseded heads too"

        testCase "the batch fold is exactly the fact-by-fact fold, row order and census included"
        <| fun () ->
            let heads = [ for i in 0..39 -> headAt "elasticity" i ]
            let neighbours = [ for i in 100..109 -> headAt "revenue" i ]

            let start =
                FactSurfaceFold.applyFacts "elasticity" (heads @ neighbours) (emptySnapshot 16)
                |> fst

            let added = headAt "elasticity" 200
            let addedThenRetired = successorOf 201 added
            let retiredAgain = successorOf 202 addedThenRetired

            let batch = [
                successorOf 300 heads[3]
                headAt "revenue" 301
                added
                successorOf 302 heads[7]
                addedThenRetired
                identified {
                    headAt "elasticity" 303 with
                        Subject = heads[9].Subject
                        Method = HumanAsserted "cfo"
                }
                retiredAgain
                successorOf 304 neighbours[2]
                // Supersedes an id the snapshot never held as a row.
                {
                    headAt "elasticity" 305 with
                        Supersedes = Some "no-such-fact"
                }
            ]

            let batched, _ = FactSurfaceFold.applyFacts "elasticity" batch start

            let oneByOne =
                batch
                |> List.fold (fun acc f -> FactSurfaceFold.applyFact "elasticity" f acc) start

            Expect.equal batched.Rows oneByOne.Rows "the same rows, in the same order"
            Expect.equal batched.Census oneByOne.Census "the same census"
            Expect.equal batched oneByOne "the same snapshot"

        testCase "the census decodes a small difference and refuses what it cannot vouch for"
        <| fun () ->
            let ids = [ for i in 0..999 -> sprintf "fact-%04d" i ]
            let census = FactCensus.ofIds (FactCensus.widthFor 32) ids

            Expect.equal
                (FactCensus.valueOf census)
                (FactCensus.valueOfIds ids)
                "the table and the bare value agree on the same ids"

            let fresh = [ for i in 0..19 -> sprintf "new-%02d" i ]

            match FactCensus.unseen census (ids @ fresh) with
            | Ok missing -> Expect.equal (Set.ofList missing) (Set.ofList fresh) "exactly the new ids decode"
            | Error e -> failtestf "a 20-id difference at capacity 32 should decode: %A" e

            match FactCensus.unseen census ids with
            | Ok missing -> Expect.isEmpty missing "a converged census has nothing unseen"
            | Error e -> failtestf "no difference should decode trivially: %A" e

            let tooMany = [ for i in 0..499 -> sprintf "bulk-%03d" i ]

            match FactCensus.unseen census (ids @ tooMany) with
            | Error FactCensus.Undecodable -> ()
            | other -> failtestf "500 new ids cannot decode at capacity 32, got %A" other

            // An erasure that an addition hides from the count: 999 + 1.
            let erasedOne = (ids |> List.filter ((<>) "fact-0500")) @ [ "replacement" ]

            Expect.equal (FactCensus.valueOfIds erasedOne).Count census.Count "the count alone cannot see this shape"

            Expect.notEqual (FactCensus.valueOfIds erasedOne) (FactCensus.valueOf census) "the digest can"

            match FactCensus.unseen census erasedOne with
            | Error(FactCensus.Departed 1) -> ()
            | other -> failtestf "one departed id must be reported, got %A" other

        testCaseAsync "a snapshot's size does not grow when another metric in the scope is refreshed"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled

            // Capacity for the whole refresh below, so the neighbour's 400
            // facts are folded incrementally — the path that used to append
            // each one's id to this snapshot.
            let surfaced =
                storeOver storage clock {
                    FactSurfaceOptions.always with
                        MaxIncrementalFold = 512
                }

            let scope = newScope ()

            for i in 0..199 do
                do!
                    assertSeed
                        surfaced
                        scope
                        (draftAt
                            [ "eu"; sprintf "sku-%06d" i ]
                            "elasticity"
                            rollup
                            (KernelFixtures.scalar (decimal i))
                            (sprintf "e%d" i))

            do! expectSameAnswers "seeded" enumerating surfaced scope
            let! before = surfaceBlobSize storage scope

            // Refresh a neighbouring metric twice over, every restatement
            // superseding the last — the history the id list used to carry.
            for round in 0..1 do
                for i in 0..199 do
                    do!
                        assertSeed
                            surfaced
                            scope
                            (draftAt
                                [ "eu"; sprintf "sku-%06d" i ]
                                "revenue"
                                rollup
                                (KernelFixtures.scalar (decimal (i + round)))
                                (sprintf "r%d-%d" round i))

            do! expectSameAnswers "after the neighbour's refresh" enumerating surfaced scope
            let! after = surfaceBlobSize storage scope

            printfn "Phase 891 snapshot: %d bytes before a neighbouring refresh of 400 facts, %d after" before after
            Expect.equal after before "the snapshot is a function of its own heads, not of the scope's history"
        }

        testCaseAsync "a second population question against an unchanged store downloads no snapshot"
        <| async {
            let counting = CountingBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())
            let storage = counting :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let surfaced = storeOver storage clock FactSurfaceOptions.always
            let scope = newScope ()

            do! seed702 storage clock enumerating scope

            // Built cold (a rebuild), then asked again.
            let! first = surfaced.QueryPopulation(TestScope.resolved scope, levelTwo)
            counting.Reset()
            let! second = surfaced.QueryPopulation(TestScope.resolved scope, levelTwo)
            let snapshotReads = counting.SurfaceDownloads

            // Verify the probe: the same question through a fresh store —
            // a cold cache over the same blob — DOES download the snapshot.
            let fresh = storeOver storage clock FactSurfaceOptions.always
            counting.Reset()
            let! third = fresh.QueryPopulation(TestScope.resolved scope, levelTwo)
            let coldReads = counting.SurfaceDownloads

            Expect.equal second first "the cached answer is the same answer"
            Expect.equal third first "and so is a cold cache's"
            Expect.equal snapshotReads 0 "a warm cache over an unchanged log reads no snapshot"
            Expect.equal coldReads 1 "a cold cache reads the snapshot blob exactly as before"
            do! expectSameAnswers "cached" enumerating surfaced scope
        }

        testCaseAsync "a second replica writing behind a warm cache is folded in before the next answer"
        <| async {
            let counting = CountingBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())
            let storage = counting :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let replicaA = storeOver storage clock FactSurfaceOptions.always
            let replicaB = storeOver storage clock FactSurfaceOptions.always
            let scope = newScope ()

            do! seed702 storage clock replicaA scope
            do! expectSameAnswers "replica A warm" enumerating replicaA scope

            // Replica B writes through its OWN maintenance — a supersession
            // and a new subject — and then a fact reaches the log through
            // neither replica.
            do!
                assertSeed
                    replicaB
                    scope
                    (draftAt [ "eu"; "sku-000002" ] "elasticity" rollup (KernelFixtures.scalar 612m) "b-v2")

            do!
                assertSeed
                    replicaB
                    scope
                    (draftAt [ "eu"; "sku-000077" ] "elasticity" rollup (KernelFixtures.scalar 611m) "b-77")

            let smuggled =
                identified {
                    syntheticFact 777777 (KernelFixtures.scalar 613m) with
                        Subject = {
                            Hierarchy = "geography"
                            Path = [ "eu"; "sku-777777" ]
                        }
                        AsOf = KernelFixtures.instant baseAsOf
                }

            do! writeRaw storage scope smuggled

            counting.Reset()
            let! viaA = replicaA.QueryPopulation(TestScope.resolved scope, levelTwo)
            let! viaLog = enumerating.QueryPopulation(TestScope.resolved scope, levelTwo)

            Expect.equal viaA viaLog "replica A answers what the log says, not what its cache held"
            Expect.isGreaterThanOrEqual counting.SurfaceDownloads 1 "the moved census sent replica A to the blob"

            match viaA with
            | Error e -> failtestf "population read refused: %s" (FactStoreError.describe e)
            | Ok population ->
                let values = population.Ranked |> List.map _.Value

                Expect.containsAll
                    values
                    [
                        KernelFixtures.scalar 613m
                        KernelFixtures.scalar 612m
                        KernelFixtures.scalar 611m
                    ]
                    "both replicas' writes and the out-of-band one rank"

            do! expectSameAnswers "replica A after replica B" enumerating replicaA scope
        }

        testCaseAsync "an erasure is rebuilt from the log, with or without FactSurface.drop"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let surfaced = storeOver storage clock FactSurfaceOptions.always
            let scope = newScope ()

            do! seed702 storage clock surfaced scope

            do!
                assertSeed
                    surfaced
                    scope
                    (draftAt [ "eu"; "sku-000040" ] "elasticity" rollup (KernelFixtures.scalar 401m) "e40-v1")

            let! latest =
                surfaced.Assert(
                    TestScope.resolved scope,
                    draftAt [ "eu"; "sku-000040" ] "elasticity" rollup (KernelFixtures.scalar 402m) "e40-v2"
                )

            let erased =
                match latest with
                | Ok f -> f
                | Error e -> failtestf "seed failed: %s" (FactStoreError.describe e)

            do! expectSameAnswers "before the erasure" enumerating surfaced scope

            // The shape the pre-891 reconcile could not see: one fact
            // erased and another added, so the census COUNT is unchanged.
            let! deleted = storage.Delete(scope, sprintf "_facts/%s.json" erased.FactId)

            match deleted with
            | Error e -> failtestf "could not erase: %s" e
            | Ok _ -> ()

            do!
                writeRaw storage scope {
                    headAt "elasticity" 404040 with
                        AsOf = KernelFixtures.instant baseAsOf
                }

            // Verify the probe: the erased head is gone from the log, so the
            // enumeration ranks its predecessor again.
            let! gone = enumerating.Get(TestScope.resolved scope, erased.FactId) |> TestScope.ok
            Expect.isNone gone "the erased fact is no longer readable"

            do! expectSameAnswers "after an erasure, without a drop" enumerating surfaced scope

            let! afterErasure = surfaced.QueryPopulation(TestScope.resolved scope, levelTwo)

            match afterErasure with
            | Error e -> failtestf "population read refused: %s" (FactStoreError.describe e)
            | Ok population ->
                Expect.isFalse
                    (population.Ranked |> List.exists (fun f -> f.FactId = erased.FactId))
                    "the erased head never ranks"

            // And the operator's flush still does what it always did.
            do! FactSurface.drop storage scope
            do! expectSameAnswers "after the erasure and a drop" enumerating surfaced scope
            let! rebuilt = storage.List(scope, FactSurface.Prefix)
            Expect.isNonEmpty rebuilt "the next read rebuilt the surface"
        }

        testCaseAsync "a version-1 snapshot reads as no surface and is rebuilt"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let clock = steppingClock baseAsOf
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let surfaced = storeOver storage clock FactSurfaceOptions.always
            let scope = newScope ()

            do! seed702 storage clock enumerating scope

            // A pre-891 snapshot: its header and one absorbed id, and no rows.
            let legacy =
                Encoding.UTF8.GetBytes(sprintf "%s\t1\telasticity\t0\t1\t0\nf00000001\n" FactSurfaceCodec.Magic)

            let! _ = storage.Upload(scope, FactSurface.blobName "elasticity", legacy)

            do! expectSameAnswers "over a version-1 snapshot" enumerating surfaced scope

            let! r = storage.Download(scope, FactSurface.blobName "elasticity")

            match r with
            | Error e -> failtestf "no snapshot after the read: %s" e
            | Ok bytes ->
                let header = Encoding.UTF8.GetString(bytes).Split('\n')[0]

                Expect.stringStarts
                    header
                    (sprintf "%s\t%d\t" FactSurfaceCodec.Magic FactSurfaceCodec.Version)
                    "the read rebuilt it in the current format"
        }

        testCase "a snapshot's bytes do not depend on the order its rows were folded in"
        <| fun () ->
            let heads = [ for i in 0..9 -> headAt "elasticity" i ]

            let encoded (facts: Fact list) =
                FactSurfaceFold.applyFacts "elasticity" facts (emptySnapshot 8)
                |> fst
                |> FactSurfaceCodec.encode

            Expect.equal
                (encoded (List.rev heads))
                (encoded heads)
                "the same heads render the same bytes whatever order they arrive in"

        testCase "the parse cache is bounded in entries and bytes and evicts oldest first"
        <| fun () ->
            let snapshotOf (rows: int) =
                FactSurfaceFold.applyFacts
                    "elasticity"
                    [ for i in 0 .. rows - 1 -> headAt "elasticity" i ]
                    (emptySnapshot 8)
                |> fst

            let small = snapshotOf 1
            let weight = FactSurfaceCodec.estimatedBytes small

            let byEntries = FactSurfaceCache(2, Int64.MaxValue)
            byEntries.Store("s", "a", small)
            byEntries.Store("s", "b", small)
            byEntries.Store("s", "c", small)
            let census = FactCensus.valueOf small.Census

            Expect.equal byEntries.Count 2 "never more than the entry bound"
            Expect.isNone (byEntries.TryGet("s", "a", census)) "the oldest went first"
            Expect.isSome (byEntries.TryGet("s", "c", census)) "the newest stayed"

            let byBytes = FactSurfaceCache(100, 2L * weight)
            byBytes.Store("s", "a", small)
            byBytes.Store("s", "b", small)
            byBytes.Store("s", "c", small)

            Expect.isLessThanOrEqual byBytes.Bytes (2L * weight) "never more than the byte bound"
            Expect.isNone (byBytes.TryGet("s", "a", census)) "the oldest went first"

            let large = snapshotOf 50
            byBytes.Store("s", "big", large)

            Expect.isNone
                (byBytes.TryGet("s", "big", FactCensus.valueOf large.Census))
                "an entry over the budget is never admitted"

            let other = FactCensus.valueOf (snapshotOf 2).Census
            Expect.isNone (byEntries.TryGet("s", "c", other)) "a different census is a miss"
            Expect.isNone (byEntries.TryGet("s", "c", census)) "and the out-of-date entry was dropped"

            byEntries.Store("s", "d", { small with Stale = true })
            Expect.isNone (byEntries.TryGet("s", "d", census)) "a stale snapshot is never cached"

        testCase "the parse cache does not exist when the surface is disabled"
        <| fun () ->
            let over options =
                BlobFactStore(
                    InMemoryBlobStorage.InMemoryBlobStorage(),
                    InMemoryEventStore.InMemoryEventStore(),
                    None,
                    (fun () -> DateTime.UtcNow),
                    options
                )

            Expect.isNone (over FactSurfaceOptions.disabled).SurfaceCache "off when the surface is"
            Expect.isSome (over FactSurfaceOptions.defaults).SurfaceCache "on when it is not"
    ]

// ─── The metric surface at the requirement's cardinality (Phase 702) ─
//
// Phase 701 measured its enumeration at 500 heads and extrapolated. The
// acceptance for this phase names 100,000, so this measures at 100,000 —
// both paths, on the same seeded store, in the same process, so the ratio
// is a comparison rather than two numbers from two occasions.
//
// The population is seeded by writing fact blobs directly in the store's
// own on-disk format rather than through `Assert`, because `Assert`
// re-enumerates the scope to derive each supersession edge and is
// therefore quadratic in the seed: 100,000 assertions is not a slow test,
// it is an impossible one. Writing the log directly is also exactly the
// situation a rebuild-from-the-append-only-log exists for — a restore, an
// import, a second replica. The seeded blobs are PROVEN readable by the
// store before anything is measured; a format that had drifted would
// otherwise make every number below a measurement of an empty store.

[<Literal>]
let private SurfaceScaleSize = 100_000

let private scaleFact (index: int) : Fact =
    identified {
        syntheticFact index (KernelFixtures.scalar (decimal ((index * 7) % SurfaceScaleSize))) with
            Metric = MetricRef "elasticity"
    }

let metricSurfaceScaleTests =
    testList "Phase 702 metric surface at scale" [

        testCaseAsync "a 100,000-subject population reads through the surface with a bounded number of fact reads"
        <| async {
            // Counted as well as timed. The wall-clock ratio below is
            // measured over an IN-MEMORY blob backend, where a "blob read"
            // is a dictionary lookup — which flatters the enumeration
            // enormously and is the opposite of the deployment this tier
            // exists for. Against object storage each of those reads is a
            // request; the read COUNT is therefore the claim that survives
            // a change of backend, and the clock is the weaker of the two
            // numbers here rather than the stronger.
            let counting = CountingBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())
            let storage = counting :> IBlobStorage
            let scope = newScope ()
            let seeding = Diagnostics.Stopwatch.StartNew()

            for i in 0 .. SurfaceScaleSize - 1 do
                let fact = scaleFact i
                let payload = factBytes fact
                let! _ = storage.Upload(scope, sprintf "_facts/%s.json" fact.FactId, payload)
                ()

            seeding.Stop()

            let clock = steppingClock (baseAsOf.AddDays 1.0)
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let surfaced = storeOver storage clock FactSurfaceOptions.defaults

            // Verify the probe before trusting any verdict it produces.
            let probe = scaleFact 7
            let! readBack = enumerating.Get(TestScope.resolved scope, probe.FactId) |> TestScope.ok
            Expect.equal readBack (Some probe) "the seeded blobs are in the store's own format"

            let query = {
                PopulationQuery.create elasticity "geography" with
                    Level = Some 2
                    Ordering = Descending
                    TopK = 10
            }

            counting.Reset()
            let enumerated = Diagnostics.Stopwatch.StartNew()
            let! viaLog = enumerating.QueryPopulation(TestScope.resolved scope, query)
            enumerated.Stop()
            let logReads = counting.Downloads

            let cold = Diagnostics.Stopwatch.StartNew()
            let! viaSurfaceCold = surfaced.QueryPopulation(TestScope.resolved scope, query)
            cold.Stop()

            counting.Reset()
            let warm = Diagnostics.Stopwatch.StartNew()
            let! viaSurfaceWarm = surfaced.QueryPopulation(TestScope.resolved scope, query)
            warm.Stop()
            let warmReads = counting.Downloads

            let perHead (ms: int64) = float ms / float SurfaceScaleSize

            printfn
                "Phase 702 scale: %d heads — seed %dms | enumeration %dms / %d blob reads (%.3f ms/head, ~%.1fs at 300,000) | surface cold %dms | surface warm %dms / %d blob reads (%.4f ms/head, ~%.2fs at 300,000) | %.1fx faster, %.0fx fewer reads"
                SurfaceScaleSize
                seeding.ElapsedMilliseconds
                enumerated.ElapsedMilliseconds
                logReads
                (perHead enumerated.ElapsedMilliseconds)
                (perHead enumerated.ElapsedMilliseconds * 300000.0 / 1000.0)
                cold.ElapsedMilliseconds
                warm.ElapsedMilliseconds
                warmReads
                (perHead warm.ElapsedMilliseconds)
                (perHead warm.ElapsedMilliseconds * 300000.0 / 1000.0)
                (float enumerated.ElapsedMilliseconds / float (max warm.ElapsedMilliseconds 1L))
                (float logReads / float (max warmReads 1))

            Expect.equal viaSurfaceCold viaLog "the cold surface build answers what the log does"
            Expect.equal viaSurfaceWarm viaLog "and so does the warm read"
            Expect.equal logReads SurfaceScaleSize "the enumeration reads every one of the 100,000 heads"

            Expect.isLessThanOrEqual
                warmReads
                (1 + PopulationQuery.effectiveTopK query)
                "and the surface reads one snapshot plus the page it returns — at a HUNDRED THOUSAND subjects"

            match viaLog with
            | Error e -> failtestf "population read refused: %s" (FactStoreError.describe e)
            | Ok population ->
                Expect.equal population.Stats.FactCount SurfaceScaleSize "the whole seeded population was summarised"
                Expect.equal population.Stats.SubjectCount SurfaceScaleSize "one head per subject"

                Expect.equal
                    (population.Ranked |> List.truncate 3 |> List.map _.Value)
                    [
                        KernelFixtures.scalar (decimal (SurfaceScaleSize - 1))
                        KernelFixtures.scalar (decimal (SurfaceScaleSize - 2))
                        KernelFixtures.scalar (decimal (SurfaceScaleSize - 3))
                    ]
                    "the page is the true top of the population"

                Expect.equal population.Stats.Minimum (Some 0m) "smallest of the permutation"
                Expect.isTrue population.Truncated "the rest of the population stayed out of the answer"
        }

        testCaseAsync
            "at 100,000 heads the snapshot ignores a neighbour, the fold is linear and a repeat read parses nothing"
        <| async {
            // Phase 891's measure-first run, repeated after the change on
            // the same shape (the before-figures are in the note above
            // `metricSurfaceTests`' Phase 891 cases). Counted as well as
            // timed; only the counts are asserted.
            let counting = CountingBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())
            let storage = counting :> IBlobStorage
            let scope = newScope ()

            for i in 0 .. SurfaceScaleSize - 1 do
                do! writeRaw storage scope (scaleFact i)

            let clock = steppingClock (baseAsOf.AddDays 1.0)
            let enumerating = storeOver storage clock FactSurfaceOptions.disabled
            let surfaced = storeOver storage clock FactSurfaceOptions.defaults

            let probe = scaleFact 7
            let! readBack = enumerating.Get(TestScope.resolved scope, probe.FactId) |> TestScope.ok
            Expect.equal readBack (Some probe) "the seeded blobs are in the store's own format"

            let query = {
                PopulationQuery.create elasticity "geography" with
                    Level = Some 2
                    Ordering = Descending
                    TopK = 10
            }

            let! viaLog = enumerating.QueryPopulation(TestScope.resolved scope, query)
            let! cold = surfaced.QueryPopulation(TestScope.resolved scope, query)
            let! census = storage.List(scope, "_facts/")
            let! sizeAlone = surfaceBlobSize storage scope

            counting.Reset()
            let warmClock = Diagnostics.Stopwatch.StartNew()
            let! warm = surfaced.QueryPopulation(TestScope.resolved scope, query)
            warmClock.Stop()
            let warmSnapshotReads = counting.SurfaceDownloads

            // The same read with no cache — a fresh store over the same
            // converged blob — is the pre-891 read path: download and parse.
            let uncachedClock = Diagnostics.Stopwatch.StartNew()

            let! uncached =
                (storeOver storage clock FactSurfaceOptions.defaults).QueryPopulation(TestScope.resolved scope, query)

            uncachedClock.Stop()

            // What the census check costs a read: one key per listed id.
            let ids = census |> List.map (fun n -> n.Substring(7, n.Length - 12))
            let digestClock = Diagnostics.Stopwatch.StartNew()
            let value = FactCensus.valueOfIds ids
            digestClock.Stop()
            Expect.equal value.Count SurfaceScaleSize "the digest covered the whole census"

            // A neighbouring metric of the same size, written into the log.
            for i in 0 .. SurfaceScaleSize - 1 do
                do!
                    writeRaw
                        storage
                        scope
                        (identified {
                            scaleFact (SurfaceScaleSize + i) with
                                Metric = MetricRef "revenue"
                        })

            let! viaLogAfter = enumerating.QueryPopulation(TestScope.resolved scope, query)
            let! afterNeighbour = surfaced.QueryPopulation(TestScope.resolved scope, query)
            let! censusAfter = storage.List(scope, "_facts/")
            let! sizeWithNeighbour = surfaceBlobSize storage scope

            // A refresh restating every subject, folded into the snapshot.
            let! blob = storage.Download(scope, FactSurface.blobName "elasticity")

            let snapshot =
                match blob |> Result.toOption |> Option.bind FactSurfaceCodec.decode with
                | Some s -> s
                | None -> failtest "the snapshot did not read back"

            let successors =
                snapshot.Rows
                |> List.mapi (fun i row ->
                    identified {
                        scaleFact (2 * SurfaceScaleSize + i) with
                            Subject = row.Member.Subject
                            AsOf = KernelFixtures.instant (row.Member.AsOf.AddDays 1.0)
                            Supersedes = Some row.Member.FactId
                    })

            let foldClock = Diagnostics.Stopwatch.StartNew()
            let refreshed, visits = FactSurfaceFold.applyFacts "elasticity" successors snapshot
            foldClock.Stop()

            printfn
                "Phase 891 scale (loaded machine): %d heads — census %d entries, snapshot %d bytes; with a %d-fact neighbour census %d entries, snapshot %d bytes | read without the cache %dms, cached %dms with %d snapshot downloads | census digest %dms | superseding fold of %d over %d rows %dms, %d row visits"
                SurfaceScaleSize
                (List.length census)
                sizeAlone
                SurfaceScaleSize
                (List.length censusAfter)
                sizeWithNeighbour
                uncachedClock.ElapsedMilliseconds
                warmClock.ElapsedMilliseconds
                warmSnapshotReads
                digestClock.ElapsedMilliseconds
                (List.length successors)
                (List.length snapshot.Rows)
                foldClock.ElapsedMilliseconds
                visits

            Expect.equal cold viaLog "the cold surface answers what the log does"
            Expect.equal warm viaLog "and so does the cached read"
            Expect.equal uncached viaLog "and a read with no cache at all"
            Expect.equal afterNeighbour viaLogAfter "and the read after the neighbour's arrival"
            Expect.equal warmSnapshotReads 0 "a repeat question over an unchanged log downloads no snapshot"
            Expect.equal sizeWithNeighbour sizeAlone "a neighbour of 100,000 facts adds nothing to this snapshot"
            Expect.equal (List.length refreshed.Rows) SurfaceScaleSize "the refresh replaced every head"
            Expect.isLessThanOrEqual visits (3 * SurfaceScaleSize) "in row visits linear in the batch"
        }

    ]

// ─── Phase 890 — the point-read index ────────────────────────────────
//
// **Measured first**, before the index existed, over the seed below
// (10,000 facts: 1,000 subjects × 10 quarters of one metric) through the
// counting decorator: one point read (subject, metric, period) cost 10,000
// downloads and 1 list; `QuerySupersessionChain` 10,001 downloads and 1
// list; one `Assert` superseding a fact 10,001 downloads and 2 lists. The
// tests below hold the after-shape structurally — counts, never a clock —
// and compare it across two scope sizes, because "does not depend on the
// scope's size" is a claim about a slope, not a number.
//
// The whole `IFactStore` contract is bound once more with the index forced
// on (`FactIndexOptions.always`), as Phase 702 did for the surface, so every
// contract case runs through the indexed path; the direct comparison below
// then holds the two paths' answers equal on shapes the contract does not
// enumerate.

let private indexFactory () : IFactStore * string * string =
    let store =
        BlobFactStore.createWithIndex
            (InMemoryBlobStorage.InMemoryBlobStorage())
            (InMemoryEventStore.InMemoryEventStore())
            None
            (fun () -> DateTime.UtcNow)
            FactSurfaceOptions.defaults
            FactIndexOptions.always

    store, newScope (), newScope ()

/// The generic contract pack bound to a store with the point-read index
/// forced on at every size.
let indexTests =
    IFactStoreContract.tests "BlobFactStore (point-read index)" indexFactory

let private indexRegistryFactory (registry: IMetricRegistry) : IFactStore * string * string =
    let store =
        BlobFactStore.createWithIndex
            (InMemoryBlobStorage.InMemoryBlobStorage())
            (InMemoryEventStore.InMemoryEventStore())
            (Some registry)
            (fun () -> DateTime.UtcNow)
            FactSurfaceOptions.defaults
            FactIndexOptions.always

    store, newScope (), newScope ()

/// The registry-directed population contract bound to the same store.
let indexPopulationRegistryTests =
    IFactStoreContract.populationRegistryTests "BlobFactStore (point-read index)" indexRegistryFactory

[<Literal>]
let private PointScaleSize = 10_000

let private pointPeriod (k: int) : TemporalExtent =
    KernelFixtures.period
        (DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(3 * k))
        (DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(3 * k + 3))
        None

let private pointFact (index: int) : Fact =
    identified {
        syntheticFact index (KernelFixtures.scalar (decimal index)) with
            Subject = {
                Hierarchy = "geography"
                Path = [ "eu"; sprintf "sku-%04d" (index / 10) ]
            }
            Metric = MetricRef "revenue"
            Period = pointPeriod (index % 10)
    }

let private seedPoints (storage: IBlobStorage) (scope: string) (count: int) = async {
    for i in 0 .. count - 1 do
        let fact = pointFact i
        let payload = factBytes fact
        let! _ = storage.Upload(scope, sprintf "_facts/%s.json" fact.FactId, payload)
        ()
}

let private blobStoreWithIndex (storage: IBlobStorage) (clock: unit -> DateTime) (index: FactIndexOptions) =
    BlobFactStore(
        storage,
        InMemoryEventStore.InMemoryEventStore(),
        Some surfaceRegistry,
        clock,
        FactSurfaceOptions.defaults,
        index
    )

let private storeWithIndex (storage: IBlobStorage) (clock: unit -> DateTime) (index: FactIndexOptions) : IFactStore =
    blobStoreWithIndex storage clock index :> IFactStore

let private leavesIn (storage: IBlobStorage) (scope: string) = storage.List(scope, FactIndex.Prefix)

/// The counts one measured run produces.
type private PointReadCost = {
    Enumerated: int
    Cold: int
    Warm: int
    WarmLists: int
    Chain: int
    Superseding: int
    NewLineage: int
}

/// Seed `size` facts, then count what each indexed operation reads.
let private measurePointReads (size: int) = async {
    let counting = CountingBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())
    let storage = counting :> IBlobStorage
    let scope = newScope ()
    do! seedPoints storage scope size

    let clock = steppingClock (baseAsOf.AddDays 1.0)
    let enumerating = storeWithIndex storage clock FactIndexOptions.disabled
    let indexed = storeWithIndex storage clock FactIndexOptions.defaults

    // Verify the probe before trusting any count it produces.
    let target = pointFact 423
    let! readBack = enumerating.Get(TestScope.resolved scope, target.FactId) |> TestScope.ok
    Expect.equal readBack (Some target) "the seeded blobs are in the store's own format"

    let query = {
        FactQuery.forSubjectMetric target.Subject target.Metric with
            PeriodOverlaps = Some target.Period
    }

    counting.Reset()
    let! viaLog = enumerating.Query(TestScope.resolved scope, query) |> TestScope.ok
    let enumerated = counting.Downloads

    // Cold: the first consulting read finds no leaves, so it enumerates
    // (the truth) and writes every missing leaf from the facts it read.
    counting.Reset()
    let! cold = indexed.Query(TestScope.resolved scope, query) |> TestScope.ok
    let coldReads = counting.Downloads

    counting.Reset()
    let! warm = indexed.Query(TestScope.resolved scope, query) |> TestScope.ok
    let warmReads = counting.Downloads
    let warmLists = counting.Lists

    counting.Reset()

    let! chain =
        indexed.QuerySupersessionChain(TestScope.resolved scope, target.FactId)
        |> TestScope.ok

    let chainReads = counting.Downloads

    counting.Reset()

    let! superseding =
        indexed.Assert(
            TestScope.resolved scope,
            {
                draftAt target.Subject.Path "revenue" syntheticMethod (KernelFixtures.scalar 1m) "new-input" with
                    Period = target.Period
            }
        )

    let supersedingReads = counting.Downloads

    counting.Reset()

    let! fresh =
        indexed.Assert(
            TestScope.resolved scope,
            {
                draftAt [ "eu"; "sku-new" ] "revenue" syntheticMethod (KernelFixtures.scalar 2m) "fresh" with
                    Period = target.Period
            }
        )

    let newReads = counting.Downloads

    Expect.equal viaLog [ target ] "the enumeration finds the one fact"
    Expect.equal cold viaLog "the cold read answers what the log does"
    Expect.equal warm viaLog "and so does the warm, indexed read"
    Expect.equal chain [ target ] "the chain is the target's lineage"

    match superseding, fresh with
    | Ok f, Ok g ->
        Expect.equal f.Supersedes (Some target.FactId) "the indexed head lookup found the head"
        Expect.isNone g.Supersedes "a new lineage has no head"
    | _ -> failtestf "assert failed: %A / %A" superseding fresh

    return {
        Enumerated = enumerated
        Cold = coldReads
        Warm = warmReads
        WarmLists = warmLists
        Chain = chainReads
        Superseding = supersedingReads
        NewLineage = newReads
    }
}

/// An `IBlobStorage` probe for the failure and fan-out cases: it can refuse
/// every index-leaf write, and it records the most downloads ever in flight
/// at once (with an optional delay so that concurrency can show at all).
type private ProbeBlobStorage(inner: IBlobStorage) =
    let gate = obj ()
    let mutable refuseIndex = false
    let mutable delay = false
    let mutable inFlight = 0
    let mutable maxInFlight = 0

    member _.RefuseIndexWrites
        with get () = refuseIndex
        and set v = refuseIndex <- v

    member _.DelayDownloads
        with get () = delay
        and set v = delay <- v

    member _.MaxInFlight = lock gate (fun () -> maxInFlight)

    interface IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            ToolUp.Platform.BlobStorage.composeNotSupported "test double"

        member _.Upload(container, blobName, content) =
            if refuseIndex && blobName.StartsWith(FactIndex.Prefix, StringComparison.Ordinal) then
                async.Return(Error "index write refused (test)")
            else
                inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = async {
            lock gate (fun () ->
                inFlight <- inFlight + 1
                maxInFlight <- max maxInFlight inFlight)

            try
                if delay then
                    do! Async.Sleep 2

                return! inner.Download(container, blobName)
            finally
                lock gate (fun () -> inFlight <- inFlight - 1)
        }

        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, prefix) = inner.List(container, prefix)
        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)

let private unmarkedPeriod: TemporalExtent =
    KernelFixtures.period (DateTime(2026, 1, 1)) (DateTime(2026, 2, 1)) None

let private localPeriod: TemporalExtent =
    KernelFixtures.period
        (DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Local))
        (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Local))
        None

let private q3: TemporalExtent =
    KernelFixtures.period
        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "Q3-2026")

let private estimator = Computed("estimator", "1", "p0")

/// Paths carrying every character a blob path or the lineage key's own
/// separators could trip on, and the empty segment.
let private awkwardPath = [ "a/b"; ""; "c>d"; "x|y"; "100%"; "é" ]

/// Seed every shape a narrowed read could get wrong, through `store`, and
/// return what was written in order. The awkward path's lineage carries
/// segments the kernel refuses on write (`>`, `|`, the empty member), so it
/// is put at rest as an earlier store left it: each version at the next
/// reading of the store's `clock`, the second superseding the first, with
/// the index leaves that store wrote when `withLeaves`.
let private seed890
    (storage: IBlobStorage)
    (clock: unit -> DateTime)
    (withLeaves: bool)
    (store: IFactStore)
    (scope: string)
    =
    async {
        let drafts = [
            draftAt [ "uk" ] "revenue" rollup (KernelFixtures.scalar 1m) "uk-q2-v1"
            draftAt [ "uk" ] "revenue" rollup (KernelFixtures.scalar 2m) "uk-q2-v2"
            draftAt [ "uk" ] "revenue" estimator (KernelFixtures.scalar 3m) "uk-q2-est"
            {
                draftAt [ "uk" ] "revenue" rollup (KernelFixtures.scalar 4m) "uk-q3" with
                    Period = q3
            }
            {
                draftAt [ "uk" ] "revenue" rollup (KernelFixtures.scalar 5m) "uk-un-v1" with
                    Period = unmarkedPeriod
            }
            {
                draftAt [ "uk" ] "revenue" rollup (KernelFixtures.scalar 6m) "uk-un-v2" with
                    Period = unmarkedPeriod
            }
            {
                draftAt [ "uk" ] "revenue" rollup (KernelFixtures.scalar 7m) "uk-loc" with
                    Period = localPeriod
            }
            draftAt [ "uk" ] "cost" rollup (KernelFixtures.scalar 8m) "uk-cost"
            draftAt [ "fr" ] "revenue" rollup (KernelFixtures.scalar 9m) "fr-q2"
        ]

        let awkward = [
            draftAt awkwardPath "revenue" rollup (KernelFixtures.scalar 10m) "awk-v1"
            draftAt awkwardPath "revenue" rollup (KernelFixtures.scalar 11m) "awk-v2"
        ]

        let after = [
            draftAt [ "de" ] "elasticity" rollup (KernelFixtures.scalar 12m) "de-rollup"
            draftAt [ "de" ] "elasticity" estimator (KernelFixtures.scalar 13m) "de-est"
        ]

        let written = ResizeArray<Fact>()

        let assertAll (ds: FactDraft list) = async {
            for d in ds do
                let! r = store.Assert(TestScope.resolved scope, d)

                match r with
                | Ok f -> written.Add f
                | Error e -> failtestf "seed failed: %s" (FactStoreError.describe e)
        }

        do! assertAll drafts
        let atRest = IFactStoreContract.AtRest.facts clock awkward
        do! IFactStoreContract.AtRest.toBlob storage scope withLeaves atRest
        written.AddRange atRest
        do! assertAll after
        return List.ofSeq written
    }

/// The query matrix: every subject × metric × period clause × method clause
/// × history flag × visibility instant the seed can distinguish.
let private queries890 (midway: DateTime) : FactQuery list = [
    for path in [ [ "uk" ]; [ "fr" ]; awkwardPath; [ "de" ]; [ "nobody" ] ] do
        for metric in [ "revenue"; "cost"; "elasticity" ] do
            for period in [ None; Some q2; Some q3; Some unmarkedPeriod; Some localPeriod ] do
                for method' in [ None; Some rollup; Some estimator ] do
                    for history in [ false; true ] do
                        for asOf in [ None; Some midway ] ->
                            {
                                Subject = Some { Hierarchy = "geography"; Path = path }
                                SubjectBranch = None
                                Metric = Some(MetricRef metric)
                                PeriodOverlaps = period
                                Method = method'
                                AsOf = asOf
                                IncludeSuperseded = history
                            }
]

/// Both read paths, every query in the matrix, every chain: equal.
let private expectSameReads (enumerating: IFactStore) (indexed: IFactStore) (scope: string) (facts: Fact list) = async {
    let midway = Instant.toDateTime facts[0].AsOf

    for query in queries890 midway do
        let! a = enumerating.Query(TestScope.resolved scope, query) |> TestScope.ok
        let! b = indexed.Query(TestScope.resolved scope, query) |> TestScope.ok
        Expect.equal b a (sprintf "Query agrees for %A" query)

        let! ca =
            enumerating.QueryWithCompetition(TestScope.resolved scope, query)
            |> TestScope.ok

        let! cb = indexed.QueryWithCompetition(TestScope.resolved scope, query) |> TestScope.ok
        Expect.equal cb ca (sprintf "QueryWithCompetition agrees for %A" query)

    for f in facts do
        let! a =
            enumerating.QuerySupersessionChain(TestScope.resolved scope, f.FactId)
            |> TestScope.ok

        let! b =
            indexed.QuerySupersessionChain(TestScope.resolved scope, f.FactId)
            |> TestScope.ok

        Expect.equal b a (sprintf "the chain of %s agrees" f.FactId)
}

let private fixedClock () = baseAsOf.AddDays 30.0

// ─── A fact read that fails is a fault, never an absence ────────────
//
// A download that fails over a blob the store still holds, or a blob that
// will not parse, used to read as "no such fact": the fan-out dropped it,
// so a query, a population page and a supersession chain all answered over
// fewer facts than the scope holds, and the metric surface then folded its
// census over the smaller set. Each case below reads through one injected
// fault and requires the read to FAIL rather than answer short.

/// An `IBlobStorage` decorator that fails the download of one named blob
/// while the blob itself stays where it is.
type private OneBlobOutage(inner: IBlobStorage) =
    member val Failing: string option = None with get, set

    interface IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            ToolUp.Platform.BlobStorage.composeNotSupported "test double"

        member _.Upload(container, blobName, content) =
            inner.Upload(container, blobName, content)

        member this.Download(container, blobName) = async {
            if this.Failing = Some blobName then
                return Error "injected storage outage"
            else
                return! inner.Download(container, blobName)
        }

        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, prefix) = inner.List(container, prefix)
        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)

let private factBlob (factId: string) = sprintf "_facts/%s.json" factId

/// The read either answers `StorageFault` or answers over every fact; an
/// answer over fewer is the defect.
let private neverShorter (label: string) (expected: int) (count: 'T -> int) (read: Async<Result<'T, FactStoreError>>) = async {
    match! read with
    | Ok answered ->
        Expect.equal
            (count answered)
            expected
            (sprintf "%s: a read over a faulted blob must fail, never answer over fewer facts" label)
    | Error(FactStoreError.StorageFault _) -> ()
    | Error other -> failtestf "%s: a faulted read is a StorageFault, got %s" label (FactStoreError.describe other)
}

/// Three subjects of one metric, one fact each.
let private seedThree (store: IFactStore) (scope: string) = async {
    let facts = ResizeArray<Fact>()

    for name in [ "a"; "b"; "c" ] do
        match!
            store.Assert(
                TestScope.resolved scope,
                draftAt [ "eu"; name ] "elasticity" rollup (KernelFixtures.scalar 10m) ("h-" + name)
            )
        with
        | Ok f -> facts.Add f
        | Error e -> failtestf "seed failed: %s" (FactStoreError.describe e)

    return List.ofSeq facts
}

let private rankedCount (r: Result<PopulationResult, FactStoreError>) =
    match r with
    | Ok population -> population.Ranked.Length
    | Error e -> failtestf "population read refused: %s" (FactStoreError.describe e)

let private readFaultTests =
    testList "BlobFactStore read faults" [

        // The cross-executor law, over every read member, with surfaces off
        // and on.
        for surfaces, label in
            [
                FactSurfaceOptions.disabled, "BlobFactStore"
                FactSurfaceOptions.always, "BlobFactStore (surfaces on)"
            ] do
            IFactStoreContract.readFaultTests label (fun () ->
                let storage =
                    IFactStoreContract.FaultableBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())

                {
                    IFactStoreContract.Executor = storeOver storage (steppingClock baseAsOf) surfaces
                    InScope = newScope ()
                    Fault = storage.Fault
                    Point = None
                    Population = None
                })

            IFactStoreContract.integrityFaultTests label (fun () ->
                let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
                let scope = newScope ()

                {
                    IFactStoreContract.DamagedStore = storeOver storage (steppingClock baseAsOf) surfaces
                    DamagedScope = scope
                    Rewrite = factBlob >> IFactStoreContract.rewriteBlob storage scope
                })

        // The delegated decorator answers an inner store's integrity fault
        // as itself, on every member that passes the read to it.
        IFactStoreContract.integrityFaultTests "DelegatedFactStore (over BlobFactStore)" (fun () ->
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let scope = newScope ()
            let clock = steppingClock baseAsOf
            let inner = storeOver storage clock FactSurfaceOptions.disabled

            {
                IFactStoreContract.DamagedStore = DelegatedFactStore.create inner storage [] None clock :> IFactStore
                DamagedScope = scope
                Rewrite = factBlob >> IFactStoreContract.rewriteBlob storage scope
            })

        // A recorded quote is the delegated store's own stored fact: one
        // recorded under another fact's id is an IntegrityFault naming it.
        testCaseAsync "Phase 1557 - a delegated quote that is another fact answers IntegrityFault naming its id"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let scope = newScope ()
            let! seeded = seedThree (storeOver storage (steppingClock baseAsOf) FactSurfaceOptions.disabled) scope
            let kept, held = seeded.[0], seeded.[1]
            let tables = DelegateTableStore storage

            for fact in [ kept; held ] do
                match! tables.RecordQuote(scope, fact) with
                | Ok() -> ()
                | Error e -> failtestf "the quote was not recorded: %s" e

            let keptText = ref ""

            IFactStoreContract.rewriteBlob storage scope (tables.QuoteName kept.FactId) (fun text ->
                keptText.Value <- text
                text)

            IFactStoreContract.rewriteBlob storage scope (tables.QuoteName held.FactId) (fun _ -> keptText.Value)

            match! tables.Quote(scope, held.FactId) with
            | Error(FactStoreError.IntegrityFault(named, found)) ->
                Expect.equal named held.FactId "the fault names the id the quote is held under"
                Expect.equal found.Class RefusalClass.FactIdMismatch "and says what was found"
            | other -> failtestf "expected an integrity fault, got %A" other

            match! tables.Quote(scope, kept.FactId) with
            | Ok(Some read) -> Expect.equal read.FactId kept.FactId "the quote under its own id still reads"
            | other -> failtestf "the quote under its own id did not read: %A" other
        }

        testCaseAsync
            "a failed download fails Query, QueryPopulation and the supersession chain instead of shortening them"
        <| async {
            let outage = OneBlobOutage(InMemoryBlobStorage.InMemoryBlobStorage())
            let store = storeOver outage (steppingClock baseAsOf) FactSurfaceOptions.disabled
            let scope = newScope ()
            let! seeded = seedThree store scope

            // A three-fact chain on one more subject.
            let! d1 =
                store.Assert(
                    TestScope.resolved scope,
                    draftAt [ "eu"; "d" ] "elasticity" rollup (KernelFixtures.scalar 1m) "d1"
                )

            let! d2 =
                store.Assert(
                    TestScope.resolved scope,
                    draftAt [ "eu"; "d" ] "elasticity" rollup (KernelFixtures.scalar 2m) "d2"
                )

            let! d3 =
                store.Assert(
                    TestScope.resolved scope,
                    draftAt [ "eu"; "d" ] "elasticity" rollup (KernelFixtures.scalar 3m) "d3"
                )

            let middle, head =
                match d1, d2, d3 with
                | Ok _, Ok b, Ok c -> b, c
                | _ -> failtest "chain seed failed"

            outage.Failing <- Some(factBlob seeded.Head.FactId)

            do!
                store.Query(TestScope.resolved scope, FactQuery.all)
                |> neverShorter "Query" 4 List.length

            do!
                store.QueryPopulation(TestScope.resolved scope, levelTwo)
                |> neverShorter "QueryPopulation" 4 _.Ranked.Length

            outage.Failing <- Some(factBlob middle.FactId)

            do!
                store.QuerySupersessionChain(TestScope.resolved scope, head.FactId)
                |> neverShorter "QuerySupersessionChain" 3 List.length
        }

        testCaseAsync
            "a blob that does not parse fails the read as an integrity fault naming its fact, instead of dropping out of it"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let store = storeOver storage (steppingClock baseAsOf) FactSurfaceOptions.disabled
            let scope = newScope ()
            let! seeded = seedThree store scope

            let! corrupted = storage.Upload(scope, factBlob seeded.Head.FactId, Encoding.UTF8.GetBytes "{ not a fact")
            Expect.isOk corrupted "the corruption was written"

            match! store.Query(TestScope.resolved scope, FactQuery.all) with
            | Error(FactStoreError.IntegrityFault(factId, found)) ->
                Expect.equal factId seeded.Head.FactId "the fault names the fact the blob holds"
                Expect.notEqual found.Class RefusalClass.FactIdMismatch "bytes that are not a fact at all"
            | other -> failtestf "Query over a corrupt blob: expected an integrity fault, got %A" other
        }

        testCaseAsync "the surface never folds its census over a faulted load"
        <| async {
            let outage = OneBlobOutage(InMemoryBlobStorage.InMemoryBlobStorage())
            let store = storeOver outage (steppingClock baseAsOf) FactSurfaceOptions.always
            let scope = newScope ()
            let! _ = seedThree store scope
            let! first = store.QueryPopulation(TestScope.resolved scope, levelTwo)
            Expect.equal (rankedCount first) 3 "the surface answers the seed"

            // A fact reaches the log behind the surface, so the next read
            // must reconcile, and its one download fails.
            let late = syntheticFact 424242 (KernelFixtures.scalar 20m)
            do! writeRaw outage scope late
            outage.Failing <- Some(factBlob late.FactId)

            do!
                store.QueryPopulation(TestScope.resolved scope, levelTwo)
                |> neverShorter "the reconciling read" 4 _.Ranked.Length

            // The outage clears: the late fact must still be found, so the
            // faulted reconcile cannot have absorbed it.
            outage.Failing <- None
            let! after = store.QueryPopulation(TestScope.resolved scope, levelTwo)
            Expect.equal (rankedCount after) 4 "the late fact ranks once it can be read"
        }

        testCaseAsync
            "the fault is typed, names the blob and is counted; a fact that does not exist is still an absence"
        <| async {
            let outage = OneBlobOutage(InMemoryBlobStorage.InMemoryBlobStorage())

            let blob =
                BlobFactStore(outage, InMemoryEventStore.InMemoryEventStore(), None, steppingClock baseAsOf)

            let store = blob :> IFactStore
            let scope = newScope ()
            let! seeded = seedThree store scope

            let! unknown = store.Get(TestScope.resolved scope, "no-such-fact") |> TestScope.ok
            Expect.isNone unknown "an id with no blob reads as absent"
            Expect.equal blob.ReadFaults 0L "an absence is not a fault"

            let target = factBlob seeded.Head.FactId
            outage.Failing <- Some target

            match! store.Get(TestScope.resolved scope, seeded.Head.FactId) with
            | Ok read -> failtestf "a faulted point read answered %A" read
            | Error(FactStoreError.StorageFault(_, reason)) ->
                Expect.stringContains reason $"'{target}'" "the fault names the blob"
                Expect.stringContains reason "injected" "and carries the storage's reason"
            | Error other -> failtestf "the fault was not a storage fault: %s" (FactStoreError.describe other)

            Expect.equal blob.ReadFaults 1L "the fault was counted"
        }
    ]

// ─── Phase 1122 — a series read costs its answer, not the scope ──────
//
// The fact browse's chart read (Phase 1113) is a head query naming a
// metric, a method and a period range, and no subject. Until 1122 that
// query enumerated on this store — the point-read index has no prefix that
// walks one metric across subjects — so every chart downloaded every fact
// in the scope (measured on a consumer deployment: about 1,700 downloads a
// chart at 1,742 facts). It now rides the Phase 702 metric surface, whose
// rows carry each head's subject, period, method and `AsOf`, and reads only
// the heads the surface admits.
//
// The second pin is the point read the same deployment measured at 1,755
// downloads for a handful of calls: a scope filled by ONE batch from empty
// crossed the index threshold inside that batch, the batch decided "below
// the threshold" from the census it started with and wrote no leaf, and
// the first point read then found the index incomplete and enumerated.

[<Literal>]
let private SeriesMonths = 12

let private seriesMethod = Computed("sales-rollup", "v1", "sku-sales")

let private seriesMonth (k: int) : TemporalExtent =
    KernelFixtures.period
        (DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths k)
        (DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(k + 1))
        (Some(sprintf "m%02d" k))

/// Original fact `index` of a seeded series scope: one subject per twelve
/// facts, one month each. Subjects alternate between two metrics, so the
/// series metric shares its scope (and its surface's census) with a
/// neighbour it must never read.
let private seriesFact (index: int) : Fact =
    identified {
        syntheticFact index (KernelFixtures.scalar (decimal index)) with
            Subject = {
                Hierarchy = "products"
                Path = [
                    sprintf "brand-%02d" (index / SeriesMonths % 10)
                    sprintf "sku-%05d" (index / SeriesMonths)
                ]
            }
            Metric = MetricRef(if index / SeriesMonths % 2 = 0 then "revenue" else "units")
            Method = seriesMethod
            Period = seriesMonth (index % SeriesMonths)
    }

/// Seed `count` facts behind the store's back: nine in ten are originals,
/// and every ninth original's lineage carries a revision that supersedes it
/// — so the scope holds history the read must step over, not only heads.
let private seedSeries (storage: IBlobStorage) (scope: string) (count: int) = async {
    let upload (fact: Fact) = async {
        let payload = factBytes fact
        let! _ = storage.Upload(scope, sprintf "_facts/%s.json" fact.FactId, payload)
        ()
    }

    let originals = count - count / 10

    for i in 0 .. originals - 1 do
        let original = seriesFact i
        do! upload original

        if i % 9 = 0 then
            do!
                upload (
                    identified {
                        original with
                            Value = KernelFixtures.scalar (decimal (i + 1))
                            Evidence = {
                                original.Evidence with
                                    InputHashes = [ sprintf "r%d" i ]
                            }
                            AsOf = KernelFixtures.instant (baseAsOf.AddDays 1.0)
                            Supersedes = Some original.FactId
                    }
                )
}

/// The chart read: revenue under the table's method over three months.
let private seriesQuery: FactQuery = {
    FactQuery.all with
        Metric = Some(MetricRef "revenue")
        Method = Some seriesMethod
        PeriodOverlaps =
            Some {
                From = (seriesMonth 0).From
                To = (seriesMonth 2).To
                Label = None
            }
}

let private storeWithPolicies
    (storage: IBlobStorage)
    (clock: unit -> DateTime)
    (surface: FactSurfaceOptions)
    (index: FactIndexOptions)
    : IFactStore =
    BlobFactStore(storage, InMemoryEventStore.InMemoryEventStore(), Some surfaceRegistry, clock, surface, index)
    :> IFactStore

/// What one measured series run produces.
type private SeriesReadCost = {
    Facts: int
    Points: int
    Before: int
    BeforeMs: float
    Cold: int
    Warm: int
    WarmLists: int
    WarmMs: float
    Replica: int
    AfterRevision: int
    RevisionPoints: int
}

let private timed (work: Async<'T>) : Async<'T * float> = async {
    let sw = Diagnostics.Stopwatch.StartNew()
    let! value = work
    return value, sw.Elapsed.TotalMilliseconds
}

/// Seed `size` facts, then count what the chart read downloads before
/// (the enumeration) and after (the surface), cold and warm, from a second
/// replica, and after a slice-scoped run supersedes one period.
let private measureSeriesRead (size: int) = async {
    let counting = CountingBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())
    let storage = counting :> IBlobStorage
    let scope = newScope ()
    do! seedSeries storage scope size

    let enumerating =
        storeWithPolicies storage fixedClock FactSurfaceOptions.disabled FactIndexOptions.defaults

    let surfaced =
        storeWithPolicies storage fixedClock FactSurfaceOptions.defaults FactIndexOptions.defaults

    // Verify the probe before trusting any count it produces.
    let probe = seriesFact 24
    let! readBack = enumerating.Get(TestScope.resolved scope, probe.FactId) |> TestScope.ok
    Expect.equal readBack (Some probe) "the seeded blobs are in the store's own format"

    counting.Reset()
    let! viaLog, beforeMs = timed (enumerating.Query(TestScope.resolved scope, seriesQuery) |> TestScope.ok)
    let before = counting.Downloads

    Expect.isNonEmpty viaLog "the chart has points"
    Expect.allEqual (viaLog |> List.map _.Metric) (MetricRef "revenue") "every point is the series metric"
    Expect.exists viaLog (fun f -> f.Supersedes.IsSome) "and the revisions are among them, as heads"

    counting.Reset()
    let! cold = surfaced.Query(TestScope.resolved scope, seriesQuery) |> TestScope.ok
    let coldReads = counting.Downloads

    counting.Reset()
    let! warm, warmMs = timed (surfaced.Query(TestScope.resolved scope, seriesQuery) |> TestScope.ok)
    let warmReads = counting.Downloads
    let warmLists = counting.Lists

    // A second replica: no parse cache, so it downloads the snapshot once.
    let replica =
        storeWithPolicies storage fixedClock FactSurfaceOptions.defaults FactIndexOptions.defaults

    counting.Reset()
    let! fromReplica = replica.Query(TestScope.resolved scope, seriesQuery) |> TestScope.ok
    let replicaReads = counting.Downloads

    Expect.equal cold viaLog "the cold surfaced read answers what the log does"
    Expect.equal warm viaLog "and so does the warm one"
    Expect.equal fromReplica viaLog "and so does a second replica's"

    // The deciding question: a slice-scoped run that supersedes one period.
    // The batch folds into the snapshot it finds, so the read after it is
    // as cheap as the read before it — no rebuild, no enumeration.
    let revisedSubjects = [ for i in 0..3 -> (seriesFact (i * 2 * SeriesMonths)).Subject.Path ]

    let! revision =
        surfaced.AssertBatch(
            TestScope.resolved scope,
            [
                for path in revisedSubjects ->
                    {
                        draftAt
                            path
                            "revenue"
                            seriesMethod
                            (KernelFixtures.scalar 1m)
                            (sprintf "rerun-%s" (String.concat "/" path)) with
                            Subject = { Hierarchy = "products"; Path = path }
                            Period = seriesMonth 1
                    }
            ]
        )

    match revision with
    | Ok receipt ->
        Expect.equal receipt.SupersedingCount (List.length revisedSubjects) "each draft revised its period's head"
    | Error e -> failtestf "the slice-scoped run failed: %s" (FactStoreError.describe e)

    counting.Reset()
    let! afterRevision = surfaced.Query(TestScope.resolved scope, seriesQuery) |> TestScope.ok
    let afterRevisionReads = counting.Downloads
    let! afterRevisionLog = enumerating.Query(TestScope.resolved scope, seriesQuery) |> TestScope.ok
    Expect.equal afterRevision afterRevisionLog "after the revision the surfaced read still answers what the log does"

    return {
        Facts = size
        Points = List.length viaLog
        Before = before
        BeforeMs = beforeMs
        Cold = coldReads
        Warm = warmReads
        WarmLists = warmLists
        WarmMs = warmMs
        Replica = replicaReads
        AfterRevision = afterRevisionReads
        RevisionPoints = List.length afterRevision
    }
}

let private seriesReadTests =
    testList "Phase 1122 — a series read scales with its answer" [

        testCaseAsync "a series read downloads the heads it returns, not the scope, at 2,000 and 20,000 facts"
        <| async {
            let! small = measureSeriesRead 2_000
            let! large = measureSeriesRead 20_000

            for m in [ small; large ] do
                printfn
                    "Phase 1122 series read at %d facts (%d points): before (enumeration) %d downloads, %.1f ms in memory | after: cold first read %d (builds the surface once), warm %d downloads + %d list, %.1f ms in memory, second replica %d, after a slice-scoped revision %d (%d points)"
                    m.Facts
                    m.Points
                    m.Before
                    m.BeforeMs
                    m.Cold
                    m.Warm
                    m.WarmLists
                    m.WarmMs
                    m.Replica
                    m.AfterRevision
                    m.RevisionPoints

            for m in [ small; large ] do
                Expect.equal m.Before m.Facts "before: the chart read downloads every fact in the scope"
                Expect.equal m.Warm m.Points "after: a warm chart read downloads exactly the points it returns"
                Expect.equal m.WarmLists 1 "and lists the census once"
                Expect.equal m.Replica (m.Points + 1) "a second replica adds one snapshot download, never the scope"
                Expect.equal m.AfterRevision m.RevisionPoints "a slice-scoped revision leaves the read at its points"
        }

        testCaseAsync "a point read after one batch crosses the index threshold reads its fact, not the scope"
        <| async {
            let counting = CountingBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())
            let storage = counting :> IBlobStorage
            let scope = newScope ()

            let store =
                storeWithIndex storage (steppingClock baseAsOf) FactIndexOptions.defaults

            // The shape a first table run takes: one batch into an empty
            // scope, well past the 512-fact threshold.
            let drafts = [
                for i in 0..1_999 ->
                    draftAt
                        [ "eu"; sprintf "sku-%05d" i ]
                        "revenue"
                        rollup
                        (KernelFixtures.scalar (decimal i))
                        (sprintf "b%d" i)
            ]

            let! written = store.AssertBatch(TestScope.resolved scope, drafts)
            Expect.isOk written "the batch is stored"

            // The target's content address, computed rather than looked up:
            // a lookup would itself repair a missing index before the count.
            let d = List.item 423 drafts

            let targetId =
                Fact.compute
                    d.Subject
                    d.Metric
                    d.Period
                    d.Method
                    (Fact.effectiveInputHashes d.Method d.Evidence d.Value)

            counting.Reset()
            let! got = store.Get(TestScope.resolved scope, targetId) |> TestScope.ok
            let! chain = store.QuerySupersessionChain(TestScope.resolved scope, targetId) |> TestScope.ok
            let reads = counting.Downloads

            Expect.equal (got |> Option.map _.FactId) (Some targetId) "the point read finds the fact"
            Expect.equal (chain |> List.map _.FactId) [ targetId ] "and its one-fact lineage"
            Expect.equal reads 3 "the fact, the chain's target and its lineage — not the 2,000-fact scope"

            let! leaves = leavesIn storage scope
            Expect.equal leaves.Length 2_000 "the batch that crossed the threshold indexed every fact it wrote"
        }
    ]

// ─── Phase 1124 — a first upload leaves its metrics' surfaces warm ───
//
// Until 1124 a metric's surface was built on its first read: the first
// series or population read after a first upload enumerated the scope once
// per metric (1122 measured the cold series read at 22,251 downloads over
// 20,000 facts). The batch that wrote those facts had the whole scope in
// hand — it loads it to find lineage heads whenever the point-read index
// is not consulted or is incomplete — so it now builds each touched
// metric's absent snapshot from the facts it read plus the facts it wrote,
// through the read-time rebuild's own heads selection and census.

/// Draft `i` of a first-upload series batch: one subject per twelve
/// drafts, one month each, subjects alternating between two metrics — the
/// same shape `seriesFact` seeds behind the store's back.
let private firstUploadDraft (i: int) (value: decimal) (hash: string) : FactDraft =
    let path = [
        sprintf "brand-%02d" (i / SeriesMonths % 10)
        sprintf "sku-%05d" (i / SeriesMonths)
    ]

    let metric = if i / SeriesMonths % 2 = 0 then "revenue" else "units"

    {
        draftAt path metric seriesMethod (KernelFixtures.scalar value) hash with
            Subject = { Hierarchy = "products"; Path = path }
            Period = seriesMonth (i % SeriesMonths)
    }

let private populationOf (metric: string) : PopulationQuery = {
    PopulationQuery.create (MetricRef metric) "products" with
        Level = Some 2
        Ordering = Descending
}

let private snapshotBytes (storage: IBlobStorage) (scope: string) (metric: string) = async {
    let! r = storage.Download(scope, FactSurface.blobName metric)

    return
        match r with
        | Ok bytes -> Some bytes
        | Error _ -> None
}

/// What one measured first upload produces.
type private FirstUploadCost = {
    Facts: int
    Points: int
    /// The pre-1124 cold first read — the enumeration a read-time build pays.
    BeforeSeries: int
    BeforePopulation: int
    /// After: the first reads on the writing replica, then on a second one.
    Series: int
    Population: int
    ReplicaSeries: int
    ReplicaPopulation: int
    Ranked: int
}

/// One `AssertBatch` of `size` drafts into an empty scope, then the first
/// series and population reads, counted at the storage. The "before"
/// figures are the same first reads after the surfaces are flushed — the
/// read-time build every first read paid before 1124 — and the snapshots
/// those reads rebuild are compared byte for byte with the assert-built
/// ones.
let private measureFirstUpload (size: int) = async {
    let counting = CountingBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())
    let storage = counting :> IBlobStorage
    let scope = newScope ()

    let writer =
        storeWithPolicies storage (steppingClock baseAsOf) FactSurfaceOptions.defaults FactIndexOptions.defaults

    let replica () =
        storeWithPolicies storage fixedClock FactSurfaceOptions.defaults FactIndexOptions.defaults

    let drafts = [ for i in 0 .. size - 1 -> firstUploadDraft i (decimal i) (sprintf "u%d" i) ]
    let! written = writer.AssertBatch(TestScope.resolved scope, drafts)
    Expect.isOk written "the first upload is stored"

    let population (store: IFactStore) (metric: string) = async {
        match! store.QueryPopulation(TestScope.resolved scope, populationOf metric) with
        | Ok r -> return r
        | Error e -> return failtestf "population read over %s failed: %s" metric (FactStoreError.describe e)
    }

    counting.Reset()
    let! chart = writer.Query(TestScope.resolved scope, seriesQuery) |> TestScope.ok
    let seriesReads = counting.Downloads

    counting.Reset()
    let! ranked = population writer "units"
    let populationReads = counting.Downloads

    counting.Reset()
    let! replicaChart = replica().Query(TestScope.resolved scope, seriesQuery) |> TestScope.ok
    let replicaSeriesReads = counting.Downloads

    counting.Reset()
    let! replicaRanked = population (replica ()) "units"
    let replicaPopulationReads = counting.Downloads

    // Verify the probe: the warm figures mean nothing unless the snapshots
    // the reads stood on were written by the batch.
    let! revenueAtAssert = snapshotBytes storage scope "revenue"
    let! unitsAtAssert = snapshotBytes storage scope "units"
    Expect.isSome revenueAtAssert "the batch built the revenue surface"
    Expect.isSome unitsAtAssert "and the units surface"

    // Before: flush the surfaces and read again from a fresh replica — the
    // cold first read every metric paid until 1124.
    do! FactSurface.drop storage scope

    counting.Reset()
    let! rebuiltChart = replica().Query(TestScope.resolved scope, seriesQuery) |> TestScope.ok
    let beforeSeries = counting.Downloads

    counting.Reset()
    let! rebuiltRanked = population (replica ()) "units"
    let beforePopulation = counting.Downloads

    let! revenueAtRead = snapshotBytes storage scope "revenue"
    let! unitsAtRead = snapshotBytes storage scope "units"

    Expect.equal revenueAtAssert revenueAtRead "the assert-built revenue snapshot is the one a read builds"
    Expect.equal unitsAtAssert unitsAtRead "and so is the units snapshot"
    Expect.equal chart rebuiltChart "the warm chart answers what the rebuilt one does"
    Expect.equal replicaChart rebuiltChart "and so does the second replica's"
    Expect.equal ranked rebuiltRanked "the warm population answers what the rebuilt one does"
    Expect.equal replicaRanked rebuiltRanked "and so does the second replica's"

    return {
        Facts = size
        Points = List.length chart
        BeforeSeries = beforeSeries
        BeforePopulation = beforePopulation
        Series = seriesReads
        Population = populationReads
        ReplicaSeries = replicaSeriesReads
        ReplicaPopulation = replicaPopulationReads
        Ranked = List.length ranked.Ranked
    }
}

let private firstUploadSurfaceTests =
    testList "Phase 1124 — a first upload leaves its metrics' surfaces warm" [

        testCaseAsync
            "the first series and population reads after one upload download their answer, at 2,000 and 20,000 facts"
        <| async {
            let! small = measureFirstUpload 2_000
            let! large = measureFirstUpload 20_000

            for m in [ small; large ] do
                printfn
                    "Phase 1124 first reads after one %d-fact upload: before (read-time build) series %d downloads, population %d | after: series %d for %d points, population %d for %d ranked; a second replica series %d, population %d"
                    m.Facts
                    m.BeforeSeries
                    m.BeforePopulation
                    m.Series
                    m.Points
                    m.Population
                    m.Ranked
                    m.ReplicaSeries
                    m.ReplicaPopulation

            for m in [ small; large ] do
                Expect.isGreaterThanOrEqual m.BeforeSeries m.Facts "before: the first chart enumerated the scope"
                Expect.isGreaterThanOrEqual m.BeforePopulation m.Facts "before: the first population read did too"
                Expect.equal m.Series m.Points "after: the first chart downloads exactly its points"
                Expect.equal m.Population m.Ranked "after: the first population read downloads exactly its ranked page"

                Expect.equal
                    m.ReplicaSeries
                    (m.Points + 1)
                    "a second replica adds one snapshot download, never the scope"

                Expect.equal m.ReplicaPopulation (m.Ranked + 1) "for the population read too"
        }

        testCaseAsync "a batch that crosses the threshold over earlier facts builds the snapshot a read would build"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let scope = newScope ()

            let writer =
                storeWithPolicies storage (steppingClock baseAsOf) FactSurfaceOptions.defaults FactIndexOptions.defaults

            let enumerating =
                storeWithPolicies storage fixedClock FactSurfaceOptions.disabled FactIndexOptions.disabled

            // Below both thresholds: no snapshot, no index.
            let! first =
                writer.AssertBatch(
                    TestScope.resolved scope,
                    [ for i in 0..299 -> firstUploadDraft i (decimal i) (sprintf "a%d" i) ]
                )

            Expect.isOk first "the first batch is stored"
            let! early = snapshotBytes storage scope "revenue"
            Expect.isNone early "below the threshold the batch builds no surface"

            // Crossing: new lineages, and revisions superseding forty of the
            // first batch's heads — the build must retire what they replace.
            let! second =
                writer.AssertBatch(
                    TestScope.resolved scope,
                    [
                        for i in 300..799 -> firstUploadDraft i (decimal i) (sprintf "a%d" i)
                        for i in 0..39 -> firstUploadDraft i (decimal (i + 1000)) (sprintf "rev%d" i)
                    ]
                )

            match second with
            | Ok receipt -> Expect.equal receipt.SupersedingCount 40 "each revision superseded its lineage's head"
            | Error e -> failtestf "the crossing batch failed: %s" (FactStoreError.describe e)

            let! revenueAtAssert = snapshotBytes storage scope "revenue"
            let! unitsAtAssert = snapshotBytes storage scope "units"
            Expect.isSome revenueAtAssert "the crossing batch built the revenue surface"

            do! FactSurface.drop storage scope

            let reader =
                storeWithPolicies storage fixedClock FactSurfaceOptions.defaults FactIndexOptions.defaults

            let! viaSurface = reader.Query(TestScope.resolved scope, seriesQuery) |> TestScope.ok
            let! _ = reader.QueryPopulation(TestScope.resolved scope, populationOf "units")
            let! revenueAtRead = snapshotBytes storage scope "revenue"
            let! unitsAtRead = snapshotBytes storage scope "units"

            Expect.equal revenueAtAssert revenueAtRead "the assert-built snapshot equals the read-built one"
            Expect.equal unitsAtAssert unitsAtRead "for every metric the batch touched"

            let! viaLog = enumerating.Query(TestScope.resolved scope, seriesQuery) |> TestScope.ok
            Expect.equal viaSurface viaLog "and the surfaced read answers what the log does"
        }
    ]

// ─── Phase 1126 — a surface row carries what a series point needs ────
//
// The browse's chart read answers from the surface rows, so a row now
// carries the head's period label and value. A non-scalar head (a table
// run's `Absent` gap, an interval, a category) cannot be rendered from a
// magnitude, so its value travels whole; a scalar head's is its magnitude
// column. A snapshot in the version-2 shape has no labels, so it is rebuilt,
// never read.

/// Draft `i` of a mixed upload: one metric, twelve months per subject, with
/// every shape the row has to carry, and labels absent and present. (An
/// empty label is no longer a fact any store holds: the kernel refuses it
/// on write and on read.)
let private mixedDraft (i: int) (hash: string) : FactDraft =
    let path = [
        sprintf "brand-%02d" (i / SeriesMonths % 4)
        sprintf "sku-%05d" (i / SeriesMonths)
    ]

    let month = seriesMonth (i % SeriesMonths)

    let value =
        match i % 5 with
        | 0 -> Absent "no data loaded for this period"
        | 1 -> Interval(DecimalText.ofDecimal (decimal i), DecimalText.ofDecimal (decimal i + 0.50m))
        | 2 -> Categorical(sprintf "tier\t%d>core" (i % 3))
        | _ -> KernelFixtures.scalar (decimal i + 0.10m)

    {
        draftAt path "revenue" seriesMethod value hash with
            Subject = { Hierarchy = "products"; Path = path }
            Period = {
                month with
                    Label =
                        match i % 7 with
                        | 0 -> None
                        | _ -> month.Label
            }
    }

let private decodedRows (storage: IBlobStorage) (scope: string) = async {
    let! bytes = snapshotBytes storage scope "revenue"

    return
        match bytes |> Option.bind FactSurfaceCodec.decode with
        | Some snapshot -> snapshot.Rows
        | None -> failtest "the revenue snapshot did not read back"
}

let private seriesRowTests =
    testList "Phase 1126 — a surface row carries what a series point needs" [

        testCaseAsync "every value shape and label round-trips, and the assert-built snapshot equals the read-built one"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let scope = newScope ()

            let writer =
                storeWithPolicies storage (steppingClock baseAsOf) FactSurfaceOptions.always FactIndexOptions.defaults

            let! first =
                writer.AssertBatch(TestScope.resolved scope, [ for i in 0..239 -> mixedDraft i (sprintf "m%d" i) ])

            Expect.isOk first "the upload is stored"

            // The first upload BUILDS the snapshot (Phase 1124); a read over a
            // flushed surface rebuilds it. One heads selection, one shape.
            let! atAssert = snapshotBytes storage scope "revenue"
            do! FactSurface.drop storage scope

            let reader =
                storeWithPolicies storage fixedClock FactSurfaceOptions.always FactIndexOptions.defaults

            let! _ = reader.QueryPopulation(TestScope.resolved scope, populationOf "revenue")
            let! atRead = snapshotBytes storage scope "revenue"

            Expect.isSome atAssert "the batch built the surface"
            Expect.equal atAssert atRead "the assert-built snapshot is byte-for-byte the read-built one"

            // Revisions over a slice of the heads, folded into the snapshot at
            // assert: the maintained rows carry the revisions' labels and values.
            let! second =
                writer.AssertBatch(
                    TestScope.resolved scope,
                    [ for i in 0..23 -> mixedDraft (i * 10) (sprintf "rev%d" i) ]
                )

            match second with
            | Ok receipt -> Expect.equal receipt.SupersedingCount 24 "each revision superseded its lineage's head"
            | Error e -> failtestf "the revision batch failed: %s" (FactStoreError.describe e)

            let! rowsAtAssert = decodedRows storage scope

            let! heads =
                reader.Query(
                    TestScope.resolved scope,
                    {
                        FactQuery.all with
                            Metric = Some(MetricRef "revenue")
                    }
                )
                |> TestScope.ok

            let fromFacts =
                heads
                |> List.map (fun f -> f.FactId, (f.Period.Label, f.Value, Disclosure.toString f.Disclosure))
                |> Map.ofList

            let fromRows =
                rowsAtAssert
                |> List.map (fun r -> r.Member.FactId, (r.Label, r.Value, r.Disclosure))
                |> Map.ofList

            Expect.equal fromRows fromFacts "each row carries its head's label, value and classification"

            let shapes =
                rowsAtAssert
                |> List.map (fun r ->
                    match r.Value with
                    | Scalar _ -> "scalar"
                    | Absent _ -> "absent"
                    | Interval _ -> "interval"
                    | Categorical _ -> "categorical"
                    | _ -> "other")
                |> Set.ofList

            Expect.equal
                shapes
                (Set.ofList [ "scalar"; "absent"; "interval"; "categorical" ])
                "the corpus holds every shape"

            Expect.equal
                (rowsAtAssert
                 |> List.map _.Label
                 |> List.filter (fun l -> l.IsNone || l = Some "")
                 |> List.distinct
                 |> List.sort)
                [ None ]
                "an absent label is carried as absent, never as an empty one"

            Expect.isTrue (rowsAtAssert |> List.exists (fun r -> r.Label.IsSome)) "and a present label as itself"
        }

        testCaseAsync "a version-2 snapshot is rebuilt in the current shape, never read without labels"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let scope = newScope ()

            let store =
                storeWithPolicies storage (steppingClock baseAsOf) FactSurfaceOptions.always FactIndexOptions.defaults

            let! written =
                store.AssertBatch(TestScope.resolved scope, [ for i in 0..59 -> mixedDraft i (sprintf "v%d" i) ])

            Expect.isOk written "the upload is stored"
            let! current = snapshotBytes storage scope "revenue"

            // The same snapshot as a version-2 writer left it: the header's
            // version, and nine fields per row — no label, no value.
            let legacy =
                match current with
                | None -> failtest "no snapshot to downgrade"
                | Some bytes ->
                    let lines = Encoding.UTF8.GetString(bytes).Split('\n')
                    let header = lines[0].Split('\t')
                    header[1] <- "2"

                    let rows =
                        lines[1 .. lines.Length - 3]
                        |> Array.map (fun line -> line.Split('\t') |> Array.truncate 9 |> String.concat "\t")

                    Array.concat [ [| String.concat "\t" header |]; rows; lines[lines.Length - 2 ..] ]
                    |> String.concat "\n"
                    |> Encoding.UTF8.GetBytes

            Expect.isNone (FactSurfaceCodec.decode legacy) "this build does not read a version-2 snapshot"
            let! _ = storage.Upload(scope, FactSurface.blobName "revenue", legacy)

            let reader =
                storeWithPolicies storage fixedClock FactSurfaceOptions.always FactIndexOptions.defaults

            let! _ = reader.QueryPopulation(TestScope.resolved scope, populationOf "revenue")
            let! rebuilt = snapshotBytes storage scope "revenue"

            Expect.equal rebuilt current "the read rebuilt it, through the census path, into the current shape"
        }
    ]

let pointReadIndexTests =
    testList "Phase 890 point-read index" [

        testCaseAsync "a point read reads the facts it concerns, whatever the scope's size"
        <| async {
            let! small = measurePointReads 1_000
            let! large = measurePointReads PointScaleSize

            printfn
                "Phase 890 point reads: before (enumeration) %d downloads at 1,000 facts, %d at 10,000 | after, warm: point read %d / %d downloads (%d lists), chain %d / %d, superseding assert %d / %d, new-lineage assert %d / %d | cold first read %d / %d (enumerates once, writes the index)"
                small.Enumerated
                large.Enumerated
                small.Warm
                large.Warm
                large.WarmLists
                small.Chain
                large.Chain
                small.Superseding
                large.Superseding
                small.NewLineage
                large.NewLineage
                small.Cold
                large.Cold

            Expect.equal large.Enumerated PointScaleSize "the enumeration reads every one of the 10,000 facts"
            Expect.equal large.Cold PointScaleSize "the cold read enumerates exactly once"
            Expect.equal large.Warm 1 "the warm point read reads the one fact it returns"
            Expect.equal large.WarmLists 2 "and lists the census and the leaves"
            Expect.equal large.Chain 2 "the chain reads the target and its one-fact lineage"

            // The surface's own snapshot probe is one of these reads on the
            // assert path; the head lookup's confirmation is the other.
            Expect.isLessThanOrEqual large.Superseding 2 "a superseding assert reads its head, not the scope"
            Expect.isLessThanOrEqual large.NewLineage 1 "a new lineage reads no fact at all"

            Expect.equal
                (large.Warm, large.Chain, large.Superseding, large.NewLineage)
                (small.Warm, small.Chain, small.Superseding, small.NewLineage)
                "no indexed count depends on the scope's size"
        }

        testCaseAsync "the indexed and enumerating paths agree on every query, competition and chain"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let scope = newScope ()
            let clock = steppingClock baseAsOf
            let writer = storeWithIndex storage clock FactIndexOptions.always
            let! facts = seed890 storage clock true writer scope
            let enumerating = storeWithIndex storage fixedClock FactIndexOptions.disabled
            let indexed = storeWithIndex storage fixedClock FactIndexOptions.always

            let! leaves = leavesIn storage scope
            Expect.equal leaves.Length facts.Length "one leaf per fact, written with the fact"

            do! expectSameReads enumerating indexed scope facts
        }

        testCaseAsync "deleting the index and re-querying rebuilds it and answers the same"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let scope = newScope ()
            let clock = steppingClock baseAsOf
            let writer = storeWithIndex storage clock FactIndexOptions.always
            let! facts = seed890 storage clock true writer scope
            let enumerating = storeWithIndex storage fixedClock FactIndexOptions.disabled
            let indexed = storeWithIndex storage fixedClock FactIndexOptions.always

            let! before = leavesIn storage scope

            for leaf in before do
                let! _ = storage.Delete(scope, leaf)
                ()

            let! emptied = leavesIn storage scope
            Expect.isEmpty emptied "the index is gone"

            let query =
                FactQuery.forSubjectMetric
                    {
                        Hierarchy = "geography"
                        Path = [ "uk" ]
                    }
                    (MetricRef "revenue")

            let! viaLog = enumerating.Query(TestScope.resolved scope, query) |> TestScope.ok
            let! viaIndex = indexed.Query(TestScope.resolved scope, query) |> TestScope.ok
            Expect.equal viaIndex viaLog "the re-query answers what the log does"

            let! rebuilt = leavesIn storage scope
            Expect.equal (List.sort rebuilt) (List.sort before) "and wrote the index back, leaf for leaf"

            do! expectSameReads enumerating indexed scope facts
        }

        testCaseAsync "a failed index write degrades to the enumeration and is repaired, never a different answer"
        <| async {
            let probe = ProbeBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())
            let storage = probe :> IBlobStorage
            let scope = newScope ()
            let clock = steppingClock baseAsOf
            let writer = storeWithIndex storage clock FactIndexOptions.always

            probe.RefuseIndexWrites <- true
            let! facts = seed890 storage clock true writer scope
            let! refused = leavesIn storage scope
            Expect.isEmpty refused "every leaf write failed, and no assert did"

            let enumerating = storeWithIndex storage fixedClock FactIndexOptions.disabled
            let maintained = blobStoreWithIndex storage fixedClock FactIndexOptions.always
            let indexed = maintained :> IFactStore
            do! expectSameReads enumerating indexed scope facts

            let! consistency = maintained.IndexConsistencyCheck(scope, 100)

            Expect.equal
                (consistency |> List.map (fun e -> e.UnindexedCanonicals))
                [ facts.Length ]
                "the consistency check names the drift"

            probe.RefuseIndexWrites <- false

            let! _ =
                indexed.Query(
                    TestScope.resolved scope,
                    FactQuery.forSubjectMetric
                        {
                            Hierarchy = "geography"
                            Path = [ "fr" ]
                        }
                        (MetricRef "revenue")
                )
                |> TestScope.ok

            let! repaired = leavesIn storage scope
            Expect.equal repaired.Length facts.Length "one read repaired every missing leaf"

            let! after = maintained.IndexConsistencyCheck(scope, 100)

            Expect.equal
                (after
                 |> List.map (fun e -> e.SampleSize, e.ConsistentEntries, e.OrphanedIndexEntries, e.UnindexedCanonicals))
                [ facts.Length, facts.Length, 0, 0 ]
                "and the check reports no drift"

            do! expectSameReads enumerating indexed scope facts
        }

        testCaseAsync "a fact written behind the store's back is still read, and indexed by that read"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let scope = newScope ()
            let clock = steppingClock baseAsOf
            let writer = storeWithIndex storage clock FactIndexOptions.always
            let! facts = seed890 storage clock true writer scope

            let outOfBand =
                identified {
                    pointFact 1 with
                        Subject = {
                            Hierarchy = "geography"
                            Path = [ "uk" ]
                        }
                        Period = q2
                        Method = Computed("manual", "1", "p0")
                }

            let payload = factBytes outOfBand

            let! _ = storage.Upload(scope, sprintf "_facts/%s.json" outOfBand.FactId, payload)

            let indexed = storeWithIndex storage fixedClock FactIndexOptions.always
            let enumerating = storeWithIndex storage fixedClock FactIndexOptions.disabled

            let query = {
                FactQuery.forSubjectMetric outOfBand.Subject outOfBand.Metric with
                    PeriodOverlaps = Some q2
            }

            let! viaIndex = indexed.Query(TestScope.resolved scope, query) |> TestScope.ok
            Expect.contains viaIndex outOfBand "the unindexed fact is in the answer"

            let! leaves = leavesIn storage scope
            Expect.equal leaves.Length (facts.Length + 1) "and now has its leaf"

            do! expectSameReads enumerating indexed scope (outOfBand :: facts)
        }

        testCaseAsync "RebuildIndex writes every leaf and the consistency check finds orphans"
        <| async {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let scope = newScope ()
            let clock = steppingClock baseAsOf

            let writer = storeWithIndex storage clock FactIndexOptions.disabled

            let! facts = seed890 storage clock false writer scope
            let! none = leavesIn storage scope
            Expect.isEmpty none "a disabled store writes no index"

            let maintained = blobStoreWithIndex storage fixedClock FactIndexOptions.always
            let indexed = maintained :> IFactStore
            let! rebuilt = maintained.RebuildIndex scope
            Expect.equal rebuilt facts.Length "every fact indexed"

            let! clean = maintained.IndexConsistencyCheck(scope, 100)

            Expect.equal
                (clean
                 |> List.map (fun e -> e.StoreName, e.IndexName, e.UnindexedCanonicals, e.OrphanedIndexEntries))
                [ "facts", "_factindex", 0, 0 ]
                "a rebuilt index has no drift"

            // An erasure: the fact goes, its leaf stays. Reads ignore the
            // orphan (only census members are read); the check names it.
            let erased = facts |> List.find (fun f -> f.Subject.Path = [ "fr" ])
            let! _ = storage.Delete(scope, sprintf "_facts/%s.json" erased.FactId)
            let! orphaned = maintained.IndexConsistencyCheck(scope, 100)

            Expect.equal (orphaned |> List.map (fun e -> e.OrphanedIndexEntries)) [ 1 ] "the orphaned leaf is reported"

            let! fr =
                indexed.Query(TestScope.resolved scope, FactQuery.forSubjectMetric erased.Subject erased.Metric)
                |> TestScope.ok

            Expect.isEmpty fr "and never read"
        }

        testCaseAsync "below the threshold no index is written and the blob layout is unchanged"
        <| async {
            let plain = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let defaulted = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
            let scope = newScope ()
            let clockA = steppingClock baseAsOf
            let clockB = steppingClock baseAsOf

            let enumerating = storeWithIndex plain clockA FactIndexOptions.disabled

            let belowThreshold = storeWithIndex defaulted clockB FactIndexOptions.defaults

            let! factsA = seed890 plain clockA false enumerating scope
            let! factsB = seed890 defaulted clockB false belowThreshold scope
            Expect.equal factsB factsA "the same facts, the same transaction times"

            let query =
                FactQuery.forSubjectMetric
                    {
                        Hierarchy = "geography"
                        Path = [ "uk" ]
                    }
                    (MetricRef "revenue")

            let! a = enumerating.Query(TestScope.resolved scope, query) |> TestScope.ok
            let! b = belowThreshold.Query(TestScope.resolved scope, query) |> TestScope.ok
            Expect.equal b a "the same answer"

            let! namesA = plain.List(scope, "")
            let! namesB = defaulted.List(scope, "")
            Expect.equal (List.sort namesB) (List.sort namesA) "the same blobs"
            Expect.isFalse (namesB |> List.exists (fun n -> n.StartsWith(FactIndex.Prefix))) "and no index blob"

            for name in namesA do
                let! bytesA = plain.Download(scope, name)
                let! bytesB = defaulted.Download(scope, name)
                Expect.equal bytesB bytesA (sprintf "%s is byte-identical" name)
        }

        testCaseAsync "every blob fan-out runs under the stated bound"
        <| async {
            let probe = ProbeBlobStorage(InMemoryBlobStorage.InMemoryBlobStorage())
            let storage = probe :> IBlobStorage
            let scope = newScope ()
            do! seedPoints storage scope 2_000
            probe.DelayDownloads <- true

            let store = storeWithIndex storage fixedClock FactIndexOptions.disabled
            let! everything = store.Query(TestScope.resolved scope, FactQuery.all) |> TestScope.ok
            Expect.equal everything.Length 2_000 "the whole-store walk read every fact"

            // The probe first: a delay that produced no concurrency would
            // make any bound hold vacuously.
            Expect.isGreaterThan probe.MaxInFlight 1 "the reads did overlap"
            Expect.isLessThanOrEqual probe.MaxInFlight 16 "and never more than BlobFanOut.Bound at once"
        }

        readFaultTests
        seriesReadTests
        firstUploadSurfaceTests
        seriesRowTests
    ]

// ─── Phase 1089 — fact ids on the canonical frame ────────────────────
//
// The golden ids below were computed OUTSIDE this code base — Python's
// `hashlib` over the hand-written frame text — so a recipe change, or a
// drift in a field's rendering, goes red here rather than re-pinning
// itself. The legacy pin is the id a pre-1089 store holds for the same
// fact: it proves the test pack's `legacyFactId` reproduces what an
// upgrading deployment actually has at rest, which is what the migration
// law seeds.

let private goldenDraft (inputs: string list) : FactDraft = {
    scalarDraft "unused" 100m with
        Evidence = {
            ResultRef = None
            InputHashes = inputs
            TriggerRef = None
        }
}

let private inputA = "sha256:" + String.replicate 32 "ab"
let private inputB = "sha256:" + String.replicate 32 "0c"

let private computeOf (d: FactDraft) =
    Fact.compute d.Subject d.Metric d.Period d.Method (Fact.effectiveInputHashes d.Method d.Evidence d.Value)

/// The fact a pre-1089 store would hold for `d`.
let private storedFor (d: FactDraft) : Fact = {
    FactId = ""
    Subject = d.Subject
    Metric = d.Metric
    Value = d.Value
    Period = d.Period
    AsOf = KernelFixtures.instant (DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc))
    Method = d.Method
    Evidence = d.Evidence
    Confidence = d.Confidence
    Supersedes = None
    Disclosure = d.Disclosure
}

let private migrationHarnessOver
    (storage: IBlobStorage)
    (surfaces: FactSurfaceOptions)
    : IFactStoreContract.FactIdMigrationHarness =
    let store =
        BlobFactStore(
            storage,
            InMemoryEventStore.InMemoryEventStore(),
            None,
            (fun () -> DateTime.UtcNow),
            surfaces,
            FactIndexOptions.always
        )

    let scope = newScope ()

    {
        IFactStoreContract.Store = store
        Scope = scope
        // The saved shape a migration starts from, keyed by the old ids, with
        // the index leaves the store that saved them wrote.
        SeedRaw = IFactStoreContract.AtRest.toBlob storage scope true
        SeedSaved =
            fun held -> async {
                for f, text in held do
                    let! written = storage.Upload(scope, sprintf "_facts/%s.json" f.FactId, Encoding.UTF8.GetBytes text)

                    match written with
                    | Ok _ -> ()
                    | Error e -> failtestf "could not put %s at rest: %s" f.FactId e

                    let! _ = storage.Upload(scope, FactIndexLayout.leafName f, Array.empty)
                    ()
            }
        Stored =
            fun () -> async {
                let! export = store.ExportScope scope
                Expect.isEmpty export.Unreadable "every blob reads as its own fact"
                return export.Facts
            }
        Migrate = fun dryRun -> store.MigrateIds(scope, dryRun)
    }

let private migrationHarness (surfaces: FactSurfaceOptions) () : IFactStoreContract.FactIdMigrationHarness =
    migrationHarnessOver (InMemoryBlobStorage.InMemoryBlobStorage()) surfaces

/// A fact's value member, damaged as a saved fact can hold it: in the
/// legacy saved shape (`Value`) or the specification's encoding (`value`).
let private valueDamages: (string * (string -> Nodes.JsonObject -> unit)) list = [
    "its value missing", (fun name node -> Expect.isTrue (node.Remove name) $"the saved fact holds {name}")
    "a null value",
    (fun name node ->
        Expect.isTrue (node.ContainsKey name) $"the saved fact holds {name}"
        node[name] <- null)
]

/// `text` with its value member damaged by `edit`.
let private withValueDamaged (edit: string -> Nodes.JsonObject -> unit) (name: string) (text: string) =
    let node = Nodes.JsonNode.Parse(text).AsObject()
    edit name node
    node.ToJsonString()

/// The id migration's refusal of a scope, naming each offending blob.
let private refusedScope (scope: string) (offenders: (string * string) list) =
    sprintf
        "scope %s holds %d blob(s) that do not read as their own fact; nothing was migrated: %s"
        scope
        offenders.Length
        (offenders
         |> List.map (fun (factId, why) -> sprintf "_facts/%s.json (%s)" factId why)
         |> String.concat "; ")

/// What the store does with either damage, step by step. The fact awaits
/// migration (a storage fault, and the export reads it with its value
/// null); the migration refuses the scope naming the fact, planned or run,
/// first or again, and the fact stays as saved under its legacy id.
let private legacyValueOutcome (scope: string) (factId: string) : string list =
    let refused =
        "Error: " + refusedScope scope [ factId, "the fact's value is missing or null" ]

    [
        "read under the legacy id: StorageFault"
        "export: 1 fact(s) [(true, true)], 0 unreadable"
        "dry run: " + refused
        "migrate: " + refused
        "migrate again: " + refused
        "export after: 1 fact(s) [(true, true)], 0 unreadable"
        "read under the legacy id after: StorageFault"
    ]

let factIdTests =
    testList "Phase 1089 — fact ids on the canonical frame" [

        testCase "Fact.compute is pinned against an independently computed id"
        <| fun () ->
            Expect.equal
                (computeOf (goldenDraft [ inputA ]))
                "40727a358c081002f3a3bfd84dc402727bdd7fe423445939e3ddde4fe3b78417"
                "frame of fact | subject | metric | period | method | input"

            Expect.equal
                (computeOf (goldenDraft [ inputA; inputB ]))
                "18428aedfa0d799356786c65ee4271ca25ce6d66e3be5a2845f7d1341b55441a"
                "two inputs, ordinal-sorted, each its own field"

            Expect.equal
                (computeOf (goldenDraft [ inputB; inputA ]))
                (computeOf (goldenDraft [ inputA; inputB ]))
                "input order does not change identity"

        testCase "the legacy recipe the migration reads is pinned against the ids at rest"
        <| fun () ->
            Expect.equal
                (IFactStoreContract.legacyFactId (storedFor (goldenDraft [ inputA ])))
                "c05cdc0b8ca539eb87004c0f3f46ab98f07a386e6bbf07d768694fc5b11852c4"
                "the pre-1089 id of the golden fact"

            Expect.equal
                (IFactStoreContract.legacyFactId (storedFor (goldenDraft [ inputA; inputB ])))
                "8218b9611e19e7d139b09784618855e8173b8c7f740cf8cfc5b8b0161a86c4d3"
                "and with two inputs"

        testCase "the migration plan moves a legacy id to Fact.computeFor and maps the link"
        <| fun () ->
            let v1 = storedFor (goldenDraft [ inputA ])

            let v1 = {
                v1 with
                    FactId = IFactStoreContract.legacyFactId v1
            }

            let v2 = {
                storedFor (goldenDraft [ inputB ]) with
                    AsOf = KernelFixtures.instant (DateTime(2026, 8, 2, 0, 0, 0, DateTimeKind.Utc))
                    Supersedes = Some v1.FactId
            }

            let v2 = {
                v2 with
                    FactId = IFactStoreContract.legacyFactId v2
            }

            let plan = FactIdMigration.plan [ v1; v2 ]

            Expect.equal
                (plan |> List.map (fun (b, a) -> b.FactId, a.FactId))
                [ v1.FactId, Fact.computeFor v1; v2.FactId, Fact.computeFor v2 ]
                "each id recomputed"

            Expect.equal (plan |> List.last |> snd |> _.Supersedes) (Some(Fact.computeFor v1)) "the link mapped"
            Expect.isEmpty (FactIdMigration.plan (plan |> List.map snd)) "a migrated scope plans nothing"

        IFactStoreContract.idMigrationTests "BlobFactStore" (migrationHarness FactSurfaceOptions.disabled)
        IFactStoreContract.idMigrationTests "BlobFactStore (surfaces on)" (migrationHarness FactSurfaceOptions.always)

        testCaseAsync "after a migration the point-read index and the census agree"
        <| async {
            let h = migrationHarness FactSurfaceOptions.always ()
            let store = h.Store :?> BlobFactStore
            let v1 = storedFor (goldenDraft [ inputA ])

            let v1 = {
                v1 with
                    FactId = IFactStoreContract.legacyFactId v1
            }

            do! h.SeedRaw [ v1 ]
            let! _ = h.Migrate false
            let! check = store.IndexConsistencyCheck(h.Scope, 10)

            match check with
            | [ entry ] ->
                Expect.equal entry.SampleSize 1 "the one fact sampled"
                Expect.equal entry.ConsistentEntries 1 "its leaf describes it"
                Expect.equal entry.OrphanedIndexEntries 0 "the legacy leaf was removed"
            | other -> failtestf "expected one consistency entry, got %A" other

            let! export = store.ExportScope h.Scope
            Expect.isEmpty export.Unreadable "every blob reads as its own fact"
            Expect.equal (export.Facts |> List.map _.FactId) [ Fact.computeFor v1 ] "one blob, under the new id"
        }

        testList "a legacy fact whose value is missing or null, through the id migration" [
            for damage, edit in valueDamages do
                testCaseAsync $"a legacy fact with {damage}: read, migrated, read again"
                <| async {
                    let h = migrationHarness FactSurfaceOptions.disabled ()
                    let store = h.Store :?> BlobFactStore
                    let v1 = storedFor (goldenDraft [ inputA ])

                    let v1 = {
                        v1 with
                            FactId = IFactStoreContract.legacyFactId v1
                    }

                    do!
                        h.SeedSaved [
                            v1, withValueDamaged edit "Value" (JsonSerializer.Serialize(v1, FactStorageJson.options))
                        ]

                    let trace = ResizeArray<string>()
                    let note step (text: string) = trace.Add(step + ": " + text)

                    let attempt step (work: Async<string>) = async {
                        try
                            let! text = work
                            note step text
                        with ex ->
                            note step ("raises " + ex.GetType().Name)
                    }

                    let exported () = async {
                        let! export = store.ExportScope h.Scope

                        return
                            sprintf
                                "%d fact(s) %A, %d unreadable"
                                export.Facts.Length
                                (export.Facts |> List.map (fun f -> f.FactId = v1.FactId, isNull (box f.Value)))
                                export.Unreadable.Length
                    }

                    let got (factId: string) = async {
                        match! h.Store.Get(TestScope.resolved h.Scope, factId) with
                        | Ok(Some f) -> return sprintf "a fact, value null %b" (isNull (box f.Value))
                        | Ok None -> return "none"
                        | Error e ->
                            let case, _ =
                                Microsoft.FSharp.Reflection.FSharpValue.GetUnionFields(e, typeof<FactStoreError>)

                            return case.Name
                    }

                    do! attempt "read under the legacy id" (got v1.FactId)
                    do! attempt "export" (exported ())

                    for step, dryRun in [ "dry run", true; "migrate", false; "migrate again", false ] do
                        do!
                            attempt
                                step
                                (async {
                                    match! h.Migrate dryRun with
                                    | Ok r -> return sprintf "Ok, read %d, rekeyed %d" r.FactsRead r.Rekeyed
                                    | Error e -> return "Error: " + e
                                })

                    do! attempt "export after" (exported ())
                    do! attempt "read under the legacy id after" (got v1.FactId)

                    Expect.sequenceEqual trace (legacyValueOutcome h.Scope v1.FactId) "each step's answer"
                }

                // The scope around the damaged fact: two legacy facts that
                // would move, the second superseding the first. They stay
                // where they are until the damaged fact is gone.
                for shape, factId, member', text in
                    [
                        "under a legacy id",
                        IFactStoreContract.legacyFactId,
                        "Value",
                        (fun f -> JsonSerializer.Serialize(f, FactStorageJson.options))
                        "in the legacy shape under its current id",
                        Fact.computeFor,
                        "Value",
                        (fun f -> JsonSerializer.Serialize(f, FactStorageJson.options))
                        "in the specification's encoding",
                        Fact.computeFor,
                        "value",
                        (fun f -> FactWire.writeFact f |> Result.defaultWith (Refusal.describe >> failtest))
                    ] do
                    testCaseAsync $"a fact with {damage}, {shape}, stops its scope, and nothing stored changes"
                    <| async {
                        let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
                        let h = migrationHarnessOver storage FactSurfaceOptions.always
                        let addressed recipe (f: Fact) = { f with FactId = recipe f }

                        let v1 =
                            addressed IFactStoreContract.legacyFactId (storedFor (goldenDraft [ inputA ]))

                        let v2 =
                            addressed IFactStoreContract.legacyFactId {
                                storedFor (goldenDraft [ inputB ]) with
                                    Supersedes = Some v1.FactId
                            }

                        let damaged = addressed factId (storedFor (goldenDraft [ inputA; inputB ]))
                        do! h.SeedRaw [ v1; v2 ]
                        do! h.SeedSaved [ damaged, withValueDamaged edit member' (text damaged) ]

                        let stored () = async {
                            let! names = storage.List(h.Scope, "")
                            let blobs = ResizeArray()

                            for name in List.sort names do
                                match! storage.Download(h.Scope, name) with
                                | Ok bytes -> blobs.Add(name, Convert.ToHexString bytes)
                                | Error e -> failtestf "could not read %s: %s" name e

                            return List.ofSeq blobs
                        }

                        let! before = stored ()
                        Expect.hasLength before 6 "three facts and their leaves at rest"
                        let refusals = ResizeArray()

                        for dryRun in [ true; false; false ] do
                            match! h.Migrate dryRun with
                            | Ok r -> failtestf "expected the scope refused, got %s" (FactIdMigration.render r)
                            | Error e -> refusals.Add e

                        let refusal = refusals[0]
                        Expect.allEqual refusals refusal "a dry run, a run and a second run answer alike"
                        Expect.stringContains refusal damaged.FactId "the refusal names the fact"
                        Expect.stringContains refusal "holds 1 blob(s)" "and only that one"
                        Expect.stringContains refusal "value" "and the cause"
                        Expect.isFalse (refusal.Contains v1.FactId) "the sound facts are not named"

                        let! after = stored ()
                        Expect.equal after before "every stored byte is as it was"

                        // The damaged fact was the only thing in the way.
                        let! _ = storage.Delete(h.Scope, sprintf "_facts/%s.json" damaged.FactId)

                        match! h.Migrate false with
                        | Ok r -> Expect.equal r.Rekeyed 2 "without it the rest of the scope moves"
                        | Error e -> failtestf "expected the scope migrated, got %s" e
                    }

            testCaseAsync "one refusal names every fact that stops the scope, each with its own cause"
            <| async {
                let h = migrationHarness FactSurfaceOptions.disabled ()

                let legacy inputs =
                    let f = storedFor (goldenDraft inputs)

                    {
                        f with
                            FactId = IFactStoreContract.legacyFactId f
                    }

                let valueless, metricless = legacy [ inputA ], legacy [ inputB ]

                let saved (f: Fact) =
                    JsonSerializer.Serialize(f, FactStorageJson.options)

                let remove name (node: Nodes.JsonObject) = node.Remove name |> ignore

                do!
                    h.SeedSaved [
                        valueless, withValueDamaged remove "Value" (saved valueless)
                        metricless, withValueDamaged remove "Metric" (saved metricless)
                    ]

                match! h.Migrate false with
                | Ok r -> failtestf "expected the scope refused, got %s" (FactIdMigration.render r)
                | Error refusal ->
                    Expect.stringContains refusal "holds 2 blob(s)" "both counted"

                    Expect.stringContains
                        refusal
                        (sprintf "_facts/%s.json (the fact's value is missing or null)" valueless.FactId)
                        "the fact with no value"

                    Expect.stringContains
                        refusal
                        (sprintf "_facts/%s.json (does not parse as a fact" metricless.FactId)
                        "and the one with no metric"
            }
        ]
    ]

// ─── Facts at rest that the kernel now refuses on write ──────────────

let private atRestHarness
    (surfaces: FactSurfaceOptions)
    (index: FactIndexOptions)
    ()
    : IFactStoreContract.FactStoreAtRest =
    let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
    let scope = newScope ()

    {
        Target =
            BlobFactStore(
                storage,
                InMemoryEventStore.InMemoryEventStore(),
                None,
                (fun () -> DateTime.UtcNow),
                surfaces,
                index
            )
        TargetScope = scope
        SeedAtRest = IFactStoreContract.AtRest.toBlob storage scope (index.Enabled && index.MinimumFacts = 0)
    }

/// The collision law bound to both blob read paths.
let atRestTests =
    testList "Facts at rest — BlobFactStore" [
        IFactStoreContract.atRestTests
            "BlobFactStore"
            (atRestHarness FactSurfaceOptions.disabled FactIndexOptions.disabled)
        IFactStoreContract.atRestTests
            "BlobFactStore (index + surface)"
            (atRestHarness FactSurfaceOptions.always FactIndexOptions.always)
    ]