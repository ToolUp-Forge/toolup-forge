// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IDisclosureTaintIndexSourceContract

open System
open Expecto
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Tests.KernelFixtures

// ─── IDisclosureTaintIndexSource — the conformance pack ──────────────
//
// A fact store that keeps each scope's disclosure-taint index answers, for
// every scope and after every write, exactly the index rebuilt from its own
// whole listing (`DisclosureTaintIndex.ofFacts` over the facts it holds,
// superseded facts included). Three laws:
//
//  1. after any write the index equals the rebuild;
//  2. the index does not depend on the order writes land in (the delta is a
//     lattice join, so two scopes written in opposite orders agree);
//  3. reading again rebuilds nothing: where the store counts its rebuilds,
//     the count moves at most once, on the first read of a scope, and never
//     on a later read or after a later write.
//
// A store that offers `IDisclosureTaintAncestrySource` too binds
// `ancestryTests`. Its first law is the one the disclosure gate rests on: for
// any set of ids, the walk over the ancestry answers what the walk over the
// whole index answers. A gate over the store then decides as one that reads
// the whole index. The rest say what is in the answer: the ancestry of an
// input no stored fact carries, nothing for an id nobody holds, nothing of
// another scope, and no more as unrelated facts are written.

/// What an implementation hands the pack: the index source, the fact store
/// that writes it (usually the same object), two fresh scopes, and the
/// store's rebuild counter when it exposes one.
type TaintIndexHarness = {
    Source: IDisclosureTaintIndexSource
    Store: IFactStore
    ScopeA: string
    ScopeB: string
    Rebuilds: (unit -> int64) option
}

let private q2: TemporalExtent =
    period
        (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "Q2-2026")

let private draft (subjectMember: string) (metric: string) (inputs: string list) (value: FactValue) : FactDraft = {
    Subject = {
        Hierarchy = "geography"
        Path = [ subjectMember ]
    }
    Metric = MetricRef metric
    Value = value
    Period = q2
    Method = Computed("rollup", "1", "p0")
    Evidence = {
        ResultRef = None
        InputHashes = inputs
        TriggerRef = None
    }
    Confidence = None
    Disclosure = Surfaceable
}

/// A tainted producer, a fact derived from it, and an unrelated fact.
let private producer = {
    draft "uk" "raw" [ "dov-in" ] (Series(HostKey "dov-raw", None)) with
        Disclosure = Restricted "licensed"
}

let private derived = {
    draft "uk" "derived" [ "dov-raw" ] (scalar 1m) with
        Method = Computed("passthrough", "1", "p0")
}

let private unrelated = draft "fr" "revenue" [ "sha256:fr" ] (scalar 2m)

/// The producer's next version in its lineage: it supersedes the first.
let private producerV2 = {
    producer with
        Evidence = {
            producer.Evidence with
                InputHashes = [ "dov-in-2" ]
        }
}

