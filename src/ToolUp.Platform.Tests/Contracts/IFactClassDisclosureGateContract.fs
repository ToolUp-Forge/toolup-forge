// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IFactClassDisclosureGateContract

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Compose

// ─── IFactClassDisclosureGate contract pack ──────────────────────────
//
// Parametrised laws for any `IFactClassDisclosureGate`. The class form's
// whole contract is that serving a grouped read on its verdict is the same as
// judging every head the read sums, so every law is stated against the
// implementation's own row form over the same heads:
//
//   1. A class verdict never admits what the row form would refuse: where it
//      admits, the row form discloses every head of every class.
//   2. Where it admits, it writes the audit rows the row form writes for
//      those heads; where it sends the read to the heads, it writes none, so
//      the heads are audited once, where they are judged.
//   3. Under a composed declassification budget a class verdict is charged
//      or declined, never skipped: where it sends the read to the heads it
//      asks the ledger nothing (the heads are charged there, once), and where
//      it admits a read whose heads the row form charges, it charges too.
//
// Each read is a corpus of facts written to a fresh harness's store, grouped
// by metric and classification as a store's grouped read would group them.

/// What a binding supplies: the store the heads are written to, the audit
/// stream the gate writes, the class form and the row form it must agree
/// with, the scope, the surface the read is judged at, the ambient request
/// context of the binding's configuration (a purpose claim, a viewer), and,
/// where a declassification budget is composed, how many reservations its
/// ledger has been asked for so far.
type ClassGateHarness = {
    Store: IFactStore
    Events: IEventStore
    Classes: IFactClassDisclosureGate
    Rows: IHeldFactRowDisclosureGate
    ScopeId: string
    Scope: ResolvedScope
    Surface: FactEgressSurface
    Within: Async<unit> -> Async<unit>
    Reservations: (unit -> int) option
}

let private q2: TemporalExtent =
    KernelFixtures.period
        (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "Q2-2026")

/// A fact of `metric` for the subject `path`, classified `disclosure`.
let draftOf (metric: string) (path: string) (disclosure: Disclosure) : FactDraft = {
    Subject = {
        Hierarchy = "geography"
        Path = [ path ]
    }
    Metric = MetricRef metric
    Value = KernelFixtures.scalar 100m
    Period = q2
    Method = Computed("rollup", "1", "p0")
    Evidence = {
        ResultRef = None
        InputHashes = [ "hash-" + path ]
        TriggerRef = None
    }
    Confidence = None
    Disclosure = disclosure
}

/// The reads every binding is held to, whatever its configuration: one where
/// every head is open, and one where a class of each kind the base gate
/// decides differently is summed beside open ones.
let corpora: (string * FactDraft list) list = [
    "every head open",
    [
        for path in [ "uk"; "fr"; "de" ] do
            draftOf "revenue" path Surfaceable
            draftOf "units" path Surfaceable
    ]
    "an internal, a restricted and an unregistered class beside open ones",
    [
        draftOf "revenue" "uk" Surfaceable
        draftOf "revenue" "fr" Internal
        draftOf "units" "uk" Surfaceable
        draftOf "units" "fr" (Restricted "vendor-terms")
        draftOf "units" "de" (Restricted "unregistered")
    ]
]

/// The heads as a store's grouped read by classification groups them: one
/// group per metric in first-appearance order, one class per classification
/// in ordinal order, its representative its least fact id. The buckets are
/// not read by the gate, and are left empty.
let classesOf (heads: HeldFactRow list) : FactBucketClassGroup list =
    heads
    |> List.groupBy _.Metric
    |> List.map (fun (metric, rows) -> {
        Metric = MetricRef metric
        Buckets = []
        Classes =
            rows
            |> List.groupBy (fun r -> Disclosure.toString r.Disclosure)
            |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
            |> List.map (fun (disclosure, members) -> {
                Disclosure = disclosure
                Representative =
                    members
                    |> List.map _.FactId
                    |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
                    |> List.head
                Count = members.Length
            })
    })

let private written (h: ClassGateHarness) (drafts: FactDraft list) : Async<HeldFactRow list> = async {
    let! facts =
        drafts
        |> List.map (fun draft -> async {
            match! h.Store.Assert(h.Scope, draft) with
            | Ok fact -> return HeldFactRow.ofFact fact
            | Error e -> return failtestf "assert failed: %s" (FactStoreError.describe e)
        })
        |> Async.Sequential

    return facts |> List.ofArray |> List.distinctBy _.FactId
}

