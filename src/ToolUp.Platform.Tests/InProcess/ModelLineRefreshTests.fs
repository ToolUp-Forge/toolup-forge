// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ModelLineRefreshTests

open System
open Expecto
open Fuaran.Compute
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.Audit
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Jobs
open ToolUp.Platform.Testing
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Tests.KernelFixtures

// ─── A model line refreshed by declared rules ───────────────────────────
//
// The loop over the shipped machinery: the blob-backed registry and dataset
// store, the Compute fit provider, the evaluation runner, an in-memory line
// store. A line starts with an artifact a person fitted on the first vintage
// and promoted; each test then hands the line a second vintage.

let private scopeId = "team-refresh"
let private lineName = "sales"
let private datasetId = "sales-slice"
let private t0 = DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)

type private World = {
    Deps: ModelLineRefreshDeps
    Datasets: IDatasetStore
    Artifacts: IDataObjectStore
    Registry: IModelRegistry
    Lines: IModelLineStore
    Audit: TestAuditLog
}

let private worldWith (budget: ComputeBudgetGuard option) : World =
    let dir = TempDir.forRun "model-line-refresh"
    let blob = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
    let dataObjects = DataObjectStore(blob) :> IDataObjectStore
    let datasets = BlobDatasetStore.create dataObjects
    let audit = TestAuditLog()
    let registry = BlobModelRegistry.create dataObjects audit
    let provider = ComputeFitModelProvider(datasets, dataObjects)
    let fits = ModelFitProviderRegistry [ provider :> IModelFitProvider ]
    let scores = ModelScoreProviderRegistry [ provider :> IModelScoreProvider ]
    let scorer = ModelScorer.create scores datasets audit ModelScorePolicy.permissive
    let lines = InMemoryModelLineStore() :> IModelLineStore

    {
        Deps = {
            Registry = registry
            Lines = lines
            Fits = fits
            Evaluations = ModelEvaluationRunner.create fits registry scorer datasets dataObjects audit
            Datasets = datasets
            DataObjects = dataObjects
            Audit = audit
            Budget = budget
            Now = fun () -> t0
        }
        Datasets = datasets
        Artifacts = dataObjects
        Registry = registry
        Lines = lines
        Audit = audit
    }

let private world () = worldWith None

let private schema: DatasetSchema = {
    Columns = [
        {
            Name = "subject"
            DType = DatasetDType.Categorical
            Nullable = false
            Role = DatasetColumnRole.PanelUnit
        }
        {
            Name = "period_from"
            DType = DatasetDType.Timestamp
            Nullable = false
            Role = DatasetColumnRole.PanelPeriod
        }
        {
            Name = VintageQuality.PeriodEndColumn
            DType = DatasetDType.Timestamp
            Nullable = false
            Role = DatasetColumnRole.Plain
        }
        {
            Name = "t"
            DType = DatasetDType.Float
            Nullable = false
            Role = DatasetColumnRole.Plain
        }
        {
            Name = "value"
            DType = DatasetDType.Float
            Nullable = false
            Role = DatasetColumnRole.Target
        }
    ]
}

let private month (m: int) =
    DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(m - 1)

/// `value = 10 + 2t`, with a residual alternating in sign.
let private trend (m: int) =
    10.0 + 2.0 * float m + (if m % 2 = 0 then 0.5 else -0.5)

let private row (m: int) (value: float) : DatasetRow = {
    Cells = [
        DatasetValue.Categorical "north"
        DatasetValue.Timestamp(month m)
        DatasetValue.Timestamp(month (m + 1))
        DatasetValue.Float(float m)
        DatasetValue.Float value
    ]
}

let private rowsUpTo (months: int) = [ for m in 1..months -> row m (trend m) ]

/// A vintage of the bound dataset, read at `readAt`.
let private vintage (w: World) (rows: DatasetRow list) (readAt: DateTimeOffset) = async {
    let metadata = Map [ FactSliceVintage.ReadAtKey, readAt.UtcDateTime.ToString "o" ]

    match! w.Datasets.Create(scopeId, datasetId, schema, rows, "u1", metadata, Versioned) with
    | Ok version -> return version
    | Error e -> return failtestf "vintage failed: %s" (DatasetError.describe e)
}