let private ok (label: string) (r: Result<'T, FactStoreError>) : 'T =
    match r with
    | Ok v -> v
    | Error e -> failtestf "%s: expected Ok, got %s" label (FactStoreError.describe e)

let private wholeStore (store: IFactStore) (scope: string) =
    store.Query(
        TestScope.resolved scope,
        {
            FactQuery.all with
                IncludeSuperseded = true
        }
    )
    |> TestScope.ok

/// The index `source` answers for `scope`, asserted equal to the rebuild.
let private agrees (h: TaintIndexHarness) (label: string) (scope: string) = async {
    let! index = h.Source.ReadTaintIndex(TestScope.resolved scope)
    let! all = wholeStore h.Store scope
    Expect.equal index (DisclosureTaintIndex.ofFacts all) label
    return index
}

// ── The ancestry laws ──────────────────────────────────────────────

/// Every ingredient the walk reads: two tainting policies of two contributing
/// parties, one that taints nothing, and a routine narrowed to one version.
let private walkConfig =
    let policy (policyRef: string) (mode: DisclosureMode) (party: string option) = {
        PolicyRef = policyRef
        Mode = mode
        PermitSurfaces = [ FactRetrieval ]
        ContributorScope = party
    }

    DisclosureTaintConfig.ofLists [
        policy "licensed" TaintPropagating (Some "party-a")
        policy "licensed-b" TaintPropagating (Some "party-b")
        policy "plain-hold" Plain (Some "party-a")
    ] [
        {
            OperationId = "aggregate"
            Rationale = "the aggregate names no member"
            AcceptingScopes = [ "party-a" ]
            Versions = [ "1" ]
        }
    ]

let private walkFrom (index: DisclosureTaintIndex) : string -> TaintOutcome =
    DisclosureTaint.analyzeIndex walkConfig index (DisclosureTaintIndex.upstream index)

/// Thirty facts over a dozen data-object versions, drawn from `seed`, each made
/// from the ids written before it: a fact may take several versions, one nobody
/// produced and one it produced itself, and may name earlier facts; several
/// facts may produce one version, and versions may go round in a circle.
let private drawnDrafts (seed: int) : (string list -> FactDraft) list =
    let rng = Random seed
    let version () = $"dov-{rng.Next 12}"

    [
        for i in 1..30 ->
            fun (written: string list) -> {
                draft
                    "uk"
                    $"drawn-{seed}-{i}"
                    [
                        for _ in 1 .. rng.Next 4 do
                            version ()

                        if not written.IsEmpty && rng.Next 3 = 0 then
                            FactInput.ofFactId written[rng.Next written.Length]
                    ]
                    (scalar (decimal i)) with
                    Method =
                        Computed((if rng.Next 4 = 0 then "aggregate" else "passthrough"), string (1 + rng.Next 2), "p0")
                    Value =
                        (if rng.Next 2 = 0 then
                             Series(HostKey(version ()), None)
                         else
                             scalar (decimal i))
                    Disclosure =
                        (match rng.Next 6 with
                         | 0 -> Restricted "licensed"
                         | 1 -> Restricted "licensed-b"
                         | 2 -> Restricted "plain-hold"
                         | _ -> Surfaceable)
            }
    ]

/// The ancestry `h`'s source answers in `scope`, which its whole index has to
/// have been read in first: a store may answer `None` until then.
let private ancestryOf (h: TaintIndexHarness) (scope: string) (factIds: string list) (inputs: string list) = async {
    let source = h.Source :?> IDisclosureTaintAncestrySource

    match! source.ReadTaintAncestry(TestScope.resolved scope, factIds, inputs) with
    | Some ancestry -> return ancestry
    | None -> return failtest "a scope whose index has been read answers its ancestry"
}

/// `ancestry` holds at least the ancestry in `whole`, and nothing `whole` does
/// not hold as it holds it.
let private isAncestryIn whole factIds inputs (ancestry: DisclosureTaintIndex) (label: string) =
    for factId, node in DisclosureTaintIndex.toEntries ancestry do
        Expect.equal (DisclosureTaintIndex.tryNode factId whole) (Some node) $"{label}: {factId} as the index holds it"

    let needed =
        DisclosureTaintIndex.factIds (DisclosureTaintIndex.ancestry factIds inputs whole)

    Expect.isEmpty
        (Set.difference needed (DisclosureTaintIndex.factIds ancestry))
        $"{label}: nothing upstream is missing"

/// `inner` offering its whole index and no ancestry.
type private WholeIndexStore(inner: IFactStore, source: IDisclosureTaintIndexSource) =
    interface IFactStore with
        member _.Assert(scope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = inner.Get(scope, factId)
        member _.Query(scope, query) = inner.Query(scope, query)

        member _.QueryWithCompetition(scope, query) =
            inner.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope, factId) =
            inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, query) = inner.QueryPopulation(scope, query)

    interface IDisclosureTaintIndexSource with
        member _.ReadTaintIndex scope = source.ReadTaintIndex scope

