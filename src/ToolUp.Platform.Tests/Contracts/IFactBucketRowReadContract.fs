// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IFactBucketRowReadContract

open System
open Expecto
open ToolUp.Platform
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests

// ─── IFactBucketRowRead contract pack ────────────────────────────────
//
// Parametrised laws for any `IFactBucketRowRead`. The seam's whole contract
// is that its buckets are the heads its own row read
// (`IFactSliceRowRead.QuerySliceRows`) returns, summed: each head placed in
// the bucket of the grain its period starts in, under its path truncated to
// the grouping's depth. So every law is stated against the implementation's
// own row read over the same scope and query, summed in the test:
//
//   1. A coarse-grain read of the additive metrics is answered, one group
//      per metric in the order named, each the row read's heads summed: one
//      row per non-empty bucket and subject, ordered by subject path then
//      bucket start, its bounds and label the grain's, its sum exact, its
//      `AsOf` the oldest head's, and its
//      contributors exactly the heads placed in it, each with its id and its
//      classification. A store that offers the seam and declines the read it
//      exists for offers nothing.
//   2. At the defaults (`FactBucketGrouping.none`), where answered, each head
//      is its own bucket, a metric not declared additive included, and a
//      head that holds no number is a bucket with no sum.
//   3. Naming the metrics in another order reorders the groups and nothing
//      else.
//   4. A coarser subject level, where answered, is the heads rolled up to
//      it, at the table's own period and at the coarse grain.
//   5. A grouping that sums the heads of a metric the registry does not
//      declare additive is declined, alone or beside an additive one.
//   6. The read keeps to its scope: under a scope that holds nothing, every
//      group is empty, or the read is declined.
//
// A decline (`None`) means "read the heads and sum them in the engine", and
// the contract lets a store decline any call; the laws accept one wherever
// the documentation does, and hold an answer to the sum wherever one is
// given. The binding supplies a populated harness: its population sits whole
// in the coarse grain's buckets (no head straddles one, and no two heads of
// one subject overlap in one), carries more than one classification and at
// least one head that holds no number, and its additive metrics are declared
// so in the store's registry.

/// What a binding supplies: the store's row read and bucketed read over a
/// populated, fresh scope, the head query the browse would ask, and the
/// metrics and groupings the population was written for.
type BucketRowHarness = {
    /// The store's row read: the heads the buckets are held to.
    Rows: IFactSliceRowRead
    /// The store's bucketed read.
    Buckets: IFactBucketRowRead
    /// The populated scope.
    Scope: ResolvedScope
    /// The browse's head query of the population; `Metric` is not read.
    Query: FactQuery
    /// Metrics that hold heads and are declared additive.
    Additive: MetricRef list
    /// Metrics that hold heads and are not declared additive.
    NotAdditive: MetricRef list
    /// A coarser grain (`FactPeriodGrain`) the population sits whole in.
    Grain: string
    /// A subject depth coarser than the population's own subjects.
    SubjectDepth: int
}

/// `rows` summed into the buckets of `grouping` in the test, contributors
/// sorted by id; `None` where a head straddles its bucket or two heads of one
/// subject overlap in one.
let private summed (grouping: FactBucketGrouping) (rows: FactSurfaceRow list) : FactBucketRow list option =
    let placed =
        rows
        |> List.map (fun r ->
            let from, until =
                FactPeriodGrain.bucketOf grouping.Grain r.Member.PeriodFrom
                |> Option.defaultValue (r.Member.PeriodFrom, r.Member.PeriodTo)

            let path =
                match grouping.SubjectDepth with
                | Some depth -> List.truncate depth r.Member.Subject.Path
                | None -> r.Member.Subject.Path

            (path, from, until), r)

    let straddles =
        placed |> List.exists (fun ((_, _, until), r) -> r.Member.PeriodTo > until)

    let overlaps =
        placed
        |> List.groupBy (fun ((_, from, until), r) -> r.Member.Subject.Path, from, until)
        |> List.exists (fun (_, group) ->
            group
            |> List.map snd
            |> List.sortBy (fun r -> r.Member.PeriodFrom, r.Member.PeriodTo)
            |> List.pairwise
            |> List.exists (fun (earlier, later) -> later.Member.PeriodFrom < earlier.Member.PeriodTo))

    if straddles || overlaps then
        None
    else
        placed
        |> List.groupBy fst
        |> List.map (fun ((path, from, until), group) ->
            let heads = group |> List.map snd
            let values = heads |> List.map _.Member.Magnitude

            ({
                Subject = {
                    Hierarchy = (List.head heads).Member.Subject.Hierarchy
                    Path = path
                }
                PeriodFrom = from
                PeriodTo = until
                Label =
                    if grouping.Grain = FactPeriodGrain.Native then
                        (List.head heads).Label
                    else
                        FactPeriodGrain.label grouping.Grain from
                Sum =
                    if List.forall Option.isSome values then
                        Some(values |> List.sumBy Option.get)
                    else
                        None
                AsOf = heads |> List.map _.Member.AsOf |> List.min
                Contributors =
                    heads
                    |> List.map (fun r -> {
                        FactId = r.Member.FactId
                        Disclosure = r.Disclosure
                    })
                    |> List.sortBy _.FactId
            }
            : FactBucketRow))
        |> List.sortBy (fun b -> b.Subject.Path, b.PeriodFrom)
        |> Some

