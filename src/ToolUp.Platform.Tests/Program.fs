// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Program

open System.Reflection
open Expecto
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Tests.AI
open ToolUp.Platform.Tests.RAG
open ToolUp.Platform.Tests.Graph
open ToolUp.Platform.Tests.Remoting
open ToolUp.Platform.Tests.Support

/// The modules this pack compiles for the fixtures in them, whose lists another
/// pack runs. Discovery would otherwise run them a second time here.
let private runElsewhere: PackEntry.RunElsewhere list = [
    {
        Module = "ToolUp.Platform.Tests.InProcess.BuildTranscriptTests"
        Pack = "Platform.Infra"
    }
    {
        Module = "ToolUp.Platform.Tests.InProcess.DataObjectStoreTests"
        Pack = "Platform.Infra"
    }
    {
        Module = "ToolUp.Platform.Tests.InProcess.DatasetStoreTests"
        Pack = "Platform.Infra"
    }
    {
        Module = "ToolUp.Platform.Tests.Contracts.IModelRegistryContract"
        Pack = "Platform.Infra"
    }
    {
        Module = "ToolUp.Platform.Tests.InProcess.ShareTokenStoreTests"
        Pack = "Platform.Scope"
    }
    {
        Module = "ToolUp.Platform.Tests.InProcess.SsePerConnectionWriterTests"
        Pack = "Platform.Jobs"
    }
]

