// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.DelegateFactTests

// ─── Phase 889 — the delegate fact ───────────────────────────────────
//
// What this pack pins, one list each:
//
//   1. **Equivalence.** Over one seeded population, a delegated store and a
//      plain one (the default writer's facts) return the same ranking —
//      subjects, values AND fact ids — the same statistics and the same
//      point reads.
//   2. **Only what is quoted becomes a fact.** Over a 100,000-subject table
//      a top-ten question mints at most ten facts, no subject that was never
//      quoted has one, and a row minted twice is one fact.
//   3. **Quoting.** A delegated value passes the numeric-fidelity gate, and
//      the quoted fact's provenance names the run that produced it; the
//      minted fact carries its column's disclosure from birth.
//   4. **History.** An append-by-run table answers `AsOf` from the run that
//      was current then, without moving the current head; a replace table
//      refuses `AsOf` on both doors, with a reason, and never approximates.
//   5. **Refresh.** A commit advances the delegate record and supersedes
//      every fact quoted from the previous run — a changed row to its new
//      value, a removed row to `Absent` — and the next question quotes the
//      new values. The read path alone also never serves a stale head.
//   6. **Whole-store walks.** Coherence checking asks the table for
//      per-parent totals (and a quoted sample raises no false partial load);
//      the coverage narrative reads the last run's reach and mints nothing.
//   7. **Composition.** No delegate is the same app; `DelegateFacts`
//      decorates the store and the writer in DI, end to end.
//  10. **The orphan sweep (Phase 977).** Over a store refusing the
//      post-terminal deletes, an ended run's staged rows and provenance
//      survive; the sweep reclaims them, reports the counts, is idempotent,
//      never touches a live run, and runs at the end of every run - for
//      both the default writer and the delegate one.
//  11. **Rows kept by period.** A table stored in the earlier layout is
//      read as it is and carried over by its next commit; an append-by-run
//      table answers `AsOf` through restatements; a point read of one
//      period retires only that period's stale quotes.

open System
open Expecto
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.Scope.StorageScopeResolver
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.AI.AnswerVerifier
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.KernelFixtures

// ─── Fixtures ────────────────────────────────────────────────────────

let private t0 = DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)

let private newScope () = "team-" + Guid.NewGuid().ToString("N")

let private metric (id: string) (rollUp: RollUp option) : MetricDefinition = {
    ToolUp.Platform.Tests.KernelFixtures.metric id id "count" "count" "" with
        Direction = HigherIsBetter
        RollUp = rollUp
}

let private products: SubjectDefinition = {
    Id = "products"
    Name = "Products"
    Levels = [ "brand"; "sku" ]
    Calendar = None
}

let private registry: IMetricRegistry =
    MetricRegistry.build [
        {
            MetricRegistration.Module = "sales"
            Definition = metric "revenue" (Some(Additive(DecimalText.ofDecimal 0.01m)))
        }
        {
            MetricRegistration.Module = "sales"
            Definition = metric "segment" None
        }
    ] [
        {
            SubjectRegistration.Module = "sales"
            Definition = products
        }
    ]

let private skuTable (history: FactTableHistoryMode) : FactTableDefinition = {
    Id = "sku-sales"
    SchemaVersion = 1
    Hierarchy = "products"
    Level = "sku"
    Columns = [
        FactTableDefinition.column "revenue" FactTableValueShape.Scalar
        {
            (FactTableDefinition.column "segment" FactTableValueShape.Categorical) with
                Disclosure = Some FactTableDisclosure.Internal
        }
    ]
    PeriodGrain = FactTablePeriodGrain.Month
    ProducingOperation = "sales-rollup"
    RefreshCadence = TimeSpan.FromDays 1.0
    HistoryMode = history
    Disclosure = FactTableDisclosure.Surfaceable
    Requirement = FactTableRequirement.Optional
}

let private tablesFor (history: FactTableHistoryMode) (destination: string) : IFactTableRegistry =
    FactTableRegistry.build [
        {
            FactTableRegistration.Module = "sales"
            Definition = skuTable history
        }
    ] [ BindFactTable("sku-sales", destination) ]

let private september: TemporalExtent =
    period
        (DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "2026-09")

let private row (brand: string) (sku: string) (revenue: decimal) : FactTableRow = {
    Subject = [ brand; sku ]
    Period = september
    Values = Map.ofList [ "revenue", scalar revenue; "segment", Categorical "core" ]
}

/// A population with ties (the ranking's tiebreak is load-bearing) across
/// ten brands.
let private population (n: int) : FactTableRow list = [
    for i in 1..n -> row (sprintf "brand-%02d" (i % 10)) (sprintf "sku-%06d" i) (decimal ((i * 37) % 97))
]

/// A clock that moves one second per reading.
let private tickingClock () : unit -> DateTime =
    let ticks = ref 0

    fun () ->
        ticks.Value <- ticks.Value + 1
        t0.AddSeconds(float ticks.Value)

type private World = {
    Writer: IFactTableWriter
    /// The composed store — the delegated decorator, or the plain store.
    Store: IFactStore
    /// The store under the decorator — what the fact tier actually holds.
    Inner: IFactStore
    Delegated: DelegatedFactStore option
    Events: IEventStore
    Storage: IBlobStorage
    Scope: ResolvedScope
}

let private plainWorldOver (storage: IBlobStorage) (history: FactTableHistoryMode) : World =
    let clock = tickingClock ()
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let store =
        BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock

    {
        Writer =
            DefaultFactTableWriter.createWithClock
                store
                storage
                events
                (tablesFor history DefaultFactTableWriter.Destination)
                (Some registry)
                clock
        Store = store
        Inner = store
        Delegated = None
        Events = events
        Storage = storage
        Scope = TestScope.resolved (newScope ())
    }

let private plainWorld (history: FactTableHistoryMode) : World =
    plainWorldOver (InMemoryBlobStorage() :> IBlobStorage) history

let private delegatedWorldOver (storage: IBlobStorage) (history: FactTableHistoryMode) (refresh: bool) : World =
    let clock = tickingClock ()
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let inner =
        BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock

    let tables = tablesFor history DelegateFact.Destination

    let delegates =
        match DelegateFacts.resolve tables (Some registry) [ "sku-sales" ] with
        | Ok ds -> ds
        | Error e -> failtestf "resolve: %s" e

    let delegated =
        DelegatedFactStore.create inner storage delegates (Some registry) clock

    let composed = delegated :> IFactStore

    {
        Writer =
            DelegatedFactStore.writer
                None
                storage
                events
                tables
                (Some registry)
                delegates
                (fun () -> if refresh then Some composed else None)
                clock
        Store = composed
        Inner = inner
        Delegated = Some delegated
        Events = events
        Storage = storage
        Scope = TestScope.resolved (newScope ())
    }

let private delegatedWorldWith (history: FactTableHistoryMode) (refresh: bool) : World =
    delegatedWorldOver (InMemoryBlobStorage() :> IBlobStorage) history refresh

let private delegatedWorld (history: FactTableHistoryMode) = delegatedWorldWith history true

/// Open, stage (in batches) and commit.
let private commit (w: World) (rows: FactTableRow list) : string * FactTableCommit =
    let opened =
        match w.Writer.OpenRun(w.Scope, "sku-sales") |> Async.RunSynchronously with
        | Ok r -> r
        | Error e -> failtestf "open: %s" (FactTableWriteError.describe e)

    for batch in rows |> List.chunkBySize 10_000 do
        match w.Writer.WriteRows(w.Scope, opened.RunId, batch) |> Async.RunSynchronously with
        | Ok _ -> ()
        | Error e -> failtestf "write: %s" (FactTableWriteError.describe e)

    match w.Writer.Commit(w.Scope, opened.RunId) |> Async.RunSynchronously with
    | Ok c -> opened.RunId, c
    | Error e -> failtestf "commit: %s" (FactTableWriteError.describe e)

let private top (w: World) (k: int) (configure: PopulationQuery -> PopulationQuery) : PopulationResult =
    let q =
        {
            PopulationQuery.create (MetricRef "revenue") "products" with
                TopK = k
                Ordering = Descending
        }
        |> configure

    match w.Store.QueryPopulation(w.Scope, q) |> Async.RunSynchronously with
    | Ok r -> r
    | Error e -> failtestf "population: %s" (FactStoreError.describe e)

let private point (w: World) (metricId: string) (path: string list) : Fact list =
    w.Store.Query(w.Scope, FactQuery.forSubjectMetric { Hierarchy = "products"; Path = path } (MetricRef metricId))
    |> TestScope.ok
    |> Async.RunSynchronously

/// Every fact the fact tier holds for a metric at the sku level (history
/// included) — asked of the INNER store, so nothing is minted by asking.
let private held (w: World) (metricId: string) : Fact list =
    w.Inner.Query(
        w.Scope,
        {
            FactQuery.all with
                Metric = Some(MetricRef metricId)
                IncludeSuperseded = true
        }
    )
    |> TestScope.ok
    |> Async.RunSynchronously
    |> List.filter (fun f -> f.Subject.Path.Length = 2)

let private valueOf (f: Fact) =
    match f.Value with
    | Scalar d -> DecimalText.toDecimal d
    | other -> failtestf "expected a scalar, got %A" other

// ─── 1. Equivalence ──────────────────────────────────────────────────

let private equivalenceTests =
    testList "decorator versus plain store over one seeded population" [
        test "the ranking — subjects, values and fact ids — and the statistics are the plain store's" {
            let rows = population 500
            let plain = plainWorld FactTableHistoryMode.AppendByRun
            let delegated = delegatedWorld FactTableHistoryMode.AppendByRun
            commit plain rows |> ignore
            commit delegated rows |> ignore

            for configure in
                [
                    id
                    (fun (q: PopulationQuery) -> { q with Ordering = Ascending })
                    (fun q -> {
                        q with
                            PathPrefix = Some [ "brand-03" ]
                    })
                    (fun q -> { q with Threshold = Some(AtLeast 50m) })
                    (fun q -> { q with Level = Some 2 })
                ] do
                let p = top plain 10 configure
                let d = top delegated 10 configure

                let shape (r: PopulationResult) =
                    r.Ranked |> List.map (fun f -> f.FactId, f.Subject, f.Value)

                Expect.equal (shape d) (shape p) "same ranking, same ids"
                Expect.equal d.Truncated p.Truncated "same truncation"
                Expect.equal d.EffectiveTopK p.EffectiveTopK "same effective top-k"
                Expect.equal d.Direction p.Direction "same direction"
                Expect.equal d.Stats p.Stats "same statistics"
        }

        test
            "a path filter the table's query can state as one prefix is translated, and answers as the plain store does" {
            let rows = population 500
            let plain = plainWorld FactTableHistoryMode.AppendByRun
            let delegated = delegatedWorld FactTableHistoryMode.AppendByRun
            commit plain rows |> ignore
            commit delegated rows |> ignore

            for configure in
                [
                    (fun (q: PopulationQuery) -> {
                        q with
                            PathAnyOf = Some [ [ "brand-03" ] ]
                    })
                    (fun q -> {
                        q with
                            PathAnyOf = Some [ [ "brand-03" ]; [ "brand-03"; "sku-000013" ] ]
                    })
                    (fun q -> {
                        q with
                            PathPrefix = Some [ "brand-03" ]
                            PathAnyOf = Some [ [ "brand-03" ]; [ "brand-04" ] ]
                    })
                    (fun q -> {
                        q with
                            PathPrefix = Some [ "brand-03" ]
                            PathExclude = Some [ [ "brand-04" ] ]
                    })
                    (fun q -> {
                        q with
                            PathAnyOf = Some [ [ "brand-99" ] ]
                    })
                    (fun q -> { q with PathExclude = Some [ [] ] })
                    (fun q -> {
                        q with
                            PathAnyOf = Some [ [ "brand-03" ] ]
                            PathExclude = Some [ [ "brand-03" ] ]
                    })
                ] do
                let p = top plain 10 configure
                let d = top delegated 10 configure

                let shape (r: PopulationResult) =
                    r.Ranked |> List.map (fun f -> f.FactId, f.Subject, f.Value)

                Expect.equal (shape d) (shape p) "same ranking, same ids"
                Expect.equal d.Truncated p.Truncated "same truncation"
                Expect.equal d.Stats p.Stats "same statistics"
        }

        test "a path filter the table's query cannot state as one prefix is refused by name, never widened" {
            let delegated = delegatedWorld FactTableHistoryMode.AppendByRun
            commit delegated (population 100) |> ignore

            for filter, configure in
                [
                    "PathAnyOf",
                    (fun (q: PopulationQuery) -> {
                        q with
                            PathAnyOf = Some [ [ "brand-03" ]; [ "brand-04" ] ]
                    })
                    "PathExclude",
                    (fun q -> {
                        q with
                            PathExclude = Some [ [ "brand-03" ] ]
                    })
                    "PathExclude",
                    (fun q -> {
                        q with
                            PathPrefix = Some [ "brand-03" ]
                            PathExclude = Some [ [ "brand-03"; "sku-000013" ] ]
                    })
                ] do
                let q =
                    {
                        PopulationQuery.create (MetricRef "revenue") "products" with
                            TopK = 10
                            Ordering = Descending
                    }
                    |> configure

                match delegated.Store.QueryPopulation(delegated.Scope, q) |> Async.RunSynchronously with
                | Ok r -> failtestf "%s: expected a refusal, got %d ranked" filter (List.length r.Ranked)
                | Error refusal ->
                    Expect.stringContains (FactStoreError.describe refusal) filter "the refusal names the filter"
                    Expect.stringContains (FactStoreError.describe refusal) "sku-sales" "and the table"
        }

        test "a point read quotes the value the plain store holds, under the same id" {
            let rows = population 50
            let plain = plainWorld FactTableHistoryMode.AppendByRun
            let delegated = delegatedWorld FactTableHistoryMode.AppendByRun
            commit plain rows |> ignore
            commit delegated rows |> ignore

            for path in [ [ "brand-01"; "sku-000001" ]; [ "brand-07"; "sku-000017" ] ] do
                for metricId in [ "revenue"; "segment" ] do
                    let p =
                        point plain metricId path |> List.map (fun f -> f.FactId, f.Value, f.Disclosure)

                    let d =
                        point delegated metricId path
                        |> List.map (fun f -> f.FactId, f.Value, f.Disclosure)

                    Expect.equal d p (sprintf "%s of %A" metricId path)
        }

        test "an undelegated read passes through untouched" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun
            commit w (population 20) |> ignore

            let draft: FactDraft = {
                Subject = {
                    Hierarchy = "products"
                    Path = [ "brand-01" ]
                }
                Metric = MetricRef "revenue"
                Value = scalar 5m
                Period = september
                Method = HumanAsserted "analyst"
                Evidence = {
                    ResultRef = None
                    InputHashes = []
                    TriggerRef = None
                }
                Confidence = None
                Disclosure = Surfaceable
            }

            let asserted =
                match w.Store.Assert(w.Scope, draft) |> Async.RunSynchronously with
                | Ok f -> f
                | Error e -> failtestf "assert: %s" (FactStoreError.describe e)

            Expect.equal
                (point w "revenue" [ "brand-01" ] |> List.map _.FactId)
                [ asserted.FactId ]
                "a brand-level read"

            let population = top w 10 (fun q -> { q with Level = Some 1 })

            Expect.equal (population.Ranked |> List.map _.FactId) [ asserted.FactId ] "another level's population"
        }
    ]

// ─── 2. Only what is quoted becomes a fact ───────────────────────────

