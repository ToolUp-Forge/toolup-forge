// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.FactSliceVintageTests

open System
open Expecto
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Tests.KernelFixtures

let private scopeId = "team-slice"

let private quarter (month: int) : TemporalExtent =
    period
        (DateTime(2026, month, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, month + 3, 1, 0, 0, 0, DateTimeKind.Utc))
        None

let private draft (store: string) (value: decimal) (inputs: string) (disclosure: Disclosure) : FactDraft = {
    Subject = {
        Hierarchy = "retail"
        Path = [ "uk"; store ]
    }
    Metric = MetricRef "sales"
    Value = scalar value
    Period = quarter 1
    Method = Computed("rollup", "1", "p0")
    Evidence = {
        ResultRef = None
        InputHashes = [ inputs ]
        TriggerRef = None
    }
    Confidence = None
    Disclosure = disclosure
}

let private binding: FactSliceVintageBinding = {
    DatasetId = "sales-slice"
    Spec = {
        Metric = "sales"
        Subjects = SubjectBranch.ofHierarchy "retail"
        PeriodFrom = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        PeriodTo = DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc)
        Method = None
        AsOf = FactSliceAsOf.Current
    }
}

/// A policy every `Restricted` fact under "panel-ok" passes at the export door.
let private resolver: DisclosurePolicyResolver =
    fun policyRef surface ->
        if policyRef = "panel-ok" && surface = FactExport then
            Some true
        else
            None

/// One clone: a fact store, its gate, and a dataset store, each fresh.
let private clone () =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let facts = BlobFactStore.create (InMemoryBlobStorage()) events
    let gate = FactDisclosureGate.createWithPolicyResolver resolver facts events

    let datasets =
        BlobDatasetStore.create (DataObjectStore(InMemoryBlobStorage() :> IBlobStorage) :> IDataObjectStore)

    facts, gate, datasets

let private assertFact (facts: IFactStore) (d: FactDraft) : Fact =
    match facts.Assert(TestScope.resolved scopeId, d) |> Async.RunSynchronously with
    | Ok fact -> fact
    | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)

let private now () =
    DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc)

let private materialise facts gate datasets =
    FactSliceVintage.materialise facts gate datasets now (TestScope.resolved scopeId) "modeller" binding

let private minted (outcome: Result<FactSliceVintageOutcome, FactSliceVintageError>) =
    match outcome with
    | Ok(FactSliceVintageOutcome.Minted(version, change)) -> version, change
    | Ok(FactSliceVintageOutcome.Unchanged version) ->
        failtestf "expected a new version; v%d was unchanged" version.Version
    | Error e -> failtestf "materialise failed: %s" (FactSliceVintageError.describe e)

let private unchanged (outcome: Result<FactSliceVintageOutcome, FactSliceVintageError>) =
    match outcome with
    | Ok(FactSliceVintageOutcome.Unchanged version) -> version
    | Ok(FactSliceVintageOutcome.Minted(version, _)) ->
        failtestf "expected no new version; v%d was minted" version.Version
    | Error e -> failtestf "materialise failed: %s" (FactSliceVintageError.describe e)