/// `buckets` with each bucket's contributors sorted by id: the order of a
/// bucket's contributors is not part of the contract.
let private normalised (buckets: FactBucketRow list) =
    buckets
    |> List.map (fun b -> {
        b with
            Contributors = b.Contributors |> List.sortBy _.FactId
    })

/// The row read's heads of each of `metrics`, in the order named.
let private headsOf (h: BucketRowHarness) (metrics: MetricRef list) = async {
    match! h.Rows.QuerySliceRows(h.Scope, h.Query, metrics) with
    | Some groups -> return groups
    | None -> return failtest "the row read the buckets are held to declined the browse's head query"
}

/// `Some groups` held to the row read's heads summed under `grouping`; `None`
/// is a decline.
let private agrees (h: BucketRowHarness) (metrics: MetricRef list) (grouping: FactBucketGrouping) (what: string) = async {
    match! h.Buckets.QueryBucketRows(h.Scope, h.Query, metrics, grouping) with
    | None -> return None
    | Some groups ->
        Expect.equal (groups |> List.map fst) metrics $"{what}: one group per metric, in the order named"

        let! heads = headsOf h metrics

        for (metric, buckets), (_, rows) in List.zip groups heads do
            let expected =
                match summed grouping rows with
                | Some expected -> expected
                | None ->
                    failtestf
                        "%s: the binding's population of %s does not sit whole in the grouping's buckets"
                        what
                        metric.Value

            Expect.equal
                (normalised buckets)
                expected
                $"{what}: {metric.Value}'s buckets are the row read's heads summed, ordered by subject then bucket start"

        return Some groups
}

/// The coarse grain at the population's own subjects.
let private coarse (h: BucketRowHarness) = {
    FactBucketGrouping.none with
        Grain = h.Grain
}