let private quotedOnlyTests =
    testList "only what is quoted becomes a fact" [
        test "over a 100,000-subject table a top-ten question mints at most ten facts" {
            let w = delegatedWorld FactTableHistoryMode.Replace
            let _, c = commit w (population 100_000)
            Expect.equal c.RowCount 100_000 "the run holds the population"
            Expect.equal c.FactsWritten 0 "and wrote no fact"
            Expect.isEmpty (held w "revenue") "nothing is held before a question"

            let r = top w 10 id
            Expect.equal r.Ranked.Length 10 "a top ten"
            Expect.equal r.Stats.FactCount 100_000 "the summary is of the whole population"
            Expect.isTrue r.Truncated "the ranking was bounded"

            let minted = held w "revenue"
            Expect.isLessThanOrEqual minted.Length 10 "at most ten facts minted"

            Expect.equal
                (minted |> List.map _.FactId |> Set.ofList)
                (r.Ranked |> List.map _.FactId |> Set.ofList)
                "exactly the quoted rows"

            let quoted = r.Ranked |> List.map _.Subject.Path |> Set.ofList

            let unquoted =
                [
                    for i in 1..100_000 -> [ sprintf "brand-%02d" (i % 10); sprintf "sku-%06d" i ]
                ]
                |> List.find (fun p -> not (quoted.Contains p))

            let asked =
                w.Inner.Query(
                    w.Scope,
                    FactQuery.forSubjectMetric
                        {
                            Hierarchy = "products"
                            Path = unquoted
                        }
                        (MetricRef "revenue")
                )
                |> TestScope.ok
                |> Async.RunSynchronously

            Expect.isEmpty asked "a subject never quoted has no fact"
        }

        test "a row minted twice is one fact" {
            let w = delegatedWorld FactTableHistoryMode.Replace
            commit w (population 100) |> ignore
            let first = top w 5 id
            let second = top w 5 id
            let again = point w "revenue" first.Ranked.Head.Subject.Path

            Expect.equal (second.Ranked |> List.map _.FactId) (first.Ranked |> List.map _.FactId) "the same ids"
            Expect.equal (again |> List.map _.FactId) [ first.Ranked.Head.FactId ] "a point read of a ranked row"
            Expect.equal (held w "revenue").Length 5 "five facts, however often asked"
        }

        test "the delegate is one record in the fact tier, pointing at the run" {
            let w = delegatedWorld FactTableHistoryMode.Replace
            let _, c = commit w (population 10)

            let records =
                w.Inner.Query(
                    w.Scope,
                    FactQuery.forSubjectMetric { Hierarchy = "products"; Path = [] } (MetricRef "revenue")
                )
                |> TestScope.ok
                |> Async.RunSynchronously

            Expect.equal
                (records |> List.map _.Value)
                [ Series(HostKey(DelegateFact.token c.Watermark), None) ]
                "one record, naming the run"

            let current =
                match w.Delegated.Value.Current(w.Scope.ScopeId) |> Async.RunSynchronously with
                | Ok ds -> ds
                | Error e -> failtestf "current: %s" (DelegateRefusal.describe e)

            Expect.equal
                (current |> List.map (fun d -> d.Metric.Value, d.Watermark))
                [ "revenue", Some c.Watermark; "segment", Some c.Watermark ]
                "the records advanced to the run"
        }
    ]

// ─── 3. Quoting ──────────────────────────────────────────────────────

let private quotingTests =
    testList "a quoted number has a fact id and a provenance" [
        test "the numeric-fidelity gate passes an answer quoting a delegated value" {
            let w = delegatedWorld FactTableHistoryMode.Replace
            let runId, c = commit w [ row "acme" "a1" 1234.5m; row "acme" "a2" 20m ]
            let best = (top w 1 id).Ranked.Head

            let verdict =
                NumericFidelity.verify
                    "The best seller made 1234.5 last month."
                    [
                        {
                            FactId = best.FactId
                            Rendering = FactRendering.renderFor None best.Value
                            Metric = "revenue"
                            Inputs = []
                        }
                    ]
                    (Some registry)
                    "Annotate"

            Expect.equal verdict.Verified 1 "the quoted number is verified"
            Expect.equal verdict.Unmatched 0 "and nothing is unmatched"

            Expect.equal (verdict.Numbers |> List.choose _.MatchedFactId) [ best.FactId ] "against the minted fact's id"

            // The provenance chain reaches the run that produced the row.
            let stored =
                w.Store.Get(w.Scope, best.FactId)
                |> TestScope.ok
                |> Async.RunSynchronously
                |> Option.defaultWith (fun () -> failtest "the quoted fact is stored")

            Expect.equal stored.Evidence.ResultRef (Some(DelegateFact.token c.Watermark)) "the run's watermark"
            Expect.contains stored.Evidence.InputHashes (DelegateFact.token c.Watermark) "is an input"
            Expect.equal stored.Evidence.TriggerRef (Some(DelegateMint.triggerRef "sku-sales" runId)) "names the run"

            Expect.equal
                stored.Method
                (DelegateFact.methodOf (skuTable FactTableHistoryMode.Replace))
                "the table's method"
        }

        test "a minted fact carries its column's disclosure from birth" {
            let w = delegatedWorld FactTableHistoryMode.Replace
            commit w [ row "acme" "a1" 1m ] |> ignore
            let segment = point w "segment" [ "acme"; "a1" ]
            let revenue = point w "revenue" [ "acme"; "a1" ]
            Expect.equal (segment |> List.map _.Disclosure) [ Disclosure.Internal ] "the column's class"
            Expect.equal (revenue |> List.map _.Disclosure) [ Surfaceable ] "the table's class"

            let gate = FactDisclosureGate.create w.Store w.Events

            let verdicts =
                gate.Check(w.Scope, "reader", FactToolResult, (segment @ revenue) |> List.map _.FactId)
                |> Async.RunSynchronously

            Expect.equal verdicts[segment.Head.FactId] (FactNotDisclosable "Internal") "the gate reads the class"
            Expect.equal verdicts[revenue.Head.FactId] FactDisclosable "and discloses a surfaceable quote"
        }
    ]

// ─── 4. History ──────────────────────────────────────────────────────

let private historyTests =
    testList "history" [
        test "an append-by-run table answers AsOf from the run current then, and the head does not move" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun
            let _, first = commit w [ row "acme" "a1" 10m; row "acme" "a2" 5m ]
            let _, second = commit w [ row "acme" "a1" 30m; row "acme" "a2" 5m ]
            let between = first.Watermark.CommittedAt.AddTicks 1L

            let asOf =
                w.Store.Query(
                    w.Scope,
                    FactQuery.forSubjectMetric
                        {
                            Hierarchy = "products"
                            Path = [ "acme"; "a1" ]
                        }
                        (MetricRef "revenue")
                    |> FactQuery.asOf between
                )
                |> TestScope.ok
                |> Async.RunSynchronously

            Expect.equal (asOf |> List.map valueOf) [ 10m ] "the first run's value"
            Expect.contains asOf.Head.Evidence.InputHashes (DelegateFact.token first.Watermark) "named by its run"

            Expect.equal
                (w.Store.Get(w.Scope, asOf.Head.FactId)
                 |> TestScope.ok
                 |> Async.RunSynchronously
                 |> Option.map _.FactId)
                (Some asOf.Head.FactId)
                "resolvable by id, so the gate can judge it"

            let ranked = top w 1 (PopulationQuery.asOf between)
            Expect.equal (ranked.Ranked |> List.map valueOf) [ 10m ] "the population door agrees"

            let now = point w "revenue" [ "acme"; "a1" ]
            Expect.equal (now |> List.map valueOf) [ 30m ] "the current head is still the second run's"
            Expect.contains now.Head.Evidence.InputHashes (DelegateFact.token second.Watermark) "named by its run"
        }

        test "Phase 1554 — a recorded quote that does not read as its own fact is an IntegrityFault naming it" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun
            let _, first = commit w [ row "acme" "a1" 10m ]
            let _ = commit w [ row "acme" "a1" 30m ]
            let between = first.Watermark.CommittedAt.AddTicks 1L

            let quoted =
                w.Store.Query(
                    w.Scope,
                    FactQuery.forSubjectMetric
                        {
                            Hierarchy = "products"
                            Path = [ "acme"; "a1" ]
                        }
                        (MetricRef "revenue")
                    |> FactQuery.asOf between
                )
                |> TestScope.ok
                |> Async.RunSynchronously
                |> List.exactlyOne

            // The reconstruction is recorded beside the log; its subject is
            // in its id, so writing another over it leaves bytes that decode
            // and no longer give the id they state.
            let name = sprintf "_delegate-tables/quotes/%s.json" quoted.FactId
            let scopeId = w.Scope.ScopeId

            let text =
                match w.Storage.Download(scopeId, name) |> Async.RunSynchronously with
                | Ok bytes -> Text.Encoding.UTF8.GetString bytes
                | Error e -> failtestf "the quote did not download: %s" e

            Expect.stringContains text "\"a1\"" "the quote carries its subject"

            w.Storage.Upload(scopeId, name, Text.Encoding.UTF8.GetBytes(text.Replace("\"a1\"", "\"a9\"")))
            |> Async.RunSynchronously
            |> Result.mapError failtest
            |> ignore

            match w.Store.Get(w.Scope, quoted.FactId) |> Async.RunSynchronously with
            | Error(FactStoreError.IntegrityFault(factId, found)) ->
                Expect.equal factId quoted.FactId "the fault names the quoted fact"
                Expect.equal found.Class RefusalClass.FactIdMismatch "and says what was found"
            | other -> failtestf "expected an integrity fault, got %A" other
        }

        test "a replace table refuses AsOf on both doors, naming the reason, and never approximates" {
            let w = delegatedWorld FactTableHistoryMode.Replace
            let _, c = commit w [ row "acme" "a1" 10m ]
            let t = c.Watermark.CommittedAt.AddSeconds 1.0

            let q =
                {
                    PopulationQuery.create (MetricRef "revenue") "products" with
                        Ordering = Descending
                }
                |> PopulationQuery.asOf t

            match w.Store.QueryPopulation(w.Scope, q) |> Async.RunSynchronously with
            | Ok r -> failtestf "expected a refusal, got %d ranked" r.Ranked.Length
            | Error reason ->
                Expect.stringContains
                    (FactStoreError.describe reason)
                    "Approximate"
                    "the population door names the history"

                Expect.stringContains (FactStoreError.describe reason) "sku-sales" "and the table"

            let pointed =
                w.Store.Query(
                    w.Scope,
                    FactQuery.forSubjectMetric
                        {
                            Hierarchy = "products"
                            Path = [ "acme"; "a1" ]
                        }
                        (MetricRef "revenue")
                    |> FactQuery.asOf t
                )
                |> TestScope.ok
                |> Async.RunSynchronously

            match pointed |> List.map (fun f -> f, f.Value) with
            | [ refused, Absent reason ] ->
                Expect.stringContains reason "Approximate" "the point door says why"

                Expect.isSome
                    (w.Store.Get(w.Scope, refused.FactId) |> TestScope.ok |> Async.RunSynchronously)
                    "and the refusal is resolvable by id"
            | other -> failtestf "expected one Absent refusal, got %A" (other |> List.map snd)

            Expect.isEmpty (held w "revenue") "a refusal mints nothing"
        }
    ]

// ─── 5. Refresh ──────────────────────────────────────────────────────

let private refreshTests =
    testList "refresh" [
        test "a commit supersedes every fact quoted from the previous run" {
            let w = delegatedWorld FactTableHistoryMode.Replace

            commit w [ row "acme" "a1" 10m; row "acme" "a2" 20m; row "acme" "a3" 30m ]
            |> ignore

            let quotedA1 = point w "revenue" [ "acme"; "a1" ] |> List.exactlyOne
            let quotedA2 = point w "revenue" [ "acme"; "a2" ] |> List.exactlyOne

            // a1 changes, a2 is removed, a3 is unchanged and was never quoted.
            let _, second = commit w [ row "acme" "a1" 15m; row "acme" "a3" 30m ]

            // Read the INNER store: the refresh, not a new question, moved it.
            let headOf path =
                w.Inner.Query(
                    w.Scope,
                    FactQuery.forSubjectMetric { Hierarchy = "products"; Path = path } (MetricRef "revenue")
                )
                |> TestScope.ok
                |> Async.RunSynchronously
                |> List.exactlyOne

            let a1 = headOf [ "acme"; "a1" ]
            Expect.equal (valueOf a1) 15m "a changed row's quote reads the new value"
            Expect.equal a1.Supersedes (Some quotedA1.FactId) "and supersedes the old quote"

            let a2 = headOf [ "acme"; "a2" ]

            match a2.Value with
            | Absent reason -> Expect.stringContains reason (DelegateFact.token second.Watermark) "names the run"
            | other -> failtestf "a removed row's quote should read Absent, got %A" other

            Expect.equal a2.Supersedes (Some quotedA2.FactId) "superseding the old quote"

            let chain =
                w.Store.QuerySupersessionChain(w.Scope, quotedA1.FactId)
                |> TestScope.ok
                |> Async.RunSynchronously
                |> List.map _.FactId

            Expect.equal chain [ quotedA1.FactId; a1.FactId ] "the chain runs old to new"

            Expect.equal
                (point w "revenue" [ "acme"; "a1" ] |> List.map valueOf)
                [ 15m ]
                "a repeated question quotes the new value"

            Expect.isEmpty
                (held w "revenue" |> List.filter (fun f -> f.Subject.Path = [ "acme"; "a3" ]))
                "an unquoted row is still not a fact"
        }

        test "the delegated invalidation walk finds exactly the quotes of a superseded run" {
            // No refresh wired: the walk is what a refresh would run.
            let w = delegatedWorldWith FactTableHistoryMode.Replace false
            commit w [ row "acme" "a1" 10m; row "acme" "a2" 20m ] |> ignore
            let quoted = point w "revenue" [ "acme"; "a1" ] |> List.exactlyOne
            let _, second = commit w [ row "acme" "a1" 11m; row "acme" "a2" 20m ]

            let d =
                w.Delegated.Value.Delegates
                |> List.find (fun d -> d.Metric = MetricRef "revenue")

            let stale =
                FactInvalidation.staleDelegatedHeads w.Inner w.Scope d (DelegateFact.token second.Watermark)
                |> TestScope.ok
                |> Async.RunSynchronously

            Expect.equal (stale |> List.map _.FactId) [ quoted.FactId ] "the one stale quote"

            // Even without the refresh, the read path never serves it.
            Expect.equal (point w "revenue" [ "acme"; "a1" ] |> List.map valueOf) [ 11m ] "the current value"
        }

        test "without a refresh, a removed row's stale quote is retired on read" {
            let w = delegatedWorldWith FactTableHistoryMode.Replace false
            commit w [ row "acme" "a1" 10m; row "acme" "a2" 20m ] |> ignore
            point w "revenue" [ "acme"; "a2" ] |> ignore
            commit w [ row "acme" "a1" 10m ] |> ignore

            match point w "revenue" [ "acme"; "a2" ] |> List.map _.Value with
            | [ Absent _ ] -> ()
            | other -> failtestf "expected the stale quote retired to Absent, got %A" other
        }
    ]

// ─── 6. Whole-store walks ────────────────────────────────────────────

let private brandFact (w: World) (brand: string) (value: decimal) =
    let draft: FactDraft = {
        Subject = {
            Hierarchy = "products"
            Path = [ brand ]
        }
        Metric = MetricRef "revenue"
        Value = scalar value
        Period = september
        Method = Computed("brand-rollup", "v1", "")
        Evidence = {
            ResultRef = None
            InputHashes = [ "brand-load" ]
            TriggerRef = None
        }
        Confidence = None
        Disclosure = Surfaceable
    }

    match w.Store.Assert(w.Scope, draft) |> Async.RunSynchronously with
    | Ok _ -> ()
    | Error e -> failtestf "assert: %s" (FactStoreError.describe e)

