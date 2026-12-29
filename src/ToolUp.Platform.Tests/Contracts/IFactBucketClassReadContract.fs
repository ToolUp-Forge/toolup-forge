// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IFactBucketClassReadContract

open System
open Expecto
open ToolUp.Platform
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests

// ─── IFactBucketClassRead contract pack ──────────────────────────────
//
// Parametrised laws for any `IFactBucketClassRead`. The seam answers what the
// bucketed row read (`IFactBucketRowRead`) answers with the contributors left
// out, so every law is stated against the implementation's own bucketed row
// read, and its own heads, over the same scope and query:
//
//   1. A read of the additive metrics summed to a subject level is answered,
//      at the table's own period and at a coarser grain: one group per metric
//      in the order named, the same buckets in the same order, each with how
//      many heads it sums, how many of them hold a number, the sum of those
//      and the least of their subjects; and beside the buckets one class per
//      classification among those heads, with its count and its least fact
//      id. A store that offers the seam and declines the read it exists for
//      offers nothing.
//   2. Naming the metrics in another order reorders the groups and nothing
//      else.
//   3. A read the bucketed row read declines is declined.
//   4. A store that cannot answer every metric asked exactly answers `None`,
//      never the groups of those it can: a metric it does not hold whole
//      (`Elsewhere`) is declined alone and beside others.
//   5. The read keeps to its scope: under a scope that holds nothing, every
//      group is empty, or the read is declined.
//
// The binding supplies a populated harness: its population sits whole in the
// coarse grain's buckets, carries more than one classification and at least
// one head that holds no number beside one that does in the same bucket.

/// What a binding supplies: the store's three reads over a populated, fresh
/// scope, the head query a view's roll-up would ask, and the metrics and
/// groupings the population was written for.
type BucketClassHarness = {
    /// The store's row read: the heads themselves.
    Rows: IFactSliceRowRead
    /// The store's bucketed row read: the buckets and heads the classes are
    /// held to.
    Buckets: IFactBucketRowRead
    /// The store's class read.
    Classes: IFactBucketClassRead
    /// The populated scope.
    Scope: ResolvedScope
    /// The head query of the population; `Metric` is not read.
    Query: FactQuery
    /// Metrics that hold heads and are declared additive, more than one.
    Additive: MetricRef list
    /// Metrics that hold heads and are not declared additive.
    NotAdditive: MetricRef list
    /// Additive metrics the store answers as rows and cannot answer as
    /// classes, because it holds them otherwise; empty where it has none.
    Elsewhere: MetricRef list
    /// A coarser grain (`FactPeriodGrain`) the population sits whole in.
    Grain: string
    /// A subject depth coarser than the population's own subjects.
    SubjectDepth: int
}

let private ordinal (a: string) (b: string) = String.CompareOrdinal(a, b)

/// The group a bucketed row read's `buckets` of `metric` make with their
/// contributors left out, `heads` being its heads by fact id: what the class
/// read owes for the same call.
let groupOf
    (heads: Map<string, FactSurfaceRow>)
    (metric: MetricRef, buckets: FactBucketRow list)
    : FactBucketClassGroup =
    let totalOf (b: FactBucketRow) : FactBucketTotal =
        let summed = b.Contributors |> List.map (fun c -> heads[c.FactId].Member)
        let numbers = summed |> List.choose _.Magnitude

        {
            Subject = b.Subject
            First =
                summed
                |> List.map _.Subject
                |> List.sortWith (fun x y -> List.compareWith ordinal x.Path y.Path)
                |> List.head
            PeriodFrom = b.PeriodFrom
            PeriodTo = b.PeriodTo
            Label = b.Label
            Sum = if numbers.IsEmpty then None else Some(List.sum numbers)
            Heads = summed.Length
            Numbered = numbers.Length
            AsOf = b.AsOf
        }

    {
        Metric = metric
        Buckets = buckets |> List.map totalOf
        Classes =
            buckets
            |> List.collect _.Contributors
            |> List.groupBy _.Disclosure
            |> List.sortWith (fun (x, _) (y, _) -> ordinal x y)
            |> List.map (fun (disclosure, members) -> {
                Disclosure = disclosure
                Representative = members |> List.map _.FactId |> List.sortWith ordinal |> List.head
                Count = members.Length
            })
    }

/// The groupings a view's leading roll-up asks: to a subject level, at the
/// table's own period and at the coarse grain.
let private rollUps (h: BucketClassHarness) = [
    for grain in [ FactPeriodGrain.Native; h.Grain ] ->
        {
            Grain = grain
            SubjectDepth = Some h.SubjectDepth
        }
]

let private asked (h: BucketClassHarness) (scope: ResolvedScope) metrics grouping =
    h.Classes.QueryBucketClasses(scope, h.Query, metrics, grouping)