let private refOf (version: DatasetVersion) : DatasetVersionRef = {
    ScopeId = version.ScopeId
    DatasetId = version.DatasetId
    Version = version.Version
}

let private ok =
    function
    | Ok v -> v
    | Error e -> failtestf "expected Ok; got %A" e

let private linear: Transform list = [ Fit(FitSpec.ols "value" [ "t", Col "t" ]) ]

let private quadratic: Transform list = [
    Derive("t2", Binary(Mul, Col "t", Col "t"))
    Fit(FitSpec.ols "value" [ "t", Col "t"; "t2", Col "t2" ])
]

let private refitOf (pipeline: Transform list) : RefitSpec = {
    ProviderKind = ComputeFitModelProvider.Kind
    Spec = ok (ComputeFitModelProvider.spec pipeline)
    Seed = ComputeFitModelProvider.NoSeed
    Gates = []
}

/// Promote when the predictions moved by at most 5% and the error is no
/// more than half a unit worse than the current artifact's.
let private bands: PromotionTolerance list = [
    {
        Metric = ShadowComparison.MaxRelativeShift
        Direction = MetricDirection.LowerIsBetter
        Comparator = PromotionComparator.AtMost 0.05
    }
    {
        Metric = "rmse"
        Direction = MetricDirection.LowerIsBetter
        Comparator = PromotionComparator.NoWorseThanIncumbentBy 0.5
    }
]

let private policy: ModelLineRefreshPolicy = {
    ModelLineRefreshPolicy.create lineName "sales-refresh" datasetId (refitOf linear) with
        DeclaredBy = Some "owner-1"
        PromoteWhen = bands
        Grant = ModelLineRefreshPolicy.promotionGrant
}

let private lineDeps (w: World) : ModelLineDeps = {
    Registry = w.Registry
    Lines = w.Lines
    Audit = w.Audit
    Now = fun () -> t0
}

/// An artifact fitted on `first` and approved by a person.
let private approvedArtifact (w: World) (first: DatasetVersion) = async {
    let request =
        ok (ComputeFitModelProvider.request (refOf first) linear [] SubmitterClass.Human)

    let! outcome = ModelFitEnvelope.runFit w.Deps.Fits w.Audit request
    let! artifact = w.Registry.Register(scopeId, ok outcome, "owner-1", Map.empty, "")
    let artifact = ok artifact

    let! approved =
        w.Registry.TransitionStatus(
            scopeId,
            artifact.CompositeKey.Hash,
            ModelArtifactStatus.Approved,
            Owner,
            UserId "owner-1"
        )

    ok approved |> ignore
    return artifact
}

/// The line's first artifact: fitted on `first` and promoted by a person.
let private seedLine (w: World) (first: DatasetVersion) = async {
    let! artifact = approvedArtifact w first

    let! promoted =
        ModelLines.promote (lineDeps w) scopeId ModelTransitionAuthority.full {
            Line = lineName
            ArtifactKey = artifact.CompositeKey.Hash
            Author = ModelTransitionAuthor.LocalUser(UserId "owner-1", Owner)
            Reason = Some "the first fit"
        }

    ok promoted |> ignore
    return artifact
}

let private current (w: World) (asOf: DateTimeOffset) = async {
    let! resolution = ModelLines.resolve (lineDeps w) scopeId lineName asOf
    return ModelLineResolution.artifactKey (ok resolution)
}

let private refreshed (w: World) (p: ModelLineRefreshPolicy) = async {
    let! record = ModelLineRefresh.refresh w.Deps scopeId "refresh-test" p
    return ok record
}

let private silentLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

/// An event store whose every write reports failure.
type private RefusingEventStore() =
    interface IEventStore with
        member _.Write evt = async {
            return Error(EventStoreError.WriteFailed(evt.ScopeId, evt.Id, "pinned", "simulated outage"))
        }

        member _.ReadAll _ = async { return [] }
        member _.ReadByType(_, _) = async { return [] }
        member _.ReadBySource(_, _) = async { return [] }
        member _.ListScopes() = async { return [] }

        member _.Erase(_, _, _, _) = async { return Ok(Unchecked.defaultof<ErasureSummary>) }

