// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IHeldFactRowDisclosureGateContract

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

// ─── IHeldFactRowDisclosureGate contract pack (Phase 1126) ───────────
//
// Parametrised laws for any `IHeldFactRowDisclosureGate`. The row form's
// whole contract is that it judges as the id form judges, so every law is
// stated against the implementation's own id form over the same store:
//
//   1. Over the rows of stored facts, as a door reads them, the verdicts and
//      the audit rows are the id form's.
//   2. An id the caller holds no row for is denied `unknown-fact`, exactly
//      as the id form denies an id the scope does not hold.
//   3. A held row whose id is not named is not judged.
//
// `figureTests` holds a gate over a store that answers with figures it holds
// no fact for (`IDisclosureTaintFigureSource`) to a gate over a store that
// holds each as a fact, both read from the same history:
//
//   4. A contributing party's access row is written for its own figures.
//   5. A figure inherits the restriction its run's inputs carry.
//   6. Its verdicts and audit rows are the stored facts'.
//   7. A figure nobody can say the derivation of is withheld, and never shown
//      as one derived from nothing.
//   8. So is a figure whose run names a fact no store holds.
//
// The factory hands back a fresh harness, so concurrent runs cannot
// interfere.

/// What a binding supplies: the store and audit stream the gate reads and
/// writes, the id form the row form must agree with, the row form itself,
/// and a scope (by id, and as the resolved scope a request would carry).
type RowGateHarness = {
    Store: IFactStore
    Events: IEventStore
    IdForm: IFactDisclosureGate
    Rows: IHeldFactRowDisclosureGate
    ScopeId: string
    Scope: ResolvedScope
}

let private q2: TemporalExtent =
    KernelFixtures.period
        (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "Q2-2026")

let private draftWith (metric: string) (disclosure: Disclosure) : FactDraft = {
    Subject = {
        Hierarchy = "geography"
        Path = [ "uk" ]
    }
    Metric = MetricRef metric
    Value = KernelFixtures.scalar 100m
    Period = q2
    Method = Computed("rollup", "1", "p0")
    Evidence = {
        ResultRef = None
        InputHashes = [ "hashA" ]
        TriggerRef = None
    }
    Confidence = None
    Disclosure = disclosure
}

let private assertFact (h: RowGateHarness) (draft: FactDraft) : Async<Fact> = async {
    match! h.Store.Assert(TestScope.resolved h.ScopeId, draft) with
    | Ok fact -> return fact
    | Error e -> return failtestf "assert failed: %s" (FactStoreError.describe e)
}

/// The id form's verdicts and audit rows, then the row form's over the rows
/// of the facts a door's own reads return.
let private bothForms (h: RowGateHarness) (ids: string list) = async {
    let rowsOf (rows: ModuleEvent list) =
        rows |> List.map (fun e -> e.EventType, e.Payload) |> List.sort

    let! before = h.Events.ReadBySource(h.ScopeId, FactEvents.SourceModule)
    let! byId = h.IdForm.Check(h.Scope, "user-1", FactRetrieval, ids)
    let! afterId = h.Events.ReadBySource(h.ScopeId, FactEvents.SourceModule)

    let! read =
        ids
        |> List.map (fun factId -> h.Store.Get(h.Scope, factId) |> TestScope.ok)
        |> Async.Sequential

    let held = read |> Array.choose id |> Array.map HeldFactRow.ofFact |> List.ofArray

    let! byRows = h.Rows.CheckHeldRows(h.Scope, "user-1", FactRetrieval, ids, held)
    let! afterRows = h.Events.ReadBySource(h.ScopeId, FactEvents.SourceModule)

    return byId, rowsOf (afterId |> List.skip before.Length), byRows, rowsOf (afterRows |> List.skip afterId.Length)
}

