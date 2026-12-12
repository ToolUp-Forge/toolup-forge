// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IFactSliceRowReadContract

open System
open Expecto
open ToolUp.Platform
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests

// ─── IFactSliceRowRead contract pack ─────────────────────────────────
//
// Parametrised laws for any `IFactSliceRowRead`. The seam's whole contract
// is that one call answers what a call per metric would, so every law is
// stated against the implementation's own `Query` (and its own
// `QuerySeriesRows`, where that answers) over the same scope, metric by
// metric:
//
//   1. The browse's slice query (one method, no subject, no superseded
//      facts, several metrics) is answered, one group per metric in the
//      order named, each group `Query`'s facts for that metric as
//      `FactSurfaceRow.ofFact` makes them, in `Query`'s order. A metric that
//      holds nothing is an empty group. A store that offers the seam and
//      declines the query it exists for offers nothing.
//   2. Naming the metrics in another order reorders the groups and nothing
//      else.
//   3. A windowed slice query, where answered, is the per-metric answer too.
//   4. Any other query a store chooses to answer is the per-metric answer; a
//      store may decline it.
//
// The population carries what a row must not get wrong: a competing
// method's head on the same subject and period, a superseded fact, a
// removed row (an `Absent` head), a restricted classification, an
// unlabelled period and a head that is not a scalar, over two metrics, and
// a third metric that holds nothing. The factory hands back a fresh harness,
// so concurrent runs cannot interfere.

/// What a binding supplies: the store, its slice row read, and a fresh scope.
type SliceRowHarness = {
    Store: IFactStore
    Rows: IFactSliceRowRead
    Scope: ResolvedScope
}

let private month (m: int) (label: bool) : TemporalExtent =
    let from = DateTime(2026, m, 1, 0, 0, 0, DateTimeKind.Utc)
    KernelFixtures.period from (from.AddMonths 1) (if label then Some(from.ToString "yyyy-MM") else None)

let private method = Computed("rollup", "1", "p0")

let private revenue = MetricRef "revenue"
let private units = MetricRef "units"
let private margin = MetricRef "margin"

let private draft (metric: MetricRef) (sku: string) (m: int) (value: FactValue) (input: string) : FactDraft = {
    Subject = {
        Hierarchy = "products"
        Path = [ "acme"; sku ]
    }
    Metric = metric
    Value = value
    Period = month m (not (sku = "a1" && m = 4))
    Method = method
    Evidence = {
        ResultRef = None
        InputHashes = [ sprintf "input-%s-%s-%d-%s" metric.Value sku m input ]
        TriggerRef = None
    }
    Confidence = None
    Disclosure =
        if metric = revenue && sku = "a2" && m = 1 then
            Restricted "vendor-terms"
        else
            Surfaceable
}

let private assertAll (h: SliceRowHarness) (drafts: FactDraft list) = async {
    for d in drafts do
        match! h.Store.Assert(h.Scope, d) with
        | Ok _ -> ()
        | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)
}

/// Two skus over four months of two metrics, a competing method's head, a
/// superseded fact, a removed row, a restricted head, an unlabelled period
/// and a categorical head.
let private populate (h: SliceRowHarness) = async {
    do!
        assertAll
            h
            ([
                for metric in [ revenue; units ] do
                    for sku in [ "a1"; "a2" ] do
                        for m in 1..4 ->
                            if metric = revenue && sku = "a2" && m = 4 then
                                draft metric sku m (Categorical "flat") "first"
                            else
                                draft metric sku m (KernelFixtures.scalar (decimal m + 0.25m)) "first"
             ]
             @ [
                 {
                     draft revenue "a1" 2 (KernelFixtures.scalar 99m) "other" with
                         Method = Computed("other-rollup", "1", "p0")
                 }
             ])

    // A revision of a1's third month of revenue, and a1's second month of
    // units removed, as a table run removes a row.
    do!
        assertAll h [
            draft revenue "a1" 3 (KernelFixtures.scalar 33.5m) "revised"
            draft units "a1" 2 (Absent "removed by run r2") "removed"
        ]
}

let private slice: FactQuery = {
    FactQuery.all with
        Method = Some method
}

/// The store's `Query` answer for one metric, as rows.
let private queried (h: SliceRowHarness) (query: FactQuery) (metric: MetricRef) = async {
    match! h.Store.Query(h.Scope, { query with Metric = Some metric }) with
    | Ok facts -> return facts |> List.map FactSurfaceRow.ofFact
    | Error e -> return failtestf "query failed: %s" (FactStoreError.describe e)
}

