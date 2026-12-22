// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ModelledFactStoreTests

open System
open System.Text
open System.Text.RegularExpressions
open Expecto
open Microsoft.Extensions.DependencyInjection
open Fuaran.Facts
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.IModelledFactStoreContract.Fixtures
open ToolUp.Facts
open ToolUp.Platform.Tests.InProcess.ModelledFactComposition

// ─── The blob store ──────────────────────────────────────────────────

/// `storage` with only `IBlobStorage`: the store's unconditional write path.
let private plain (storage: IBlobStorage) : IBlobStorage =
    { new IBlobStorage with
        member _.Upload(c, n, b) = storage.Upload(c, n, b)
        member _.Download(c, n) = storage.Download(c, n)
        member _.Delete(c, n) = storage.Delete(c, n)
        member _.List(c, p) = storage.List(c, p)
        member _.Exists(c, n) = storage.Exists(c, n)
        member _.GetMetadata(c, n) = storage.GetMetadata(c, n)

        member _.DownloadRange(c, n, offset, length) =
            storage.DownloadRange(c, n, offset, length)

        member _.CanComposeFrom = storage.CanComposeFrom
        member _.ComposeFrom(c, target, sources) = storage.ComposeFrom(c, target, sources)

        member _.Erase(c, prefix, policy, dryRun) =
            storage.Erase(c, prefix, policy, dryRun)
    }

let private blobBound (wrap: IBlobStorage -> IBlobStorage) () : IModelledFactStoreContract.ModelledFactStoreHarness =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    {
        Store = BlobModelledFactStore.create (wrap (InMemoryBlobStorage.InMemoryBlobStorage())) events
        Events = events
    }

/// The blob store over a backend the integrity law can write over.
let private blobDamaged () : IModelledFactStoreContract.ModelledFactDamageHarness =
    let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
    let scope = newScope ()

    {
        DamagedStore = BlobModelledFactStore.create storage (InMemoryEventStore.InMemoryEventStore() :> IEventStore)
        DamagedScope = scope
        Rewrite =
            fun id rewrite ->
                IFactStoreContract.rewriteBlob storage scope (BlobModelledFactStore.Prefix + id + ".json") rewrite
    }

/// Both stores over one blob backend.
let private sharedBlob () =
    let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    storage, BlobFactStore.create storage events, BlobModelledFactStore.create storage events