/// The lists this pack runs. A NEW TEST FILE IS NOT NAMED HERE: discovery finds
/// every public `Test` value the assembly holds, so a file adds its lists by
/// existing, and a contract is bound to an implementation in the file that
/// tests it (`let tests = IWidgetContract.tests "MyWidget" create`).
///
/// What is named is what discovery cannot build: a contract applied here to its
/// arguments, which no binding holds, and the group that runs several lists
/// under one lock. Which list is in which pack, and why:
/// docs/migrations/1194-platform-pack-partition.md.
let private registeredTests =
    testList "ToolUp.Platform.Tests" [
        IModelScoreProviderContract.tests "reference" IModelScoreProviderContract.referenceSubject
        IModelEvaluationMetricsContract.tests "reference" IModelEvaluationMetricsContract.referenceSubject
        IFactTableWriterContract.tests "DefaultFactTableWriter" IFactTableWriterContract.defaultWriterFactory
        IFactTableWriterContract.tests
            "DefaultFactTableWriter over a store the binding builds"
            IFactTableWriterContract.defaultWriterOverBlobFactory
        IFactTableWriterContract.exclusivityTests
            "DefaultFactTableWriter over a store the binding builds"
            IFactTableWriterContract.defaultWriterOverBlobFactory
        IFactTableWriterContract.provenanceTests
            "DefaultFactTableWriter over a store the binding builds"
            IFactTableWriterContract.defaultWriterOverBlobFactory
        IFactTableWriterContract.runOptionsTests
            "DefaultFactTableWriter over a store the binding builds"
            IFactTableWriterContract.defaultWriterOverBlobFactory
        IFactTableWriterContract.latestRunReadTests
            "DefaultFactTableWriter"
            "_fact-tables/"
            IFactTableWriterContract.defaultWriterOn
        IFactTableWriterContract.latestRunReadTests
            "DelegateTableWriter"
            "_delegate-tables/"
            IFactTableWriterContract.delegateWriterOn
        IFactTableWriterContract.sliceCostTests
            "DefaultFactTableWriter"
            "_fact-tables/"
            IFactTableWriterContract.defaultWriterOn
        IFactTableWriterContract.sliceCostTests
            "DelegateTableWriter"
            "_delegate-tables/"
            IFactTableWriterContract.delegateWriterOn
        IFactTableWriterContract.tests
            "notifying decorator over DefaultFactTableWriter"
            IFactTableWriterContract.notifyingWriterFactory
        IFactTableWriterContract.provenanceTests "DefaultFactTableWriter" IFactTableWriterContract.defaultWriterFactory
        IFactTableWriterContract.provenanceTests "DelegateTableWriter" IFactTableWriterContract.delegateWriterFactory
        IFactTableWriterContract.provenanceTests
            "notifying decorator over DefaultFactTableWriter"
            IFactTableWriterContract.notifyingWriterFactory
        IFactTableWriterContract.provenanceTests
            "notifying decorator over DelegateTableWriter"
            IFactTableWriterContract.notifyingDelegateWriterFactory
        IFactTableWriterContract.decoratorTests "notifying decorator" IFactTableWriterContract.notifying
        IFactTableWriterContract.decoratorTests
            "DelegateTableWriter, for a table it does not hold"
            IFactTableWriterContract.delegatePassThrough
        IFactTableWriterContract.exclusivityTests "DefaultFactTableWriter" IFactTableWriterContract.defaultWriterFactory
        IFactTableWriterContract.exclusivityTests "DelegateTableWriter" IFactTableWriterContract.delegateWriterFactory
        IFactTableWriterContract.exclusivityTests
            "notifying decorator over DefaultFactTableWriter"
            IFactTableWriterContract.notifyingWriterFactory
        IFactTableWriterContract.exclusivityTests
            "notifying decorator over DelegateTableWriter"
            IFactTableWriterContract.notifyingDelegateWriterFactory
        IFactTableWriterContract.runOptionsTests "DefaultFactTableWriter" IFactTableWriterContract.defaultWriterFactory
        IFactTableWriterContract.runOptionsTests
            "notifying decorator over DefaultFactTableWriter"
            IFactTableWriterContract.notifyingWriterFactory
        IFactTableWriterContract.runOptionsTests "DelegateTableWriter" IFactTableWriterContract.delegateWriterFactory
        IFactTableWriterContract.runOptionsTests
            "notifying decorator over DelegateTableWriter"
            IFactTableWriterContract.notifyingDelegateWriterFactory
        IFactTableOrphanSweepContract.tests "DefaultFactTableWriter" IFactTableOrphanSweepContract.defaultWriterFactory
        IFactTableOrphanSweepContract.tests "DelegateTableWriter" IFactTableOrphanSweepContract.delegateWriterFactory
        IFactTableWriterContract.runRecordTests "DefaultFactTableWriter" IFactTableWriterContract.defaultWriterFactory
        IFactTableWriterContract.runRecordTests "DelegateTableWriter" IFactTableWriterContract.delegateWriterFactory
        IFactTableWriterContract.runRecordTests
            "notifying decorator over DefaultFactTableWriter"
            IFactTableWriterContract.notifyingWriterFactory
        IFactTableOrphanSweepContract.tests
            "notifying decorator over DefaultFactTableWriter"
            IFactTableOrphanSweepContract.notifyingWriterFactory
        testSequencedGroup
            "env-mutating-config-validators"
            (testList "env-mutating config validators (Phase 653)" [
                AIProviderEnvValidatorTests.providerTests
                AIProviderEnvValidatorTests.modelTests
                AIProviderProbeValidatorTests.tests
                OidcAuthValidatorTimeoutTests.tests
                GitHubAuthProviderTests.envTests
            ])
        IAnswerVerifierContract.tests "NumericFidelityVerifier" (fun () ->
            ToolUp.AI.AnswerVerifier.NumericFidelityVerifier() :> ToolUp.AI.AnswerVerifier.IAnswerVerifier)
        IAnswerVerifierContract.tests "StrictFactOnlyVerifier" (fun () ->
            ToolUp.AI.AnswerVerifier.StrictFactOnlyVerifier() :> ToolUp.AI.AnswerVerifier.IAnswerVerifier)
        IAnswerTurnVerifierContract.tests "NumericFidelityVerifier" (fun () ->
            ToolUp.AI.AnswerVerifier.NumericFidelityVerifier() :> ToolUp.AI.AnswerVerifier.IAnswerTurnVerifier)
        IAnswerTurnVerifierContract.tests "StrictFactOnlyVerifier" (fun () ->
            ToolUp.AI.AnswerVerifier.StrictFactOnlyVerifier() :> ToolUp.AI.AnswerVerifier.IAnswerTurnVerifier)
        IAnswerPassageVerifierContract.tests "NumericFidelityVerifier" (fun () ->
            ToolUp.AI.AnswerVerifier.NumericFidelityVerifier() :> ToolUp.AI.AnswerVerifier.IAnswerPassageVerifier)
        IAnswerPassageVerifierContract.tests "StrictFactOnlyVerifier" (fun () ->
            ToolUp.AI.AnswerVerifier.StrictFactOnlyVerifier() :> ToolUp.AI.AnswerVerifier.IAnswerPassageVerifier)
        ISpecRefusalContract.tests
            "PipelineRefusal"
            typeof<ToolUp.Facts.PipelineRefusal>
            ISpecRefusalContract.pipelineRefusals
        ISpecRefusalContract.tests
            "SpecDoorRefusal"
            typeof<ToolUp.Facts.SpecDoorRefusal>
            ISpecRefusalContract.doorRefusals
        ISpecRefusalContract.tests "MethodRefusal" typeof<ToolUp.Facts.MethodRefusal> MethodRegistryTests.methodRefusals
        IKnowledgeCatalogStoreContract.tests "BlobKnowledgeCatalogStore" (fun () ->
            let storage =
                InMemoryBlobStorage.InMemoryBlobStorage() :> ToolUp.Platform.BlobStorage.IBlobStorage

            {
                Open = fun () -> KnowledgeBase.ServerIndexStorage.BlobKnowledgeCatalogStore(storage) :> _
                Close = ignore
                Dispose = ignore
            })
    ]
    |> PackEntry.withDiscovered (Assembly.GetExecutingAssembly()) runElsewhere