/// `Some groups` is the per-metric answer; `None` is a decline.
let private agrees (h: SliceRowHarness) (query: FactQuery) (metrics: MetricRef list) (what: string) = async {
    match! h.Rows.QuerySliceRows(h.Scope, query, metrics) with
    | None -> return None
    | Some groups ->
        Expect.equal (groups |> List.map fst) metrics $"{what}: one group per metric, in the order named"

        for metric, rows in groups do
            let! expected = queried h query metric
            Expect.equal rows expected $"{what}: {metric.Value}'s rows are Query's facts, in Query's order"

            let! single = h.Rows.QuerySeriesRows(h.Scope, { query with Metric = Some metric })

            single
            |> Option.iter (fun single ->
                Expect.equal rows single $"{what}: {metric.Value}'s rows are the series read's")

        return Some groups
}

let tests (name: string) (factory: unit -> SliceRowHarness) =
    testList $"{name} — IFactSliceRowRead contract" [

        testCaseAsync "the browse's slice query is answered, one group per metric, each Query's facts in Query's order"
        <| async {
            let h = factory ()
            do! populate h

            let! competing = queried h { slice with Method = None } revenue

            Expect.isTrue
                (competing |> List.exists (fun r -> r.Value = KernelFixtures.scalar 99m))
                "the competing method's head is stored, so excluding it is a real exclusion"

            match! agrees h slice [ revenue; units; margin ] "the slice query" with
            | None -> failtest "a store offering the seam declined the browse's own slice query"
            | Some groups ->
                let rowsOf metric =
                    groups |> List.find (fst >> (=) metric) |> snd

                Expect.equal (rowsOf revenue).Length 8 "two skus over four months; the competing head is not one"
                Expect.equal (rowsOf units).Length 8 "the removed row is a head like any other"
                Expect.isEmpty (rowsOf margin) "a metric that holds nothing is an empty group"

                Expect.isTrue
                    (rowsOf revenue
                     |> List.exists (fun r -> r.Disclosure = Disclosure.toString (Restricted "vendor-terms")))
                    "the restricted head is a row, carrying its classification"

                Expect.isTrue
                    (rowsOf revenue |> List.exists (fun r -> r.Value = KernelFixtures.scalar 33.5m))
                    "the revised value is the head"

                Expect.isTrue
                    (rowsOf units |> List.exists (fun r -> r.Value = Absent "removed by run r2"))
                    "the removal is the head"

                Expect.isTrue (rowsOf units |> List.exists (fun r -> r.Label.IsNone)) "the unlabelled period is a row"
        }

        testCaseAsync "naming the metrics in another order reorders the groups and nothing else"
        <| async {
            let h = factory ()
            do! populate h

            let! forward = agrees h slice [ revenue; units ] "forward"
            let! backward = agrees h slice [ units; revenue ] "backward"

            match forward, backward with
            | Some forward, Some backward -> Expect.equal (List.rev backward) forward "the same groups"
            | _ -> failtest "a store offering the seam declined the browse's own slice query"
        }

        testCaseAsync "a windowed slice query, where answered, is the per-metric answer"
        <| async {
            let h = factory ()
            do! populate h

            let window = {
                slice with
                    PeriodOverlaps =
                        Some(
                            KernelFixtures.period
                                (DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc))
                                (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
                                None
                        )
            }

            match! agrees h window [ revenue; units ] "the window" with
            | Some groups -> Expect.equal (groups |> List.sumBy (snd >> List.length)) 8 "two months of two skus, twice"
            | None -> ()
        }

        testCaseAsync "any other query a store answers is the per-metric answer"
        <| async {
            let h = factory ()
            do! populate h

            let others = [
                { slice with IncludeSuperseded = true }, "superseded facts"
                { slice with Method = None }, "no method"
                {
                    slice with
                        Subject =
                            Some {
                                Hierarchy = "products"
                                Path = [ "acme"; "a1" ]
                            }
                },
                "a named subject"
                {
                    slice with
                        AsOf = Some(DateTime.UtcNow.AddMinutes 1.0)
                },
                "an instant"
            ]

            for query, what in others do
                let! _ = agrees h query [ revenue; units ] what
                ()

            let! _ = agrees h slice [] "no metric"
            ()
        }
    ]