let tests =
    testList "Fact-slice vintages" [
        testCaseAsync "the same facts give the same vintage in two clones, and re-materialising mints nothing"
        <| async {
            let seed (facts: IFactStore) =
                assertFact facts (draft "leeds" 120m "a" Disclosure.Surfaceable) |> ignore
                assertFact facts (draft "york" 80m "b" Disclosure.Surfaceable) |> ignore

            let factsA, gateA, datasetsA = clone ()
            let factsB, gateB, datasetsB = clone ()
            seed factsA
            seed factsB

            let! a = materialise factsA gateA datasetsA
            let! b = materialise factsB gateB datasetsB
            let versionA, changeA = minted a
            let versionB, _ = minted b

            Expect.equal
                versionA.Metadata[FactSliceVintage.AddressKey]
                versionB.Metadata[FactSliceVintage.AddressKey]
                "two clones holding the same facts address the same vintage"

            Expect.equal versionA.ContentHash versionB.ContentHash "and write the same bytes"
            Expect.equal versionA.RowCount 2L "one row per held fact"
            Expect.equal (List.length changeA.Added) 2 "a first version adds every fact"
            Expect.isEmpty versionA.Labels "surfaceable facts carry no label"

            let! again = materialise factsA gateA datasetsA
            let replayed = unchanged again
            Expect.equal replayed.Version versionA.Version "the unchanged slice returns the existing version"

            let! versions = datasetsA.ListVersions(scopeId, binding.DatasetId)
            Expect.equal (List.length versions) 1 "and writes none"
        }

        testCaseAsync "one new fact mints one new version that names it"
        <| async {
            let facts, gate, datasets = clone ()
            assertFact facts (draft "leeds" 120m "a" Disclosure.Surfaceable) |> ignore
            let! first = materialise facts gate datasets
            let v1, _ = minted first

            let added = assertFact facts (draft "hull" 45m "c" Disclosure.Surfaceable)
            let! second = materialise facts gate datasets
            let v2, change = minted second

            Expect.equal v2.Version (v1.Version + 1) "one new version"
            Expect.equal change.Added [ added.FactId ] "naming the new fact"
            Expect.isEmpty change.Removed "nothing removed"
            Expect.isEmpty change.Revised "nothing revised"
            Expect.stringContains v2.Metadata[FactSliceVintage.ChangeKey] added.FactId "the change rides the version"
        }

        testCaseAsync "a revised input supersedes, and the new version names the revision"
        <| async {
            let facts, gate, datasets = clone ()
            let original = assertFact facts (draft "leeds" 120m "a" Disclosure.Surfaceable)
            let! first = materialise facts gate datasets
            minted first |> ignore

            let revised = assertFact facts (draft "leeds" 125m "a2" Disclosure.Surfaceable)
            Expect.equal revised.Supersedes (Some original.FactId) "the store derived the supersession"

            let! second = materialise facts gate datasets
            let _, change = minted second
            Expect.equal change.Revised [ original.FactId, revised.FactId ] "the revision is named"
            Expect.isEmpty change.Added "a revision is not an addition"
            Expect.isEmpty change.Removed "nor a removal"
        }

        testCaseAsync "a withheld fact is absent, and the vintage is labelled partial"
        <| async {
            let facts, gate, datasets = clone ()
            let shown = assertFact facts (draft "leeds" 120m "a" Disclosure.Surfaceable)
            assertFact facts (draft "york" 80m "b" Disclosure.Internal) |> ignore

            let! outcome = materialise facts gate datasets
            let version, _ = minted outcome

            Expect.equal version.RowCount 1L "the withheld fact holds no row"
            Expect.equal version.Metadata[FactSliceVintage.InputsKey] shown.FactId "and is not an input"
            Expect.equal version.Metadata[FactSliceVintage.WithheldKey] "1" "the vintage records the withholding"
            Expect.equal version.Metadata[FactSliceVintage.WithheldPoliciesKey] "Internal" "by policy, never by id"

            Expect.contains
                version.Labels
                (DataProvenanceLabel.Classified FactSliceVintage.PartialTag)
                "the vintage is labelled partial"

            let! page = datasets.ReadPage(scopeId, binding.DatasetId, version.Version, DatasetPageQuery.firstPage 100)

            match page with
            | Ok p ->
                Expect.equal p.Rows.Length 1 "one row"
                Expect.equal p.Rows.Head.Cells.Head (DatasetValue.Text shown.FactId) "the shown fact's row"
            | Error e -> failtestf "read failed: %s" (DatasetError.describe e)
        }

        testCaseAsync "an admitted restricted fact's policy labels the vintage, and a fit over it reaches the labels"
        <| async {
            let facts, gate, datasets = clone ()

            assertFact facts (draft "leeds" 120m "a" (Disclosure.Restricted "panel-ok"))
            |> ignore

            assertFact facts (draft "york" 80m "b" (Disclosure.Restricted "unknown-policy"))
            |> ignore

            let! outcome = materialise facts gate datasets
            let version, _ = minted outcome

            let expected = [
                DataProvenanceLabel.Classified(FactSliceVintage.RestrictedTagPrefix + "panel-ok")
                DataProvenanceLabel.Classified FactSliceVintage.PartialTag
            ]

            Expect.equal version.Labels expected "the admitted policy and the partial slice label the version"

            let vintage: DatasetVersionRef = {
                ScopeId = scopeId
                DatasetId = binding.DatasetId
                Version = version.Version
            }

            let key =
                FitCompositeKey.compute "spec-1" (DatasetVersionRef.key vintage) 7L "provider" "1"

            match DatasetVersionRef.tryParseKey key.DatasetVersion with
            | None -> failtest "the fit's composite key names no dataset version"
            | Some named ->
                match! datasets.GetVersion(named.ScopeId, named.DatasetId, named.Version) with
                | Ok fitInput -> Expect.equal fitInput.Labels expected "the fit's input carries the slice's labels"
                | Error e -> failtestf "the fit's input could not be read: %s" (DatasetError.describe e)
        }

        testCaseAsync "a slice read at a fixed instant ignores facts asserted after it"
        <| async {
            let facts, gate, datasets = clone ()
            assertFact facts (draft "leeds" 120m "a" Disclosure.Surfaceable) |> ignore

            let fixedBinding = {
                binding with
                    Spec = {
                        binding.Spec with
                            AsOf = FactSliceAsOf.At(DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                    }
            }

            let! outcome =
                FactSliceVintage.materialise
                    facts
                    gate
                    datasets
                    now
                    (TestScope.resolved scopeId)
                    "modeller"
                    fixedBinding

            let version, _ = minted outcome
            Expect.equal version.RowCount 0L "nothing was known at that instant"
        }

        testCaseAsync "the job materialises under its resolved scope and refuses an anonymous one"
        <| async {
            let facts, gate, datasets = clone ()
            assertFact facts (draft "leeds" 120m "a" Disclosure.Surfaceable) |> ignore

            let handler =
                RunJob.handler
                    Logger.silent
                    (FactSliceVintageJob.job [ binding ] facts gate datasets now (fun _ _ _ -> async.Return()))

            let ctx (scope: ResolvedScope) (payload: string) : JobContext = {
                JobId = Guid.NewGuid()
                ScopeId = scopeId
                AccessContext = AccessContexts.forSubject (AuthenticatedUser FactSliceVintageJob.Actor)
                Attempt = 1
                Trigger = Trigger.Manual
                Scope = scope
                TriggerSource = ScheduledByCron
                ScheduledAt = now ()
                RunningAt = now ()
                Payload = payload
                DeadLetterDestination = None
            }

            let payload =
                JobPayload.serialise<FactSliceVintageJobPayload> { DatasetId = binding.DatasetId }

            let! ok = handler.Execute(ctx (TestScope.resolved scopeId) payload)
            Expect.equal ok Success "the job materialises the binding"

            let! latest = datasets.GetLatest(scopeId, binding.DatasetId)

            match latest with
            | Ok v -> Expect.equal v.CreatedBy FactSliceVintageJob.Actor "read and written as the job's principal"
            | Error e -> failtestf "no vintage: %s" (DatasetError.describe e)

            match! handler.Execute(ctx ResolvedScope.anonymous payload) with
            | PermanentFailure _ -> ()
            | other -> failtestf "expected an anonymous job to be refused; got %A" other

            let unbound =
                JobPayload.serialise<FactSliceVintageJobPayload> { DatasetId = "nothing-bound" }

            match! handler.Execute(ctx (TestScope.resolved scopeId) unbound) with
            | PermanentFailure _ -> ()
            | other -> failtestf "expected an unbound dataset to be refused; got %A" other
        }

        testCase "a malformed binding is refused by the options, named by its field"
        <| fun () ->
            let bad = {
                binding with
                    Spec = {
                        binding.Spec with
                            PeriodFrom = binding.Spec.PeriodTo
                    }
            }

            Expect.isNonEmpty (FactSliceVintage.malformed [ bad ]) "an empty period range is malformed"
            Expect.isNonEmpty (FactSliceVintage.malformed [ binding; binding ]) "a dataset bound twice is malformed"
            Expect.isEmpty (FactSliceVintage.malformed [ binding ]) "a well-formed binding is not"

            match
                FactsComposeOptions.refusals {
                    FactsComposeOptions.defaults with
                        FactSliceVintages = [ bad ]
                }
            with
            | CompositionRefusal.InvalidDeclaration(field, _) :: _ ->
                Expect.equal field "FactsComposeOptions.FactSliceVintages" "named by its field"
            | other -> failtestf "expected the binding to be refused; got %A" other
    ]