let private auditSince (h: ClassGateHarness) (seen: int) = async {
    let! rows = h.Events.ReadBySource(h.ScopeId, FactEvents.SourceModule)

    return
        rows
        |> List.skip seen
        |> List.map (fun e -> e.EventType, e.Payload)
        |> List.sort,
        rows.Length
}

/// The class form's verdict and audit rows over `drafts`, then the row form's
/// verdicts and audit rows over the same heads, both in the binding's context.
let private bothForms (h: ClassGateHarness) (drafts: FactDraft list) = async {
    let! heads = written h drafts
    let ids = heads |> List.map _.FactId
    let mutable verdict = FactClassVerdict.Admitted
    let mutable verdicts = Map.empty

    let! _, start = auditSince h 0

    do!
        h.Within(
            async {
                let! v = h.Classes.JudgeClasses(h.Scope, "user-1", h.Surface, classesOf heads)
                verdict <- v
            }
        )

    let! classRows, afterClass = auditSince h start

    do!
        h.Within(
            async {
                let! v = h.Rows.CheckHeldRows(h.Scope, "user-1", h.Surface, ids, heads)
                verdicts <- v
            }
        )

    let! rowRows, _ = auditSince h afterClass
    return heads, verdict, classRows, verdicts, rowRows
}

let tests (name: string) (bindingCorpora: (string * FactDraft list) list) (factory: unit -> ClassGateHarness) =
    let reads = corpora @ bindingCorpora
    let budgeted = (factory ()).Reservations.IsSome

    testList $"{name} — IFactClassDisclosureGate contract" [

        testCaseAsync "a class verdict never admits what the row form would refuse"
        <| async {
            for read, drafts in reads do
                let! heads, verdict, _, verdicts, _ = bothForms (factory ()) drafts

                match verdict with
                | FactClassVerdict.Admitted ->
                    for head in heads do
                        Expect.equal
                            (verdicts.TryFind head.FactId)
                            (Some FactDisclosable)
                            (sprintf "%s: admitted, so the row form discloses %s" read head.FactId)
                | FactClassVerdict.RowsNeeded reason ->
                    Expect.isNotEmpty reason (sprintf "%s: sent to the heads with a named reason" read)
        }

        testCaseAsync "an admitted verdict writes the row form's audit rows, and one sent to the heads writes none"
        <| async {
            for read, drafts in reads do
                let! _, verdict, classRows, _, rowRows = bothForms (factory ()) drafts

                match verdict with
                | FactClassVerdict.Admitted ->
                    Expect.equal classRows rowRows (sprintf "%s: the row form's audit rows" read)
                | FactClassVerdict.RowsNeeded _ ->
                    Expect.isEmpty classRows (sprintf "%s: nothing audited before the heads are judged" read)
        }

        if budgeted then
            testCaseAsync "under a composed budget a class verdict is charged or declined, never skipped"
            <| async {
                let mutable charging = 0

                for read, drafts in reads do
                    let h = factory ()
                    let reserved = h.Reservations.Value
                    let! heads = written h drafts
                    let before = reserved ()
                    let mutable verdict = FactClassVerdict.Admitted

                    do!
                        h.Within(
                            async {
                                let! v = h.Classes.JudgeClasses(h.Scope, "user-1", h.Surface, classesOf heads)
                                verdict <- v
                            }
                        )

                    let byClass = reserved () - before

                    // The same heads, judged one by one, in a fresh harness.
                    let rowsHarness = factory ()
                    let! rowHeads = written rowsHarness drafts

                    do!
                        rowsHarness.Within(
                            rowsHarness.Rows.CheckHeldRows(
                                rowsHarness.Scope,
                                "user-1",
                                rowsHarness.Surface,
                                rowHeads |> List.map _.FactId,
                                rowHeads
                            )
                            |> Async.Ignore
                        )

                    let byRows = rowsHarness.Reservations.Value()

                    if byRows > 0 then
                        charging <- charging + 1

                    match verdict with
                    | FactClassVerdict.RowsNeeded _ ->
                        Expect.equal byClass 0 (sprintf "%s: sent to the heads, and the ledger asked nothing" read)
                    | FactClassVerdict.Admitted ->
                        Expect.equal
                            (byClass > 0)
                            (byRows > 0)
                            (sprintf "%s: admitted, and charged where the row form charges" read)

                Expect.isGreaterThan charging 0 "a read the row form charges was judged, so the law is not vacuous"
            }
    ]