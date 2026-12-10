// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IModelledFactStoreContract

open System
open System.Text.Json
open Expecto
open Fuaran.Facts
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Tests
open ToolUp.Facts

// ─── IModelledFactStore contract pack ────────────────────────────────
//
// Parametrised tests for any `IModelledFactStore` implementation: publish,
// read and query parity. A record round-trips byte for byte, a replay is a
// no-op, a different record under a stored id refuses the whole publish
// with nothing written, an id that is not the record's frame is refused,
// every query clause admits what it says, answers come in one order, and a
// scope holds only its own records (GP 4). Each case asks the harness for a
// fresh store and works in scopes of its own, so runs cannot interfere.

/// The record fixtures the pack publishes, shared with the stores' own tests.
module Fixtures =

    let newScope () = "team-" + Guid.NewGuid().ToString("N")

    let hash (c: char) = "sha256:" + String(c, 64)

    let model (modelId: string) (vintage: string) (mode: ModelRunMode) : ModelProvenance = {
        ModelId = modelId
        ModelVersion = vintage
        SpecHash = hash 'a'
        DatasetVintageHash = hash 'b'
        ProviderId = "provider.reference"
        RunMode = mode
    }

    let weekStart (week: int) =
        DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc).AddDays(7.0 * float week)

    let shopModel = model "shop-response" "2026-06" Promoted

    /// A stamped modelled fact for `site` / `metric` over one week.
    let modelled (site: string) (metric: string) (week: int) (value: decimal) (provenance: ModelProvenance) =
        ModelledFact.stamp {
            ModelledFactId = ""
            Subject = {
                Hierarchy = "site"
                Path = [ "north"; site ]
            }
            Metric = MetricRef metric
            Value = KernelFixtures.scalar value
            Period = KernelFixtures.period (weekStart week) (weekStart (week + 1)) None
            AsOf = KernelFixtures.instant (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(float week))
            Model = provenance
            Uncertainty = None
            Evidence = {
                ResultRef = None
                InputHashes = [ hash 'c' ]
                TriggerRef = None
            }
            Disclosure = Disclosure.Surfaceable
        }

    let encoded (fact: ModelledFact) =
        match ModelledFactWire.write fact with
        | Ok text -> text
        | Error refusal -> failwithf "fixture does not encode: %s" (Refusal.describe refusal)

    let ids (facts: ModelledFact list) = facts |> List.map _.ModelledFactId

    /// The publish audit rows a scope's trail holds.
    let publishedRows (events: IEventStore) (scope: string) = async {
        let! rows = events.ReadBySource(scope, ModelledFactEvents.SourceModule)
        return rows |> List.filter (fun r -> r.EventType = ModelledFactEvents.PublishedType)
    }

open Fixtures

/// What the pack runs over: a fresh store and the event log it audits into.
type ModelledFactStoreHarness = {
    Store: IModelledFactStore
    Events: IEventStore
}