let private separationTests =
    let ok = TestScope.ok

    testList "Phase 1525 — observed and modelled facts never meet (blob)" [

        testCaseAsync "in one scope, neither store answers the other's records"
        <| async {
            let storage, facts, modelledStore = sharedBlob ()
            let shard = newScope ()
            let scope = TestScope.resolved shard
            let model' = modelled "s1" "revenue" 0 10m shopModel
            let! asserted = ok (facts.Assert(scope, observed "s1" "revenue" 0 10m))
            let! _ = ok (modelledStore.Publish(scope, [ model' ]))

            let! observedAll = ok (facts.Query(scope, FactQuery.all))

            Expect.equal
                (observedAll |> List.map _.FactId)
                [ asserted.FactId ]
                "the observed store answers its fact only"

            let! observedSeries = ok (facts.Query(scope, FactQuery.forSubjectMetric model'.Subject model'.Metric))

            Expect.equal (observedSeries |> List.map _.FactId) [ asserted.FactId ] "and only it, for the shared series"

            let! observedById = ok (facts.Get(scope, model'.ModelledFactId))
            Expect.isNone observedById "the observed store has no record under a modelled id"

            let! modelledAll = ok (modelledStore.Query(scope, ModelledFactQuery.all))
            Expect.equal (ids modelledAll) [ model'.ModelledFactId ] "the modelled store answers its record only"

            let! modelledById = ok (modelledStore.Get(scope, asserted.FactId))
            Expect.isNone modelledById "the modelled store has no record under an observed id"

            Expect.notEqual model'.ModelledFactId asserted.FactId "the identity frames are domain-separated"

            let! observedNames = storage.List(shard, "_facts/")
            let! modelledNames = storage.List(shard, BlobModelledFactStore.Prefix)

            Expect.equal
                modelledNames
                [ BlobModelledFactStore.Prefix + model'.ModelledFactId + ".json" ]
                "one modelled blob"

            Expect.isFalse
                (observedNames
                 |> List.exists (fun n -> n.StartsWith BlobModelledFactStore.Prefix))
                "the observed census lists no modelled blob"
        }

        testCaseAsync "an observed record planted among modelled ones is an integrity fault, never an answer"
        <| async {
            let storage, facts, modelledStore = sharedBlob ()
            let shard = newScope ()
            let scope = TestScope.resolved shard
            let! asserted = ok (facts.Assert(scope, observed "s1" "revenue" 0 10m))

            match! storage.Download(shard, "_facts/" + asserted.FactId + ".json") with
            | Error e -> failtestf "the observed blob is not where the store keeps it: %s" e
            | Ok bytes ->
                let! _ = storage.Upload(shard, BlobModelledFactStore.Prefix + asserted.FactId + ".json", bytes)
                // The modelled store reads bytes that are not a modelled fact:
                // the integrity fault, naming the id the blob's name holds.
                match! modelledStore.Query(scope, ModelledFactQuery.all) with
                | Error(FactStoreError.IntegrityFault(id, found)) ->
                    Expect.equal id asserted.FactId "the fault names the planted blob's id"
                    Expect.equal found.Class RefusalClass.KindUnknown "a record of another kind"
                | other -> failtestf "expected an integrity fault, got %A" other
        }

        testCaseAsync "a modelled record planted among observed ones is a fault, never an answer"
        <| async {
            let storage, facts, modelledStore = sharedBlob ()
            let shard = newScope ()
            let scope = TestScope.resolved shard
            let model' = modelled "s1" "revenue" 0 10m shopModel
            let! _ = ok (modelledStore.Publish(scope, [ model' ]))

            let! _ =
                storage.Upload(
                    shard,
                    "_facts/" + model'.ModelledFactId + ".json",
                    Encoding.UTF8.GetBytes(encoded model')
                )

            // The observed store reads bytes that are not a fact at all: the
            // integrity fault, naming the fact the blob's name holds.
            match! facts.Query(scope, FactQuery.all) with
            | Error(FactStoreError.IntegrityFault(factId, found)) ->
                Expect.equal factId model'.ModelledFactId "the fault names the planted blob's id"
                Expect.equal found.Class RefusalClass.KindUnknown "a record of another kind"
            | other -> failtestf "expected an integrity fault, got %A" other
        }

        testCaseAsync "a publish audits under its own source module, never the observed trail"
        <| async {
            let b = blobBound id ()
            let shard = newScope ()
            let! _ = ok (b.Store.Publish(TestScope.resolved shard, [ modelled "s1" "revenue" 0 10m shopModel ]))
            let! observedTrail = b.Events.ReadBySource(shard, FactEvents.SourceModule)
            Expect.isEmpty observedTrail "a modelled publish writes nothing to the observed trail"
            let! modelledTrail = publishedRows b.Events shard
            Expect.hasLength modelledTrail 1 "one row on its own trail"
        }
    ]

let private composeTests =
    testList "Phase 1525 — the modelled fact store composes on request" [

        testCase "nothing composes it unless asked"
        <| fun _ ->
            let services, _ =
                ServerApp.empty
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        EnableStore = true
                }
                |> servicesOf

            Expect.equal (registrations services) 0 "the fact tier alone composes no modelled store"

        testCase "withModelledFactStore composes the blob store, with or without the fact tier"
        <| fun _ ->
            for app in
                [
                    ServerApp.empty |> FactsCompose.withModelledFactStore
                    ServerApp.empty
                    |> FactsCompose.withModelledFactStore
                    |> FactsCompose.withOptions {
                        FactsComposeOptions.defaults with
                            EnableStore = true
                    }
                ] do
                let services, sp = servicesOf app
                Expect.equal (registrations services) 1 "registered once"
                Expect.isTrue (sp.GetService<IModelledFactStore>() :? BlobModelledFactStore) "the blob store"
    ]

// ─── Registration ────────────────────────────────────────────────────

/// The contract over the blob store (conditional and plain backends),
/// separation, and composition.
[<Tests>]
let tests =
    testList "Phase 1525 — IModelledFactStore" [
        IModelledFactStoreContract.tests "BlobModelledFactStore" (blobBound id)
        IModelledFactStoreContract.tests "BlobModelledFactStore, unconditional backend" (blobBound plain)
        IModelledFactStoreContract.integrityFaultTests "BlobModelledFactStore" blobDamaged
        separationTests
        composeTests
    ]