let private walkTests =
    testList "whole-store walks take the delegated path" [
        test "coherence asks the table for per-parent totals, and a quoted sample is not a partial load" {
            let w = delegatedWorld FactTableHistoryMode.Replace

            commit w [ row "acme" "a1" 10m; row "acme" "a2" 20m; row "zeta" "z1" 5m ]
            |> ignore

            brandFact w "acme" 30m // reconciles with its children
            brandFact w "zeta" 9m // does not
            // Quote one acme child: the fact tier now holds a SAMPLE of acme.
            point w "revenue" [ "acme"; "a1" ] |> ignore

            let findings =
                CoherenceCheck.findings w.Store (Some registry) CoherenceConfig.defaults w.Scope
                |> Async.RunSynchronously

            Expect.equal
                (findings |> List.map (fun f -> f.Subject.Path, f.Expected, f.Found))
                [ [ "zeta" ], 5m, 9m ]
                "one finding"

            Expect.equal findings.Head.ChildCount 1 "counted by the table"
            Expect.equal (held w "revenue").Length 1 "the walk minted nothing"
        }

        test "coverage is generated from the declaration and the last run, with no population read" {
            let w = delegatedWorld FactTableHistoryMode.Replace
            let _, c = commit w (population 1_000)
            let gate = FactDisclosureGate.create w.Store w.Events

            let coverage =
                CoverageNarrative.readCoverageWith
                    (Some(w.Delegated.Value :> IDelegatedFactWalks))
                    (t0.AddDays 1.0)
                    w.Store
                    gate
                    w.Scope
                    "reader"
                    (registry.TryGetMetric "revenue").Value
                    [ products ]
                |> Async.RunSynchronously

            match coverage.Populations with
            | [ p ] ->
                let stats =
                    p.Stats
                    |> Option.defaultWith (fun () -> failtest "a surfaceable population is described")

                Expect.equal stats.FactCount c.RowCount "the run's row count"
                Expect.equal stats.SubjectCount 1_000 "its subjects"
                Expect.equal stats.ComparableCount 1_000 "its comparable cells"
                Expect.equal stats.PeriodFrom (Some(Instant.toDateTime september.From)) "its period reach"
                Expect.equal stats.PeriodTo (Some(Instant.toDateTime september.To)) "to the end"
                Expect.isEmpty p.Cited "and cites nothing it would have to mint"
            | other -> failtestf "expected one population, got %d" other.Length

            Expect.isEmpty (held w "revenue") "nothing was minted"

            let segment =
                CoverageNarrative.readCoverageWith
                    (Some(w.Delegated.Value :> IDelegatedFactWalks))
                    (t0.AddDays 1.0)
                    w.Store
                    gate
                    w.Scope
                    "reader"
                    (registry.TryGetMetric "segment").Value
                    [ products ]
                |> Async.RunSynchronously

            match segment.Populations with
            | [ p ] ->
                Expect.equal p.Posture (CoverageNarrative.WhollyRestricted [ "Internal" ]) "an internal column"
                Expect.isNone p.Stats "is not described"
            | other -> failtestf "expected one population, got %d" other.Length
        }
    ]

// ─── 7. Composition ──────────────────────────────────────────────────

let private enabledApp () = {
    ServerApp.empty with
        Config = {
            ServerConfig.defaults with
                Stores = {
                    ServerConfig.defaults.Stores with
                        FactStore = FeatureMode.Enabled
                }
        }
}

let private compositionTests =
    testList "composition" [
        test "a composition with no delegate binds no table, and one with no fact store is the same app" {
            let app =
                FactsCompose.withOptions
                    {
                        FactsComposeOptions.defaults with
                            DelegateFacts = []
                    }
                    (enabledApp ())

            Expect.isEmpty app.FactTableBindings "no table named, none bound"
            let off = ServerApp.empty

            Expect.isTrue
                (obj.ReferenceEquals(
                    off,
                    FactsCompose.withOptions
                        {
                            FactsComposeOptions.defaults with
                                DelegateFacts = [ "sku-sales" ]
                        }
                        off
                ))
                "no fact store"
        }

        test "DelegateFacts binds the table and decorates the store and the writer, end to end" {
            let clock = tickingClock ()
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let inner =
                BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock

            let app =
                FactsCompose.withOptions
                    {
                        FactsComposeOptions.defaults with
                            StoreImplementation = Some(FactStoreReplacement.create "test" (fun _ -> inner))
                            DelegateFacts = [ "sku-sales" ]
                    }
                    (enabledApp ())

            Expect.contains
                app.FactTableBindings
                (BindFactTable("sku-sales", DelegateFact.Destination))
                "the table is bound to the delegate destination"

            let tables = tablesFor FactTableHistoryMode.Replace DelegateFact.Destination
            let services = ServiceCollection() :> IServiceCollection
            services.AddSingleton<IBlobStorage>(storage) |> ignore
            services.AddSingleton<IEventStore>(events) |> ignore
            services.AddSingleton<IMetricRegistry>(registry) |> ignore
            services.AddSingleton<IFactTableRegistry>(tables) |> ignore
            services.AddSingleton<IFactStore>(inner) |> ignore

            match ServerApp.serviceConfig app with
            | Some configure -> configure services |> ignore
            | None -> failtest "the decoration must be registered"

            let sp = services.BuildServiceProvider()
            let store = sp.GetRequiredService<IFactStore>()
            let writer = sp.GetRequiredService<IFactTableWriter>()
            Expect.isTrue (store :? IDelegatedFactWalks) "the store is decorated"

            let w = {
                Writer = writer
                Store = store
                Inner = inner
                Delegated = Some(sp.GetRequiredService<DelegatedFactStore>())
                Events = events
                Storage = storage
                Scope = TestScope.resolved (newScope ())
            }

            let _, c = commit w (population 200)
            Expect.equal c.FactsWritten 0 "the composed writer holds the table"
            let r = top w 3 id
            Expect.equal r.Stats.FactCount 200 "the composed store answers from it"
            Expect.equal (held w "revenue").Length 3 "minting only the quoted rows"
        }

        // Phase 946 — the two ways a table cannot be delegated surface at
        // the fact-table preflight, not at the first DI resolution.
        test "a delegated table no module declares fails the fact-table preflight (Phase 946)" {
            let app =
                FactsCompose.withOptions
                    {
                        FactsComposeOptions.defaults with
                            DelegateFacts = [ "undeclared-table" ]
                    }
                    (enabledApp ())

            let composition = ServerApp.factTableComposition app

            let undeclared =
                FactTablePreflight.defects composition
                |> List.filter (fun d -> d.RuleCode = FactTablePreflight.UndeclaredBindingRule)

            match undeclared with
            | [ d ] ->
                Expect.equal d.Severity DefectError "an error: the composition refuses to start"
                Expect.stringContains d.Message "undeclared-table" "the defect names the table"
            | other -> failtestf "expected one undeclared-binding defect, got %A" other

            // The validator is registered although the app declares no table:
            // a binding alone is enough for the preflight to run.
            let services = ServiceCollection() :> IServiceCollection
            FactTablePreflight.serviceRegistration composition services |> ignore

            let validators =
                services
                |> Seq.filter (fun d -> d.ServiceType = typeof<ConfigValidation.IConfigValidator>)
                |> Seq.length

            Expect.equal validators 1 "the fact-table preflight runs"
        }

        test "a delegated table over an unregistered hierarchy fails the fact-table preflight (Phase 946)" {
            let geo = {
                skuTable FactTableHistoryMode.Replace with
                    Id = "geo-sales"
                    Hierarchy = "geo"
            }

            let app =
                enabledApp ()
                |> ServerApp.addModules [ ServerModule.create "sales" |> ServerModule.declareFactTables [ geo ] ]
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        DelegateFacts = [ "geo-sales" ]
                }

            let codes =
                FactTablePreflight.defects (ServerApp.factTableComposition app)
                |> List.map (fun d -> d.RuleCode, d.Severity)

            Expect.contains
                codes
                (FactTablePreflight.UnknownSubjectLevelRule, DefectError)
                "the unregistered hierarchy is named before any resolution"
        }
    ]

// ─── 8. Imported runs (Phase 938) ────────────────────────────────────

let private kept (w: World) (prefix: string) : string list =
    w.Storage.List(w.Scope.ScopeId, "_delegate-tables/" + prefix)
    |> Async.RunSynchronously

let private importedTests =
    testList "imported runs (Phase 938)" [

        test "a computed run keeps no provenance and records no lineage (GP 11)" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun
            commit w (population 20) |> ignore
            point w "revenue" [ "brand-01"; "sku-000001" ] |> ignore

            Expect.isEmpty (kept w "provenance/") "no provenance for a computed run"
            Expect.isEmpty (kept w "lineages/") "and no imported lineage"
        }

        test "an imported run keeps its provenance once committed, and an abandoned one drops it" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun

            let imported =
                ImportedRun [
                    {
                        RootMember = "brand-01"
                        CertificateRef = "cert:brand-01"
                        TriggerRef = "import:brand-01"
                        Withdrawal = None
                        Cells = []
                    }
                ]

            let openImported () =
                match w.Writer.OpenRun(w.Scope, "sku-sales", imported) |> Async.RunSynchronously with
                | Ok run -> run
                | Error e -> failtestf "open: %s" (FactTableWriteError.describe e)

            let committed = openImported ()

            w.Writer.WriteRows(w.Scope, committed.RunId, population 20)
            |> Async.RunSynchronously
            |> Result.defaultWith (fun e -> failtestf "write: %s" (FactTableWriteError.describe e))
            |> ignore

            w.Writer.Commit(w.Scope, committed.RunId)
            |> Async.RunSynchronously
            |> Result.defaultWith (fun e -> failtestf "commit: %s" (FactTableWriteError.describe e))
            |> ignore

            Expect.hasLength (kept w "provenance/") 1 "a committed run's provenance stays: its rows are minted under it"
            Expect.hasLength (kept w "lineages/") 1 "and the table records the lineage it imported under"

            match point w "revenue" [ "brand-01"; "sku-000001" ] with
            | [ fact ] -> Expect.equal fact.Method (Imported "cert:brand-01") "the origin's row mints Imported"
            | other -> failtestf "expected one fact, got %d" other.Length

            match point w "revenue" [ "brand-02"; "sku-000002" ] with
            | [ fact ] ->
                Expect.equal fact.Method (Computed("sales-rollup", "v1", "sku-sales")) "a row under no origin does not"
            | other -> failtestf "expected one fact, got %d" other.Length

            let abandoned = openImported ()
            Expect.hasLength (kept w "provenance/") 2 "kept while open"

            w.Writer.Abandon(w.Scope, abandoned.RunId, "changed my mind")
            |> Async.RunSynchronously
            |> Result.defaultWith (fun e -> failtestf "abandon: %s" (FactTableWriteError.describe e))
            |> ignore

            Expect.hasLength (kept w "provenance/") 1 "an abandoned run's provenance goes with it"
        }
    ]

// ─── 9. Imported-method reads (Phase 964) ────────────────────────────

/// Commit one run of `rows` imported under `origins`.
let private commitImported (w: World) (origins: FactTableImportOrigin list) (rows: FactTableRow list) =
    let opened =
        match
            w.Writer.OpenRun(w.Scope, "sku-sales", ImportedRun origins)
            |> Async.RunSynchronously
        with
        | Ok run -> run
        | Error e -> failtestf "open: %s" (FactTableWriteError.describe e)

    w.Writer.WriteRows(w.Scope, opened.RunId, rows)
    |> Async.RunSynchronously
    |> Result.defaultWith (fun e -> failtestf "write: %s" (FactTableWriteError.describe e))
    |> ignore

    w.Writer.Commit(w.Scope, opened.RunId)
    |> Async.RunSynchronously
    |> Result.defaultWith (fun e -> failtestf "commit: %s" (FactTableWriteError.describe e))
    |> ignore

let private origin (root: string) : FactTableImportOrigin = {
    RootMember = root
    CertificateRef = "cert:" + root
    TriggerRef = "import:" + root
    Withdrawal = None
    Cells = []
}

let private pointBy (w: World) (path: string list) (method: MethodRef) : Fact list =
    w.Store.Query(
        w.Scope,
        {
            FactQuery.forSubjectMetric { Hierarchy = "products"; Path = path } (MetricRef "revenue") with
                Method = Some method
        }
    )
    |> TestScope.ok
    |> Async.RunSynchronously

let private importedMethodTests =
    testList "reads by an imported method (Phase 964)" [

        test "a point read naming a recorded import is delegated, before anything is quoted" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun
            commitImported w [ origin "brand-01" ] (population 20)

            match pointBy w [ "brand-01"; "sku-000001" ] (Imported "cert:brand-01") with
            | [ fact ] ->
                Expect.equal fact.Method (Imported "cert:brand-01") "the row is minted in its imported lineage"
                Expect.equal (valueOf fact) 37m "with the table's value"
            | other -> failtestf "expected the imported row, got %d fact(s)" other.Length

            Expect.isEmpty
                (pointBy w [ "brand-02"; "sku-000002" ] (Imported "cert:brand-01"))
                "a row under no origin is not in that lineage"
        }

        test "a point read naming an import the table never recorded is not delegated" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun
            commitImported w [ origin "brand-01" ] (population 20)

            Expect.isEmpty
                (pointBy w [ "brand-01"; "sku-000001" ] (Imported "cert:elsewhere"))
                "an unknown certificate reaches the inner store, which holds nothing"

            Expect.isEmpty (held w "revenue") "and nothing was minted by asking"
        }

        test "a population read for one recorded import ranks that origin's rows from the table" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun
            commitImported w [ origin "brand-01" ] (population 200)

            let byMethod =
                top w 5 (fun q -> {
                    q with
                        Methods = OneMethod(Imported "cert:brand-01")
                })

            let byPrefix =
                top w 5 (fun q -> {
                    q with
                        PathPrefix = Some [ "brand-01" ]
                })

            Expect.hasLength byMethod.Ranked 5 "the top five of the origin's twenty rows"

            Expect.allEqual
                (byMethod.Ranked |> List.map _.Method)
                (Imported "cert:brand-01")
                "every ranked fact is in the imported lineage"

            Expect.equal
                (byMethod.Ranked |> List.map (fun f -> f.Subject.Path, valueOf f))
                (byPrefix.Ranked |> List.map (fun f -> f.Subject.Path, valueOf f))
                "the same rows, in the same order, as the origin's subtree"

            Expect.equal byMethod.Stats byPrefix.Stats "and the statistics are over that lineage alone"
        }

        test "a population read for a recorded import the run does not carry is empty" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun
            commitImported w [ origin "brand-01" ] (population 50)
            // The next run is computed: the table still records the lineage,
            // but the current run mints nothing into it.
            commit w (population 50) |> ignore

            let r =
                top w 5 (fun q -> {
                    q with
                        Methods = OneMethod(Imported "cert:brand-01")
                })

            Expect.isEmpty r.Ranked "the current run carries no row in that lineage"
        }

        test "a population read for a certificate imported under several roots is refused by name" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun

            let shared (root: string) = {
                origin root with
                    CertificateRef = "cert:shared"
            }

            commitImported w [ shared "brand-01"; shared "brand-02" ] (population 50)

            let q = {
                PopulationQuery.create (MetricRef "revenue") "products" with
                    TopK = 5
                    Ordering = Descending
                    Methods = OneMethod(Imported "cert:shared")
            }

            match w.Store.QueryPopulation(w.Scope, q) |> Async.RunSynchronously with
            | Error reason ->
                Expect.stringContains (FactStoreError.describe reason) "cert:shared" "names the certificate"
                Expect.stringContains (FactStoreError.describe reason) "brand-01, brand-02" "and the roots it spans"
            | Ok r -> failtestf "expected a named refusal, got %d ranked facts" r.Ranked.Length
        }
    ]