let private refusedWith (fragment: string) (answer: Result<'T, FactStoreError>) =
    match answer with
    | Error(FactStoreError.Refused reason) -> Expect.stringContains reason fragment "the refusal says why"
    | other -> failtestf "expected a refusal naming %s, got %A" fragment other

let tests (name: string) (harness: unit -> ModelledFactStoreHarness) =
    let ok = TestScope.ok

    testList (sprintf "IModelledFactStore contract — %s" name) [

        testCaseAsync "a published record reads back byte for byte, by id and by query"
        <| async {
            let b = harness ()
            let scope = TestScope.resolved (newScope ())
            let fact = modelled "s1" "revenue" 0 120.5m shopModel

            let! answered = ok (b.Store.Publish(scope, [ fact ]))
            Expect.equal (ids answered) [ fact.ModelledFactId ] "the publish answers the record"

            let! got = ok (b.Store.Get(scope, fact.ModelledFactId))

            match got with
            | Some stored -> Expect.equal (encoded stored) (encoded fact) "the same canonical bytes"
            | None -> failtest "the published record is not readable by id"

            let! all = ok (b.Store.Query(scope, ModelledFactQuery.all))
            Expect.equal (ids all) [ fact.ModelledFactId ] "the query answers it"
        }

        testCaseAsync "an unknown id, and a key that is not an id, read as absent"
        <| async {
            let b = harness ()
            let scope = TestScope.resolved (newScope ())
            let! published = ok (b.Store.Publish(scope, [ modelled "s1" "revenue" 0 1m shopModel ]))
            Expect.hasLength published 1 "one record"

            let! unknown = ok (b.Store.Get(scope, String('0', 64)))
            Expect.isNone unknown "no record under an unknown id"

            for key in [ "../_facts/x"; ""; "ABC"; String('f', 63) ] do
                let! got = ok (b.Store.Get(scope, key))
                Expect.isNone got (sprintf "%s is not an id" key)
        }

        testCaseAsync "republishing an identical record writes nothing and audits nothing"
        <| async {
            let b = harness ()
            let shard = newScope ()
            let scope = TestScope.resolved shard
            let fact = modelled "s1" "revenue" 0 10m shopModel

            let! first = ok (b.Store.Publish(scope, [ fact ]))
            let! again = ok (b.Store.Publish(scope, [ fact; fact ]))
            Expect.equal (ids again) (ids first) "the stored record, once"

            let! rows = publishedRows b.Events shard
            Expect.hasLength rows 1 "one audit row: the first publish"

            let payload =
                JsonSerializer.Deserialize<ModelledFactsPublishedEvent>(rows.Head.Payload, PlatformJson.options)

            Expect.equal payload.Written [ fact.ModelledFactId ] "the row names the id it wrote"

            let! all = ok (b.Store.Query(scope, ModelledFactQuery.all))
            Expect.hasLength all 1 "one record stored"
        }

        testCaseAsync "a different record under a stored id refuses the whole publish, writing nothing"
        <| async {
            let b = harness ()
            let scope = TestScope.resolved (newScope ())
            let fact = modelled "s1" "revenue" 0 10m shopModel
            let! _ = ok (b.Store.Publish(scope, [ fact ]))

            // Outside the identity frame: same id, different record.
            let restated = {
                fact with
                    Disclosure = Disclosure.Internal
            }

            Expect.equal (ModelledFact.computeFor restated) fact.ModelledFactId "the frame leaves disclosure out"

            let fresh = modelled "s2" "revenue" 0 11m shopModel
            let! answer = b.Store.Publish(scope, [ fresh; restated ])
            refusedWith "#1" answer
            refusedWith "different modelled fact is already stored" answer

            let! stored = ok (b.Store.Get(scope, fact.ModelledFactId))
            Expect.equal (stored |> Option.map encoded) (Some(encoded fact)) "the stored record is unchanged"

            let! notWritten = ok (b.Store.Get(scope, fresh.ModelledFactId))
            Expect.isNone notWritten "the other record of the refused publish was not written"
        }

        testCaseAsync "a record whose id is not its frame is refused by position, writing nothing"
        <| async {
            let b = harness ()
            let scope = TestScope.resolved (newScope ())
            let good = modelled "s1" "revenue" 0 10m shopModel

            let forged = {
                modelled "s2" "revenue" 0 10m shopModel with
                    ModelledFactId = good.ModelledFactId
            }

            let! answer = b.Store.Publish(scope, [ good; forged ])
            refusedWith "#1" answer

            let! all = ok (b.Store.Query(scope, ModelledFactQuery.all))
            Expect.isEmpty all "nothing was written"
        }

        testCaseAsync "one id listed twice with different contents is refused"
        <| async {
            let b = harness ()
            let scope = TestScope.resolved (newScope ())
            let fact = modelled "s1" "revenue" 0 10m shopModel

            let! answer =
                b.Store.Publish(
                    scope,
                    [
                        fact
                        {
                            fact with
                                Disclosure = Disclosure.Internal
                        }
                    ]
                )

            refusedWith "listed more than once" answer
        }

        testCaseAsync "an empty publish answers nothing and audits nothing"
        <| async {
            let b = harness ()
            let shard = newScope ()
            let! answered = ok (b.Store.Publish(TestScope.resolved shard, []))
            Expect.isEmpty answered "nothing"
            let! rows = publishedRows b.Events shard
            Expect.isEmpty rows "no audit row"
        }

        testCaseAsync "every query clause admits what it names, and answers come in one order"
        <| async {
            let b = harness ()
            let scope = TestScope.resolved (newScope ())
            let vintage1 = shopModel
            let vintage2 = model "shop-response" "2026-07" Promoted
            let preview = model "shop-response" "2026-07" RefitPreview

            let other = {
                model "footfall" "2026-06" Frozen with
                    DatasetVintageHash = hash 'e'
            }

            let facts = [
                modelled "s2" "revenue" 1 2m vintage1
                modelled "s1" "revenue" 0 1m vintage1
                modelled "s1" "revenue" 0 3m vintage2
                modelled "s1" "revenue" 2 4m preview
                modelled "s3" "visits" 0 5m other
            ]

            let! _ = ok (b.Store.Publish(scope, facts))

            let query (q: ModelledFactQuery) = async {
                let! answer = ok (b.Store.Query(scope, q))
                return ids answer
            }

            let expected (q: ModelledFactQuery) =
                facts
                |> List.filter (ModelledFactQuery.admits q)
                |> ModelledFactQuery.ordered
                |> ids

            let cases = [
                "all", ModelledFactQuery.all, 5
                "one vintage", ModelledFactQuery.forVintage "shop-response" "2026-06", 2
                "one model",
                {
                    ModelledFactQuery.all with
                        ModelId = Some "shop-response"
                },
                4
                "one run mode",
                {
                    ModelledFactQuery.all with
                        RunMode = Some RefitPreview
                },
                1
                "one dataset vintage",
                {
                    ModelledFactQuery.all with
                        DatasetVintageHash = Some(hash 'e')
                },
                1
                "one metric",
                {
                    ModelledFactQuery.all with
                        Metric = Some(MetricRef "visits")
                },
                1
                "one subject",
                {
                    ModelledFactQuery.all with
                        Subject =
                            Some {
                                Hierarchy = "site"
                                Path = [ "north"; "s1" ]
                            }
                },
                3
                "a branch",
                {
                    ModelledFactQuery.all with
                        SubjectBranch =
                            Some {
                                Hierarchy = "site"
                                PathPrefix = Some [ "north" ]
                                Level = Some 2
                            }
                },
                5
                "a branch it misses",
                {
                    ModelledFactQuery.all with
                        SubjectBranch =
                            Some {
                                Hierarchy = "site"
                                PathPrefix = Some [ "south" ]
                                Level = None
                            }
                },
                0
                "a period",
                {
                    ModelledFactQuery.all with
                        PeriodOverlaps = Some(KernelFixtures.period (weekStart 1) (weekStart 2) None)
                },
                1
                "produced by an instant",
                {
                    ModelledFactQuery.all with
                        AsOf = Some(DateTime(2026, 7, 1, 1, 0, 0, DateTimeKind.Utc))
                },
                4
            ]

            for label, q, count in cases do
                let! answer = query q
                Expect.hasLength answer count label
                Expect.equal answer (expected q) (label + ": the shared decision, in the shared order")
        }

        testCaseAsync "a scope holds only its own records"
        <| async {
            let b = harness ()
            let a = TestScope.resolved (newScope ())
            let other = TestScope.resolved (newScope ())
            let fact = modelled "s1" "revenue" 0 10m shopModel
            let! _ = ok (b.Store.Publish(a, [ fact ]))

            let! got = ok (b.Store.Get(other, fact.ModelledFactId))
            Expect.isNone got "not by id"
            let! all = ok (b.Store.Query(other, ModelledFactQuery.all))
            Expect.isEmpty all "not by query"
        }
    ]
// ─── The integrity law — a stored record the store cannot trust ─────
//
// A stored record that the modelled reader refuses, or that reads as a
// record other than the one its key names, answers `IntegrityFault` naming
// the id it is held under, on every member that reads it — never
// `StorageFault`, which says a retry may pass, and never a different record.

/// A store whose stored record the harness can damage.
type ModelledFactDamageHarness = {
    DamagedStore: IModelledFactStore
    DamagedScope: string
    /// Write the stored text of the record with this id over with what the
    /// function makes of it, under the same key.
    Rewrite: string -> (string -> string) -> unit
}

let integrityFaultTests (name: string) (harness: unit -> ModelledFactDamageHarness) =
    let ok = TestScope.ok

    let damaged (cls: RefusalClass) (label: string) (id: string) (answer: Async<Result<'T, FactStoreError>>) = async {
        match! answer with
        | Error(FactStoreError.IntegrityFault(named, found)) ->
            Expect.equal named id (sprintf "%s: the fault names the id the record is held under" label)
            Expect.equal found.Class cls (sprintf "%s: and says what was found" label)
        | Error other ->
            failtestf "%s: a damaged record is an IntegrityFault, got %s" label (FactStoreError.describe other)
        | Ok _ -> failtestf "%s: a read over a damaged record answered as if it could trust it" label
    }

    let seeded (h: ModelledFactDamageHarness) = async {
        let kept = modelled "s1" "revenue" 0 10m shopModel
        let held = modelled "s2" "revenue" 1 20m shopModel
        let scope = TestScope.resolved h.DamagedScope
        let! _ = ok (h.DamagedStore.Publish(scope, [ kept; held ]))
        return scope, kept, held
    }

    testList (sprintf "IModelledFactStore integrity law — %s" name) [

        testCaseAsync "a record the modelled reader refuses answers IntegrityFault naming it, on every member"
        <| async {
            let h = harness ()
            let! scope, kept, held = seeded h

            h.Rewrite held.ModelledFactId (fun text ->
                if not (text.Contains "\"revenue\"") then
                    failtestf "the stored record does not name its metric: %s" text

                text.Replace("\"revenue\"", "\"margin\""))

            do!
                h.DamagedStore.Get(scope, held.ModelledFactId)
                |> damaged RefusalClass.FactIdMismatch "Get" held.ModelledFactId

            do!
                h.DamagedStore.Query(scope, ModelledFactQuery.all)
                |> damaged RefusalClass.FactIdMismatch "Query" held.ModelledFactId

            do!
                h.DamagedStore.Publish(scope, [ held ])
                |> damaged RefusalClass.FactIdMismatch "Publish (a replay over the damaged record)" held.ModelledFactId

            let! read = ok (h.DamagedStore.Get(scope, kept.ModelledFactId))
            Expect.equal (read |> Option.map encoded) (Some(encoded kept)) "a record beside it reads as it did"
        }

        testCaseAsync "a record stored under another record's id answers IntegrityFault naming the id it is held under"
        <| async {
            let h = harness ()
            let! scope, kept, held = seeded h
            h.Rewrite held.ModelledFactId (fun _ -> encoded kept)

            do!
                h.DamagedStore.Get(scope, held.ModelledFactId)
                |> damaged RefusalClass.FactIdMismatch "Get" held.ModelledFactId

            do!
                h.DamagedStore.Query(scope, ModelledFactQuery.all)
                |> damaged RefusalClass.FactIdMismatch "Query" held.ModelledFactId

            let! read = ok (h.DamagedStore.Get(scope, kept.ModelledFactId))

            Expect.equal
                (read |> Option.map encoded)
                (Some(encoded kept))
                "the record the bytes are reads under its own id"
        }
    ]