let private deliberatelyUnregistered: TestRegistrationGuard.Exemption list = []

/// What this pack declares about its own lists for the
/// `TOOLUP_TEST_LANE` lanes. See `Support/TestLane.fs` for the lane
/// vocabulary and `Support/TestLaneFilter.fs` for how a declaration is
/// applied (by physical identity, after the guard).
///
/// **`Slow` is measured, not judged.** The rule is: a registered list
/// costs ≥ 10 s of wall-clock AND its slowest single case is ≥ 2 s —
/// i.e. it is slow because it holds long-running cases (benchmarks,
/// timeout clamps, polling waits), not because it holds many cheap ones.
/// The second clause is what earns the rule its keep: on the 2026-09-12
/// measurement it correctly left the public-API approval baseline
/// (13.6 s spread over 182 cases, slowest 0.3 s) IN the fast lane, where a
/// cheap, frequently-broken gate belongs, while a `≥ 10 s` rule alone would
/// have thrown it out. The rule holds for every pack of the Platform family.
///
/// Re-derive it — do not trust this list because it is written down:
///
///     dotnet src/ToolUp.Platform.Tests<.Part>/bin/Debug/net10.0/ToolUp.Platform.Tests<.Part>.dll \
///         --junit-summary platform.xml
///
/// then group `//testcase/@time` by the second `;`-separated segment of
/// `@name`. Measured 2026-09-12 on the campaign machine (Debug,
/// sequenced): 10,325 cases, 716.3 s of case time inside an 884.8 s pack
/// wall-clock, of which these six lists are 144 cases and 616.0 s — 86 %
/// of the case time in 1.4 % of the cases. `HnswFidelity` alone is
/// 560.6 s, and ONE case inside it (`latency smoke`) is 539.3 s: 56 % of
/// the entire 967 s `VerifyAll`.
let private laneDeclaration: TestLaneFilter.LaneDeclaration = {
    Slow = [
        // 560.6 s / 5 cases — a brute-force-scan latency benchmark.
        HnswFidelityTests.tests
        // 12.8 s / 32 cases — slowest case 6.2 s.
        OcrProviderTests.tests
        // 12.3 s / 66 cases — slowest case 4.0 s.
        HttpComputeDispatcherTests.tests
        // 10.2 s / 16 cases — slowest case 5.0 s.
        GrantGovernanceTests.tests
        // 10.1 s / 16 cases — a 10 s timeout-clamp assertion.
        ConfigValidatorAggregatorTests.tests
        // 10.0 s / 9 cases — a 10 s cancel-law defect probe.
        IExternalComputeDispatcherContract.selfTests
        // 20.7 s / 11 cases — four cases outlive a 4 s server-token lifetime
        // (measured 2026-10-21); slowest case 4.9 s.
        StreamAuthBothSignInsTests.tests
    ]
    // Deliberately EMPTY, and that is a declaration rather than an
    // omission. `pure` means "touches no filesystem, process, socket or
    // environment variable", and no list in this pack has been audited
    // to that standard — the pack is the filesystem-heavy one by
    // construction (`LocalFileStorageTests`, `PersistentEventStoreTests`,
    // the blob-backed store conformance packs). The `pure` lane is
    // therefore carried by the PACK-level declaration in the repo-root
    // `Build.fs`, and this pack is not in it. Running this dll under
    // `TOOLUP_TEST_LANE=pure` runs the registration guard and nothing
    // else — honest, non-vacuous, and never a false purity claim.
    // Adding a list here is an opt-in an auditor makes case by case.
    Pure = []
}

/// The guard's floor is a LOWER BOUND on the `[<Tests>]` bindings its sweep
/// finds (about 85 % of them), so adding a list never needs an edit here; it
/// moves only when bindings are deliberately removed.
[<EntryPoint>]
let main argv =
    PackEntry.run
        {
            Row = "Platform"
            Assembly = Assembly.GetExecutingAssembly()
            GuardFloor = 104
            Exemptions = deliberatelyUnregistered
            Lanes = laneDeclaration
            Registered = registeredTests
        }
        argv