let tests (name: string) (factory: unit -> RowGateHarness) =
    testList $"{name} — IHeldFactRowDisclosureGate contract" [

        testCaseAsync "the row form's verdicts and audit rows are the id form's"
        <| async {
            let h = factory ()
            let! surfaceable = assertFact h (draftWith "revenue" Surfaceable)
            let! internal' = assertFact h (draftWith "margin" Internal)
            let! restricted = assertFact h (draftWith "syndicated" (Restricted "vendor-terms"))
            let ids = [ surfaceable.FactId; internal'.FactId; restricted.FactId ]

            let! byId, idRows, byRows, rowRows = bothForms h ids

            Expect.equal byRows byId "the same verdict for every id"
            Expect.equal rowRows idRows "the same audit rows"
            Expect.equal (byId.TryFind surfaceable.FactId) (Some FactDisclosable) "the oracle admits the open fact"
            Expect.isNonEmpty idRows "the oracle audited its denies, so the rows compared are not vacuous"
        }

        testCaseAsync "an id with no held row is denied as an unknown id is"
        <| async {
            let h = factory ()
            let! byId, idRows, byRows, rowRows = bothForms h [ "no-such-fact" ]

            Expect.equal (byRows.TryFind "no-such-fact") (Some(FactNotDisclosable "unknown-fact")) "denied, never open"
            Expect.equal byRows byId "as the id form denies it"
            Expect.equal rowRows idRows "and audited as the id form audits it"
        }

        testCaseAsync "a held row whose id is not named is not judged"
        <| async {
            let h = factory ()
            let! named = assertFact h (draftWith "revenue" Surfaceable)
            let! extra = assertFact h (draftWith "margin" Surfaceable)

            let! verdicts =
                h.Rows.CheckHeldRows(
                    h.Scope,
                    "user-1",
                    FactRetrieval,
                    [ named.FactId ],
                    [ HeldFactRow.ofFact named; HeldFactRow.ofFact extra ]
                )

            Expect.equal (verdicts |> Map.keys |> List.ofSeq) [ named.FactId ] "only the named id has a verdict"
        }
    ]

/// What a figure binding supplies: a store with nothing written to it yet, the
/// audit stream, and the row form of a gate made over the store with a taint
/// configuration.
type FigureGateHarness = {
    Store: IFactStore
    Events: IEventStore
    Scope: ResolvedScope
    Rows: DisclosureTaintConfig -> IHeldFactRowDisclosureGate
    /// Writes one run of figures naming `inputs`, and answers the rows a door
    /// reads them back as, in one order whatever the store.
    Write: string list -> HeldFactRow list
}

/// The data-object version the runs name, which a restricted fact produced.
let private source = "sha256:" + String('c', 64)

/// The party's policy, shown at the browse and carried on, and the source's,
/// shown nowhere.
let private figurePolicies: DisclosurePolicy list = [
    {
        PolicyRef = "party-terms"
        Mode = TaintPropagating
        PermitSurfaces = [ FactBrowse ]
        ContributorScope = Some "party-a"
    }
    {
        PolicyRef = "source-terms"
        Mode = TaintPropagating
        PermitSurfaces = []
        ContributorScope = Some "party-b"
    }
]

let private figureConfig = DisclosureTaintConfig.ofLists figurePolicies []

let private plantSource (h: FigureGateHarness) = async {
    let! planted =
        h.Store.Assert(
            h.Scope,
            {
                draftWith "source" (Restricted "source-terms") with
                    Value = Series(HostKey source, None)
            }
        )

    match planted with
    | Ok _ -> ()
    | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)
}

/// The verdicts on `rows` in their order, and the audit rows written.
let private judgeFigures (h: FigureGateHarness) config surface (rows: HeldFactRow list) = async {
    let! before = h.Events.ReadBySource(h.Scope.ScopeId, FactEvents.SourceModule)
    let ids = rows |> List.map _.FactId
    let! verdicts = (h.Rows config).CheckHeldRows(h.Scope, "user-1", surface, ids, rows)
    let! after = h.Events.ReadBySource(h.Scope.ScopeId, FactEvents.SourceModule)
    let seen = before |> List.map _.Id |> Set.ofList

    return
        ids |> List.map verdicts.TryFind,
        after
        |> List.filter (fun e -> not (seen.Contains e.Id))
        |> List.map (fun e -> e.EventType, e.Payload)
        |> List.sort
}

