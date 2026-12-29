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
open ToolUp.Platform.Narrative
open ToolUp.Platform.Tests.InProcess.DelegateFactHarness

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

        test "a figure the default writer stored before its table was delegated is judged as it is stored" {
            let taint =
                DisclosureTaintConfig.ofLists [
                    {
                        PolicyRef = "licensed"
                        Mode = TaintPropagating
                        PermitSurfaces = []
                        ContributorScope = None
                    }
                ] []

            let source = "sha256:" + String('b', 64)

            for name, inputs, expected in
                [
                    "from nothing restricted", [], FactDisclosable
                    "from a restricted input", [ source ], FactNotDisclosable "licensed"
                ] do
                let clock = tickingClock ()
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let before = plainWorldOf storage (skuTable FactTableHistoryMode.AppendByRun)

                assertedIn before.Inner before.Scope {
                    visitsDraft "north" 1m with
                        Value = Series(HostKey source, None)
                        Disclosure = Restricted "licensed"
                }
                |> ignore

                commitUnder (FactTableRunOptions.none |> FactTableRunOptions.withInputs inputs) before [
                    row "acme" "a1" 10m
                    row "acme" "a2" 20m
                ]
                |> ignore

                let minted =
                    held before "revenue" |> List.filter (fun f -> f.Subject.Path.Length = 2)

                Expect.hasLength minted 2 "the default writer minted a fact a row"

                let w =
                    delegatedOver
                        before.Inner
                        storage
                        before.Events
                        clock
                        FactTableHistoryMode.AppendByRun
                        before.Scope.ScopeId

                let judged () =
                    let gate = FactDisclosureGate(w.Store, w.Events, taint = taint)
                    let ids = minted |> List.map _.FactId

                    let rows =
                        minted
                        |> List.map (fun fact -> {
                            HeldFactRow.ofFact fact with
                                Derivation =
                                    FigureDerivation.Place {
                                        Subject = fact.Subject
                                        PeriodFrom = Instant.toDateTime fact.Period.From
                                        PeriodTo = Instant.toDateTime fact.Period.To
                                    }
                        })

                    let byId =
                        (gate :> IFactDisclosureGate).Check(w.Scope, "reader", FactBrowse, ids)
                        |> Async.RunSynchronously

                    let byRow =
                        (gate :> IHeldFactRowDisclosureGate)
                            .CheckHeldRows(w.Scope, "reader", FactBrowse, rows |> List.map _.FactId, rows)
                        |> Async.RunSynchronously

                    Map.toList byId |> List.map snd, Map.toList byRow |> List.map snd

                let byId, byRow = judged ()
                Expect.equal byId [ expected; expected ] $"{name}, by id"
                Expect.equal byRow [ expected; expected ] $"{name}, as a row"

                commit w [ row "acme" "a1" 11m; row "acme" "a2" 21m ] |> ignore
                let byId, byRow = judged ()
                Expect.equal byId [ expected; expected ] $"{name}, by id, once the table has a run of its own"
                Expect.equal byRow [ expected; expected ] $"{name}, as a row read before that run"

                for run in minted |> List.choose _.Evidence.TriggerRef |> List.distinct do
                    let runId = run.Substring(run.IndexOf '/' + 1)

                    storage.Delete(w.Scope.ScopeId, $"_fact-tables/runs/{runId}.json")
                    |> Async.RunSynchronously
                    |> ignore

                Expect.allEqual
                    (fst (judged ()))
                    (FactNotDisclosable DisclosureStages.UnknownDerivationRef)
                    $"{name}, where nothing says which writer ran it"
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

let private replacingWith (backend: string) (store: IFactStore) =
    FactsCompose.withOptions {
        FactsComposeOptions.defaults with
            StoreImplementation = Some(FactStoreReplacement.create backend (fun _ -> store))
    }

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

// ─── 13. The class read of a table no delegate holds ─────────────────

/// An inner store offering the grouped read by classification, answered by
/// `answer`, and a bucketed read answered by `buckets`; every other read is
/// `inner`'s.
type private ClassReads
    (
        inner: IFactStore,
        answer: MetricRef list -> Async<FactBucketClassGroup list option>,
        buckets: MetricRef list -> Async<(MetricRef * FactBucketRow list) list option>
    ) =
    let asked = ResizeArray<string * FactQuery * MetricRef list * FactBucketGrouping>()

    /// Each grouped read by classification asked, as it was put.
    member _.Asked = List.ofSeq asked

    interface IFactBucketClassRead with
        member _.QueryBucketClasses(scope, query, metrics, grouping) =
            asked.Add((scope.ScopeId, query, metrics, grouping))
            answer metrics

    interface IFactBucketRowRead with
        member _.QueryBucketRows(_, _, metrics, _) = buckets metrics

    interface IFactStore with
        member _.Assert(scope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = inner.Get(scope, factId)
        member _.Query(scope, q) = inner.Query(scope, q)
        member _.QueryWithCompetition(scope, q) = inner.QueryWithCompetition(scope, q)

        member _.QuerySupersessionChain(scope, factId) =
            inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, q) = inner.QueryPopulation(scope, q)

/// `inner` offering its facts as rows, summed into buckets, and classified,
/// each read built on the one before: a store with the class read and no
/// database. Its classes are the groups the contract derives from its
/// buckets, so it stands under the delegated store and is not itself bound.
type private SummingStore(inner: IFactStore, registry: IMetricRegistry) =
    let rowsOf scope (query: FactQuery) (metrics: MetricRef list) =
        metrics
        |> List.map (fun m -> async {
            let! facts = inner.Query(scope, { query with Metric = Some m }) |> TestScope.ok
            return m, facts |> List.map FactSurfaceRow.ofFact
        })
        |> Async.Sequential

    let adds (m: MetricRef) =
        match registry.TryGetMetric m.Value |> Option.bind _.RollUp with
        | Some(Additive _) -> true
        | _ -> false

    let answers (grouping: FactBucketGrouping) metrics =
        List.contains grouping.Grain FactPeriodGrain.all
        && (not (FactBucketGrouping.sums grouping) || List.forall adds metrics)

    let bucketOf (grouping: FactBucketGrouping) ((path, from, until), heads: FactSurfaceRow list) : FactBucketRow =
        let numbers = heads |> List.map _.Member.Magnitude

        {
            Subject = {
                heads.Head.Member.Subject with
                    Path = path
            }
            PeriodFrom = from
            PeriodTo = until
            Label =
                if grouping.Grain = FactPeriodGrain.Native then
                    heads.Head.Label
                else
                    FactPeriodGrain.label grouping.Grain from
            Sum =
                if List.forall Option.isSome numbers then
                    Some(numbers |> List.sumBy Option.get)
                else
                    None
            AsOf = heads |> List.map _.Member.AsOf |> List.min
            Contributors =
                heads
                |> List.map (fun r -> {
                    FactId = r.Member.FactId
                    Disclosure = r.Disclosure
                })
        }

    let bucketsOf (grouping: FactBucketGrouping) (rows: FactSurfaceRow list) =
        rows
        |> List.groupBy (fun r ->
            let from, until =
                FactPeriodGrain.bucketOf grouping.Grain r.Member.PeriodFrom
                |> Option.defaultValue (r.Member.PeriodFrom, r.Member.PeriodTo)

            let path = r.Member.Subject.Path

            (grouping.SubjectDepth
             |> Option.map (fun depth -> List.truncate depth path)
             |> Option.defaultValue path),
            from,
            until)
        |> List.map (bucketOf grouping)
        |> List.sortBy (fun b -> b.Subject.Path, b.PeriodFrom)

    interface IFactSliceRowRead with
        member _.QuerySeriesRows(scope, query) = async {
            let! rows = rowsOf scope query (Option.toList query.Metric)
            return rows |> Array.tryHead |> Option.map snd
        }

        member _.QuerySliceRows(scope, query, metrics) = async {
            let! rows = rowsOf scope query metrics
            return Some(List.ofArray rows)
        }

    interface IFactBucketRowRead with
        member _.QueryBucketRows(scope, query, metrics, grouping) = async {
            if answers grouping metrics then
                let! rows = rowsOf scope query metrics
                return Some [ for m, rows in rows -> m, bucketsOf grouping rows ]
            else
                return None
        }

    interface IFactBucketClassRead with
        member _.QueryBucketClasses(scope, query, metrics, grouping) = async {
            if answers grouping metrics then
                let! rows = rowsOf scope query metrics

                return
                    Some [
                        for m, rows in rows ->
                            ToolUp.Platform.Tests.Contracts.IFactBucketClassReadContract.groupOf
                                (rows |> List.map (fun r -> r.Member.FactId, r) |> Map.ofList)
                                (m, bucketsOf grouping rows)
                    ]
            else
                return None
        }

    interface IFactStore with
        member _.Assert(scope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = inner.Get(scope, factId)
        member _.Query(scope, q) = inner.Query(scope, q)
        member _.QueryWithCompetition(scope, q) = inner.QueryWithCompetition(scope, q)

        member _.QuerySupersessionChain(scope, factId) =
            inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, q) = inner.QueryPopulation(scope, q)

let private classReadTests =
    let units, revenue, visits =
        MetricRef "units", MetricRef "revenue", MetricRef "visits"

    // `units` and `orders` add up and are held by no delegate; `visits` is
    // registered and does not; `revenue` is the delegated table's.
    let metrics =
        MetricRegistry.build [
            for definition in
                [
                    metric "revenue" (Some(Additive(DecimalText.ofDecimal 0.01m)))
                    metric "units" (Some(Additive(DecimalText.ofDecimal 0.01m)))
                    metric "orders" (Some(Additive(DecimalText.ofDecimal 0.01m)))
                    metric "visits" None
                    metric "segment" None
                ] do
                {
                    MetricRegistration.Module = "sales"
                    Definition = definition
                }
        ] [
            {
                SubjectRegistration.Module = "sales"
                Definition = products
            }
        ]

    let delegates =
        match
            DelegateFacts.resolve (tablesFor FactTableHistoryMode.AppendByRun DelegateFact.Destination) (Some metrics) [
                "sku-sales"
            ]
        with
        | Ok ds -> ds
        | Error e -> failtestf "resolve: %s" e

    let brand: SubjectRef = {
        Hierarchy = "products"
        Path = [ "acme" ]
    }

    // One bucket of two heads, one of each classification.
    let groupOf (m: MetricRef) : FactBucketClassGroup = {
        Metric = m
        Buckets = [
            {
                Subject = brand
                First = { brand with Path = [ "acme"; "a1" ] }
                PeriodFrom = t0
                PeriodTo = t0.AddMonths 1
                Label = Some "2026-09"
                Sum = Some 12m
                Heads = 2
                Numbered = 2
                AsOf = t0
            }
        ]
        Classes = [
            {
                Disclosure = Disclosure.toString Internal
                Representative = "fact-a"
                Count = 1
            }
            {
                Disclosure = Disclosure.toString Surfaceable
                Representative = "fact-b"
                Count = 1
            }
        ]
    }

    let answering (ms: MetricRef list) =
        async.Return(Some(ms |> List.map groupOf))

    let emptyBuckets (ms: MetricRef list) =
        async.Return(Some(ms |> List.map (fun m -> m, [])))

    let byBrand = {
        FactBucketGrouping.none with
            SubjectDepth = Some 1
    }

    // The branch a view's read of the whole table names.
    let branch = {
        FactQuery.all with
            SubjectBranch =
                Some {
                    Hierarchy = "products"
                    PathPrefix = None
                    Level = Some 2
                }
            Method = Some(delegates.Head.Method)
    }

    let blob () =
        BlobFactStore.createWithRegistryAndClock
            (InMemoryBlobStorage())
            (InMemoryEventStore.InMemoryEventStore())
            (Some metrics)
            (tickingClock ())

    let over (inner: IFactStore) : DelegatedFactStore =
        DelegatedFactStore.create inner (InMemoryBlobStorage()) delegates (Some metrics) (tickingClock ())

    let scope = TestScope.resolved (newScope ())

    let classesOf (store: obj) query ms grouping =
        match store with
        | :? IFactBucketClassRead as classes ->
            classes.QueryBucketClasses(scope, query, ms, grouping) |> Async.RunSynchronously
        | _ -> failtest "the delegated store does not offer the class read"

    let bucketsOf (store: DelegatedFactStore) query ms grouping =
        (store :> IFactBucketRowRead).QueryBucketRows(scope, query, ms, grouping)
        |> Async.RunSynchronously

    let contractHarness () =
        let storage = InMemoryBlobStorage() :> IBlobStorage
        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
        let clock = tickingClock ()
        let inner = SummingStore(blob (), metrics)
        let tables = tablesFor FactTableHistoryMode.AppendByRun DelegateFact.Destination
        let store = DelegatedFactStore.create inner storage delegates (Some metrics) clock

        let w = {
            Writer =
                DelegatedFactStore.writer
                    None
                    storage
                    events
                    tables
                    (Some metrics)
                    delegates
                    (fun () -> Some(store :> IFactStore))
                    clock
            Store = store
            Inner = inner
            Delegated = Some store
            Events = events
            Storage = storage
            Scope = TestScope.resolved (newScope ())
        }

        let query = branch
        let additive, notAdditive = [ units; MetricRef "orders" ], [ visits ]
        commit w [ row "acme" "a1" 10m; row "acme" "a2" 5m ] |> ignore

        for metric in additive @ notAdditive do
            for i, (brand, sku) in List.indexed [ "acme", "a1"; "acme", "a2"; "zeta", "z1" ] do
                for d in 0..2 do
                    let from = t0.AddDays(float d)

                    assertedIn w.Store w.Scope {
                        visitsDraft "unused" 0m with
                            Subject = {
                                Hierarchy = "products"
                                Path = [ brand; sku ]
                            }
                            Metric = metric
                            Method = query.Method.Value
                            Period = period from (from.AddDays 1.0) None
                            Value =
                                (if i = 1 && d = 1 then
                                     Absent "not counted"
                                 else
                                     scalar (decimal (10 * i + d) + 0.25m))
                            Disclosure = if i = 0 then Internal else Surfaceable
                    }
                    |> ignore

        ({
            Rows = store
            Buckets = store
            Classes = store
            Scope = w.Scope
            Query = query
            Additive = additive
            NotAdditive = notAdditive
            Elsewhere = [ revenue ]
            Grain = FactPeriodGrain.CalendarMonth
            SubjectDepth = 1
        }
        : ToolUp.Platform.Tests.Contracts.IFactBucketClassReadContract.BucketClassHarness)

    testList "the class read of a table no delegate holds" [
        test "a class read naming no delegated metric is the inner store's answer, asked once as it was put" {
            let inner = ClassReads(blob (), answering, emptyBuckets)
            let store = over inner

            Expect.equal
                (classesOf store branch [ units; visits ] FactBucketGrouping.none)
                (Some [ groupOf units; groupOf visits ])
                "the inner store's groups"

            Expect.equal (classesOf store branch [ units ] byBrand) (Some [ groupOf units ]) "and its sums to a level"

            Expect.equal
                inner.Asked
                [
                    scope.ScopeId, branch, [ units; visits ], FactBucketGrouping.none
                    scope.ScopeId, branch, [ units ], byBrand
                ]
                "each asked once, as it was put"
        }

        test "a class read naming a delegated metric, alone or beside others, is declined and the inner store not asked" {
            let inner = ClassReads(blob (), answering, emptyBuckets)
            let store = over inner

            // Reads the table answers, and reads of its metric the inner store
            // answers with what was quoted: all of them have a row path.
            let queries = [
                "the table's branch", branch
                "no branch", { branch with SubjectBranch = None }
                "another method",
                {
                    branch with
                        Method = Some(HumanAsserted "analyst")
                }
                "one subject",
                {
                    branch with
                        SubjectBranch = None
                        Subject = Some { brand with Path = [ "acme"; "a1" ] }
                }
            ]

            for name, query in queries do
                for asked in [ [ revenue ]; [ revenue; units ]; [ units; revenue ] ] do
                    Expect.isNone
                        (classesOf store query asked FactBucketGrouping.none)
                        (sprintf "%s: %A is declined" name asked)

            Expect.equal inner.Asked [] "the inner store is asked nothing"
        }

        test "what is declined for a delegated table is answered from its rows" {
            // The inner store holds one quote of the table's two rows, and
            // would answer its class read from that one alone.
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let inner = ClassReads(blob (), answering, emptyBuckets)

            let w =
                delegatedOver
                    inner
                    storage
                    (InMemoryEventStore.InMemoryEventStore())
                    (tickingClock ())
                    FactTableHistoryMode.AppendByRun
                    (newScope ())

            commit w [ row "acme" "a1" 10m; row "acme" "a2" 5m ] |> ignore
            Expect.equal (point w "revenue" [ "acme"; "a1" ]).Length 1 "one row is quoted"
            Expect.equal (held w "revenue").Length 1 "and is all the inner store holds of the table"

            let store = w.Delegated.Value

            Expect.isNone
                ((store :> obj :?> IFactBucketClassRead).QueryBucketClasses(w.Scope, branch, [ revenue ], byBrand)
                 |> Async.RunSynchronously)
                "the class read is declined"

            match
                (store :> IFactBucketRowRead).QueryBucketRows(w.Scope, branch, [ revenue ], byBrand)
                |> Async.RunSynchronously
            with
            | Some [ m, [ bucket ] ] ->
                Expect.equal m revenue "the metric asked"
                Expect.equal bucket.Sum (Some 15m) "both rows of the table are summed"
                Expect.equal bucket.Contributors.Length 2 "each of them a contributor"
            | other -> failtestf "one bucket of the table: %A" other
        }

        test "an inner store without the class read is declined, whatever is asked" {
            let store = over (blob ())

            for asked in [ [ units ]; [ revenue ]; [ units; revenue ] ] do
                Expect.isNone (classesOf store branch asked FactBucketGrouping.none) (sprintf "%A" asked)
        }

        test "a fault met by the class read is declined, as the bucketed row read declines it" {
            let faults _ : Async<'T option> = async { return failwith "the store is unreachable" }
            let throws _ : Async<'T option> = failwith "the store is unreachable"

            for name, store in
                [
                    "while reading", over (ClassReads(blob (), faults, faults))
                    "when asked", over (ClassReads(blob (), throws, throws))
                ] do
                Expect.isNone (bucketsOf store branch [ units ] byBrand) (sprintf "%s: the row read declines" name)
                Expect.isNone (classesOf store branch [ units ] byBrand) (sprintf "%s: and the class read" name)
        }

        test "the class read is declined wherever the bucketed row read is, before the inner store is asked" {
            let inner = ClassReads(blob (), answering, emptyBuckets)
            let store = over inner

            for name, asked, grouping in
                [
                    "a sum of a metric not declared additive", [ units; visits ], byBrand
                    "a grain not offered",
                    [ units ],
                    {
                        FactBucketGrouping.none with
                            Grain = "fortnight"
                    }
                ] do
                Expect.isNone (bucketsOf store branch asked grouping) (sprintf "%s: the row read declines" name)
                Expect.isNone (classesOf store branch asked grouping) (sprintf "%s: and the class read" name)

            Expect.equal inner.Asked [] "the inner store is asked nothing"

            let misordered =
                over (ClassReads(blob (), List.rev >> answering, List.rev >> emptyBuckets))

            Expect.isNone
                (bucketsOf misordered branch [ units; visits ] FactBucketGrouping.none)
                "groups that are not the ones asked for: the row read declines"

            Expect.isNone (classesOf misordered branch [ units; visits ] FactBucketGrouping.none) "and the class read"
        }

        ToolUp.Platform.Tests.Contracts.IFactBucketClassReadContract.tests
            "DelegatedFactStore over a store that sums in process"
            contractHarness
    ]

#warnon "44"

// ─── What a cell was derived from ────────────────────────────────────
//
// A delegated table's cell is judged as the fact the default writer would
// have stored for it. Under `AppendByRun` the two have one id, so a world of
// each writer over one history is compared verdict for verdict and audit row
// for audit row.

/// The data-object version a run is computed from.
let private licensedSource = "sha256:" + String('b', 64)

/// The table's own policy, a contributing party's, and a policy no surface
/// here permits: both propagate.
let private partyConfig =
    DisclosureTaintConfig.ofLists [
        {
            PolicyRef = "panel"
            Mode = TaintPropagating
            PermitSurfaces = [ FactBrowse; FactRetrieval ]
            ContributorScope = Some "panel-co"
        }
        {
            PolicyRef = "licensed"
            Mode = TaintPropagating
            PermitSurfaces = []
            ContributorScope = None
        }
    ] []

/// `partyConfig` with a routine that clears the source for a figure of the
/// table's own operation.
let private clearingConfig =
    DisclosureTaintConfig.ofLists (partyConfig.Policies |> Map.toList |> List.map snd) [
        {
            OperationId = "sales-rollup"
            Rationale = "a month's total names no sale"
            AcceptingScopes = []
            Versions = []
        }
    ]

/// The restricted fact that produced `licensedSource`.
let private plantLicensed (w: World) =
    assertedIn w.Inner w.Scope {
        visitsDraft "north" 1m with
            Value = Series(HostKey licensedSource, None)
            Disclosure = Restricted "licensed"
    }
    |> ignore

let private writtenBy (delegated: bool) (table: FactTableDefinition) : World =
    let storage = InMemoryBlobStorage() :> IBlobStorage

    if delegated then
        let clock = tickingClock ()
        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

        delegatedOf
            table
            (BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock)
            storage
            events
            clock
            (newScope ())
    else
        plainWorldOf storage table

let private panelTable =
    skuTableUnder (FactTableDisclosure.Restricted "panel") FactTableHistoryMode.AppendByRun

let private fromLicensed =
    FactTableRunOptions.none |> FactTableRunOptions.withInputs [ licensedSource ]

let private monthlyRow (month: int) (sku: string) (revenue: decimal) : FactTableRow =
    let from = DateTime(2026, month, 1, 0, 0, 0, DateTimeKind.Utc)

    {
        row "acme" sku revenue with
            Period = period from (from.AddMonths 1) (Some(from.ToString "yyyy-MM"))
    }

let private gateOver (config: DisclosureTaintConfig) (w: World) =
    FactDisclosureGate(w.Store, w.Events, taint = config)

/// What `act` answers, and the audit rows it wrote.
let private withAudit (w: World) (act: unit -> 'T) : 'T * (string * string) list =
    let rows () =
        w.Events.ReadBySource(w.Scope.ScopeId, FactEvents.SourceModule)
        |> Async.RunSynchronously

    let seen = rows () |> List.map _.Id |> Set.ofList
    let answered = act ()

    answered,
    rows ()
    |> List.filter (fun e -> not (seen.Contains e.Id))
    |> List.map (fun e -> e.EventType, e.Payload)
    |> List.sort

let private judgeRowsOf (config: DisclosureTaintConfig) (w: World) =
    let rows = revenueRows w
    Expect.isNonEmpty rows "the series holds figures"

    withAudit w (fun () ->
        (gateOver config w :> IHeldFactRowDisclosureGate)
            .CheckHeldRows(w.Scope, "reader", FactBrowse, rows |> List.map _.FactId, rows)
        |> Async.RunSynchronously)

/// The chart of revenue over the table's year, at `grain`: its points, and
/// the audit rows it owes.
let private chartOf (config: DisclosureTaintConfig) (table: FactTableDefinition) (grain: string) (w: World) =
    let deps: FactBrowseHandler.FactBrowseDeps = {
        Tables = tablesOf table DelegateFact.Destination
        Writer = Some w.Writer
        Store = w.Store
        Gate = gateOver config w
        Registry = Some registry
        Clock = fun () -> t0.AddDays 1.0
        Views = None
    }

    let points, audit =
        withAudit w (fun () ->
            FactBrowseHandler.querySeries deps w.Scope "reader" {
                TableId = table.Id
                Metric = "revenue"
                SubjectPrefix = []
                SubjectLevel = None
                PeriodFrom = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                PeriodTo = DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                MaxPoints = 500
                View = None
                Grain = Some grain
            }
            |> Async.RunSynchronously)

    match points with
    | Ok series ->
        series.Points
        |> List.map (fun p -> p.SubjectPath, p.PeriodFrom, p.FactId, p.Value, p.Withheld),
        series.Withheld,
        audit
    | Error e -> failtestf "the chart: %s" e

let private accessRowsFor (party: string) (audit: (string * string) list) =
    audit
    |> List.filter (fun (kind, payload) -> kind = DisclosureEvents.AccessedType && payload.Contains party)

let private twoMonths (w: World) (options: FactTableRunOptions) =
    commitUnder options w [
        monthlyRow 8 "a1" 10m
        monthlyRow 8 "a2" 20m
        monthlyRow 9 "a1" 30m
        monthlyRow 9 "a2" 40m
    ]
    |> snd

/// A figure of a run a later one has replaced: the fact the default writer
/// stored, or the quote the delegated table reconstructs and records beside the
/// log.
let private pastFigure (w: World) (options: FactTableRunOptions) : Fact =
    let subject = {
        Hierarchy = "products"
        Path = [ "acme"; "a1" ]
    }

    let read (query: FactQuery) =
        w.Store.Query(w.Scope, query)
        |> TestScope.ok
        |> Async.RunSynchronously
        |> List.head

    let query = FactQuery.forSubjectMetric subject (MetricRef "revenue")
    let first = twoMonths w options
    let stored = if w.Delegated.IsNone then Some(read query) else None
    commit w [ monthlyRow 9 "a1" 99m ] |> ignore

    match stored with
    | Some fact -> fact
    | None ->
        let past = read (query |> FactQuery.asOf (first.Watermark.CommittedAt.AddTicks 1L))

        Expect.isNone
            (w.Inner.Get(w.Scope, past.FactId) |> TestScope.ok |> Async.RunSynchronously)
            "the quote is no fact of the store beneath"

        past

let private cellTaintTests =
    testList "a cell is judged as the fact the default writer stores for it" [

        test "a contributing party's access row is written for an unquoted cell of its own table" {
            let w = writtenBy true panelTable
            twoMonths w FactTableRunOptions.none |> ignore

            let verdicts, audit = judgeRowsOf partyConfig w

            Expect.allEqual (verdicts |> Map.values) FactDisclosable "the party's policy permits the surface"
            Expect.equal (accessRowsFor "panel-co" audit |> List.length) 4 "an access row for each figure shown"
            Expect.equal (held w "revenue") [] "and none of them was quoted"
        }

        test "a cell whose run names a restricted input is withheld, as a stored fact of the same inputs is" {
            for delegated in [ false; true ] do
                let w =
                    writtenBy delegated (skuTableUnder FactTableDisclosure.Surfaceable FactTableHistoryMode.AppendByRun)

                plantLicensed w
                twoMonths w fromLicensed |> ignore

                let verdicts, _ = judgeRowsOf partyConfig w

                Expect.allEqual
                    (verdicts |> Map.values)
                    (FactNotDisclosable "licensed")
                    $"every figure inherits the source's policy (delegated: {delegated})"
        }

        for name, config, disclosure, options in
            [
                for config, configured in [ "propagating", partyConfig; "with a routine", clearingConfig ] do
                    for own, disclosure in
                        [
                            "surfaceable", FactTableDisclosure.Surfaceable
                            "the party's own", FactTableDisclosure.Restricted "panel"
                            "withheld by its own policy", FactTableDisclosure.Restricted "licensed"
                            "internal", FactTableDisclosure.Internal
                        ] do
                        for inputs, options in
                            [ "no inputs", FactTableRunOptions.none; "a restricted input", fromLicensed ] do
                            $"{config}, {own}, {inputs}", configured, disclosure, options
            ] do
            test $"{name}: a chart's points, values and audit rows are the default writer's, before and after a quote" {
                let table = skuTableUnder disclosure FactTableHistoryMode.AppendByRun

                let written delegated =
                    let w = writtenBy delegated table
                    plantLicensed w
                    twoMonths w options |> ignore
                    w

                let stored = written false
                let cells = written true

                for grain in [ FactPeriodGrain.Native; FactPeriodGrain.CalendarMonth ] do
                    let expected = chartOf config table grain stored
                    Expect.equal (chartOf config table grain cells) expected $"unquoted, at the grain {grain}"

                Expect.equal (held cells "revenue") [] "a chart quotes nothing"

                // The population check judges every cell and quotes the one it
                // answers with; the chart after it is judged all the same.
                let gate = gateOver config cells :> IFactDisclosureGate

                JudgedPopulation.read
                    cells.Store
                    (fun facts -> gate.Check(cells.Scope, "reader", FactBrowse, facts |> List.map _.FactId))
                    cells.Scope
                    {
                        PopulationQuery.create (MetricRef "revenue") "products" with
                            TopK = 1
                            Ordering = Descending
                    }
                |> Async.RunSynchronously
                |> ignore

                Expect.equal
                    (held cells "revenue" |> List.length)
                    1
                    "a population check quotes the member it answers with, and none it judged"

                for grain in [ FactPeriodGrain.Native; FactPeriodGrain.CalendarMonth ] do
                    let expected = chartOf config table grain stored
                    Expect.equal (chartOf config table grain cells) expected $"after a check, at the grain {grain}"

                for sku in [ "a1"; "a2" ] do
                    point cells "revenue" [ "acme"; sku ] |> ignore

                Expect.equal (held cells "revenue" |> List.length) 4 "every cell is a stored fact now"

                for grain in [ FactPeriodGrain.Native; FactPeriodGrain.CalendarMonth ] do
                    let expected = chartOf config table grain stored
                    Expect.equal (chartOf config table grain cells) expected $"quoted, at the grain {grain}"
            }

        test "a quoted cell is not withheld by the record its own run leaves for its column" {
            for delegated in [ false; true ] do
                let w = writtenBy delegated panelTable
                twoMonths w FactTableRunOptions.none |> ignore
                let quoted = point w "revenue" [ "acme"; "a1" ] |> List.head

                let verdicts =
                    (gateOver partyConfig w :> IFactDisclosureGate)
                        .Check(w.Scope, "reader", FactBrowse, [ quoted.FactId ])
                    |> Async.RunSynchronously

                Expect.equal
                    (Map.toList verdicts)
                    [ quoted.FactId, FactDisclosable ]
                    $"the party's policy permits the surface (delegated: {delegated})"
        }

        test "a past quote the table reconstructs inherits what its run was derived from, in every form of the gate" {
            for delegated in [ false; true ] do
                let w =
                    writtenBy delegated (skuTableUnder FactTableDisclosure.Surfaceable FactTableHistoryMode.AppendByRun)

                plantLicensed w
                let past = pastFigure w fromLicensed
                let gate = gateOver partyConfig w

                let withheld (form: string) (check: Async<Map<string, FactDisclosureVerdict>>) =
                    Expect.equal
                        (check |> Async.RunSynchronously |> Map.toList)
                        [ past.FactId, FactNotDisclosable "licensed" ]
                        $"{form} (delegated: {delegated})"

                (gate :> IFactDisclosureGate).Check(w.Scope, "reader", FactBrowse, [ past.FactId ])
                |> withheld "asked by id"

                (gate :> IHeldFactDisclosureGate).CheckHeld(w.Scope, "reader", FactBrowse, [ past.FactId ], [ past ])
                |> withheld "handed the fact"

                (gate :> IHeldFactRowDisclosureGate)
                    .CheckHeldRows(w.Scope, "reader", FactBrowse, [ past.FactId ], [ HeldFactRow.ofFact past ])
                |> withheld "handed its row"
        }

        test "a past quote of a party's own table owes the party its access row" {
            for delegated in [ false; true ] do
                let w = writtenBy delegated panelTable
                let past = pastFigure w FactTableRunOptions.none

                let verdicts, audit =
                    withAudit w (fun () ->
                        (gateOver partyConfig w :> IFactDisclosureGate)
                            .Check(w.Scope, "reader", FactBrowse, [ past.FactId ])
                        |> Async.RunSynchronously)

                Expect.equal
                    (Map.toList verdicts)
                    [ past.FactId, FactDisclosable ]
                    $"it discloses (delegated: {delegated})"

                Expect.equal
                    (accessRowsFor "panel-co" audit |> List.length)
                    1
                    $"and is audited (delegated: {delegated})"
        }

        test "whatever else produced the run's token stays upstream of a cell, quoted or not" {
            for delegated in [ false; true ] do
                let w =
                    writtenBy delegated (skuTableUnder FactTableDisclosure.Surfaceable FactTableHistoryMode.AppendByRun)

                let token = DelegateFact.token (twoMonths w FactTableRunOptions.none).Watermark

                assertedIn w.Inner w.Scope {
                    visitsDraft "north" 1m with
                        Value = Series(HostKey token, None)
                        Disclosure = Restricted "licensed"
                }
                |> ignore

                for state in [ "unquoted"; "quoted" ] do
                    let verdicts, _ = judgeRowsOf partyConfig w

                    Expect.allEqual
                        (verdicts |> Map.values)
                        (FactNotDisclosable "licensed")
                        $"{state} (delegated: {delegated})"

                    for sku in [ "a1"; "a2" ] do
                        point w "revenue" [ "acme"; sku ] |> ignore
        }

        test
            "a cell of a run that left no record for its column is withheld: nothing says the class it was committed under" {
            for options in [ FactTableRunOptions.none; fromLicensed ] do
                let w = delegatedWorldWith FactTableHistoryMode.AppendByRun false
                plantLicensed w
                twoMonths w options |> ignore

                for quoted in [ false; true ] do
                    if quoted then
                        for sku in [ "a1"; "a2" ] do
                            point w "revenue" [ "acme"; sku ] |> ignore

                    let verdicts, _ = judgeRowsOf partyConfig w

                    Expect.allEqual
                        (verdicts |> Map.values)
                        (FactNotDisclosable DisclosureStages.UnknownDerivationRef)
                        $"quoted: {quoted}"
        }

        test "a check that cannot read a run's record admits none of the run's cells" {
            let w = delegatedWorldWith FactTableHistoryMode.AppendByRun false
            twoMonths w FactTableRunOptions.none |> ignore
            let rows = revenueRows w

            for record in
                w.Storage.List(w.Scope.ScopeId, "_delegate-tables/runs/")
                |> Async.RunSynchronously do
                w.Storage.Upload(w.Scope.ScopeId, record, Text.Encoding.UTF8.GetBytes "{")
                |> Async.RunSynchronously
                |> ignore

            // A store that has read none of it yet.
            let delegates =
                match
                    DelegateFacts.resolve
                        (tablesFor FactTableHistoryMode.AppendByRun DelegateFact.Destination)
                        (Some registry)
                        [ "sku-sales" ]
                with
                | Ok delegates -> delegates
                | Error e -> failtestf "resolve: %s" e

            let reopened =
                DelegatedFactStore.create w.Inner w.Storage delegates (Some registry) (tickingClock ())

            let judged =
                (FactDisclosureGate(reopened, w.Events, taint = partyConfig) :> IHeldFactRowDisclosureGate)
                    .CheckHeldRows(w.Scope, "reader", FactBrowse, rows |> List.map _.FactId, rows)
                |> Async.Catch
                |> Async.RunSynchronously

            match judged with
            | Choice2Of2(FactStoreFault _) -> ()
            | Choice2Of2 other -> failtestf "the store's own fault is raised, got %s" other.Message
            | Choice1Of2 verdicts -> failtestf "judged without the record: %A" verdicts
        }

        test "a row whose table a later commit replaced is withheld, and not read as derived from nothing" {
            let w = delegatedWorldWith FactTableHistoryMode.Replace true
            commit w [ row "acme" "a1" 10m; row "acme" "a2" 20m ] |> ignore
            let rows = revenueRows w
            commit w [ row "acme" "a1" 11m; row "acme" "a2" 21m ] |> ignore

            let judge config =
                (gateOver config w :> IHeldFactRowDisclosureGate)
                    .CheckHeldRows(w.Scope, "reader", FactBrowse, rows |> List.map _.FactId, rows)
                |> Async.RunSynchronously
                |> Map.values

            Expect.allEqual
                (judge partyConfig)
                (FactNotDisclosable DisclosureStages.UnknownDerivationRef)
                "the table no longer holds the row, so nothing says what it was derived from"

            Expect.allEqual
                (judge DisclosureTaintConfig.empty)
                FactDisclosable
                "and nothing asks where no policy taints"
        }

        test "a policy that does not walk taint costs a check of cells no read and no audit row" {
            let counting = FactStoreTests.CountingBlobStorage(InMemoryBlobStorage())

            let w =
                delegatedWorldOver (counting :> IBlobStorage) FactTableHistoryMode.AppendByRun true

            twoMonths w fromLicensed |> ignore
            let rows = revenueRows w

            // A policy of its own surfaces, which taints nothing.
            let plain =
                DisclosureTaintConfig.ofLists [
                    {
                        PolicyRef = "licensed"
                        Mode = Plain
                        PermitSurfaces = []
                        ContributorScope = None
                    }
                ] []

            for config, reads in [ DisclosureTaintConfig.empty, false; plain, false; partyConfig, true ] do
                counting.Reset()

                let verdicts, audit =
                    withAudit w (fun () ->
                        (gateOver config w :> IHeldFactRowDisclosureGate)
                            .CheckHeldRows(w.Scope, "reader", FactBrowse, rows |> List.map _.FactId, rows)
                        |> Async.RunSynchronously)

                Expect.allEqual (verdicts |> Map.values) FactDisclosable "each figure is shown"
                Expect.equal audit [] "nothing is owed an audit row"
                Expect.equal (counting.Downloads + counting.Lists > 0) reads "a store is read only to walk taint"
        }

        test "a figure derived from a cell nobody quoted is not recorded as derived from nothing" {
            let w =
                writtenBy true (skuTableUnder FactTableDisclosure.Surfaceable FactTableHistoryMode.AppendByRun)

            plantLicensed w
            twoMonths w fromLicensed |> ignore
            let cell = revenueRows w |> List.head

            let verdict =
                (gateOver partyConfig w :> IDerivedFigureDisclosureGate)
                    .RecordDerived(
                        w.Scope,
                        "reader",
                        FactBrowse,
                        "routine",
                        "1",
                        "figure",
                        "total",
                        [
                            {
                                FactId = cell.FactId
                                Metric = cell.Metric
                                Policies = [ "licensed" ]
                                Routine = "routine"
                                InputWithheld = false
                            }
                        ]
                    )
                |> Async.RunSynchronously

            Expect.notEqual verdict FactDisclosable "the cell's restriction, or the lack of a node, refuses it"
        }
    ]

/// `partyConfig` with a policy that taints nothing derived from it and lets
/// nobody browse.
let private classedConfig =
    DisclosureTaintConfig.ofLists
        ({
            PolicyRef = "own-use"
            Mode = Plain
            PermitSurfaces = [ FactRetrieval ]
            ContributorScope = None
         }
         :: (partyConfig.Policies |> Map.toList |> List.map snd))
        []

/// The same history in a release that declares the table as `table`: the same
/// facts and tables, and a store and a writer made over the new declaration.
let private releasedAs (table: FactTableDefinition) (w: World) : World =
    match w.Delegated with
    | Some _ -> delegatedOf table w.Inner w.Storage w.Events (tickingClock ()) w.Scope.ScopeId
    | None -> w

/// The same history in a release that declares the revenue column under
/// `disclosure`.
let private redeclared (disclosure: FactTableDisclosure) : World -> World =
    releasedAs (skuTableUnder disclosure FactTableHistoryMode.AppendByRun)

/// The verdicts of a chart's rows, by figure.
let private verdictsOf config w =
    judgeRowsOf config w |> fst |> Map.toList

let private checkIds (config: DisclosureTaintConfig) (w: World) (ids: string list) =
    (gateOver config w :> IFactDisclosureGate).Check(w.Scope, "reader", FactBrowse, ids)
    |> Async.RunSynchronously

/// A stored figure computed from the fact `factId`.
let private derivedFrom (w: World) (factId: string) : Fact =
    assertedIn w.Inner w.Scope {
        visitsDraft "south" 2m with
            Method = Computed("average", "1", "p")
            Evidence = {
                ResultRef = None
                InputHashes = [ FactInput.ofFactId factId ]
                TriggerRef = None
            }
    }

let private quoteAll (w: World) =
    for sku in [ "a1"; "a2" ] do
        point w "revenue" [ "acme"; sku ] |> ignore

let private redeclaredTests =
    testList "a cell keeps the class its run was committed under" [

        for name, committed, stored in
            [
                "a policy that taints", FactTableDisclosure.Restricted "licensed", "licensed"
                "a policy that taints nothing", FactTableDisclosure.Restricted "own-use", "own-use"
                "internal", FactTableDisclosure.Internal, "Internal"
            ] do
            test $"committed under {name} and declared surfaceable since, a cell is withheld as the stored fact is" {
                for quoted in [ false; true ] do
                    let judge delegated =
                        let w =
                            writtenBy delegated (skuTableUnder committed FactTableHistoryMode.AppendByRun)

                        twoMonths w FactTableRunOptions.none |> ignore

                        if quoted then
                            quoteAll w

                        let now = redeclared FactTableDisclosure.Surfaceable w

                        if delegated then
                            Expect.allEqual
                                (revenueRows now |> List.map _.Disclosure)
                                Surfaceable
                                "the row answers with the class declared now"

                        judgeRowsOf classedConfig now

                    let expected, expectedAudit = judge false
                    let actual, actualAudit = judge true

                    Expect.allEqual (Map.values expected) (FactNotDisclosable stored) "the stored fact keeps its class"
                    Expect.equal actual expected $"and so does the cell (quoted: {quoted})"
                    Expect.equal actualAudit expectedAudit $"with the same audit rows (quoted: {quoted})"
            }

        test "lowering a policy that taints withholds what was committed under it, at a surface it permits too" {
            for quoted in [ false; true ] do
                let w = writtenBy true panelTable
                twoMonths w FactTableRunOptions.none |> ignore

                if quoted then
                    quoteAll w

                let w = redeclared FactTableDisclosure.Surfaceable w

                Expect.allEqual
                    (verdictsOf classedConfig w |> List.map snd)
                    (FactNotDisclosable(DisclosureContributorScope.unsatisfiedRef [ "panel-co" ]))
                    $"the record's policy still taints the cell (quoted: {quoted})"
        }

        test "a row read before a commit replaced it is judged as its id is, or withheld where nothing quoted it" {
            for committed in
                [
                    FactTableDisclosure.Surfaceable
                    FactTableDisclosure.Restricted "panel"
                    FactTableDisclosure.Restricted "licensed"
                    FactTableDisclosure.Restricted "own-use"
                    FactTableDisclosure.Internal
                ] do
                for quoted in [ false; true ] do
                    let w = writtenBy true (skuTableUnder committed FactTableHistoryMode.AppendByRun)
                    twoMonths w FactTableRunOptions.none |> ignore

                    if quoted then
                        quoteAll w

                    let w = redeclared FactTableDisclosure.Surfaceable w

                    let rows =
                        revenueRows w
                        |> List.filter (fun r ->
                            not quoted || (held w "revenue" |> List.exists (fun f -> f.FactId = r.FactId)))

                    Expect.isNonEmpty rows "figures were read"
                    Expect.allEqual (rows |> List.map _.Disclosure) Surfaceable "each with the class declared now"

                    twoMonths w (FactTableRunOptions.none |> FactTableRunOptions.withInputs [ licensedSource ])
                    |> ignore

                    let now = revenueRows w |> List.map _.FactId |> Set.ofList

                    Expect.isFalse
                        (rows |> List.exists (fun r -> now.Contains r.FactId))
                        "and none is a row of the table now"

                    let byRow =
                        (gateOver classedConfig w :> IHeldFactRowDisclosureGate)
                            .CheckHeldRows(w.Scope, "reader", FactBrowse, rows |> List.map _.FactId, rows)
                        |> Async.RunSynchronously

                    if quoted then
                        Expect.equal
                            byRow
                            (checkIds classedConfig w (rows |> List.map _.FactId))
                            $"committed under {committed}: the verdict its id has"

                        Expect.equal
                            (byRow |> Map.forall (fun _ verdict -> verdict = FactDisclosable))
                            (committed = FactTableDisclosure.Surfaceable)
                            $"committed under {committed}: shown only where it was surfaceable then"
                    else
                        Expect.allEqual
                            (Map.values byRow)
                            (FactNotDisclosable DisclosureStages.UnknownDerivationRef)
                            $"committed under {committed}: nothing holds the row now"
        }

        test
            "a row is judged as its id is where its table's head reads as absent, as a store answers a read it could not make" {
            for committed in
                [
                    FactTableDisclosure.Surfaceable
                    FactTableDisclosure.Restricted "panel"
                    FactTableDisclosure.Restricted "licensed"
                    FactTableDisclosure.Restricted "own-use"
                    FactTableDisclosure.Internal
                ] do
                for quoted in [ false; true ] do
                    let w = writtenBy true (skuTableUnder committed FactTableHistoryMode.AppendByRun)
                    twoMonths w FactTableRunOptions.none |> ignore

                    if quoted then
                        quoteAll w

                    let w = redeclared FactTableDisclosure.Surfaceable w

                    let rows =
                        revenueRows w
                        |> List.filter (fun r ->
                            not quoted || (held w "revenue" |> List.exists (fun f -> f.FactId = r.FactId)))

                    Expect.isNonEmpty rows "figures were read"

                    let heads =
                        w.Storage.List(w.Scope.ScopeId, "_delegate-tables/head")
                        |> Async.RunSynchronously

                    Expect.isNonEmpty heads "the table has a head"

                    for head in heads do
                        w.Storage.Delete(w.Scope.ScopeId, head) |> Async.RunSynchronously |> ignore

                    let byRow =
                        (gateOver classedConfig w :> IHeldFactRowDisclosureGate)
                            .CheckHeldRows(w.Scope, "reader", FactBrowse, rows |> List.map _.FactId, rows)
                        |> Async.RunSynchronously

                    if quoted then
                        Expect.equal
                            byRow
                            (checkIds classedConfig w (rows |> List.map _.FactId))
                            $"committed under {committed}: the verdict its id has"

                        Expect.equal
                            (byRow |> Map.forall (fun _ verdict -> verdict = FactDisclosable))
                            (committed = FactTableDisclosure.Surfaceable)
                            $"committed under {committed}: shown only where it was surfaceable then"
                    else
                        Expect.allEqual
                            (Map.values byRow)
                            (FactNotDisclosable DisclosureStages.UnknownDerivationRef)
                            $"committed under {committed}: no fact is stored for the row"
        }

        test "a row of a table that never committed is judged by its stored fact, and withheld where none is stored" {
            let w =
                writtenBy true (skuTableUnder FactTableDisclosure.Surfaceable FactTableHistoryMode.AppendByRun)

            let subject = {
                Hierarchy = "products"
                Path = [ "acme"; "a1" ]
            }

            let judged disclosure =
                let fact =
                    assertedIn w.Inner w.Scope {
                        visitsDraft "north" 1m with
                            Subject = subject
                            Metric = MetricRef "revenue"
                            Method = HumanAsserted $"{disclosure}"
                            Disclosure = disclosure
                    }

                let row (factId: string) = {
                    HeldFactRow.ofFact fact with
                        FactId = factId
                        Derivation =
                            FigureDerivation.Place {
                                Subject = subject
                                PeriodFrom = Instant.toDateTime fact.Period.From
                                PeriodTo = Instant.toDateTime fact.Period.To
                            }
                }

                let unstored = String('e', 64)

                let verdicts =
                    (gateOver classedConfig w :> IHeldFactRowDisclosureGate)
                        .CheckHeldRows(
                            w.Scope,
                            "reader",
                            FactBrowse,
                            [ fact.FactId; unstored ],
                            [ row fact.FactId; row unstored ]
                        )
                    |> Async.RunSynchronously

                verdicts[fact.FactId], verdicts[unstored]

            Expect.equal
                (judged Surfaceable)
                (FactDisclosable, FactNotDisclosable DisclosureStages.UnknownDerivationRef)
                "surfaceable"

            Expect.equal (fst (judged Disclosure.Internal)) (FactNotDisclosable "Internal") "internal"
        }

        test "a routine limited to the version declared now clears nothing committed at another" {
            let table =
                skuTableUnder FactTableDisclosure.Surfaceable FactTableHistoryMode.AppendByRun

            let limitedTo versions =
                DisclosureTaintConfig.ofLists
                    (partyConfig.Policies |> Map.toList |> List.map snd)
                    (clearingConfig.Declassifiers
                     |> Map.toList
                     |> List.map (fun (_, routine) -> { routine with Versions = versions }))

            let next = {
                table with
                    SchemaVersion = table.SchemaVersion + 1
            }

            let earlier, later = $"v{table.SchemaVersion}", $"v{next.SchemaVersion}"

            let judge delegated quoted config =
                let w = writtenBy delegated table
                plantLicensed w
                twoMonths w fromLicensed |> ignore
                let w = releasedAs next w

                if quoted then
                    quoteAll w

                verdictsOf config w |> List.map snd

            for quoted in [ false; true ] do
                Expect.allEqual
                    (judge false quoted (limitedTo [ later ]))
                    (FactNotDisclosable "licensed")
                    "the stored fact names the version it was computed at"

                for versions in [ [ later ]; [ earlier ] ] do
                    Expect.allEqual
                        (judge true quoted (limitedTo versions))
                        (FactNotDisclosable "licensed")
                        $"a cell committed at {earlier} and declared at {later}, cleared at {versions} (quoted: {quoted})"

                Expect.allEqual
                    (judge true quoted (limitedTo []))
                    FactDisclosable
                    $"a routine that names no version clears it (quoted: {quoted})"

            let w = writtenBy true next
            plantLicensed w
            twoMonths w fromLicensed |> ignore

            Expect.allEqual
                (verdictsOf (limitedTo [ later ]) w |> List.map snd)
                FactDisclosable
                "and it clears what was committed at the version it names"
        }

        test "a class declared stricter since wins over the one a cell was committed under" {
            for committed in [ FactTableDisclosure.Surfaceable; FactTableDisclosure.Restricted "panel" ] do
                for now, refusal in
                    [
                        FactTableDisclosure.Restricted "licensed", "licensed"
                        FactTableDisclosure.Restricted "own-use", "own-use"
                        FactTableDisclosure.Internal, "Internal"
                    ] do
                    for quoted in [ false; true ] do
                        let w = writtenBy true (skuTableUnder committed FactTableHistoryMode.AppendByRun)
                        twoMonths w FactTableRunOptions.none |> ignore

                        if quoted then
                            quoteAll w

                        let w = redeclared now w

                        Expect.allEqual
                            (verdictsOf classedConfig w |> List.map snd)
                            (FactNotDisclosable refusal)
                            $"{committed} to {now} (quoted: {quoted})"
        }

        test "an id has one verdict, asked for by id or as a row, whatever its column was declared under" {
            let classes = [
                FactTableDisclosure.Surfaceable
                FactTableDisclosure.Restricted "panel"
                FactTableDisclosure.Restricted "licensed"
                FactTableDisclosure.Restricted "own-use"
                FactTableDisclosure.Internal
            ]

            for committed, now in List.allPairs classes classes do
                let w = writtenBy true (skuTableUnder committed FactTableHistoryMode.AppendByRun)
                twoMonths w FactTableRunOptions.none |> ignore
                quoteAll w
                let w = redeclared now w
                let byRow = verdictsOf classedConfig w
                let shown = List.filter (snd >> (=) FactDisclosable) >> List.map fst

                Expect.equal
                    (checkIds classedConfig w (byRow |> List.map fst) |> Map.toList |> shown)
                    (shown byRow)
                    $"{committed} to {now}"
        }

        test "a figure derived from a cell inherits the class its run was committed under" {
            let w =
                writtenBy
                    true
                    (skuTableUnder (FactTableDisclosure.Restricted "licensed") FactTableHistoryMode.AppendByRun)

            twoMonths w FactTableRunOptions.none |> ignore
            let w = redeclared FactTableDisclosure.Surfaceable w
            quoteAll w
            let cell = held w "revenue" |> List.head
            Expect.equal cell.Disclosure Surfaceable "quoted under the class declared now"

            let judged =
                (gateOver classedConfig w :> IDerivedFigureDisclosureGate)
                    .RecordDerived(
                        w.Scope,
                        "reader",
                        FactBrowse,
                        "average",
                        "1",
                        "figure",
                        "total",
                        [
                            {
                                FactId = cell.FactId
                                Metric = "revenue"
                                Policies = [ "licensed" ]
                                Routine = "average"
                                InputWithheld = false
                            }
                        ]
                    )
                |> Async.RunSynchronously

            Expect.equal
                judged
                (FactNotDisclosable "licensed")
                "the figure is judged by what the cell was committed under"
        }
    ]

let private namedInputTests =
    /// A month of cells, and a later one whose run names the first of them.
    let chained delegated (first: FactTableRunOptions) (between: World -> string -> unit) =
        let w =
            writtenBy delegated (skuTableUnder FactTableDisclosure.Surfaceable FactTableHistoryMode.AppendByRun)

        plantLicensed w

        commitUnder first w [ monthlyRow 8 "a1" 10m; monthlyRow 8 "a2" 20m ] |> ignore
        let source = revenueRows w |> List.map _.FactId |> List.sort |> List.head
        between w source
        let september = monthlyRow 9 "a1" 30m

        commitUnder
            (FactTableRunOptions.none
             |> FactTableRunOptions.withInputs [ FactInput.ofFactId source ]
             |> FactTableRunOptions.forSlice september.Period)
            w
            [ september; monthlyRow 9 "a2" 40m ]
        |> ignore

        let rows = revenueRows w


        let later =
            rows
            |> List.filter (fun r ->
                match r.Derivation with
                | FigureDerivation.Place place -> place.PeriodFrom = Instant.toDateTime september.Period.From
                | FigureDerivation.Fact fact -> fact.Period.From = september.Period.From
                | _ -> failtest "a row says where it was read")

        Expect.equal later.Length 2 "the later run's cells"

        w, source, rows, later

    let judge (w: World) (rows: HeldFactRow list) =
        (gateOver partyConfig w :> IHeldFactRowDisclosureGate)
            .CheckHeldRows(w.Scope, "reader", FactBrowse, rows |> List.map _.FactId, rows)
        |> Async.RunSynchronously

    testList "a cell whose run names a cell as an input" [

        test "is withheld where a stored fact of the same inputs is, whether or not the named cell was quoted" {
            for delegated, quoted in [ false, false; true, false; true, true ] do
                let w, _, rows, later =
                    chained delegated fromLicensed (fun w _ ->
                        if quoted then
                            quoteAll w)

                for asked in [ later; rows ] do
                    let verdicts = judge w asked

                    for cell in later do
                        Expect.notEqual
                            verdicts[cell.FactId]
                            FactDisclosable
                            $"delegated: {delegated}, quoted: {quoted}, asked with {asked.Length - later.Length} others"

                        if not delegated || quoted then
                            Expect.equal
                                verdicts[cell.FactId]
                                (FactNotDisclosable "licensed")
                                "under the source's policy"
        }

        test "has an unknown derivation while no store holds a node for the cell it names, and is judged once one does" {
            for quoted, expected in
                [
                    false, FactNotDisclosable DisclosureStages.UnknownDerivationRef
                    true, FactDisclosable
                ] do
                let w, _, rows, later =
                    chained true FactTableRunOptions.none (fun w _ ->
                        if quoted then
                            quoteAll w)

                for asked in [ later; rows ] do
                    let verdicts = judge w asked

                    Expect.allEqual
                        (later |> List.map (fun cell -> verdicts[cell.FactId]))
                        expected
                        $"quoted: {quoted}, asked with {asked.Length - later.Length} others"
        }

        test "an input naming a fact nobody holds is never read as unrestricted, for a cell quoted or not" {
            let w =
                writtenBy true (skuTableUnder FactTableDisclosure.Surfaceable FactTableHistoryMode.AppendByRun)

            twoMonths
                w
                (FactTableRunOptions.none
                 |> FactTableRunOptions.withInputs [ FactInput.ofFactId (String('d', 64)) ])
            |> ignore

            for quoted in [ false; true ] do
                if quoted then
                    quoteAll w

                Expect.allEqual
                    (judge w (revenueRows w) |> Map.values)
                    (FactNotDisclosable DisclosureStages.UnknownDerivationRef)
                    $"quoted: {quoted}"
        }
    ]

let private neighbourTests =
    testList "a figure's verdict does not depend on which others are judged with it" [

        for revenue, segment in
            [
                "surfaceable", "licensed"
                "licensed", "licensed"
                "panel", "licensed"
                "surfaceable", "panel"
            ] do
            for quoted in [ false; true ] do
                test $"a cell ({revenue}, beside a {segment} column) and a figure derived from it, quoted {quoted}" {
                    let classOf name =
                        if name = "surfaceable" then
                            FactTableDisclosure.Surfaceable
                        else
                            FactTableDisclosure.Restricted name

                    let table =
                        let table = skuTableUnder (classOf revenue) FactTableHistoryMode.AppendByRun

                        {
                            table with
                                Columns =
                                    table.Columns
                                    |> List.map (fun column ->
                                        if column.Metric = "segment" then
                                            {
                                                column with
                                                    Disclosure = Some(classOf segment)
                                            }
                                        else
                                            column)
                        }

                    let verdicts delegated =
                        let w = writtenBy delegated table
                        plantLicensed w
                        twoMonths w FactTableRunOptions.none |> ignore

                        if quoted then
                            quoteAll w

                        let cell = revenueRows w |> List.minBy _.FactId
                        let derived = HeldFactRow.ofFact (derivedFrom w cell.FactId)

                        let judge (rows: HeldFactRow list) =
                            (gateOver partyConfig w :> IHeldFactRowDisclosureGate)
                                .CheckHeldRows(w.Scope, "reader", FactBrowse, rows |> List.map _.FactId, rows)
                            |> Async.RunSynchronously

                        let cellAlone, derivedAlone = judge [ cell ], judge [ derived ]
                        let together = judge [ cell; derived ]

                        Expect.equal together[derived.FactId] derivedAlone[derived.FactId] "the derived figure"
                        Expect.equal together[cell.FactId] cellAlone[cell.FactId] "the cell"
                        Expect.equal (judge [ derived; cell ]) together "in either order"
                        together[cell.FactId], together[derived.FactId]

                    let storedCell, storedDerived = verdicts false
                    let cell, derived = verdicts true
                    Expect.equal cell storedCell "the cell is judged as the stored fact is"

                    if quoted && storedDerived <> FactDisclosable then
                        Expect.notEqual derived FactDisclosable "and nothing derived from a quoted one is judged looser"
                }
    ]

/// The held-row contract's figure laws over the platform gate and the
/// delegated store, held to the facts the default writer stores.
let private figureContractTests =
    ToolUp.Platform.Tests.Contracts.IHeldFactRowDisclosureGateContract.figureTests
        "FactDisclosureGate over DelegatedFactStore"
        (figureHarness (writtenBy false))
        (figureHarness (writtenBy true))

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
        coverageTests
        replacementOrderTests
        delegationTwiceTests
        classReadTests
        cellTaintTests
        redeclaredTests
        namedInputTests
        neighbourTests
        figureContractTests
    ]