// ─── 10. The orphan sweep (Phase 977) ────────────────────────────────

// The store double is the contract pack's (`RefusableBlobStorage`).

/// A world over a store refusing deletes on demand, for either writer.
let private refusingWorld
    (delegated: bool)
    : World * ToolUp.Platform.Tests.Contracts.IFactTableOrphanSweepContract.RefusableBlobStorage =
    let storage =
        ToolUp.Platform.Tests.Contracts.IFactTableOrphanSweepContract.RefusableBlobStorage(
            InMemoryBlobStorage() :> IBlobStorage
        )

    let world =
        if delegated then
            delegatedWorldOver storage FactTableHistoryMode.AppendByRun true
        else
            plainWorldOver storage FactTableHistoryMode.AppendByRun

    world, storage

/// A run's leftovers at rest: its staged rows, and its kept provenance.
let private leftovers (w: World) : string list * string list =
    let root, staged =
        if w.Delegated.IsSome then
            "_delegate-tables/", "staged/"
        else
            "_fact-tables/", "rows/"

    let list prefix =
        w.Storage.List(w.Scope.ScopeId, root + prefix)
        |> Async.RunSynchronously
        |> List.sort

    list staged, list "provenance/"

let private sweptOrigin: FactTableImportOrigin = {
    RootMember = "brand-01"
    CertificateRef = "cert:brand-01"
    TriggerRef = "import:brand-01"
    Withdrawal = None
    Cells = []
}

/// Open an imported run and stage `batches` of rows on it (one blob each).
let private openStaged (w: World) (batches: FactTableRow list list) : FactTableRunRecord =
    let run =
        match
            w.Writer.OpenRun(w.Scope, "sku-sales", ImportedRun [ sweptOrigin ])
            |> Async.RunSynchronously
        with
        | Ok run -> run
        | Error e -> failtestf "open: %s" (FactTableWriteError.describe e)

    for batch in batches do
        w.Writer.WriteRows(w.Scope, run.RunId, batch)
        |> Async.RunSynchronously
        |> Result.defaultWith (fun e -> failtestf "write: %s" (FactTableWriteError.describe e))
        |> ignore

    run

let private abandon (w: World) (runId: string) =
    w.Writer.Abandon(w.Scope, runId, "ended")
    |> Async.RunSynchronously
    |> Result.defaultWith (fun e -> failtestf "abandon: %s" (FactTableWriteError.describe e))
    |> ignore

let private commitRun (w: World) (runId: string) =
    w.Writer.Commit(w.Scope, runId)
    |> Async.RunSynchronously
    |> Result.defaultWith (fun e -> failtestf "commit: %s" (FactTableWriteError.describe e))

let private sweepOf (w: World) : FactTableOrphanSweepReport =
    match FactTableOrphanSweep.sweep w.Writer w.Scope |> Async.RunSynchronously with
    | Ok report -> report
    | Error e -> failtestf "sweep: %s" (FactTableWriteError.describe e)

let private isOpen (run: FactTableRunRecord) =
    match run.Status with
    | FactTableRunStatus.Open -> true
    | _ -> false

let private orphanSweepTests =
    testList "the orphan sweep (Phase 977)" [
        for delegated in [ false; true ] do
            let name = if delegated then "delegate writer" else "default writer"

            test
                $"{name}: a refused post-terminal delete leaves leftovers nothing lists; the sweep reclaims them and reports the counts" {
                let w, storage = refusingWorld delegated
                let run = openStaged w [ population 5; population 5 ]
                storage.Refusing <- true
                abandon w run.RunId

                // The red pin: the run is recorded ended, so nothing the
                // writer reports reads its blobs again — yet they are at rest.
                let runs =
                    w.Writer.Runs(w.Scope, "sku-sales")
                    |> Async.RunSynchronously
                    |> Result.defaultWith (fun e -> failtestf "runs: %s" (FactTableWriteError.describe e))

                Expect.isFalse (runs |> List.exists isOpen) "the run is recorded ended"

                let staged, provenance = leftovers w
                Expect.hasLength staged 2 "both staged batches survived the refused delete"
                Expect.hasLength provenance 1 "and so did the ended run's provenance"

                storage.Refusing <- false
                let report = sweepOf w

                Expect.equal report.RunsSwept 1 "one ended run swept"
                Expect.equal report.StagedBlobsDeleted 2 "its two staged batches went"
                Expect.equal report.ProvenanceBlobsDeleted 1 "and its provenance"
                Expect.isEmpty report.Refused "nothing refused"
                Expect.equal (leftovers w) ([], []) "nothing is left at rest"

                Expect.equal (sweepOf w) FactTableOrphanSweepReport.empty "a second sweep reclaims nothing (idempotent)"
            }

            test $"{name}: a live run's staged rows and provenance are never swept" {
                let w, storage = refusingWorld delegated
                // The ended run first: a table takes one open run at a time
                // (Phase 994), so the live run opens once it has ended.
                let ended = openStaged w [ population 5 ]
                storage.Refusing <- true
                abandon w ended.RunId
                storage.Refusing <- false
                let live = openStaged w [ population 5 ]

                let report = sweepOf w
                Expect.equal report.RunsSwept 1 "only the ended run is swept"

                let staged, provenance = leftovers w
                Expect.hasLength staged 1 "one staged batch left"
                Expect.stringContains staged.Head live.RunId "the live run's, untouched"
                Expect.hasLength provenance 1 "one provenance left"
                Expect.stringContains provenance.Head live.RunId "the live run's, untouched"

                Expect.equal (commitRun w live.RunId).RowCount 5 "the live run still commits every row it staged"
            }

            test $"{name}: the end of every run sweeps the scope, so a later run reclaims an earlier run's leftovers" {
                let w, storage = refusingWorld delegated
                let first = openStaged w [ population 5 ]
                storage.Refusing <- true
                abandon w first.RunId
                Expect.notEqual (leftovers w) ([], []) "the refused deletes left the first run's leftovers"
                storage.Refusing <- false

                let second = openStaged w [ population 5 ]
                abandon w second.RunId

                Expect.equal (leftovers w) ([], []) "the second run's end reclaimed both runs' leftovers"
            }

            test $"{name}: a sweep the store refuses names what it could not delete, and the next sweep retries it" {
                let w, storage = refusingWorld delegated
                let run = openStaged w [ population 5 ]
                storage.Refusing <- true
                abandon w run.RunId

                let refused = sweepOf w
                Expect.equal refused.StagedBlobsDeleted 0 "nothing deleted"
                Expect.hasLength refused.Refused 2 "the staged batch and the provenance are named"
                Expect.notEqual (leftovers w) ([], []) "and still at rest"

                storage.Refusing <- false
                let retried = sweepOf w

                Expect.equal
                    (retried.StagedBlobsDeleted, retried.ProvenanceBlobsDeleted)
                    (1, 1)
                    "the next sweep reclaims them"
            }

        test "delegate writer: the sweep keeps a committed run's provenance, because its rows are minted under it" {
            let w, storage = refusingWorld true
            let run = openStaged w [ population 5 ]
            storage.Refusing <- true
            commitRun w run.RunId |> ignore
            storage.Refusing <- false

            let report = sweepOf w
            Expect.equal report.StagedBlobsDeleted 1 "the committed run's staged batch is reclaimed"
            Expect.equal report.ProvenanceBlobsDeleted 0 "its provenance is not"

            Expect.equal
                (leftovers w)
                ([], [ sprintf "_delegate-tables/provenance/%s.json" run.RunId ])
                "the provenance stays at rest"

            match point w "revenue" [ "brand-01"; "sku-000001" ] with
            | [ fact ] -> Expect.equal fact.Method (Imported "cert:brand-01") "and the run's rows still mint Imported"
            | other -> failtestf "expected one fact, got %d" other.Length
        }

        test "default writer: a committed run's staged rows and provenance are reclaimed" {
            let w, storage = refusingWorld false
            let run = openStaged w [ population 5 ]
            storage.Refusing <- true
            commitRun w run.RunId |> ignore
            Expect.notEqual (leftovers w) ([], []) "the refused deletes left the committed run's leftovers"
            storage.Refusing <- false

            let report = sweepOf w
            Expect.equal (report.StagedBlobsDeleted, report.ProvenanceBlobsDeleted) (1, 1) "both reclaimed"
            Expect.equal (leftovers w) ([], []) "nothing left"
        }

        test "a decorated writer still sweeps: the fact-browse notifier forwards the sweep" {
            let w, storage = refusingWorld false
            let run = openStaged w [ population 5 ]
            storage.Refusing <- true
            abandon w run.RunId
            storage.Refusing <- false

            let decorated =
                FactBrowseHandler.notifyingWriter
                    (ToolUp.Platform.Config.NotificationChannel.InMemoryNotificationChannel(None)
                    :> INotificationChannel)
                    w.Writer

            match FactTableOrphanSweep.sweep decorated w.Scope |> Async.RunSynchronously with
            | Ok report -> Expect.equal report.RunsSwept 1 "the decorated writer's sweep reached the default writer"
            | Error e -> failtestf "sweep: %s" (FactTableWriteError.describe e)
        }
    ]

// ─── The table store's caches are bounded and never wipe ─────────────

/// Counts the downloads reaching the backing store.
type private DownloadCounter(inner: IBlobStorage) =
    let mutable downloads = 0

    member _.Downloads = downloads
    member _.Reset() = downloads <- 0

    interface IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            ToolUp.Platform.BlobStorage.composeNotSupported "test double"

        member _.Upload(container, blobName, content) =
            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) =
            downloads <- downloads + 1
            inner.Download(container, blobName)

        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, prefix) = inner.List(container, prefix)
        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)

let private committedRun (i: int) : DelegateRun = {
    TableId = sprintf "table-%d" i
    RunId = sprintf "run-%d" i
    Watermark = {
        TableId = sprintf "table-%d" i
        Sequence = 1L
        CommittedAt = t0
        ContentDigest = sprintf "digest-%d" i
    }
    RowCount = 1
    SubjectCount = 1
    ComparableByColumn = Map.empty
    PeriodFrom = None
    PeriodTo = None
}

let private boundedCacheTests =
    testList "the table store's caches are bounded" [

        testCaseAsync "a ninth table's rows evict the oldest entry, not the other eight"
        <| async {
            let counting = DownloadCounter(InMemoryBlobStorage())
            let tables = DelegateTableStore(counting)
            let scope = newScope ()

            for i in 1..9 do
                let run = committedRun i

                let! put =
                    FactTableBlobIo.put counting scope (tables.RowsName run.TableId 1L) [
                        row "brand" (sprintf "sku-%d" i) 1m
                    ]

                Expect.isOk put "the run's rows were written"

            let read i = async {
                match! tables.Rows(scope, committedRun i) with
                | Ok rows -> Expect.equal rows.Length 1 "one row"
                | Error e -> failtestf "rows of table %d: %s" i e
            }

            for i in 1..9 do
                do! read i

            counting.Reset()

            for i in 2..9 do
                do! read i

            Expect.equal counting.Downloads 0 "the eight most recent tables' rows are still cached"

            do! read 1
            Expect.equal counting.Downloads 1 "and the oldest, evicted, is read again"
        }
    ]

// ─── Run options on the delegate (Phase 1092) ────────────────────────

let private inputOf (c: char) = "sha256:" + String(c, 64)

/// Open with options, stage and commit.
let private commitWith (w: World) (options: FactTableRunOptions) (rows: FactTableRow list) =
    match
        w.Writer.OpenRun(w.Scope, "sku-sales", options = options)
        |> Async.RunSynchronously
    with
    | Error e -> Error e
    | Ok opened ->
        match w.Writer.WriteRows(w.Scope, opened.RunId, rows) |> Async.RunSynchronously with
        | Error e -> Error e
        | Ok _ -> w.Writer.Commit(w.Scope, opened.RunId) |> Async.RunSynchronously

/// Rewrite a delegated table as the layout before rows were kept by period
/// held it: a head naming every commit, and the whole table's rows as one
/// image per commit. Called after each commit, it leaves in storage what
/// that layout's writer left.
let internal storeInEarlierLayout (storage: IBlobStorage) (scopeId: string) (tableId: string) =
    let tables = DelegateTableStore(storage)

    let put name value =
        match FactTableBlobIo.put storage scopeId name value |> Async.RunSynchronously with
        | Ok() -> ()
        | Error e -> failtestf "write of %s: %s" name (FactTableWriteError.describe e)

    let head =
        match tables.PeriodHead(scopeId, tableId) |> Async.RunSynchronously with
        | Ok(Some head) -> head
        | other -> failtestf "expected a table kept by period, got %A" other

    let state =
        match tables.State(scopeId, tableId) |> Async.RunSynchronously with
        | Ok(Some state) -> state
        | other -> failtestf "expected the table's state, got %A" other

    let rows =
        match tables.Written(scopeId, state, None) |> Async.RunSynchronously with
        | Ok rows -> rows |> Array.map fst |> List.ofArray
        | Error e -> failtestf "the table's rows: %s" e

    let earlier =
        match tables.Head(scopeId, tableId) |> Async.RunSynchronously with
        | Ok head -> head |> Option.map _.Commits |> Option.defaultValue []
        | Error e -> failtestf "the earlier head: %s" e

    put (tables.RowsName tableId head.Current.Run.Watermark.Sequence) rows
    put (tables.HeadName tableId) { Commits = earlier @ [ head.Current ] }

    let kept =
        [
            sprintf "%schunks/%s/" tables.Root tableId
            tables.CommitsPrefix tableId
            tables.IndexPrefix tableId
        ]
        |> List.collect (fun prefix -> storage.List(scopeId, prefix) |> Async.RunSynchronously)

    for name in kept @ [ tables.TallyName tableId; tables.PeriodHeadName tableId ] do
        storage.Delete(scopeId, name) |> Async.RunSynchronously |> ignore

let private atTime (w: World) (t: DateTime) (path: string list) : Fact list =
    w.Store.Query(
        w.Scope,
        FactQuery.forSubjectMetric { Hierarchy = "products"; Path = path } (MetricRef "revenue")
        |> FactQuery.asOf t
    )
    |> TestScope.ok
    |> Async.RunSynchronously

let private october: TemporalExtent =
    period
        (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "2026-10")