/// The laws of a gate over `answered`, a store that answers with figures it
/// holds no fact for, held to `stored`, one that holds a fact for each: each a
/// fresh harness for a column classified as it is asked.
let figureTests (name: string) (stored: Disclosure -> FigureGateHarness) (answered: Disclosure -> FigureGateHarness) =
    let written (h: FigureGateHarness) (inputs: string list) = async {
        do! plantSource h
        let rows = h.Write inputs
        Expect.isNonEmpty rows "the run wrote figures"
        return rows
    }

    testList $"{name} — IHeldFactRowDisclosureGate over figures no fact is held for" [

        testCaseAsync "a contributing party's access row is written for each of its own figures"
        <| async {
            let h = answered (Restricted "party-terms")
            let! rows = written h []
            let! verdicts, audit = judgeFigures h figureConfig FactBrowse rows

            Expect.allEqual verdicts (Some FactDisclosable) "the party's policy permits the surface"

            Expect.equal
                (audit
                 |> List.filter (fun (kind, payload) ->
                     kind = DisclosureEvents.AccessedType && payload.Contains "party-a")
                 |> List.length)
                rows.Length
                "and the party has a row for each"
        }

        testCaseAsync "a figure whose run names a restricted input is withheld under that restriction"
        <| async {
            let h = answered Surfaceable
            let! rows = written h [ source ]
            let! verdicts, _ = judgeFigures h figureConfig FactBrowse rows

            Expect.allEqual
                verdicts
                (Some(FactNotDisclosable(DisclosureContributorScope.unsatisfiedRef [ "party-b" ])))
                "as a stored fact of the same inputs is"
        }

        testCaseAsync "the verdicts and audit rows are the stored facts'"
        <| async {
            for own in
                [
                    Surfaceable
                    Internal
                    Restricted "party-terms"
                    Restricted "source-terms"
                    Restricted "unregistered"
                ] do
                for inputs in [ []; [ source ] ] do
                    let ofStored, ofAnswered = stored own, answered own
                    let! storedRows = written ofStored inputs
                    let! answeredRows = written ofAnswered inputs

                    Expect.equal
                        (answeredRows |> List.map (fun r -> r.FactId, r.Disclosure))
                        (storedRows |> List.map (fun r -> r.FactId, r.Disclosure))
                        "the two stores answer with the same figures"

                    for accepting in [ None; Some []; Some [ "party-b" ] ] do
                        let config =
                            DisclosureTaintConfig.ofLists figurePolicies [
                                match accepting, (List.head storedRows).Derivation with
                                | Some scopes, FigureDerivation.Fact { Method = Computed(operation, _, _) } -> {
                                    OperationId = operation
                                    Rationale = "a total names no member"
                                    AcceptingScopes = scopes
                                    Versions = []
                                  }
                                | _ -> ()
                            ]

                        for surface in [ FactBrowse; FactExport ] do
                            let! expected = judgeFigures ofStored config surface storedRows
                            let! actual = judgeFigures ofAnswered config surface answeredRows
                            Expect.equal actual expected $"{own}, inputs %A{inputs}, accepting %A{accepting}, {surface}"
        }

        testCaseAsync "a figure whose run names a fact no store holds is withheld, and shown where nothing walks taint"
        <| async {
            let h = answered Surfaceable
            let! rows = written h [ FactInput.ofFactId (String('d', 64)) ]
            let! verdicts, _ = judgeFigures h figureConfig FactBrowse rows

            Expect.allEqual
                verdicts
                (Some(FactNotDisclosable DisclosureStages.UnknownDerivationRef))
                "an input nobody can find is not one that carries nothing"

            let! inert, _ = judgeFigures h DisclosureTaintConfig.empty FactBrowse rows
            Expect.allEqual inert (Some FactDisclosable) "and nothing asks where no policy taints"
        }

        testCaseAsync "a figure nobody can say the derivation of is withheld, and shown where nothing walks taint"
        <| async {
            let h = answered Surfaceable
            let! rows = written h [ source ]

            let misplaced =
                let start = DateTime(1999, 1, 1, 0, 0, 0, DateTimeKind.Utc)

                {
                    Subject = {
                        Hierarchy = "nowhere"
                        Path = [ "at-all" ]
                    }
                    PeriodFrom = start
                    PeriodTo = start.AddDays 1.0
                }

            for derivation in [ FigureDerivation.Unknown; FigureDerivation.Place misplaced ] do
                let lost = rows |> List.map (fun r -> { r with Derivation = derivation })
                let! verdicts, audit = judgeFigures h figureConfig FactBrowse lost

                Expect.allEqual
                    verdicts
                    (Some(FactNotDisclosable DisclosureStages.UnknownDerivationRef))
                    "never shown as derived from nothing"

                Expect.equal audit.Length rows.Length "and each refusal is audited"
                let! inert, _ = judgeFigures h DisclosureTaintConfig.empty FactBrowse lost
                Expect.allEqual inert (Some FactDisclosable) "no walk, and nothing it would have to know"
        }
    ]