let tests (name: string) (factory: unit -> BucketRowHarness) =
    testList $"{name} — IFactBucketRowRead contract" [

        testCaseAsync
            "a coarse-grain read of the additive metrics is answered, each bucket the row read's heads summed with every contributor's id and classification"
        <| async {
            let h = factory ()
            Expect.isNonEmpty h.Additive "the binding names an additive metric"

            match! agrees h h.Additive (coarse h) "the coarse read" with
            | None -> failtest "a store offering the seam declined a coarse-grain read of additive metrics"
            | Some groups ->
                let buckets = groups |> List.collect snd
                let! heads = headsOf h h.Additive
                let heads = heads |> List.collect snd

                Expect.isNonEmpty buckets "the population holds heads, so the read is not vacuous"

                Expect.isTrue
                    (buckets |> List.exists (fun b -> b.Contributors.Length > 1))
                    "a bucket sums more than one head"

                Expect.equal
                    (buckets |> List.collect _.Contributors |> List.map _.FactId |> List.sort)
                    (heads |> List.map _.Member.FactId |> List.sort)
                    "every head of the row read is a contributor of exactly one bucket"

                Expect.isGreaterThan
                    (buckets
                     |> List.collect _.Contributors
                     |> List.distinctBy _.Disclosure
                     |> List.length)
                    1
                    "contributors carry their own classifications, not one for the bucket"
        }

        testCaseAsync "at the defaults, where answered, each head is its own bucket"
        <| async {
            let h = factory ()
            let metrics = h.Additive @ h.NotAdditive

            match! agrees h metrics FactBucketGrouping.none "the defaults" with
            | None -> ()
            | Some groups ->
                let! heads = headsOf h metrics

                for (metric, buckets), (_, rows) in List.zip groups heads do
                    Expect.equal
                        buckets.Length
                        rows.Length
                        $"{metric.Value}: one bucket per head, a metric not declared additive included"

                    Expect.isTrue
                        (buckets |> List.forall (fun b -> b.Contributors.Length = 1))
                        $"{metric.Value}: each bucket is one head"

                Expect.isTrue
                    (groups |> List.collect snd |> List.exists (fun b -> b.Sum.IsNone))
                    "a bucket holding a head with no number has no sum"
        }

        testCaseAsync "naming the metrics in another order reorders the groups and nothing else"
        <| async {
            let h = factory ()
            let all = h.Additive @ h.NotAdditive

            let! forward = agrees h all FactBucketGrouping.none "forward"
            let! backward = agrees h (List.rev all) FactBucketGrouping.none "backward"

            match forward, backward with
            | Some forward, Some backward -> Expect.equal (List.rev backward) forward "the same groups, at the defaults"
            | _ -> ()

            if h.Additive.Length > 1 then
                let! forward = agrees h h.Additive (coarse h) "forward, coarse"
                let! backward = agrees h (List.rev h.Additive) (coarse h) "backward, coarse"

                match forward, backward with
                | Some forward, Some backward ->
                    Expect.equal (List.rev backward) forward "the same groups, at the coarse grain"
                | _ -> failtest "a store offering the seam declined a coarse-grain read of additive metrics"
        }

        testCaseAsync "a coarser subject level, where answered, is the heads rolled up to it"
        <| async {
            let h = factory ()

            for grain in [ FactPeriodGrain.Native; h.Grain ] do
                let grouping = {
                    Grain = grain
                    SubjectDepth = Some h.SubjectDepth
                }

                match! agrees h h.Additive grouping $"depth {h.SubjectDepth} at {grain}" with
                | None -> ()
                | Some groups ->
                    for _, buckets in groups do
                        Expect.isTrue
                            (buckets |> List.forall (fun b -> b.Subject.Path.Length <= h.SubjectDepth))
                            $"{grain}: every bucket's subject is at the grouping's depth"
        }

        testCaseAsync "a grouping that sums a metric not declared additive is declined"
        <| async {
            let h = factory ()
            Expect.isNonEmpty h.NotAdditive "the binding names a metric not declared additive"

            let! heads = headsOf h h.NotAdditive

            Expect.isTrue
                (heads |> List.forall (fun (_, rows) -> not rows.IsEmpty))
                "the metric holds heads, so the decline is a real one"

            for grouping, what in
                [
                    coarse h, "the coarse grain"
                    {
                        FactBucketGrouping.none with
                            SubjectDepth = Some h.SubjectDepth
                    },
                    "a subject level"
                ] do
                let! alone = h.Buckets.QueryBucketRows(h.Scope, h.Query, h.NotAdditive, grouping)
                Expect.isNone alone $"{what}: a metric not declared additive alone is declined"

                let! beside = h.Buckets.QueryBucketRows(h.Scope, h.Query, h.Additive @ h.NotAdditive, grouping)

                Expect.isNone
                    beside
                    $"{what}: beside an additive one, the read cannot answer every metric, so it is declined"
        }

        testCaseAsync "the read keeps to its scope"
        <| async {
            let h = factory ()
            let other = TestScope.resolved ("team-" + Guid.NewGuid().ToString("N"))

            for grouping in [ FactBucketGrouping.none; coarse h ] do
                match! h.Buckets.QueryBucketRows(other, h.Query, h.Additive, grouping) with
                | None -> ()
                | Some groups ->
                    Expect.equal (groups |> List.map fst) h.Additive "one group per metric, in the order named"

                    Expect.isTrue
                        (groups |> List.forall (snd >> List.isEmpty))
                        $"{grouping.Grain}: a scope that holds nothing reads no bucket"
        }
    ]