let private periodLayoutTests =
    testList "rows kept by period" [

        test
            "a table stored in the earlier layout is read as it is, and its next commit carries it over (append-by-run)" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun
            let scope = w.Scope.ScopeId
            let _, first = commit w [ row "acme" "a1" 10m; row "zeta" "z1" 5m ]
            storeInEarlierLayout w.Storage scope "sku-sales"
            let _, second = commit w [ row "acme" "a1" 11m; row "zeta" "z1" 5m ]
            storeInEarlierLayout w.Storage scope "sku-sales"

            let listed prefix =
                w.Storage.List(scope, "_delegate-tables/" + prefix) |> Async.RunSynchronously

            Expect.hasLength (listed "rows/") 2 "two whole images, as the earlier layout left them"
            Expect.isEmpty (listed "heads/") "and no head kept by period"

            Expect.equal (point w "revenue" [ "acme"; "a1" ] |> List.map valueOf) [ 11m ] "read as it is"

            Expect.equal
                (atTime w (first.Watermark.CommittedAt.AddTicks 1L) [ "acme"; "a1" ]
                 |> List.map valueOf)
                [ 10m ]
                "and its history too"

            let third =
                match
                    commitWith w (FactTableRunOptions.none |> FactTableRunOptions.forSlice october) [
                        {
                            row "acme" "a1" 12m with
                                Period = october
                        }
                    ]
                with
                | Ok c -> c
                | Error e -> failtestf "the slice over the earlier layout: %s" (FactTableWriteError.describe e)

            Expect.equal third.Change.New 1 "the slice's row is new"
            Expect.equal third.Change.Removed 0 "and it withdraws nothing outside the slice"
            Expect.hasLength (listed "heads/") 1 "the table is kept by period now"
            Expect.hasLength (listed "rows/") 2 "and its earlier images stay for the history they answer"

            let a1 = point w "revenue" [ "acme"; "a1" ]

            Expect.equal
                (a1
                 |> List.map (fun f -> f.Period, valueOf f)
                 |> List.sortBy (fun (p, _) -> p.From))
                [ september, 11m; october, 12m ]
                "the carried row and the slice's"

            Expect.contains
                (a1 |> List.find (fun f -> f.Period = september)).Evidence.InputHashes
                (DelegateFact.token second.Watermark)
                "the carried row is minted under the run that wrote it"

            Expect.equal (point w "revenue" [ "zeta"; "z1" ] |> List.map valueOf) [ 5m ] "every carried row"

            for t, expected in
                [
                    first.Watermark.CommittedAt.AddTicks 1L, [ 10m ]
                    second.Watermark.CommittedAt.AddTicks 1L, [ 11m ]
                    third.Watermark.CommittedAt.AddTicks 1L, [ 11m; 12m ]
                ] do
                Expect.equal
                    (atTime w t [ "acme"; "a1" ] |> List.map valueOf |> List.sort)
                    expected
                    (sprintf "as of %O" t)
        }

        test "a replace table stored in the earlier layout keeps only its carried-over rows after its next commit" {
            let w = delegatedWorld FactTableHistoryMode.Replace
            let scope = w.Scope.ScopeId
            commit w [ row "acme" "a1" 10m ] |> ignore
            storeInEarlierLayout w.Storage scope "sku-sales"
            commit w [ row "acme" "a1" 11m ] |> ignore
            storeInEarlierLayout w.Storage scope "sku-sales"

            match
                commitWith w (FactTableRunOptions.none |> FactTableRunOptions.forSlice october) [
                    {
                        row "acme" "a1" 12m with
                            Period = october
                    }
                ]
            with
            | Ok _ -> ()
            | Error e -> failtestf "the slice over the earlier layout: %s" (FactTableWriteError.describe e)

            let listed prefix =
                w.Storage.List(scope, "_delegate-tables/" + prefix) |> Async.RunSynchronously

            Expect.isEmpty (listed "rows/") "the earlier images are gone"
            Expect.isEmpty (listed "head/") "and so is the earlier head"

            Expect.equal
                (point w "revenue" [ "acme"; "a1" ] |> List.map valueOf |> List.sort)
                [ 11m; 12m ]
                "the carried row and the slice's"
        }

        test "an append-by-run table answers AsOf from the periods as they stood, through restatements" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun

            let sliceOf (p: TemporalExtent) =
                FactTableRunOptions.none |> FactTableRunOptions.forSlice p

            let committed (options: FactTableRunOptions) (rows: FactTableRow list) =
                match commitWith w options rows with
                | Ok c -> c
                | Error e -> failtestf "commit: %s" (FactTableWriteError.describe e)

            let first = committed FactTableRunOptions.none [ row "acme" "a1" 10m ]

            let second =
                committed (sliceOf october) [
                    {
                        row "acme" "a1" 20m with
                            Period = october
                    }
                ]

            let third = committed (sliceOf september) [ row "acme" "a1" 11m ]
            let fourth = committed (sliceOf october) []

            let asOf (c: FactTableCommit) =
                atTime w (c.Watermark.CommittedAt.AddTicks 1L) [ "acme"; "a1" ]
                |> List.map (fun f -> f.Period.Label, valueOf f)
                |> List.sort

            Expect.equal (asOf first) [ Some "2026-09", 10m ] "the first commit"
            Expect.equal (asOf second) [ Some "2026-09", 10m; Some "2026-10", 20m ] "October added"
            Expect.equal (asOf third) [ Some "2026-09", 11m; Some "2026-10", 20m ] "September restated"
            Expect.equal (asOf fourth) [ Some "2026-09", 11m ] "October withdrawn"
        }

        test "a point read of one period retires only that period's stale quotes" {
            let w = delegatedWorld FactTableHistoryMode.Replace

            match
                commitWith w FactTableRunOptions.none [
                    row "acme" "a1" 10m
                    {
                        row "acme" "a1" 20m with
                            Period = october
                    }
                ]
            with
            | Ok _ -> ()
            | Error e -> failtestf "first run: %s" (FactTableWriteError.describe e)

            let inPeriod (p: TemporalExtent) =
                w.Store.Query(
                    w.Scope,
                    {
                        FactQuery.forSubjectMetric
                            {
                                Hierarchy = "products"
                                Path = [ "acme"; "a1" ]
                            }
                            (MetricRef "revenue") with
                            PeriodOverlaps = Some p
                    }
                )
                |> TestScope.ok
                |> Async.RunSynchronously
                |> List.map valueOf

            Expect.equal (inPeriod september) [ 10m ] "September quoted"
            Expect.equal (inPeriod october) [ 20m ] "October quoted"

            match
                commitWith w (FactTableRunOptions.none |> FactTableRunOptions.forSlice october) [
                    {
                        row "acme" "a1" 21m with
                            Period = october
                    }
                ]
            with
            | Ok _ -> ()
            | Error e -> failtestf "the October slice: %s" (FactTableWriteError.describe e)

            Expect.equal (inPeriod october) [ 21m ] "October read again"
            Expect.equal (inPeriod september) [ 10m ] "and September's quote still stands, as the table holds it"
        }
    ]