/// What a gate over `store` decides of `ids`, each alone, together and as the
/// inputs of a figure, at two surfaces, and every audit row it writes.
let private decided (store: IFactStore) (scope: string) (ids: string list) = async {
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let gate =
        FactDisclosureGate.createWithTaint walkConfig store events :> IFactDisclosureGate

    let resolved = TestScope.resolved scope
    let verdicts = ResizeArray()

    for surface in [ FactRetrieval; FactExport ] do
        for asked in ids :: List.map List.singleton ids do
            let! checked' = gate.Check(resolved, "reader", surface, asked)
            let! figure = DerivedFigure.judgeAt gate resolved "reader" [ surface ] "aggregate" "1" asked
            verdicts.Add(surface, checked', figure)

    let! rows = events.ReadBySource(scope, FactEvents.SourceModule)
    return List.ofSeq verdicts, rows |> List.map (fun e -> e.EventType, e.Payload) |> List.sort
}

/// The laws of `IDisclosureTaintAncestrySource`, for a harness whose source
/// offers it.
let ancestryTests (name: string) (harness: unit -> TaintIndexHarness) =
    let drawn (h: TaintIndexHarness) (scope: string) (drafts: (string list -> FactDraft) list) = async {
        let ids = ResizeArray<string>()

        for draft in drafts do
            let! written = h.Store.Assert(TestScope.resolved scope, draft (List.ofSeq ids))
            ids.Add((ok "seed" written).FactId)

        let! whole = h.Source.ReadTaintIndex(TestScope.resolved scope)
        return List.ofSeq ids, whole
    }

    let seeded h scope (drafts: FactDraft list) =
        drawn h scope (drafts |> List.map (fun draft _ -> draft))

    testList $"{name} — IDisclosureTaintAncestrySource contract" [

        testCaseAsync "for any set of ids the walk over the ancestry is the walk over the whole index"
        <| async {
            for seed in [ 1; 2; 3 ] do
                let h = harness ()
                let! ids, whole = drawn h h.ScopeA (drawnDrafts seed)
                let rng = Random seed

                let sets =
                    [ []; ids ]
                    @ (ids |> List.map List.singleton)
                    @ List.init 10 (fun _ -> ids |> List.filter (fun _ -> rng.Next 5 = 0))

                for asked in sets do
                    let! ancestry = ancestryOf h h.ScopeA asked []
                    isAncestryIn whole asked [] ancestry $"seed {seed}"

                    for factId in asked do
                        let outcome = walkFrom ancestry factId

                        // The labels, the contributing parties, the crossings
                        // and the findings, all of them the outcome's fields.
                        Expect.equal outcome (walkFrom whole factId) $"seed {seed}: the walk from {factId}"

                Expect.exists
                    ids
                    (fun factId -> not (walkFrom whole factId).InheritedPolicyRefs.IsEmpty)
                    "something taints"
        }

        testCaseAsync "a gate decides, and audits, as one that reads the whole index"
        <| async {
            let h = harness ()
            let! ids, _ = drawn h h.ScopeA (drawnDrafts 4)
            let! narrow = decided h.Store h.ScopeA ids
            let! whole = decided (WholeIndexStore(h.Store, h.Source)) h.ScopeA ids
            Expect.equal narrow whole "every verdict, every figure and every audit row"

            let verdicts, rows = whole
            Expect.isNonEmpty rows "some of them audited"

            Expect.exists
                verdicts
                (fun (_, checked', _) -> checked' |> Map.exists (fun _ v -> v = FactNotDisclosable "licensed"))
                "some of them denied for what they inherit"
        }

        testCaseAsync "a fact named as an input is upstream, and so is what it was derived from"
        <| async {
            let h = harness ()
            let! ids, _ = seeded h h.ScopeA [ producer; derived; unrelated ]
            let derivedId = ids[1]

            let naming = draft "uk" "named" [ FactInput.ofFactId derivedId ] (scalar 3m)
            let! written = h.Store.Assert(TestScope.resolved h.ScopeA, naming)
            let named = (ok "named" written).FactId

            // No whole-index read since the write: the write left it answerable.
            let! ancestry = ancestryOf h h.ScopeA [ named ] []
            let! whole = h.Source.ReadTaintIndex(TestScope.resolved h.ScopeA)
            isAncestryIn whole [ named ] [] ancestry "a computed lineage"
            Expect.equal (walkFrom ancestry named) (walkFrom whole named) "the same walk"
            Expect.equal (walkFrom ancestry named).InheritedPolicyRefs [ "licensed" ] "which reaches the restriction"
        }

        testCaseAsync "an input no stored fact carries brings what it names and what produced it"
        <| async {
            let h = harness ()
            let! ids, whole = seeded h h.ScopeA [ producer; derived; unrelated; producerV2 ]

            let inputs = [
                "dov-raw"
                FactInput.ofFactId ids[2]
                "dov-nobody-produced"
                "fact:nobody-holds"
            ]

            let! ancestry = ancestryOf h h.ScopeA [] inputs
            isAncestryIn whole [] inputs ancestry "the inputs' ancestry"

            for id in [ ids[0]; ids[2]; ids[3] ] do
                Expect.isSome (DisclosureTaintIndex.tryNode id ancestry) "both producers and the named fact"
        }

        testCaseAsync "an id the scope does not hold has no node, and hides none"
        <| async {
            let h = harness ()
            let! ids, whole = seeded h h.ScopeA [ producer; derived ]
            let! alone = ancestryOf h h.ScopeA [ "nobody-holds" ] []
            Expect.isEmpty alone.Nodes "nothing for it"
            let asked = [ "nobody-holds"; ids[1] ]
            let! beside = ancestryOf h h.ScopeA asked []
            isAncestryIn whole asked [] beside "beside one it holds"

            let! _ = h.Source.ReadTaintIndex(TestScope.resolved h.ScopeB)
            let! other = ancestryOf h h.ScopeB ids [ "dov-raw" ]
            Expect.isEmpty other.Nodes "and nothing of another scope"
        }

        testCaseAsync "unrelated facts add nothing to an answer"
        <| async {
            let h = harness ()
            let! ids, _ = seeded h h.ScopeA [ producer; derived ]
            let! before = ancestryOf h h.ScopeA [ ids[1] ] []

            let! more =
                h.Store.AssertBatch(
                    TestScope.resolved h.ScopeA,
                    [
                        for i in 1..25 -> draft "fr" $"unrelated-{i}" [ $"dov-other-{i}" ] (scalar (decimal i))
                    ]
                )

            ok "unrelated" more |> ignore
            let! after = ancestryOf h h.ScopeA [ ids[1] ] []
            Expect.equal after before "the same nodes"
            Expect.equal (Map.count after.Nodes) 2 "the fact's and its producer's"
        }
    ]

let tests (name: string) (harness: unit -> TaintIndexHarness) =
    testList $"{name} — IDisclosureTaintIndexSource contract" [

        testCaseAsync "after every write the index equals the index rebuilt from the store"
        <| async {
            let h = harness ()
            let! empty = agrees h "an empty scope" h.ScopeA
            Expect.isEmpty empty.Nodes "an empty scope holds no node"

            let! p = h.Store.Assert(TestScope.resolved h.ScopeA, producer)
            let p = ok "producer" p
            let! _ = agrees h "after a scalar assert" h.ScopeA

            let! batch = h.Store.AssertBatch(TestScope.resolved h.ScopeA, [ derived; unrelated ])
            ok "batch" batch |> ignore
            let! _ = agrees h "after a batch" h.ScopeA

            let! v2 = h.Store.Assert(TestScope.resolved h.ScopeA, producerV2)
            ok "v2" v2 |> ignore
            let! afterSupersession = agrees h "after a supersession" h.ScopeA

            Expect.isSome
                (DisclosureTaintIndex.tryNode p.FactId afterSupersession)
                "the superseded producer is still a node: a derived fact may cite what it produced"

            let! again = h.Store.Assert(TestScope.resolved h.ScopeA, producer)
            ok "again" again |> ignore
            let! afterIdempotent = agrees h "after an idempotent assert" h.ScopeA
            Expect.equal afterIdempotent afterSupersession "an idempotent write moves no node"

            let! other = agrees h "another scope" h.ScopeB
            Expect.isEmpty other.Nodes "a write in one scope adds no node to another"
        }

        testCaseAsync "the index does not depend on the order the writes landed in"
        <| async {
            let h = harness ()
            let writes = [ producer; derived; unrelated; producerV2 ]

            for d in writes do
                let! r = h.Store.Assert(TestScope.resolved h.ScopeA, d)
                ok "forward" r |> ignore

            for d in List.rev writes do
                let! r = h.Store.Assert(TestScope.resolved h.ScopeB, d)
                ok "reverse" r |> ignore

            let! forward = agrees h "written forward" h.ScopeA
            let! reverse = agrees h "written in reverse" h.ScopeB

            Expect.equal forward reverse "the same facts in either order are the same index"
            Expect.equal (Map.count forward.Nodes) writes.Length "a node per stored fact"
        }

        testCaseAsync "reading again rebuilds nothing, and neither does a later write"
        <| async {
            let h = harness ()

            let rebuilds () =
                h.Rebuilds |> Option.map (fun read -> read ()) |> Option.defaultValue 0L

            let! batch = h.Store.AssertBatch(TestScope.resolved h.ScopeA, [ producer; derived ])
            ok "seed" batch |> ignore

            let before = rebuilds ()
            let! first = agrees h "the first read" h.ScopeA
            let afterFirst = rebuilds ()
            Expect.isLessThanOrEqual (afterFirst - before) 1L "the first read rebuilds at most once"

            let! second = agrees h "a second read" h.ScopeA
            Expect.equal second first "a second read answers the same index"

            let! r = h.Store.Assert(TestScope.resolved h.ScopeA, unrelated)
            ok "a later write" r |> ignore
            let! _ = agrees h "a read after a later write" h.ScopeA

            Expect.equal (rebuilds ()) afterFirst "neither a later read nor a later write rebuilt the index"
        }
    ]