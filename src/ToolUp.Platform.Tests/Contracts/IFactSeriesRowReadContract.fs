// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IFactSeriesRowReadContract

open System
open Expecto
open ToolUp.Platform
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests

// ─── IFactSeriesRowRead contract pack ────────────────────────────────
//
// Parametrised laws for any `IFactSeriesRowRead`. The seam's whole contract
// is that its rows are `Query`'s facts, so every law is stated against the
// implementation's own `Query` over the same scope:
//
//   1. The browse's own query (one metric under one method, no subject, no
//      superseded facts) is answered, and its rows are `Query`'s facts as
//      `FactSurfaceRow.ofFact` makes them, in the same order. A store that
//      offers the seam and declines the query it exists for offers nothing.
//   2. A windowed browse query, where answered, is `Query`'s answer too.
//   3. Any other query a store chooses to answer is `Query`'s answer; a
//      store may decline it.
//
// The population carries what a row must not get wrong: a competing
// method's head on the same subject and period, a superseded fact, a
// restricted classification, an unlabelled period and a head that is not a
// scalar. The factory hands back a fresh harness, so concurrent runs cannot
// interfere.

/// What a binding supplies: the store, its row read, and a fresh scope.
type SeriesRowHarness = {
    Store: IFactStore
    Rows: IFactSeriesRowRead
    Scope: ResolvedScope
}

let private month (m: int) (label: bool) : TemporalExtent =
    let from = DateTime(2026, m, 1, 0, 0, 0, DateTimeKind.Utc)
    KernelFixtures.period from (from.AddMonths 1) (if label then Some(from.ToString "yyyy-MM") else None)

let private method = Computed("rollup", "1", "p0")

let private draft (sku: string) (m: int) (value: FactValue) : FactDraft = {
    Subject = {
        Hierarchy = "products"
        Path = [ "acme"; sku ]
    }
    Metric = MetricRef "revenue"
    Value = value
    Period = month m (not (sku = "a1" && m = 4))
    Method = method
    Evidence = {
        ResultRef = None
        InputHashes = [ sprintf "input-%s-%d" sku m ]
        TriggerRef = None
    }
    Confidence = None
    Disclosure =
        if sku = "a2" && m = 1 then
            Restricted "vendor-terms"
        else
            Surfaceable
}

let private assertAll (h: SeriesRowHarness) (drafts: FactDraft list) = async {
    for d in drafts do
        match! h.Store.Assert(h.Scope, d) with
        | Ok _ -> ()
        | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)
}

/// Two skus over four months, a competing method's head, a superseded fact,
/// a restricted head, an unlabelled period and a categorical head.
let private populate (h: SeriesRowHarness) = async {
    do!
        assertAll
            h
            ([
                for sku in [ "a1"; "a2" ] do
                    for m in 1..4 ->
                        if sku = "a2" && m = 4 then
                            draft sku m (Categorical "flat")
                        else
                            draft sku m (KernelFixtures.scalar (decimal m + 0.25m))
             ]
             @ [
                 {
                     draft "a1" 2 (KernelFixtures.scalar 99m) with
                         Method = Computed("other-rollup", "1", "p0")
                         Evidence = {
                             ResultRef = None
                             InputHashes = [ "input-other" ]
                             TriggerRef = None
                         }
                 }
             ])

    // A revision of a1's third month: the first value is superseded.
    do!
        assertAll h [
            {
                draft "a1" 3 (KernelFixtures.scalar 33.5m) with
                    Evidence = {
                        ResultRef = None
                        InputHashes = [ "input-a1-3-revised" ]
                        TriggerRef = None
                    }
            }
        ]
}

let private browse: FactQuery = {
    FactQuery.all with
        Metric = Some(MetricRef "revenue")
        Method = Some method
}

/// The store's `Query` answer, as rows.
let private queried (h: SeriesRowHarness) (query: FactQuery) = async {
    match! h.Store.Query(h.Scope, query) with
    | Ok facts -> return facts |> List.map FactSurfaceRow.ofFact
    | Error e -> return failtestf "query failed: %s" (FactStoreError.describe e)
}

/// `Some rows` is `Query`'s answer; `None` is a decline.
let private agrees (h: SeriesRowHarness) (query: FactQuery) (what: string) = async {
    match! h.Rows.QuerySeriesRows(h.Scope, query) with
    | None -> return None
    | Some rows ->
        let! expected = queried h query
        Expect.equal rows expected $"{what}: the rows are Query's facts, in Query's order"
        return Some rows
}

let tests (name: string) (factory: unit -> SeriesRowHarness) =
    testList $"{name} — IFactSeriesRowRead contract" [

        testCaseAsync "the browse's query is answered, and its rows are Query's facts in Query's order"
        <| async {
            let h = factory ()
            do! populate h

            let! competing = queried h { browse with Method = None }

            Expect.isTrue
                (competing |> List.exists (fun r -> r.Value = KernelFixtures.scalar 99m))
                "the competing method's head is stored, so excluding it is a real exclusion"

            match! agrees h browse "the browse's query" with
            | None -> failtest "a store offering the seam declined the browse's own query"
            | Some rows ->
                Expect.equal rows.Length 8 "two skus over four months; the competing method's head is not one"

                Expect.isTrue
                    (rows
                     |> List.exists (fun r -> r.Disclosure = Disclosure.toString (Restricted "vendor-terms")))
                    "the restricted head is a row, carrying its classification"

                Expect.isTrue (rows |> List.exists (fun r -> r.Label.IsNone)) "the unlabelled period is a row"

                Expect.isTrue
                    (rows |> List.exists (fun r -> r.Value = Categorical "flat"))
                    "the categorical head is a row"

                Expect.isTrue
                    (rows |> List.exists (fun r -> r.Value = KernelFixtures.scalar 33.5m))
                    "the revised value is the head"
        }

        testCaseAsync "a windowed browse query, where answered, is Query's answer"
        <| async {
            let h = factory ()
            do! populate h

            let window = {
                browse with
                    PeriodOverlaps =
                        Some(
                            KernelFixtures.period
                                (DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc))
                                (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
                                None
                        )
            }

            match! agrees h window "the window" with
            | Some rows -> Expect.equal rows.Length 4 "two months of two skus"
            | None -> ()
        }

        testCaseAsync "any other query a store answers is Query's answer"
        <| async {
            let h = factory ()
            do! populate h

            let others = [
                { browse with IncludeSuperseded = true }, "superseded facts"
                { browse with Method = None }, "no method"
                {
                    browse with
                        Subject =
                            Some {
                                Hierarchy = "products"
                                Path = [ "acme"; "a1" ]
                            }
                },
                "a named subject"
                {
                    browse with
                        AsOf = Some(DateTime.UtcNow.AddMinutes 1.0)
                },
                "an instant"
            ]

            for query, what in others do
                let! _ = agrees h query what
                ()
        }
    ]