let private runOptionsTests =
    testList "run options ride the run record (Phase 1092)" [

        test
            "a run's declared inputs reach every row the delegate mints from it — Phase 997's gap, closed for a whole-table run" {
            let w = delegatedWorld FactTableHistoryMode.Replace

            let options =
                FactTableRunOptions.none
                |> FactTableRunOptions.withInputs [ inputOf 'a' ]
                |> FactTableRunOptions.withMethod (DeclaredMethod.create "sales.derive" "v1")

            match commitWith w options [ row "acme" "a1" 10m; row "zeta" "z1" 5m ] with
            | Error e -> failtestf "the delegate took the run's inputs: %s" (FactTableWriteError.describe e)
            | Ok _ -> ()

            for path in [ [ "acme"; "a1" ]; [ "zeta"; "z1" ] ] do
                let fact = point w "revenue" path |> List.exactlyOne
                Expect.contains (InputHash.named fact.Evidence) (inputOf 'a') $"{path} names the run's input"

                Expect.equal
                    (DeclaredMethod.ofEvidence fact.Evidence)
                    (Some(DeclaredMethod.create "sales.derive" "v1"))
                    $"{path} names the run's method"

            // The next run declares another input: its rows are minted under
            // it, and the earlier run's input is no longer on the current head.
            match
                commitWith w (FactTableRunOptions.none |> FactTableRunOptions.withInputs [ inputOf 'b' ]) [
                    row "acme" "a1" 11m
                ]
            with
            | Error e -> failtestf "second run: %s" (FactTableWriteError.describe e)
            | Ok _ -> ()

            let current = point w "revenue" [ "acme"; "a1" ] |> List.exactlyOne
            Expect.equal (valueOf current) 11m "the current run's value"
            Expect.contains (InputHash.named current.Evidence) (inputOf 'b') "under the current run's input"

            Expect.isFalse (List.contains (inputOf 'a') (InputHash.named current.Evidence)) "and not the earlier run's"
        }

        test "a slice carries every row outside it under the run that wrote it, and withdraws only the rows inside it" {
            let w = delegatedWorld FactTableHistoryMode.Replace

            let october: TemporalExtent =
                period
                    (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
                    (DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc))
                    (Some "2026-10")

            let first =
                match
                    commitWith w (FactTableRunOptions.none |> FactTableRunOptions.withInputs [ inputOf 'a' ]) [
                        row "acme" "a1" 10m
                        row "zeta" "z1" 5m
                        {
                            row "acme" "a1" 20m with
                                Period = october
                        }
                    ]
                with
                | Ok c -> c
                | Error e -> failtestf "first run: %s" (FactTableWriteError.describe e)

            let at (period: TemporalExtent) (facts: Fact list) =
                facts |> List.filter (fun f -> f.Period = period) |> List.exactlyOne

            // Quoted before the slice, so there is a fact to withdraw.
            let octoberBefore = point w "revenue" [ "acme"; "a1" ] |> at october
            Expect.equal (valueOf (point w "revenue" [ "zeta"; "z1" ] |> at september)) 5m "zeta, quoted"

            let firstRunId =
                match w.Writer.Runs(w.Scope, "sku-sales") |> Async.RunSynchronously with
                | Ok [ only ] -> only.RunId
                | other -> failtestf "expected the one run, got %A" other

            // September re-delivered without zeta, from another input.
            let sliced =
                FactTableRunOptions.none
                |> FactTableRunOptions.withInputs [ inputOf 'b' ]
                |> FactTableRunOptions.forSlice september

            let second =
                match commitWith w sliced [ row "acme" "a1" 11m ] with
                | Ok c -> c
                | Error e -> failtestf "the sliced run: %s" (FactTableWriteError.describe e)

            Expect.equal second.Change.Removed 1 "the slice's dropped row is removed"
            Expect.equal second.Change.Changed 1 "and its kept row changed"
            Expect.equal second.Watermark.Sequence (first.Watermark.Sequence + 1L) "one commit"

            match (point w "revenue" [ "zeta"; "z1" ] |> at september).Value with
            | Absent reason -> Expect.stringContains reason "removed by fact-table run" "withdrawn by the run"
            | other -> failtestf "expected zeta withdrawn, got %A" other

            let acme = point w "revenue" [ "acme"; "a1" ]
            let september' = acme |> at september
            Expect.equal (valueOf september') 11m "the slice's row"
            Expect.contains (InputHash.named september'.Evidence) (inputOf 'b') "under the slice's input"

            let october' = acme |> at october
            Expect.equal october'.FactId octoberBefore.FactId "the carried row is the fact its own run minted"
            Expect.equal (InputHash.named october'.Evidence) [ inputOf 'a' ] "under its own run's input"

            Expect.equal
                october'.Evidence.TriggerRef
                (Some(DelegateMint.triggerRef "sku-sales" firstRunId))
                "naming the run that wrote it"

            // An earlier, whole-table run's rows are what the image holds.
            match w.Writer.Status(w.Scope, "sku-sales") |> Async.RunSynchronously with
            | Ok status ->
                Expect.equal
                    (status.LastCommit |> Option.map _.Watermark.Sequence)
                    (Some second.Watermark.Sequence)
                    "the sliced run is current"
            | Error e -> failtestf "status: %s" (FactTableWriteError.describe e)
        }

        test "a slice that would split a committed row is refused and the image stands" {
            let w = delegatedWorld FactTableHistoryMode.Replace

            match commitWith w FactTableRunOptions.none [ row "acme" "a1" 10m ] with
            | Ok _ -> ()
            | Error e -> failtestf "first run: %s" (FactTableWriteError.describe e)

            // A slice from August to mid-September: it holds August whole and
            // splits the committed September row.
            let august: TemporalExtent =
                period
                    (DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc))
                    (DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc))
                    (Some "2026-08")

            let slice = {
                august with
                    To = instant (DateTime(2026, 9, 15, 0, 0, 0, DateTimeKind.Utc))
            }

            match
                commitWith w (FactTableRunOptions.none |> FactTableRunOptions.forSlice slice) [
                    {
                        row "acme" "a1" 1m with
                            Period = august
                    }
                ]
            with
            | Error(FactTableRunOptionsRefused(_, reason)) ->
                Expect.stringContains reason "splits 1 committed row" "says why"
            | other -> failtestf "expected the split refused, got %A" other

            Expect.equal (point w "revenue" [ "acme"; "a1" ] |> List.map valueOf) [ 10m ] "the committed row stands"
        }

        test "a slice over rows stored before rows were attributed is refused at open, by name, and holds nothing" {
            let w = delegatedWorld FactTableHistoryMode.Replace

            match commitWith w FactTableRunOptions.none [ row "acme" "a1" 10m; row "zeta" "z1" 5m ] with
            | Ok _ -> ()
            | Error e -> failtestf "first run: %s" (FactTableWriteError.describe e)

            // Rewrite the stored image in the shape an earlier release left
            // it: no row names its writer.
            let scope = w.Scope.ScopeId
            storeInEarlierLayout w.Storage scope "sku-sales"

            let name =
                w.Storage.List(scope, "_delegate-tables/rows/")
                |> Async.RunSynchronously
                |> List.exactlyOne

            let image =
                match w.Storage.Download(scope, name) |> Async.RunSynchronously with
                | Ok bytes -> Text.Json.Nodes.JsonNode.Parse(Text.Encoding.UTF8.GetString bytes).AsArray()
                | Error e -> failtestf "download: %s" e

            for node in image do
                node.AsObject().Remove "WrittenBy" |> ignore

            w.Storage.Upload(scope, name, Text.Encoding.UTF8.GetBytes(image.ToJsonString()))
            |> Async.RunSynchronously
            |> ignore

            let october: TemporalExtent =
                period
                    (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
                    (DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc))
                    (Some "2026-10")

            match
                w.Writer.OpenRun(
                    w.Scope,
                    "sku-sales",
                    options = (FactTableRunOptions.none |> FactTableRunOptions.forSlice october)
                )
                |> Async.RunSynchronously
            with
            | Error(FactTableRunOptionsRefused(tableId, reason)) ->
                Expect.equal tableId "sku-sales" "names the table"
                Expect.stringContains reason "stored before rows were attributed" "says why"
                Expect.stringContains reason "--attribute-delegate-rows" "and names the remedy"
            | other -> failtestf "expected FactTableRunOptionsRefused, got %A" other

            match w.Writer.Runs(w.Scope, "sku-sales") |> Async.RunSynchronously with
            | Ok runs -> Expect.hasLength runs 1 "no run was opened"
            | Error e -> failtestf "runs: %s" (FactTableWriteError.describe e)

            // The unattributed rows still read under the run whose image they are.
            Expect.equal (point w "revenue" [ "zeta"; "z1" ] |> List.map valueOf) [ 5m ] "read as before"

            // And a whole-table run, which carries nothing, is taken.
            match commitWith w FactTableRunOptions.none [ row "acme" "a1" 12m ] with
            | Ok _ -> ()
            | Error e -> failtestf "a whole-table run: %s" (FactTableWriteError.describe e)
        }

        test "a run recorded before the record kept its options mints under the method kept beside it" {
            // No refresh at commit, so nothing reads the run's options before
            // the record is rewritten below.
            let w = delegatedWorldWith FactTableHistoryMode.Replace false
            let method = DeclaredMethod.create "sales.derive" "v1"

            match
                commitWith w (FactTableRunOptions.none |> FactTableRunOptions.withMethod method) [ row "acme" "a1" 10m ]
            with
            | Ok _ -> ()
            | Error e -> failtestf "commit: %s" (FactTableWriteError.describe e)

            // Rewrite the committed record in the pre-options shape (no
            // Options, no RecordVersion) and keep its method beside it, as a
            // run committed by an earlier release left them.
            let scope = w.Scope.ScopeId

            let records =
                w.Storage.List(scope, "_delegate-tables/runs/") |> Async.RunSynchronously

            let name = records |> List.exactlyOne

            let record =
                match w.Storage.Download(scope, name) |> Async.RunSynchronously with
                | Ok bytes -> Text.Encoding.UTF8.GetString bytes
                | Error e -> failtestf "download: %s" e

            let doc = Text.Json.Nodes.JsonNode.Parse(record).AsObject()
            doc.Remove "Options" |> ignore
            doc.Remove "RecordVersion" |> ignore
            let id = doc["RunId"].GetValue<string>()

            w.Storage.Upload(scope, name, Text.Encoding.UTF8.GetBytes(doc.ToJsonString()))
            |> Async.RunSynchronously
            |> ignore

            w.Storage.Upload(
                scope,
                sprintf "_delegate-tables/methods/%s.json" id,
                Text.Encoding.UTF8.GetBytes(
                    Text.Json.JsonSerializer.Serialize(method, ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options)
                )
            )
            |> Async.RunSynchronously
            |> ignore

            match w.Writer.Runs(w.Scope, "sku-sales") |> Async.RunSynchronously with
            | Ok [ legacy ] ->
                Expect.equal legacy.Options RunOptions.empty "the old record reads with no options"
                Expect.equal legacy.RecordVersion 0 "and says it predates them"
            | other -> failtestf "expected the one run, got %A" other

            let fact = point w "revenue" [ "acme"; "a1" ] |> List.exactlyOne

            Expect.equal
                (DeclaredMethod.ofEvidence fact.Evidence)
                (Some method)
                "its rows are minted under the kept method"
        }
    ]

// ─── The disclosure-taint index through the delegate ─────────────────

/// The 1093 index law over the delegated store: a check composed with the
/// delegate reads the index, and the index is the one rebuilt from the
/// delegate's own whole-scope listing.
let private taintIndexContractTests =
    ToolUp.Platform.Tests.Contracts.IDisclosureTaintIndexSourceContract.tests "DelegatedFactStore" (fun () ->
        let w = delegatedWorld FactTableHistoryMode.AppendByRun

        {
            Source = w.Store :?> IDisclosureTaintIndexSource
            Store = w.Store
            ScopeA = newScope ()
            ScopeB = newScope ()
            Rebuilds = None
        })

let private taintIndexTests =
    testList "the disclosure-taint index passes through the delegate" [

        test "the composed delegate offers the index, so the disclosure gate never lists the scope through it" {
            let w = delegatedWorld FactTableHistoryMode.Replace

            Expect.isTrue
                (box w.Store :? IDisclosureTaintIndexSource)
                "the gate's type test finds the index on the composed store"
        }

        testCaseAsync "a fact the delegate mints is a node of the index, which equals the index rebuilt from the store"
        <| async {
            let w = delegatedWorld FactTableHistoryMode.Replace
            commit w [ row "acme" "a1" 10m ] |> ignore
            let minted = point w "revenue" [ "acme"; "a1" ] |> List.exactlyOne

            let! index = (w.Store :?> IDisclosureTaintIndexSource).ReadTaintIndex w.Scope

            let! all =
                w.Store.Query(
                    w.Scope,
                    {
                        FactQuery.all with
                            IncludeSuperseded = true
                    }
                )
                |> TestScope.ok

            Expect.equal index (DisclosureTaintIndex.ofFacts all) "the index is the store's own"
            Expect.isSome (DisclosureTaintIndex.tryNode minted.FactId index) "and holds the minted fact"
        }
    ]

/// Every Phase 889 case.
/// The `IFactStore` contract pack, its write-plan law among it, over the
/// delegated store: a write through the decorator is the inner store's plan.
let private contractTests =
    ToolUp.Platform.Tests.Contracts.IFactStoreContract.tests "DelegatedFactStore" (fun () ->
        let w = delegatedWorld FactTableHistoryMode.AppendByRun
        w.Store, newScope (), newScope ())

/// The read-fault law over the delegated store: a table that cannot be read
/// answers `StorageFault` on the point and population doors, and a quote or
/// an inner read that cannot be read does too — never a shorter answer, and
/// never a refusal fact standing in for the fault.
let private readFaultTests =
    ToolUp.Platform.Tests.Contracts.IFactStoreContract.readFaultTests "DelegatedFactStore" (fun () ->
        let storage =
            ToolUp.Platform.Tests.Contracts.IFactStoreContract.FaultableBlobStorage(InMemoryBlobStorage())

        let w = delegatedWorldOver storage FactTableHistoryMode.AppendByRun true
        commit w [ row "acme" "a1" 10m; row "zeta" "z1" 5m ] |> ignore

        {
            ToolUp.Platform.Tests.Contracts.IFactStoreContract.Executor = w.Store
            InScope = w.Scope.ScopeId
            Fault = storage.Fault
            Point =
                Some(
                    FactQuery.forSubjectMetric
                        {
                            Hierarchy = "products"
                            Path = [ "acme"; "a1" ]
                        }
                        (MetricRef "revenue")
                )
            Population =
                Some {
                    PopulationQuery.create (MetricRef "revenue") "products" with
                        Ordering = Descending
                }
        })

// ─── 12. A fact the store cannot chain ───────────────────────────────

open ToolUp.Platform.Narrative

/// The inner store with some of its facts put off their lineage, as a
/// PostgreSQL row whose lineage key is damaged or misfiled reads: each
/// still reads by id, and its chain answers empty. A chain read of a
/// faulting id faults.
type private OffLineage(inner: IFactStore) =
    let damaged = Collections.Concurrent.ConcurrentDictionary<string, bool>()
    let faulting = Collections.Concurrent.ConcurrentDictionary<string, bool>()

    member _.Damage(factId: string) = damaged[factId] <- true
    member _.Fault(factId: string) = faulting[factId] <- true

    interface IFactStore with
        member _.Assert(scope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = inner.Get(scope, factId)
        member _.Query(scope, q) = inner.Query(scope, q)
        member _.QueryWithCompetition(scope, q) = inner.QueryWithCompetition(scope, q)

        member _.QuerySupersessionChain(scope, factId) =
            if faulting.ContainsKey factId then
                async.Return(Error(FactStoreError.StorageFault("supersession chain", "the lineage is unreachable")))
            elif damaged.ContainsKey factId then
                async.Return(Ok [])
            else
                inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, q) = inner.QueryPopulation(scope, q)

/// The delegated decorator over `inner`, in `scopeId`, writing its tables to
/// `storage`.
let private delegatedOver
    (inner: IFactStore)
    (storage: IBlobStorage)
    (events: IEventStore)
    (clock: unit -> DateTime)
    (history: FactTableHistoryMode)
    (scopeId: string)
    : World =
    let tables = tablesFor history DelegateFact.Destination

    let delegates =
        match DelegateFacts.resolve tables (Some registry) [ "sku-sales" ] with
        | Ok ds -> ds
        | Error e -> failtestf "resolve: %s" e

    let delegated =
        DelegatedFactStore.create inner storage delegates (Some registry) clock

    let composed = delegated :> IFactStore

    {
        Writer =
            DelegatedFactStore.writer
                None
                storage
                events
                tables
                (Some registry)
                delegates
                (fun () -> Some composed)
                clock
        Store = composed
        Inner = inner
        Delegated = Some delegated
        Events = events
        Storage = storage
        Scope = TestScope.resolved scopeId
    }

/// A delegated world whose inner store can put a fact off its lineage:
/// `Inner` is that store, so it is the same fact tier without the
/// decorator.
let private pairedWorld (history: FactTableHistoryMode) : World * OffLineage =
    let clock = tickingClock ()
    let storage = InMemoryBlobStorage() :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let offLineage =
        OffLineage(BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock)

    delegatedOver offLineage storage events clock history (newScope ()), offLineage

let private visitsDraft (store: string) (value: decimal) : FactDraft = {
    Subject = {
        Hierarchy = "stores"
        Path = [ store ]
    }
    Metric = MetricRef "visits"
    Value = scalar value
    Period = september
    Method = HumanAsserted "analyst"
    Evidence = {
        ResultRef = None
        InputHashes = []
        TriggerRef = None
    }
    Confidence = None
    Disclosure = Surfaceable
}

let private assertedIn (store: IFactStore) (scope: ResolvedScope) (draft: FactDraft) : Fact =
    match store.Assert(scope, draft) |> Async.RunSynchronously with
    | Ok fact -> fact
    | Error e -> failtestf "assert: %s" (FactStoreError.describe e)

/// The ids of a fact's supersession chain, or the fault reading it.
let private chainOf (store: IFactStore) (scope: ResolvedScope) (factId: string) =
    store.QuerySupersessionChain(scope, factId)
    |> Async.RunSynchronously
    |> Result.map (List.map _.FactId)

/// What the narrative grounding gate makes of one citation of `factId`
/// stating `stated`, read through `store`: `Ok ()` when it grounds, else
/// the reasons it is refused.
let private groundingOf (store: IFactStore) (events: IEventStore) (scope: ResolvedScope) (factId: string) stated =
    let issuer =
        { new IGroundingCertificateIssuer with
            member _.Issue(_, _, _, _) = async { return failwith "no certificate is issued here" }
        }

    let gate =
        FactNarrativeGroundingGate.create store (FactDisclosureGate.create store events) None [] issuer

    let document: NarrativeDocument = {
        Title = "Summary"
        Subtitle = None
        Sections = [
            {
                Id = "summary"
                Heading = "Summary"
                Subheading = None
                Elements = [
                    NarrativeElement.Paragraph [ InlineSpan.Metric("Figure", stated, Some factId) ]
                ]
            }
        ]
        Provenance = None
        Lang = None
        CanonicalUrl = None
    }

    match
        gate.Check(scope, "reader", FactNarrativePublication, document)
        |> Async.RunSynchronously
    with
    | Grounded _ -> Ok()
    | Ungrounded offences -> Error(offences |> List.map _.Reason)

/// The stated form of a fact's value, as the gate renders it without a
/// registry.
let private statedOf (f: Fact) = FactRendering.renderFor None f.Value

/// A fact the delegated tables hold only as a recorded quote: a value of a
/// run that is no longer current, never read while it was.
let private recordedQuote (w: World) : Fact =
    let _, first = commit w [ row "acme" "a1" 10m ]
    commit w [ row "acme" "a1" 30m ] |> ignore

    w.Store.Query(
        w.Scope,
        FactQuery.forSubjectMetric
            {
                Hierarchy = "products"
                Path = [ "acme"; "a1" ]
            }
            (MetricRef "revenue")
        |> FactQuery.asOf (first.Watermark.CommittedAt.AddTicks 1L)
    )
    |> TestScope.ok
    |> Async.RunSynchronously
    |> List.exactlyOne

let private quoteName (factId: string) =
    sprintf "_delegate-tables/quotes/%s.json" factId

let private unchainableTests =
    testList "a fact the store cannot chain" [
        test
            "outside the delegated tables, a chain and a grounding verdict are the store's own, the damaged row included" {
            let w, offLineage = pairedWorld FactTableHistoryMode.AppendByRun
            commit w [ row "acme" "a1" 10m ] |> ignore
            let first = assertedIn w.Store w.Scope (visitsDraft "north" 17m)
            let head = assertedIn w.Store w.Scope (visitsDraft "north" 18m)
            let damaged = assertedIn w.Store w.Scope (visitsDraft "south" 5m)
            offLineage.Damage damaged.FactId
            let missing = String('f', 64)

            for factId, stated in [ first.FactId, "17"; head.FactId, "18"; damaged.FactId, "5"; missing, "5" ] do
                Expect.equal
                    (chainOf w.Store w.Scope factId)
                    (chainOf w.Inner w.Scope factId)
                    (sprintf "the chain of %s is the inner store's" factId)

                Expect.equal
                    (groundingOf w.Store w.Events w.Scope factId stated)
                    (groundingOf w.Inner w.Events w.Scope factId stated)
                    (sprintf "the verdict on %s is the inner store's" factId)

            Expect.equal (chainOf w.Store w.Scope damaged.FactId) (Ok []) "a row off its lineage chains to nothing"

            Expect.equal
                (groundingOf w.Store w.Events w.Scope damaged.FactId "5")
                (Error [ UnresolvedReference damaged.FactId ])
                "and a citation of it is refused, not grounded as current"

            Expect.equal
                (groundingOf w.Store w.Events w.Scope first.FactId "17")
                (Error [ SupersededReference(first.FactId, Some head.FactId) ])
                "ordinary supersession is refused as before"
        }

        test "a fact the default writer minted before its table was delegated is chained by the inner store" {
            let clock = tickingClock ()
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let scopeId = newScope ()

            let offLineage =
                OffLineage(BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock)

            let before = {
                Writer =
                    DefaultFactTableWriter.createWithClock
                        offLineage
                        storage
                        events
                        (tablesFor FactTableHistoryMode.AppendByRun DefaultFactTableWriter.Destination)
                        (Some registry)
                        clock
                Store = offLineage
                Inner = offLineage
                Delegated = None
                Events = events
                Storage = storage
                Scope = TestScope.resolved scopeId
            }

            let _, written = commit before [ row "acme" "a1" 10m; row "acme" "a2" 20m ]
            Expect.isGreaterThan written.FactsWritten 0 "the default writer minted facts"

            let minted =
                held before "revenue" |> List.find (fun f -> f.Subject.Path = [ "acme"; "a1" ])

            let w =
                delegatedOver offLineage storage events clock FactTableHistoryMode.AppendByRun scopeId

            Expect.equal (chainOf w.Store w.Scope minted.FactId) (Ok [ minted.FactId ]) "its own lineage"

            Expect.equal
                (groundingOf w.Store w.Events w.Scope minted.FactId (statedOf minted))
                (groundingOf w.Inner w.Events w.Scope minted.FactId (statedOf minted))
                "judged as the store without delegation judges it"

            offLineage.Damage minted.FactId
            Expect.equal (chainOf w.Store w.Scope minted.FactId) (Ok []) "off its lineage, it chains to nothing"

            Expect.equal
                (groundingOf w.Store w.Events w.Scope minted.FactId (statedOf minted))
                (Error [ UnresolvedReference minted.FactId ])
                "though its metric is delegated now, it is no quote of the tables"
        }

        test "a quote the delegated tables hold chains, grounds, and is refused once superseded" {
            let w, _ = pairedWorld FactTableHistoryMode.AppendByRun
            commit w [ row "acme" "a1" 10m ] |> ignore
            let quoted = point w "revenue" [ "acme"; "a1" ] |> List.exactlyOne
            Expect.equal (chainOf w.Store w.Scope quoted.FactId) (Ok [ quoted.FactId ]) "a chain of one"
            Expect.equal (groundingOf w.Store w.Events w.Scope quoted.FactId "10") (Ok()) "grounded"

            commit w [ row "acme" "a1" 15m ] |> ignore
            let current = point w "revenue" [ "acme"; "a1" ] |> List.exactlyOne

            Expect.equal
                (groundingOf w.Store w.Events w.Scope quoted.FactId "10")
                (Error [ SupersededReference(quoted.FactId, Some current.FactId) ])
                "superseded by the next run, refused"
        }

        test "a quote recorded beside the log is the one fact an empty inner chain is answered with" {
            let w, _ = pairedWorld FactTableHistoryMode.AppendByRun
            let quote = recordedQuote w

            Expect.equal
                (w.Inner.Get(w.Scope, quote.FactId) |> TestScope.ok |> Async.RunSynchronously)
                None
                "the inner store does not hold it"

            Expect.equal (chainOf w.Inner w.Scope quote.FactId) (Ok []) "and cannot chain it"
            Expect.equal (chainOf w.Store w.Scope quote.FactId) (Ok [ quote.FactId ]) "the tables answer it"
            Expect.equal (groundingOf w.Store w.Events w.Scope quote.FactId "10") (Ok()) "and it grounds, as before"

            let other = TestScope.resolved (newScope ())
            Expect.equal (chainOf w.Store other quote.FactId) (Ok []) "another scope holds no quote of it (GP 4)"

            Expect.equal
                (groundingOf w.Store w.Events other quote.FactId "10")
                (Error [ UnresolvedReference quote.FactId ])
                "and refuses a citation of it"
        }

        test "a quote whose record is gone is unresolved, and one whose record cannot be read is a fault" {
            let w, _ = pairedWorld FactTableHistoryMode.AppendByRun
            let gone = recordedQuote w
            let scopeId = w.Scope.ScopeId

            w.Storage.Delete(scopeId, quoteName gone.FactId)
            |> Async.RunSynchronously
            |> Result.mapError failtest
            |> ignore

            Expect.equal (chainOf w.Store w.Scope gone.FactId) (Ok []) "no record, no chain"

            Expect.equal
                (groundingOf w.Store w.Events w.Scope gone.FactId "10")
                (Error [ UnresolvedReference gone.FactId ])
                "and no citation of it grounds"

            let w, _ = pairedWorld FactTableHistoryMode.AppendByRun
            let unreadable = recordedQuote w

            w.Storage.Upload(w.Scope.ScopeId, quoteName unreadable.FactId, Text.Encoding.UTF8.GetBytes "not a fact")
            |> Async.RunSynchronously
            |> Result.mapError failtest
            |> ignore

            match chainOf w.Store w.Scope unreadable.FactId with
            | Error(FactStoreError.IntegrityFault(factId, _)) ->
                Expect.equal factId unreadable.FactId "the fault names it"
            | Error(FactStoreError.StorageFault _) -> ()
            | other -> failtestf "an unreadable quote is a fault, got %A" other

            match
                async { return groundingOf w.Store w.Events w.Scope unreadable.FactId "10" }
                |> Async.Catch
                |> Async.RunSynchronously
            with
            | Choice1Of2(Ok()) -> failtest "an unreadable quote must never ground as current"
            | _ -> ()
        }

        test "a fault reading the inner chain is the fault, never an empty chain or a quote" {
            let w, offLineage = pairedWorld FactTableHistoryMode.AppendByRun
            let ordinary = assertedIn w.Store w.Scope (visitsDraft "north" 17m)
            let quote = recordedQuote w
            offLineage.Fault ordinary.FactId
            offLineage.Fault quote.FactId

            for factId in [ ordinary.FactId; quote.FactId ] do
                match chainOf w.Store w.Scope factId with
                | Error(FactStoreError.StorageFault _) -> ()
                | other -> failtestf "the inner fault must be answered as itself, got %A" other
        }
    ]

// ─── 13. The migration task behind the delegated store ───────────────

/// A composition of the fact tier over the in-memory blob store, with
/// `knobs` applied after the fact tier, the delegated tables and the
/// migration task composed.
let private migrationComposition (knobs: ServerApp -> ServerApp) (delegated: bool) =
    let storage = InMemoryBlobStorage() :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let app =
        enabledApp ()
        |> FactsCompose.withOptions FactsComposeOptions.defaults
        |> knobs
        |> (if delegated then
                FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        DelegateFacts = [ "sku-sales" ]
                }
            else
                id)
        |> ToolUp.FactStores.Postgres.FactStoreMigrationCompose.withFactsMigrateTask

    let services = ServiceCollection() :> IServiceCollection
    services.AddSingleton<IBlobStorage>(storage) |> ignore
    services.AddSingleton<IEventStore>(events) |> ignore
    services.AddSingleton<IMetricRegistry>(registry) |> ignore

    services.AddSingleton<IFactTableRegistry>(tablesFor FactTableHistoryMode.AppendByRun DelegateFact.Destination)
    |> ignore

    match ServerApp.serviceConfig app with
    | Some configure -> configure services |> ignore
    | None -> failtest "the fact tier must be registered"

    services.BuildServiceProvider() :> IServiceProvider, storage, events