/// The wrapped provider, answering a scheduled refit by `onRefit` while a
/// person's fit still runs through it.
type private RefitIntercepting(inner: IModelFitProvider, onRefit: unit -> exn) =
    interface IModelFitProvider with
        member _.Kind = inner.Kind
        member _.ProviderVersion = inner.ProviderVersion
        member _.DeclareGates() = inner.DeclareGates()
        member _.Capabilities = inner.Capabilities

        member _.Fit request =
            if request.SubmitterClass = SubmitterClass.Scheduled then
                async { return raise (onRefit ()) }
            else
                inner.Fit request

/// The world, its refits answered by `onRefit`.
let private withRefits (w: World) (onRefit: unit -> exn) : World =
    let inner = List.head w.Deps.Fits.Providers

    {
        w with
            Deps = {
                w.Deps with
                    Fits = ModelFitProviderRegistry [ RefitIntercepting(inner, onRefit) :> IModelFitProvider ]
            }
    }

let private fitsStarted (audit: TestAuditLog) =
    audit.Events
    |> List.filter (function
        | ModelFitStarted _ -> true
        | _ -> false)
    |> List.length

let tests =
    testList "Model line refresh" [

        testCaseAsync
            "inside its bands a refit is promoted by the rule, with the rule, its author and the comparison recorded"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) t0
            let! incumbent = seedLine w first
            let! _ = vintage w (rowsUpTo 10) t0

            let! record = refreshed w policy

            Expect.equal record.Outcome ModelLineRefreshOutcome.Promoted record.Detail
            Expect.equal record.IncumbentKeyHash (Some incumbent.CompositeKey.Hash) "judged against the line's artifact"
            let candidate = Option.get record.CandidateKeyHash

            let! now = current w t0
            Expect.equal now (Some candidate) "the line names the refit"

            match! w.Lines.Get(scopeId, lineName) with
            | Ok(Some line) ->
                let last = List.last line.History
                Expect.equal last.AuthorKind "policy" "promoted by the rule"
                Expect.equal last.AuthorId "sales-refresh" "the rule is named"
                Expect.stringContains last.Reason "declared by owner-1" "and the person who declared it"
            | other -> failtestf "no line: %A" other

            match! ShadowComparisons.latestFor w.Artifacts scopeId candidate with
            | Some comparison ->
                Expect.equal (Some comparison.ComparisonId) record.ComparisonId "the record names the comparison"
                Expect.equal comparison.IncumbentKeyHash incumbent.CompositeKey.Hash "beside the line's artifact"
                Expect.equal (comparison.Movements |> List.length) 2 "on the two periods the line's artifact never saw"
                Expect.isTrue (comparison.Stability.ContainsKey ShadowComparison.MaxShift) "with the stability report"
                Expect.isTrue (comparison.Candidate.ContainsKey "rmse") "and both accuracies"
                Expect.isTrue (comparison.Incumbent.ContainsKey "rmse") "on the same holdout"
            | None -> failtest "the promotion has no shadow comparison"

            let! status = w.Registry.Get(scopeId, incumbent.CompositeKey.Hash)
            Expect.equal (ok status).Status ModelArtifactStatus.Approved "the displaced artifact stays approved"
        }

        testCaseAsync
            "outside its bands the refit is queued and the line, its history and its as-of reads are unchanged"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) t0
            let! incumbent = seedLine w first
            let! before = w.Lines.Get(scopeId, lineName)
            // The two new periods break the trend: the refit's predictions move.
            let! _ = vintage w (rowsUpTo 8 @ [ row 9 (trend 9 + 20.0); row 10 (trend 10 + 20.0) ]) t0

            let! record = refreshed w policy

            Expect.equal record.Outcome ModelLineRefreshOutcome.Queued record.Detail
            Expect.stringContains record.Detail "outside declared tolerance" "the reason names the band"
            let! now = current w t0
            Expect.equal now (Some incumbent.CompositeKey.Hash) "the line still names its artifact"
            let! after = w.Lines.Get(scopeId, lineName)
            Expect.equal (ok after) (ok before) "the line's history is untouched"
            let candidate = Option.get record.CandidateKeyHash
            let! status = w.Registry.Get(scopeId, candidate)
            Expect.equal (ok status).Status ModelArtifactStatus.Fitted "the refit waits for a person"
        }

        testCaseAsync "a policy that declares nothing promotes nothing"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) t0
            let! incumbent = seedLine w first
            let! _ = vintage w (rowsUpTo 10) t0

            let declaresNothing =
                ModelLineRefreshPolicy.create lineName "sales-refresh" datasetId (refitOf linear)

            let! record = refreshed w declaresNothing

            Expect.equal record.Outcome ModelLineRefreshOutcome.Queued record.Detail
            let! now = current w t0
            Expect.equal now (Some incumbent.CompositeKey.Hash) "nothing moved"

            let! second = vintage w (rowsUpTo 11) t0

            let noBands = { policy with PromoteWhen = [] }

            let! record = refreshed w noBands
            Expect.equal record.Vintage (Some(refOf second)) "the newer vintage was refitted"
            Expect.equal record.Outcome ModelLineRefreshOutcome.Queued record.Detail
            Expect.stringContains record.Detail "declares no promotion tolerances" "no band, no promotion"
        }

        testCaseAsync "a changed spec is never promoted by the rule"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) t0
            let! incumbent = seedLine w first
            let! _ = vintage w (rowsUpTo 10) t0

            let respecified = {
                policy with
                    Refit = refitOf quadratic
                    PromoteWhen = []
                    RejectUnless = []
            }

            let wide = {
                respecified with
                    PromoteWhen = [
                        {
                            Metric = "rmse"
                            Direction = MetricDirection.LowerIsBetter
                            Comparator = PromotionComparator.AtMost 1000.0
                        }
                    ]
            }

            let! record = refreshed w wide

            Expect.equal record.Outcome ModelLineRefreshOutcome.Queued record.Detail
            Expect.stringContains record.Detail "re-specification is promoted by a person" "the reason says why"
            let! now = current w t0
            Expect.equal now (Some incumbent.CompositeKey.Hash) "the line is unchanged"
        }

        testCaseAsync "a structural defect refuses the vintage and nothing is fitted; an advisory one refuses nothing"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) t0
            let! _ = seedLine w first
            let fitsBefore = fitsStarted w.Audit
            let! _ = vintage w (rowsUpTo 10 @ [ row 10 (trend 10) ]) t0

            let! record = refreshed w policy

            Expect.equal record.Outcome ModelLineRefreshOutcome.VintageRefused record.Detail
            Expect.isNone record.CandidateKeyHash "nothing was registered"
            Expect.equal (fitsStarted w.Audit) fitsBefore "nothing was fitted"

            let duplicate = record.Quality |> List.find (fun c -> c.Name = "duplicate-period")

            Expect.equal duplicate.Kind VintageQualityKind.Structural "a duplicate period is structural"
            Expect.isFalse duplicate.Passed "and it failed"

            // A gap is advisory: reported, and the vintage stands.
            let gapped = rowsUpTo 4 @ [ for m in 6..10 -> row m (trend m) ]
            let checks = VintageQuality.run VintageQuality.defaults schema gapped
            let missing = checks |> List.find (fun c -> c.Name = "missing-period")
            Expect.equal missing.Kind VintageQualityKind.Advisory "a missing period is advisory"
            Expect.isFalse missing.Passed "the gap is found"
            Expect.isFalse (VintageQuality.refuses checks) "and refuses nothing"

            Expect.isTrue
                (checks
                 |> List.forall (fun c ->
                     c.Name <> ""
                     && (c.Kind = VintageQualityKind.Structural || c.Kind = VintageQualityKind.Advisory)))
                "every check is named and says which it is"
        }

        testCaseAsync "an expanding refit is a fresh fit on the vintage, byte for byte"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) t0
            let! _ = seedLine w first
            let! second = vintage w (rowsUpTo 10) t0
            let! record = refreshed w policy
            let! candidate = w.Registry.Get(scopeId, Option.get record.CandidateKeyHash)
            let candidate = ok candidate

            // Another deployment that has never seen the line fits the same
            // vintage from scratch.
            let fresh = world ()
            let! _ = vintage fresh (rowsUpTo 8) t0
            let! freshSecond = vintage fresh (rowsUpTo 10) t0
            Expect.equal freshSecond.Version second.Version "the same version of the same dataset"

            let request =
                ok (ComputeFitModelProvider.request (refOf freshSecond) linear [] SubmitterClass.Human)

            let! outcome = ModelFitEnvelope.runFit fresh.Deps.Fits fresh.Audit request
            let outcome = ok outcome

            Expect.equal outcome.CompositeKey.Hash candidate.CompositeKey.Hash "the same composite key"
            Expect.equal outcome.ArtifactRef.ContentHash candidate.ArtifactRef.ContentHash "the same artifact digest"
            let! refitBytes = w.Artifacts.GetContent(scopeId, candidate.ArtifactRef.ContentHash)
            let! freshBytes = fresh.Artifacts.GetContent(scopeId, outcome.ArtifactRef.ContentHash)
            Expect.equal (ok refitBytes) (ok freshBytes) "the same bytes"
        }

        testCaseAsync "rollback is one act and restores the earlier artifact, and the as-of read still names the refit"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) t0
            let! incumbent = seedLine w first
            let! _ = vintage w (rowsUpTo 10) t0
            let! record = refreshed w policy
            Expect.equal record.Outcome ModelLineRefreshOutcome.Promoted record.Detail
            let promotedAt = t0

            let later = {
                lineDeps w with
                    Now = fun () -> t0.AddDays 1.0
            }

            let! rolledBack =
                ModelLines.promote later scopeId ModelTransitionAuthority.full {
                    Line = lineName
                    ArtifactKey = incumbent.CompositeKey.Hash
                    Author = ModelTransitionAuthor.LocalUser(UserId "owner-1", Owner)
                    Reason = Some "roll back"
                }

            ok rolledBack |> ignore
            let! now = current w (t0.AddDays 2.0)
            Expect.equal now (Some incumbent.CompositeKey.Hash) "the earlier artifact is current again"
            let! then' = current w promotedAt
            Expect.equal then' record.CandidateKeyHash "what the line named before the rollback is still answered"
        }

        testCaseAsync
            "a vintage already refreshed is answered from its record, and a sliding window reads only its periods"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) t0
            let! _ = seedLine w first
            let! _ = vintage w (rowsUpTo 10) t0

            let sliding = {
                policy with
                    Window = RefreshWindow.Sliding 6
            }

            let! record = refreshed w sliding
            let fits = fitsStarted w.Audit
            let! replay = refreshed w sliding

            Expect.equal replay record "the replay is the stored record"
            Expect.equal (fitsStarted w.Audit) fits "and fits nothing"

            let input = Option.get record.Input
            Expect.equal input.DatasetId (datasetId + ModelLineRefresh.WindowSuffix) "the window is its own dataset"

            match! w.Datasets.GetVersion(scopeId, input.DatasetId, input.Version) with
            | Ok version -> Expect.equal version.RowCount 6L "holding the six most recent periods"
            | Error e -> failtestf "no window: %s" (DatasetError.describe e)
        }

        testCaseAsync "an unchanged slice mints nothing and triggers nothing"
        <| async {
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let facts = BlobFactStore.create (InMemoryBlobStorage()) events

            let gate =
                FactDisclosureGate.createWithPolicyResolver (fun _ _ -> None) facts events

            let datasets =
                BlobDatasetStore.create (DataObjectStore(InMemoryBlobStorage() :> IBlobStorage) :> IDataObjectStore)

            let binding: FactSliceVintageBinding = {
                DatasetId = datasetId
                Spec = {
                    Metric = "sales"
                    Subjects = SubjectBranch.ofHierarchy "retail"
                    PeriodFrom = DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                    PeriodTo = DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc)
                    Method = None
                    AsOf = FactSliceAsOf.Current
                }
            }

            let draft: FactDraft = {
                Subject = {
                    Hierarchy = "retail"
                    Path = [ "uk"; "leeds" ]
                }
                Metric = MetricRef "sales"
                Value = scalar 120m
                Period =
                    period
                        (DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                        (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
                        None
                Method = Computed("rollup", "1", "p0")
                Evidence = {
                    ResultRef = None
                    InputHashes = [ "a" ]
                    TriggerRef = None
                }
                Confidence = None
                Disclosure = Disclosure.Surfaceable
            }

            match! facts.Assert(TestScope.resolved scopeId, draft) with
            | Ok _ -> ()
            | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)

            let triggered = ResizeArray<int>()

            let minted (_: ResolvedScope) (_: FactSliceVintageBinding) (version: DatasetVersion) = async {
                triggered.Add version.Version
            }

            let now () =
                DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc)

            let handler =
                RunJob.handler Logger.silent (FactSliceVintageJob.job [ binding ] facts gate datasets now minted)

            let ctx: JobContext = {
                JobId = Guid.NewGuid()
                ScopeId = scopeId
                AccessContext = AccessContexts.forSubject (AuthenticatedUser FactSliceVintageJob.Actor)
                Attempt = 1
                Trigger = Trigger.Manual
                Scope = TestScope.resolved scopeId
                TriggerSource = ScheduledByCron
                ScheduledAt = now ()
                RunningAt = now ()
                Payload = JobPayload.serialise<FactSliceVintageJobPayload> { DatasetId = datasetId }
                DeadLetterDestination = None
            }

            let! firstRun = handler.Execute ctx
            let! secondRun = handler.Execute ctx

            Expect.equal firstRun Success "the first run mints"
            Expect.equal secondRun Success "the second run mints nothing"
            Expect.equal (List.ofSeq triggered) [ 1 ] "only the minted version triggered a refresh"
        }

        testCaseAsync "a refit is charged to the compute budget, and a refused one fits nothing"
        <| async {
            let store = InMemoryComputeBudgetStore() :> IComputeBudgetStore

            let! _ =
                store.SetBudget(
                    scopeId,
                    {
                        Period = BudgetPeriod.Perpetual
                        Limits = {
                            ComputeBudgetLimits.unrestricted with
                                PeriodAllowance = 1M
                        }
                        ClassLimits = Map.empty
                    }
                )

            let w = worldWith (Some(ComputeBudgetGuard(store)))
            let! first = vintage w (rowsUpTo 8) t0
            let! _ = seedLine w first
            let! _ = vintage w (rowsUpTo 10) t0
            let! charged = refreshed w policy
            Expect.equal charged.Outcome ModelLineRefreshOutcome.Promoted charged.Detail

            let fits = fitsStarted w.Audit
            let! _ = vintage w (rowsUpTo 11) t0
            let! refused = refreshed w policy

            Expect.equal refused.Outcome ModelLineRefreshOutcome.BudgetDenied refused.Detail
            Expect.equal (fitsStarted w.Audit) fits "nothing was fitted"
        }

        testCaseAsync
            "a provider's refusal is recorded as a refusal with its reason, and the vintage is not refit until it changes"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) t0
            let! incumbent = seedLine w first
            let! _ = vintage w (rowsUpTo 10) t0

            let w =
                withRefits w (fun () -> ModelProviderRefusedException "the series is too short for this spec")

            let! record = refreshed w policy

            Expect.equal record.Outcome ModelLineRefreshOutcome.FitRefused record.Detail
            Expect.stringContains record.Detail "the series is too short for this spec" "the provider's reason"
            Expect.isTrue (ModelLineRefreshOutcome.isFinal record.Outcome) "a refusal is final"
            Expect.isNone record.CandidateKeyHash "nothing was registered"

            let fits = fitsStarted w.Audit
            let! again = refreshed w policy

            Expect.equal again record "the same vintage is answered from the record"
            Expect.equal (fitsStarted w.Audit) fits "and not refit"

            let! now = current w t0
            Expect.equal now (Some incumbent.CompositeKey.Hash) "the line is unchanged"

            let! _ = vintage w (rowsUpTo 11) t0
            let! next = refreshed w policy

            Expect.equal next.Outcome ModelLineRefreshOutcome.FitRefused next.Detail
            Expect.isGreaterThan (fitsStarted w.Audit) fits "a new vintage is refit"
        }

        testCaseAsync "a provider's failure is still FitFailed, and the same vintage is refit on the next pass"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) t0
            let! _ = seedLine w first
            let! _ = vintage w (rowsUpTo 10) t0
            let w = withRefits w (fun () -> InvalidOperationException "the worker went away")

            let! record = refreshed w policy

            Expect.equal record.Outcome ModelLineRefreshOutcome.FitFailed record.Detail
            Expect.stringContains record.Detail "the worker went away" "the failure is described"

            let fits = fitsStarted w.Audit
            let! _ = refreshed w policy

            Expect.isGreaterThan (fitsStarted w.Audit) fits "a failure is retried"
        }

        testCaseAsync "a line is stated stale past its limit, and a policy is checked when the options compose"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) (t0.AddDays -40.0)
            let! incumbent = seedLine w first

            let limited = {
                policy with
                    StalenessLimit = Some(TimeSpan.FromDays 30.0)
            }

            let! freshness = ModelLineRefresh.freshness w.Deps scopeId limited
            let freshness = ok freshness
            Expect.equal freshness.Current (Some incumbent.CompositeKey.Hash) "the line's artifact"
            Expect.equal freshness.DataAsOf (Some(t0.AddDays -40.0)) "its data are as of the vintage's read"
            Expect.isTrue freshness.Stale "past the limit"

            let declaration: ModelLineRefreshDeclaration = {
                Policies = [ policy ]
                Deps = fun _ -> w.Deps
            }

            match
                FactsComposeOptions.refusals {
                    FactsComposeOptions.defaults with
                        ModelLineRefresh = Some declaration
                }
            with
            | CompositionRefusal.InvalidDeclaration(field, reason) :: _ ->
                Expect.equal field "FactsComposeOptions.ModelLineRefresh" "named by its field"
                Expect.stringContains reason "which no fact slice materialises" "a line watching nothing is refused"
            | other -> failtestf "expected the refresh policy to be refused; got %A" other
        }

        testCaseAsync "the rule's promotion writes the line's audit row, naming the rule and who declared it"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) t0
            let! incumbent = seedLine w first
            let! _ = vintage w (rowsUpTo 10) t0

            let! record = refreshed w policy
            Expect.equal record.Outcome ModelLineRefreshOutcome.Promoted record.Detail

            match w.Audit.Events |> List.choose ModelLineAudit.tryRead with
            | [ seeded; promoted ] ->
                Expect.equal seeded.AuthorKind "user" "the person's first promotion"
                Expect.equal promoted.Act ModelLineAudit.Promoted "the rule's promotion"
                Expect.equal promoted.ArtifactKey (Option.get record.CandidateKeyHash) "names the refit"

                Expect.equal
                    promoted.PreviousArtifactKey
                    (Some incumbent.CompositeKey.Hash)
                    "and the artifact it displaced"

                Expect.equal promoted.AuthorKind "policy" "promoted by the rule"
                Expect.equal promoted.PolicyId (Some "sales-refresh") "the rule is named"
                Expect.equal promoted.DeclaredBy (Some "owner-1") "and the person who declared it"
                Expect.equal promoted.Line lineName "on the line"
                Expect.equal promoted.ScopeId scopeId "in its scope"
            | rows -> failtestf "expected one row per promotion; got %A" rows
        }

        testCaseAsync
            "under RefuseAction a line promotion whose audit row fails is refused, as a registry transition is"
        <| async {
            let w = world ()
            let! first = vintage w (rowsUpTo 8) t0
            let! artifact = approvedArtifact w first

            let strict =
                AuditLog.EventStoreAuditLog(RefusingEventStore(), silentLogger, failurePolicy = RefuseAction)
                :> IAuditLog

            let strictDeps = { lineDeps w with Audit = strict }

            let request: ModelLinePromotion = {
                Line = lineName
                ArtifactKey = artifact.CompositeKey.Hash
                Author = ModelTransitionAuthor.LocalUser(UserId "owner-1", Owner)
                Reason = Some "the first fit"
            }

            let! promoted =
                ModelLines.promote strictDeps scopeId ModelTransitionAuthority.full request
                |> Async.Catch

            match promoted with
            | Choice2Of2(:? AuditWriteRefusedException) -> ()
            | other -> failtestf "the promotion must be refused when its row cannot be written; got %A" other

            let strictRegistry = BlobModelRegistry.create w.Artifacts strict

            let! transitioned =
                strictRegistry.TransitionStatus(
                    scopeId,
                    artifact.CompositeKey.Hash,
                    ModelArtifactStatus.Retired,
                    Owner,
                    UserId "owner-1"
                )
                |> Async.Catch

            match transitioned with
            | Choice2Of2(:? AuditWriteRefusedException) -> ()
            | other -> failtestf "the registry transition is refused the same way; got %A" other
        }
    ]