let tests (name: string) (factory: unit -> BucketClassHarness) =
    testList $"{name} — IFactBucketClassRead contract" [

        testCaseAsync
            "a roll-up of the additive metrics is answered: the bucketed row read's buckets, and one class per classification of their heads"
        <| async {
            let h = factory ()
            let! rows = h.Rows.QuerySliceRows(h.Scope, h.Query, h.Additive)

            let heads =
                match rows with
                | Some groups ->
                    groups
                    |> List.collect snd
                    |> List.map (fun r -> r.Member.FactId, r)
                    |> Map.ofList
                | None -> failtest "the row read the classes are held to declined the head query"

            for grouping in rollUps h do
                let! byRows = h.Buckets.QueryBucketRows(h.Scope, h.Query, h.Additive, grouping)
                let! byClasses = asked h h.Scope h.Additive grouping

                match byRows, byClasses with
                | Some byRows, Some byClasses ->
                    Expect.equal
                        byClasses
                        (byRows |> List.map (groupOf heads))
                        $"{grouping.Grain}: the bucketed row read's groups, their contributors left out"

                    let buckets = byClasses |> List.collect _.Buckets

                    Expect.equal
                        (byClasses |> List.collect _.Classes |> List.sumBy _.Count)
                        heads.Count
                        $"{grouping.Grain}: the classes count every head of the row read"

                    Expect.exists buckets (fun b -> b.Heads > 1) "a bucket sums more than one head"

                    Expect.exists
                        buckets
                        (fun b -> b.Numbered > 0 && b.Numbered < b.Heads)
                        "a bucket sums a head with no number beside one with"

                    Expect.isGreaterThan
                        (byClasses |> List.collect _.Classes |> List.distinctBy _.Disclosure).Length
                        1
                        "the heads carry more than one classification"
                | _ ->
                    failtestf
                        "%s: both reads answer (rows %b, classes %b)"
                        grouping.Grain
                        byRows.IsSome
                        byClasses.IsSome
        }

        testCaseAsync "naming the metrics in another order reorders the groups and nothing else"
        <| async {
            let h = factory ()
            Expect.isGreaterThan h.Additive.Length 1 "the binding names more than one additive metric"

            for grouping in rollUps h do
                let! forward = asked h h.Scope h.Additive grouping
                let! backward = asked h h.Scope (List.rev h.Additive) grouping
                Expect.isSome forward $"{grouping.Grain}: answered"
                Expect.equal (backward |> Option.map List.rev) forward $"{grouping.Grain}: the same groups"
        }

        testCaseAsync "a read the bucketed row read declines is declined"
        <| async {
            let h = factory ()
            Expect.isNonEmpty h.NotAdditive "the binding names a metric not declared additive"

            for metrics, grouping, what in
                [
                    for grouping in rollUps h do
                        h.NotAdditive, grouping, "a metric not declared additive"
                        h.Additive @ h.NotAdditive, grouping, "one beside additive metrics"
                    h.Additive,
                    {
                        FactBucketGrouping.none with
                            Grain = "no such grain"
                    },
                    "a grain no read offers"
                ] do
                let! byRows = h.Buckets.QueryBucketRows(h.Scope, h.Query, metrics, grouping)
                let! byClasses = asked h h.Scope metrics grouping
                Expect.isNone byRows $"{what}, {grouping.Grain}: the bucketed row read declines"
                Expect.isNone byClasses $"{what}, {grouping.Grain}: and so does the class read"
        }

        testCaseAsync "a metric the store cannot answer declines the whole read, never only its own group"
        <| async {
            let h = factory ()

            for grouping in rollUps h do
                for metric in h.Elsewhere do
                    let! byRows = h.Buckets.QueryBucketRows(h.Scope, h.Query, metric :: h.Additive, grouping)

                    match byRows with
                    | Some((_, buckets) :: _) ->
                        Expect.isNonEmpty buckets $"{metric.Value}, {grouping.Grain}: the rows hold it"
                    | _ -> failtestf "%s, %s: the bucketed row read answers it" metric.Value grouping.Grain

                    for metrics in [ [ metric ]; metric :: h.Additive; h.Additive @ [ metric ] ] do
                        let! byClasses = asked h h.Scope metrics grouping
                        Expect.isNone byClasses $"{metrics}, {grouping.Grain}: declined"
        }

        testCaseAsync "the read keeps to its scope"
        <| async {
            let h = factory ()
            let other = TestScope.resolved ("team-" + Guid.NewGuid().ToString("N"))

            for grouping in rollUps h do
                match! asked h other h.Additive grouping with
                | None -> ()
                | Some groups ->
                    Expect.equal (groups |> List.map _.Metric) h.Additive "one group per metric, in the order named"

                    Expect.all
                        groups
                        (fun g -> g.Buckets.IsEmpty && g.Classes.IsEmpty)
                        $"{grouping.Grain}: a scope that holds nothing has no bucket and no class"
        }
    ]