let private migrate (sp: IServiceProvider) (args: string list) =
    ToolUp.FactStores.Postgres.FactsMigrateTask.runComposed sp args
    |> Async.RunSynchronously

let private migrationTests =
    testList "facts-migrate behind the delegated store" [
        test "over the blob store only, --ids moves the blob store's ids and says no PostgreSQL store is composed" {
            let sp, _, _ = migrationComposition id true
            Expect.isTrue (sp.GetRequiredService<IFactStore>() :? DelegatedFactStore) "the store is decorated"
            let text, code = migrate sp [ "--scope"; newScope (); "--ids" ]
            Expect.equal code 0 text
            Expect.stringContains text "no Postgres fact store is composed" "it says so"
        }

        test "a PostgreSQL store composed and then replaced is named, and nothing runs as if it had looked" {
            let replacement =
                BlobFactStore.create (InMemoryBlobStorage()) (InMemoryEventStore.InMemoryEventStore())

            let sp, _, _ =
                migrationComposition
                    (ToolUp.FactStores.Postgres.PostgresFactStoreCompose.withPostgresFactStore
                        "Host=unreachable.invalid;Database=none"
                        ToolUp.FactStores.Postgres.PostgresFactStoreOptions.defaults
                     >> FactsCompose.withOptions {
                         FactsComposeOptions.defaults with
                             StoreImplementation = Some(FactStoreReplacement.create "test" (fun _ -> replacement))
                     })
                    true

            for args in [ [ "--dry-run" ]; [ "--ids" ]; [ "--ids"; "--dry-run" ]; [] ] do
                let text, code = migrate sp ([ "--scope"; newScope () ] @ args)
                Expect.equal code 2 (sprintf "%A: %s" args text)

                Expect.stringContains
                    text
                    "does not serve facts from it"
                    (sprintf "%A names the composed store it could not reach" args)
        }
    ]

// ─── 14. Live: delegated tables over the PostgreSQL store ────────────

[<Literal>]
let private LiveTable = "toolup_facts_delegated"

let private liveOptions: ToolUp.FactStores.Postgres.PostgresFactStoreOptions = {
    ToolUp.FactStores.Postgres.PostgresFactStoreOptions.defaults with
        Table = LiveTable
}

let private liveTests (conn: string) =
    let dataSource = Npgsql.NpgsqlDataSource.Create conn

    let rowsIn (scopeId: string) =
        use cmd =
            dataSource.CreateCommand(sprintf "SELECT count(*) FROM %s WHERE scope = @scope" LiveTable)

        cmd.Parameters.AddWithValue("scope", scopeId) |> ignore
        cmd.ExecuteScalar() :?> int64

    let composed (delegated: bool) =
        migrationComposition
            (ToolUp.FactStores.Postgres.PostgresFactStoreCompose.withPostgresFactStore conn liveOptions)
            delegated

    let seed (storage: IBlobStorage) (events: IEventStore) (scopeId: string) =
        let source = BlobFactStore.create storage events :> IFactStore

        match
            source.AssertBatch(
                TestScope.resolved scopeId,
                [ for i in 1..12 -> visitsDraft (sprintf "store-%02d" i) (decimal i) ]
            )
            |> Async.RunSynchronously
        with
        | Ok _ -> ()
        | Error e -> failtestf "seed: %s" (FactStoreError.describe e)

    // The report with its scope and its audit record's id taken out.
    let normalised (scopeId: string) (text: string) =
        Text.RegularExpressions.Regex.Replace(text.Replace(scopeId, "<scope>"), ", audit record [0-9a-fA-F-]+", "")

    testList "live over PostgreSQL" [
        test "a row off its lineage is not answered as current with delegated tables composed" {
            let clock = tickingClock ()
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let inner =
                ToolUp.FactStores.Postgres.PostgresFactStore.createWithDataSource
                    dataSource
                    liveOptions
                    events
                    (Some registry)
                    clock
                :> IFactStore

            let w =
                delegatedOver inner storage events clock FactTableHistoryMode.AppendByRun (newScope ())

            commit w [ row "acme" "a1" 10m ] |> ignore
            let damaged = assertedIn w.Store w.Scope (visitsDraft "south" 5m)

            use cmd =
                dataSource.CreateCommand(
                    sprintf "UPDATE %s SET lineage_hash = 'misfiled' WHERE scope = @scope AND fact_id = @id" LiveTable
                )

            cmd.Parameters.AddWithValue("scope", w.Scope.ScopeId) |> ignore
            cmd.Parameters.AddWithValue("id", damaged.FactId) |> ignore
            Expect.equal (cmd.ExecuteNonQuery()) 1 "the row is put off its lineage"

            Expect.equal (chainOf w.Inner w.Scope damaged.FactId) (Ok []) "the store alone chains it to nothing"
            Expect.equal (chainOf w.Store w.Scope damaged.FactId) (Ok []) "and so does the delegated store"

            Expect.equal
                (groundingOf w.Store w.Events w.Scope damaged.FactId "5")
                (groundingOf w.Inner w.Events w.Scope damaged.FactId "5")
                "the verdict is the store's own"

            Expect.equal
                (groundingOf w.Store w.Events w.Scope damaged.FactId "5")
                (Error [ UnresolvedReference damaged.FactId ])
                "a refusal"
        }

        test "the migration task reads, and moves, the PostgreSQL rows of a host that delegates tables" {
            let runOver (delegated: bool) =
                let sp, storage, events = composed delegated
                let scopeId = newScope ()
                seed storage events scopeId

                let dry, dryCode = migrate sp [ "--scope"; scopeId; "--dry-run" ]
                let rowsAfterDry = rowsIn scopeId
                let real, realCode = migrate sp [ "--scope"; scopeId ]
                let ids, idsCode = migrate sp [ "--scope"; scopeId; "--ids"; "--dry-run" ]

                (normalised scopeId dry, dryCode),
                rowsAfterDry,
                (normalised scopeId real, realCode),
                rowsIn scopeId,
                (normalised scopeId ids, idsCode)

            let (dry, dryCode), rowsAfterDry, (real, realCode), rows, (ids, idsCode) =
                runOver true

            Expect.equal dryCode 0 dry
            Expect.stringContains dry "would migrate" "the dry run reads the source and the table"
            Expect.equal rowsAfterDry 0L "and writes nothing"
            Expect.equal realCode 0 real
            Expect.stringContains real "verified" "the real run copies and verifies"
            Expect.equal rows 12L "every fact is a row"
            Expect.equal idsCode 0 ids
            Expect.stringContains ids "postgres" "the id migration reaches the table"
            Expect.isFalse (ids.Contains "no Postgres fact store is composed") "and does not say it is absent"

            Expect.equal
                (runOver true)
                (runOver false)
                "the same reports and rows as the same host without delegated tables"
        }
    ]

let private liveDelegatedTests =
    match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
    | null
    | "" -> testList "live over PostgreSQL" [ ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> () ]
    | conn -> liveTests conn

// ─── The coverage a head records ─────────────────────────────────────

/// Rewrite a delegated table's head as the release before the period index
/// wrote it: the head holds every period itself.
let private storeInPeriodsLayout (storage: IBlobStorage) (scopeId: string) (tableId: string) =
    let tables = DelegateTableStore(storage)

    let head =
        match tables.PeriodHead(scopeId, tableId) |> Async.RunSynchronously with
        | Ok(Some head) -> head
        | other -> failtestf "expected a table kept by period, got %A" other

    let entries =
        match head.Index with
        | Some root ->
            match
                tables.IndexedEntries(
                    scopeId,
                    tableId,
                    {
                        Root = root
                        Digest = head.Current.Run.Watermark.ContentDigest
                        Undone = []
                    },
                    None
                )
                |> Async.RunSynchronously
            with
            | Ok entries -> entries
            | Error e -> failtestf "the table's periods: %s" (FactTableWriteError.describe e)
        | None -> failtest "expected a head naming its period index"

    match
        FactTableBlobIo.put storage scopeId (tables.PeriodHeadName tableId) {
            head with
                Index = None
                Periods = Some entries
        }
        |> Async.RunSynchronously
    with
    | Ok() -> ()
    | Error e -> failtestf "the head: %s" (FactTableWriteError.describe e)

let private coverageTests =
    let coverageOf (w: World) (q: PopulationQuery) =
        match w.Delegated with
        | Some store -> (store :> IFactCoverageRead).Coverage(w.Scope, q) |> Async.RunSynchronously
        | None -> failtest "a delegated world"

    let whole = {
        PopulationQuery.create (MetricRef "revenue") "products" with
            TopK = 1
            Ordering = Descending
    }

    // What the population read reports for the same query.
    let reported (w: World) (q: PopulationQuery) =
        match w.Store.QueryPopulation(w.Scope, q) |> Async.RunSynchronously with
        | Ok r -> Option.map2 (fun f t -> f, t) r.Stats.PeriodFrom r.Stats.PeriodTo
        | Error e -> failtestf "population: %s" (FactStoreError.describe e)

    let twoMonths (history: FactTableHistoryMode) =
        let w = delegatedWorld history
        commit w [ row "acme" "a1" 10m; row "zeta" "z1" 5m ] |> ignore

        match
            commitWith w (FactTableRunOptions.none |> FactTableRunOptions.forSlice october) [
                {
                    row "acme" "a1" 12m with
                        Period = october
                }
            ]
        with
        | Ok _ -> w
        | Error e -> failtestf "the October slice: %s" (FactTableWriteError.describe e)

    testList "the coverage a delegated table's head records" [
        for history in [ FactTableHistoryMode.AppendByRun; FactTableHistoryMode.Replace ] do
            test (sprintf "a head naming its period index answers the population's coverage (%A)" history) {
                let w = twoMonths history
                Expect.equal (coverageOf w whole) (Some(reported w whole)) "the population read's coverage"
                Expect.isSome (reported w whole) "September to October"
            }

            test (sprintf "a head holding its periods itself answers it too (%A)" history) {
                let w = twoMonths history
                storeInPeriodsLayout w.Storage w.Scope.ScopeId "sku-sales"
                Expect.equal (coverageOf w whole) (Some(reported w whole)) "the population read's coverage"
            }

        test "a table stored before its rows were kept by period is not answered from its head" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun
            commit w [ row "acme" "a1" 10m ] |> ignore
            storeInEarlierLayout w.Storage w.Scope.ScopeId "sku-sales"
            Expect.isNone (coverageOf w whole) "the population read answers"
        }

        test "a table that never committed covers nothing" {
            let w = delegatedWorld FactTableHistoryMode.AppendByRun
            Expect.equal (coverageOf w whole) (Some None) "empty"
            Expect.isNone (reported w whole) "as the population read reports it"
        }

        test
            "a column not every row holds a comparable value in, and every narrower read, is left to the population read" {
            let w = twoMonths FactTableHistoryMode.AppendByRun

            for label, q in
                [
                    "a categorical column",
                    {
                        whole with
                            Metric = MetricRef "segment"
                            Ordering = Ascending
                    }
                    "a prefix",
                    {
                        whole with
                            PathPrefix = Some [ "acme" ]
                    }
                    "a period",
                    {
                        whole with
                            PeriodOverlaps = Some october
                    }
                    "a value threshold",
                    {
                        whole with
                            Threshold = Some(AtLeast 11m)
                    }
                    "a past instant",
                    {
                        whole with
                            AsOf = Some(DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                    }
                    "another lineage",
                    {
                        whole with
                            Methods = OneMethod(Imported "cert:none")
                    }
                ] do
                Expect.isNone (coverageOf w q) label
        }
    ]

// ─── A store replaced after what decorates it ────────────────────────
//
// `withOptions` composes a replacement before the decorations of the same
// call, and a later call composes over the earlier one. A replacement in a
// later call would remove the decorated store from under the delegated
// tables and the coverage narrative, so the delegate writer would keep
// writing where no read looks. It is refused, naming what it would discard;
// the replacement first, then the decorations, composes and reads as before.

/// The composition's registrations over a substrate, the way the platform
/// hands them over: the app's own contributions applied to a collection that
/// already holds the storage, the events and the registries.
let private providerOf (storage: IBlobStorage) (events: IEventStore) (app: ServerApp) : IServiceProvider =
    let services = ServiceCollection() :> IServiceCollection
    services.AddSingleton<IBlobStorage>(storage) |> ignore
    services.AddSingleton<IEventStore>(events) |> ignore
    services.AddSingleton<IMetricRegistry>(registry) |> ignore

    services.AddSingleton<IFactTableRegistry>(tablesFor FactTableHistoryMode.Replace DelegateFact.Destination)
    |> ignore

    services.AddSingleton<ILogger>(ConsoleLogger.ConsoleLogger() :> ILogger)
    |> ignore

    match ServerApp.serviceConfig app with
    | Some configure -> configure services |> ignore
    | None -> failtest "the composition registers nothing"

    services.BuildServiceProvider() :> IServiceProvider

/// The world a composed provider serves: its writer and its store.
let private composedWorld (storage: IBlobStorage) (events: IEventStore) (inner: IFactStore) (sp: IServiceProvider) = {
    Writer = sp.GetRequiredService<IFactTableWriter>()
    Store = sp.GetRequiredService<IFactStore>()
    Inner = inner
    Delegated = ServiceComposition.tryService<DelegatedFactStore> sp
    Events = events
    Storage = storage
    Scope = TestScope.resolved (newScope ())
}

/// The refusal `compose` raises when its registrations are applied; a
/// composition that is not refused is published to and read back, and the
/// failure says what the read returned.
let private refusalOf (compose: IFactStore -> ServerApp) : CompositionRefusal =
    let storage = InMemoryBlobStorage() :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let replacement =
        BlobFactStore.createWithRegistryAndClock storage events (Some registry) (tickingClock ())

    match
        try
            Ok(providerOf storage events (compose replacement))
        with CompositionRefused refusal ->
            Error refusal
    with
    | Error refusal -> refusal
    | Ok sp ->
        if (ServiceComposition.tryService<IFactTableWriter> sp).IsNone then
            failtest "composed without a refusal, over a store the replacement discarded"

        let w = composedWorld storage events replacement sp
        commit w (population 50) |> ignore

        failtestf "composed without a refusal; the published table read back %d of 50 rows" (top w 3 id).Stats.FactCount

let private delegating (tables: string list) =
    FactsCompose.withOptions {
        FactsComposeOptions.defaults with
            DelegateFacts = tables
    }

let private replacingWith (backend: string) (store: IFactStore) =
    FactsCompose.withOptions {
        FactsComposeOptions.defaults with
            StoreImplementation = Some(FactStoreReplacement.create backend (fun _ -> store))
    }

let private expectReplacementRefused (refusal: CompositionRefusal) (names: string list) =
    match refusal with
    | CompositionRefusal.InvalidDeclaration(builder, reason) ->
        Expect.equal builder "FactsComposeOptions.StoreImplementation" "the replacement is the field refused"

        for name in names do
            Expect.stringContains reason name "the refusal names what the replacement would discard"

        Expect.stringContains reason "before" "and the order that works"
    | other -> failtestf "expected the replacement refused, got %A" other

/// A composition in the working order: published, read back whole, through
/// the composed store and through the walks a coherence sweep reads.
let private readsBack (compose: IFactStore -> ServerApp) =
    let storage = InMemoryBlobStorage() :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let replacement =
        BlobFactStore.createWithRegistryAndClock storage events (Some registry) (tickingClock ())

    let sp = providerOf storage events (compose replacement)
    let w = composedWorld storage events replacement sp
    let _, c = commit w (population 50)
    Expect.equal c.FactsWritten 0 "the delegate writer holds the table"
    Expect.equal (top w 3 id).Stats.FactCount 50 "the composed store reads what was published"

    let walks = sp.GetRequiredService<IDelegatedFactWalks>() :> IFactStore

    Expect.equal
        (top { w with Store = walks } 3 id).Stats.FactCount
        50
        "the store a coherence sweep reads is the composed one"

    Expect.equal (held w "revenue").Length 3 "the quoted rows are minted in the replacement"

#nowarn "44"

let private replacementOrderTests =
    testList "a store replaced after what decorates it" [
        test "delegation, then a replacement in a later call, is refused naming the tables" {
            refusalOf (fun store -> enabledApp () |> delegating [ "sku-sales" ] |> replacingWith "test" store)
            |> fun refusal -> expectReplacementRefused refusal [ "DelegateFacts"; "sku-sales" ]
        }

        test "a replacement, then delegation, composes and reads back as before" {
            readsBack (fun store -> enabledApp () |> replacingWith "test" store |> delegating [ "sku-sales" ])
        }

        test "a replacement and delegation in one record compose in the working order" {
            readsBack (fun store ->
                enabledApp ()
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        DelegateFacts = [ "sku-sales" ]
                        StoreImplementation = Some(FactStoreReplacement.create "test" (fun _ -> store))
                })
        }

        test "a replacement with the blob store's own backend name is refused the same" {
            refusalOf (fun store -> enabledApp () |> delegating [ "sku-sales" ] |> replacingWith "blob" store)
            |> fun refusal -> expectReplacementRefused refusal [ "sku-sales" ]
        }

        test "two replacements with nothing between them compose; the second is the store" {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let first =
                BlobFactStore.createWithRegistryAndClock storage events (Some registry) (tickingClock ())

            let second =
                BlobFactStore.createWithRegistryAndClock storage events (Some registry) (tickingClock ())

            let sp =
                enabledApp ()
                |> replacingWith "first" first
                |> replacingWith "second" second
                |> providerOf storage events

            Expect.isTrue
                (obj.ReferenceEquals(sp.GetRequiredService<IFactStore>(), second))
                "the later replacement is the composed store"
        }

        test "two replacements around a delegation: the second is refused" {
            refusalOf (fun store ->
                enabledApp ()
                |> replacingWith "first" store
                |> delegating [ "sku-sales" ]
                |> replacingWith "second" store)
            |> fun refusal -> expectReplacementRefused refusal [ "sku-sales" ]
        }

        test "two replacements, then delegation, compose and read back" {
            readsBack (fun store ->
                enabledApp ()
                |> replacingWith "first" store
                |> replacingWith "second" store
                |> delegating [ "sku-sales" ])
        }

        test "delegation in one call, then the same replacement and delegation in another, is refused" {
            refusalOf (fun store ->
                enabledApp ()
                |> delegating [ "sku-sales" ]
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        DelegateFacts = [ "sku-sales" ]
                        StoreImplementation = Some(FactStoreReplacement.create "test" (fun _ -> store))
                })
            |> fun refusal -> expectReplacementRefused refusal [ "sku-sales" ]
        }

        test "coverage narratives, then a replacement, is refused naming them" {
            refusalOf (fun store ->
                enabledApp ()
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        CoverageNarratives = Some(CoverageNarrative.CoverageNarrativeOptions.everyScope "reader")
                }
                |> replacingWith "test" store)
            |> fun refusal -> expectReplacementRefused refusal [ "CoverageNarratives" ]
        }

        test "a replacement, then coverage narratives, decorates the replacement" {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let store =
                BlobFactStore.createWithRegistryAndClock storage events (Some registry) (tickingClock ())

            let sp =
                enabledApp ()
                |> replacingWith "test" store
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        CoverageNarratives = Some(CoverageNarrative.CoverageNarrativeOptions.everyScope "reader")
                }
                |> providerOf storage events

            Expect.isFalse
                (obj.ReferenceEquals(sp.GetRequiredService<IFactStore>(), store))
                "the composed store is the decorator over the replacement"
        }

        test "a host that delegates nothing replaces its store exactly as before" {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

            let store =
                BlobFactStore.createWithRegistryAndClock storage events (Some registry) (tickingClock ())

            let sp =
                enabledApp ()
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        FactTableWriter = true
                }
                |> replacingWith "test" store
                |> providerOf storage events

            Expect.isTrue
                (obj.ReferenceEquals(sp.GetRequiredService<IFactStore>(), store))
                "the replacement is the store"
        }

        test "the composition's other refusals are unchanged" {
            Expect.throwsT<CompositionRefused>
                (fun () ->
                    enabledApp ()
                    |> FactsCompose.withOptions {
                        FactsComposeOptions.defaults with
                            ForecastFacts = true
                    }
                    |> ignore)
                "ForecastFacts without NarrativeForecasts is still refused at once"
        }

        test "the obsolete builders: delegation then replacement is refused" {
            refusalOf (fun store ->
                enabledApp ()
                |> FactsCompose.withDelegateFacts [ "sku-sales" ]
                |> FactsCompose.withFactStoreImplementation "test" (fun _ -> store))
            |> fun refusal -> expectReplacementRefused refusal [ "sku-sales" ]
        }

        test "the obsolete builders: replacement then delegation reads back" {
            readsBack (fun store ->
                enabledApp ()
                |> FactsCompose.withFactStoreImplementation "test" (fun _ -> store)
                |> FactsCompose.withDelegateFacts [ "sku-sales" ])
        }
    ]

#warnon "44"

/// Runs `f` on the pool with a time limit, so a composition that hangs at
/// first resolution fails the test instead of the pack.
let private withinTime (label: string) (f: unit -> 'T) : 'T =
    let task = Threading.Tasks.Task.Run(fun () -> f ())

    let finished =
        try
            task.Wait(TimeSpan.FromSeconds 30.0)
        with :? AggregateException as e ->
            Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw()
            false

    if finished then
        task.Result
    else
        failtestf "%s did not finish in 30 s: the composition hangs at first resolution" label

let private expectDelegationRefused (refusal: CompositionRefusal) (names: string list) =
    match refusal with
    | CompositionRefusal.InvalidDeclaration(builder, reason) ->
        Expect.equal builder "FactsComposeOptions.DelegateFacts" "the second delegation is the field refused"

        for name in names do
            Expect.stringContains reason name "the refusal names both sets of tables"

        Expect.stringContains reason "one list" "and the fix"
    | other -> failtestf "expected the second delegation refused, got %A" other

let private coverage =
    FactsCompose.withOptions {
        FactsComposeOptions.defaults with
            CoverageNarratives = Some(CoverageNarrative.CoverageNarrativeOptions.everyScope "reader")
    }

#nowarn "44"

let private delegationTwiceTests =
    testList "DelegateFacts declared in two calls" [
        test "two calls with different tables are refused, naming both" {
            withinTime "different tables" (fun () ->
                refusalOf (fun store ->
                    enabledApp ()
                    |> replacingWith "test" store
                    |> delegating [ "sku-sales" ]
                    |> delegating [ "other-sales" ]))
            |> fun refusal -> expectDelegationRefused refusal [ "sku-sales"; "other-sales" ]
        }

        test "two calls with the same table are refused" {
            withinTime "the same table" (fun () ->
                refusalOf (fun store ->
                    enabledApp ()
                    |> replacingWith "test" store
                    |> delegating [ "sku-sales" ]
                    |> delegating [ "sku-sales" ]))
            |> fun refusal -> expectDelegationRefused refusal [ "sku-sales" ]
        }

        test "two calls with no replacement before them are refused" {
            withinTime "no replacement" (fun () ->
                refusalOf (fun _ -> enabledApp () |> delegating [ "sku-sales" ] |> delegating [ "other-sales" ]))
            |> fun refusal -> expectDelegationRefused refusal [ "sku-sales"; "other-sales" ]
        }

        test "the obsolete builder twice is refused" {
            withinTime "the obsolete builder twice" (fun () ->
                refusalOf (fun store ->
                    enabledApp ()
                    |> FactsCompose.withFactStoreImplementation "test" (fun _ -> store)
                    |> FactsCompose.withDelegateFacts [ "sku-sales" ]
                    |> FactsCompose.withDelegateFacts [ "other-sales" ]))
            |> fun refusal -> expectDelegationRefused refusal [ "sku-sales"; "other-sales" ]
        }

        test "one list in one call composes and reads back" {
            withinTime "one list" (fun () ->
                readsBack (fun store -> enabledApp () |> replacingWith "test" store |> delegating [ "sku-sales" ]))
        }

        test "coverage narratives between two delegations: the second delegation is refused" {
            withinTime "coverage between delegations" (fun () ->
                refusalOf (fun store ->
                    enabledApp ()
                    |> replacingWith "test" store
                    |> delegating [ "sku-sales" ]
                    |> coverage
                    |> delegating [ "other-sales" ]))
            |> fun refusal -> expectDelegationRefused refusal [ "sku-sales"; "other-sales" ]
        }

        test "delegation, then coverage narratives, composes and reads back" {
            withinTime "delegation then coverage" (fun () ->
                readsBack (fun store ->
                    enabledApp ()
                    |> replacingWith "test" store
                    |> delegating [ "sku-sales" ]
                    |> coverage))
        }

        test "coverage narratives declared twice resolve without hanging" {
            withinTime "coverage twice" (fun () ->
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

                let store =
                    BlobFactStore.createWithRegistryAndClock storage events (Some registry) (tickingClock ())

                let sp =
                    enabledApp ()
                    |> replacingWith "test" store
                    |> coverage
                    |> coverage
                    |> providerOf storage events

                Expect.isFalse
                    (obj.ReferenceEquals(sp.GetRequiredService<IFactStore>(), store))
                    "the composed store is a decorator over the replacement")
        }
    ]

#warnon "44"

/// The PostgreSQL companion's composer in both orders, live. One Pending case
/// without `TOOLUP_TEST_POSTGRES`, never Failed.
let private livePostgresReplacementOrderTests =
    let name = "a store replaced after what decorates it, over PostgreSQL (live)"

    match Environment.GetEnvironmentVariable "TOOLUP_TEST_POSTGRES" with
    | null
    | "" -> testList name [ ptestCase "skipped — TOOLUP_TEST_POSTGRES not set" <| fun _ -> () ]
    | conn ->
        let options = {
            ToolUp.FactStores.Postgres.PostgresFactStoreOptions.defaults with
                Table = "toolup_facts_delegate_order"
        }

        let withPostgres =
            ToolUp.FactStores.Postgres.PostgresFactStoreCompose.withPostgresFactStore conn options

        testList name [
            test "the root's delegation, then the composer, is refused before any connection" {
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

                let refused =
                    try
                        enabledApp ()
                        |> delegating [ "sku-sales" ]
                        |> withPostgres
                        |> providerOf storage events
                        |> fun sp ->
                            let w = composedWorld storage events (sp.GetRequiredService<IFactStore>()) sp
                            commit w (population 50) |> ignore

                            failtestf
                                "composed without a refusal; the published table read back %d of 50 rows"
                                (top w 3 id).Stats.FactCount
                    with CompositionRefused refusal ->
                        refusal

                expectReplacementRefused refused [ "sku-sales"; "withPostgresFactStore" ]
            }

            test "the composer, then the root's delegation, publishes and reads back from PostgreSQL" {
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

                let sp =
                    enabledApp ()
                    |> withPostgres
                    |> delegating [ "sku-sales" ]
                    |> providerOf storage events

                let w = composedWorld storage events (sp.GetRequiredService<IFactStore>()) sp
                let _, c = commit w (population 50)
                Expect.equal c.FactsWritten 0 "the delegate writer holds the table"
                Expect.equal (top w 3 id).Stats.FactCount 50 "the composed store reads what was published"

                Expect.equal
                    (top
                        {
                            w with
                                Store = sp.GetRequiredService<IDelegatedFactWalks>() :> IFactStore
                        }
                        3
                        id)
                        .Stats.FactCount
                    50
                    "the store a coherence sweep reads is the composed one"
            }
        ]

let tests =
    testList "Phase 889 — delegate facts" [
        contractTests
        readFaultTests
        equivalenceTests
        quotedOnlyTests
        quotingTests
        historyTests
        refreshTests
        walkTests
        compositionTests
        importedTests
        importedMethodTests
        orphanSweepTests
        boundedCacheTests
        runOptionsTests
        periodLayoutTests
        taintIndexContractTests
        taintIndexTests
        unchainableTests
        migrationTests
        liveDelegatedTests
        coverageTests
        replacementOrderTests
        livePostgresReplacementOrderTests
        delegationTwiceTests
    ]