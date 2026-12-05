// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ModelLineMonitoringTests

open System
open Expecto
open Fuaran.Compute
open ToolUp.Platform
open ToolUp.Platform.Narrative
open ToolUp.Platform.Secrets
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.ArtefactSigning
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// ─── A model line monitored, and suspended when it stops working ─────────
//
// A model of demand against planned spend (`units = 5 + 3·spend`), fitted on
// a vintage read on 2026-01-15, approved and promoted onto the line `demand`
// at 2026-02-01. The monitor watches one series, keeps the line's forecast
// of it at every assessment, and judges the rolling error over a 40-day
// window against a band of 5 units. Everything runs on one test clock.

let private lineName = "demand"
let private t0 = DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc)
let private readAt = DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero)

let private acme: SubjectRef = {
    Hierarchy = "brand"
    Path = [ "acme" ]
}

let private series: ForecastSeries = { Metric = "units"; Subject = acme }

let private entry: ModelForecastLine = {
    Line = lineName
    Metric = "units"
    Period = ForecastPeriod.Month
    MaximumHorizon = 3
    Inputs = [ "spend" ]
    Label = "Forecast"
    Rounding = {
        Places = 1
        Mode = CalculationRoundingMode.HalfEven
    }
    Format = CalculationFormat.Number
}

let private monitorOf (clearance: ModelLineClearance) : ModelLineMonitor = {
    Line = lineName
    Series = [ series ]
    Horizon = 1
    Window = TimeSpan.FromDays 40.0
    Band = 5m
    MinimumPaired = 1
    Clearance = clearance
}

type private World = {
    Store: IFactStore
    Disclosure: IFactDisclosureGate
    Issuer: IGroundingCertificateIssuer
    Scope: ResolvedScope
    Clock: DateTime ref
    Registry: IModelRegistry
    Lines: IModelLineStore
    DataObjects: IDataObjectStore
    Datasets: IDatasetStore
    Fits: ModelFitProviderRegistry
    Evaluations: IModelEvaluationRunner
    Audit: TestAuditLog
}

let private world () : World =
    let clock = ref t0
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let store =
        BlobFactStore(InMemoryBlobStorage(), events, None, (fun () -> clock.Value)) :> IFactStore

    let lineage = LineageStore.EventStoreLineageStore(events) :> ILineageStore

    let graph =
        ProvenanceGraph.createWithFacts lineage (FactStoreEvidenceSource.create store)

    let disclosure = FactDisclosureGate.create store events
    let secrets = Fakes.TestSecretStore() :> ISecretStore

    let signer =
        DefaultArtefactSigner.createSystem secrets (NoOpAuditLog() :> IAuditLog) "grounding-model-monitor" Ed25519

    let dataObjects = DataObjectStore(InMemoryBlobStorage()) :> IDataObjectStore
    let datasets = BlobDatasetStore.create dataObjects
    let audit = TestAuditLog()
    let provider = ComputeFitModelProvider(datasets, dataObjects)
    let fits = ModelFitProviderRegistry [ provider :> IModelFitProvider ]
    let registry = BlobModelRegistry.create dataObjects audit
    let scores = ModelScoreProviderRegistry [ provider :> IModelScoreProvider ]
    let scorer = ModelScorer.create scores datasets audit ModelScorePolicy.permissive

    {
        Store = store
        Disclosure = disclosure
        Issuer = GroundingCertificate.createIssuer graph store disclosure events (Some signer)
        Scope = TestScope.resolved ("team-" + Guid.NewGuid().ToString "N")
        Clock = clock
        Registry = registry
        Lines = InMemoryModelLineStore() :> IModelLineStore
        DataObjects = dataObjects
        Datasets = datasets
        Fits = fits
        Evaluations = ModelEvaluationRunner.create fits registry scorer datasets dataObjects audit
        Audit = audit
    }

let private now (w: World) () = DateTimeOffset(w.Clock.Value)

let private deps (w: World) : ModelForecastDeps = {
    Registry = w.Registry
    Lines = w.Lines
    Artifacts = w.DataObjects
    Audit = w.Audit
    Budget = None
    Now = now w
    Monitoring = Some w.DataObjects
}

let private bound (w: World) : BoundModelForecasts = { Allow = [ entry ]; Deps = deps w }

let private lineDeps (w: World) : ModelLineDeps = {
    Registry = w.Registry
    Lines = w.Lines
    Audit = w.Audit
    Now = now w
}

let private refreshDeps (w: World) : ModelLineRefreshDeps = {
    Registry = w.Registry
    Lines = w.Lines
    Fits = w.Fits
    Evaluations = w.Evaluations
    Datasets = w.Datasets
    DataObjects = w.DataObjects
    Audit = w.Audit
    Budget = None
    Now = now w
}

let private ok =
    function
    | Ok v -> v
    | Error e -> failtestf "expected Ok; got %A" e

let private column name dtype role : DatasetColumn = {
    Name = name
    DType = dtype
    Nullable = false
    Role = role
}

let private schema: DatasetSchema = {
    Columns = [
        column "subject" DatasetDType.Categorical DatasetColumnRole.PanelUnit
        column "period_from" DatasetDType.Timestamp DatasetColumnRole.PanelPeriod
        column "period_to" DatasetDType.Timestamp DatasetColumnRole.Plain
        column "spend" DatasetDType.Decimal DatasetColumnRole.Plain
        column "units" DatasetDType.Float DatasetColumnRole.Target
    ]
}

let private month (m: int) =
    DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(m - 1)

/// Spend from 8 to 15, so the support covers every planned spend the tests
/// forecast from.
let private rows (slope: float) : DatasetRow list = [
    for m in 1..8 ->
        {
            Cells = [
                DatasetValue.Categorical "north"
                DatasetValue.Timestamp(month m)
                DatasetValue.Timestamp(month (m + 1))
                DatasetValue.Decimal(DatasetDecimal.tryParse (string (m + 7)) |> Option.get)
                DatasetValue.Float(5.0 + slope * float (m + 7) + (if m % 2 = 0 then 0.5 else -0.5))
            ]
        }
]

let private pipeline: Transform list = [ Fit(FitSpec.ols "units" [ "spend", Col "spend" ]) ]

/// An approved artifact of `units = 5 + slope·spend`, fitted on a vintage
/// whose facts were read at `readAt`.
let private approvedArtifact (w: World) (slope: float) = async {
    let metadata =
        Map [
            FactSliceVintage.ReadAtKey, readAt.UtcDateTime.ToString("o", Globalization.CultureInfo.InvariantCulture)
        ]

    match! w.Datasets.Create(w.Scope.ScopeId, "demand-slice", schema, rows slope, "u1", metadata, Versioned) with
    | Error e -> return failtestf "vintage failed: %s" (DatasetError.describe e)
    | Ok version ->
        let vintage: DatasetVersionRef = {
            ScopeId = version.ScopeId
            DatasetId = version.DatasetId
            Version = version.Version
        }

        let request =
            ok (ComputeFitModelProvider.request vintage pipeline [] SubmitterClass.Human)

        let! outcome = ModelFitEnvelope.runFit w.Fits w.Audit request
        let! artifact = w.Registry.Register(w.Scope.ScopeId, ok outcome, "owner-1", Map.empty, "")
        let artifact = ok artifact

        let! approved =
            w.Registry.TransitionStatus(
                w.Scope.ScopeId,
                artifact.CompositeKey.Hash,
                ModelArtifactStatus.Approved,
                Owner,
                UserId "owner-1"
            )

        return ok approved
}

let private promote (w: World) (artifact: ModelArtifact) =
    ModelLines.promote (lineDeps w) w.Scope.ScopeId ModelTransitionAuthority.full {
        Line = lineName
        ArtifactKey = artifact.CompositeKey.Hash
        Author = ModelTransitionAuthor.LocalUser(UserId "owner-1", Owner)
        Reason = None
    }
    |> Async.RunSynchronously
    |> ok
    |> ignore

let private monthPeriod (label: string) : TemporalExtent =
    let index =
        ForecastPeriodIndex.tryParse ForecastPeriod.Month label
        |> Option.defaultWith (fun () -> failtestf "'%s' is not a month" label)

    KernelFixtures.period
        (ForecastPeriodIndex.start ForecastPeriod.Month index)
        (ForecastPeriodIndex.start ForecastPeriod.Month (index + 1L))
        (Some label)

let private assertFact (w: World) (metric: string) (label: string) (value: decimal) : Fact =
    let draft: FactDraft = {
        Subject = acme
        Metric = MetricRef metric
        Value = KernelFixtures.scalar value
        Period = monthPeriod label
        Method = HumanAsserted "planner"
        Evidence = {
            ResultRef = None
            InputHashes = []
            TriggerRef = None
        }
        Confidence = None
        Disclosure = Surfaceable
    }

    match w.Store.Assert(w.Scope, draft) |> Async.RunSynchronously with
    | Ok fact -> fact
    | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)

let private at (w: World) (y: int) (m: int) (d: int) =
    w.Clock.Value <- DateTime(y, m, d, 0, 0, 0, DateTimeKind.Utc)

let private monitoringDeps (w: World) (policies: ModelLineRefreshPolicy list) : ModelLineMonitoringDeps = {
    Models = bound w
    Facts = w.Store
    Disclosure = w.Disclosure
    Metrics = None
    RefreshPolicies = policies
    Refresh = Some(refreshDeps w)
}

let private assessWith (w: World) (policies: ModelLineRefreshPolicy list) (monitor: ModelLineMonitor) =
    ModelLineAccuracy.assess (monitoringDeps w policies) w.Scope monitor
    |> Async.RunSynchronously
    |> ok

let private assess (w: World) (monitor: ModelLineMonitor) = assessWith w [] monitor

let private statusOf (w: World) (promotion: int) =
    ModelLineMonitoring.status w.DataObjects w.Scope.ScopeId lineName promotion (now w ())
    |> Async.RunSynchronously

/// The line promoted at t0 with an artifact of slope 3, and the planned
/// spend for 2026-03 (10) and 2026-04 (12).
let private seeded () =
    let w = world ()
    let artifact = approvedArtifact w 3.0 |> Async.RunSynchronously
    promote w artifact
    at w 2026 2 2
    assertFact w "spend" "2026-03" 10m |> ignore
    assertFact w "spend" "2026-04" 12m |> ignore
    assertFact w "spend" "2026-05" 14m |> ignore
    w, artifact

/// A forecast kept on 2026-03-05 (2026-03, about 35), and an actual of 60
/// landing for it on 2026-04-05: an error of about 25 against a band of 5.
let private breached (clearance: ModelLineClearance) =
    let w, artifact = seeded ()
    let monitor = monitorOf clearance
    at w 2026 3 5
    let first = assess w monitor
    Expect.equal first.Accuracy ModelLineAccuracyVerdict.Insufficient "nothing has landed yet"
    Expect.hasLength first.Kept 1 "the forecast of 2026-03 is kept"
    at w 2026 4 5
    assertFact w "units" "2026-03" 60m |> ignore
    let second = assess w monitor
    w, artifact, monitor, second

let private compute (w: World) (after: string) =
    ModelForecasts.compute (bound w) w.Store w.Disclosure w.Scope "analyst" lineName series after 1
    |> Async.RunSynchronously
    |> ok

let private gateOver (w: World) =
    FactNarrativeGroundingGate(
        w.Store,
        w.Disclosure,
        None,
        [],
        w.Issuer,
        NarrativeGrounding.defaultPolicy,
        NarrativeCalculations.empty,
        NarrativeForecasts.empty,
        Some(bound w)
    )
    :> INarrativeGroundingGate

let private stating (value: string) (reference: string) : NarrativeDocument = {
    Title = "Demand outlook"
    Subtitle = None
    Sections = [
        {
            Id = "summary"
            Heading = "Next month"
            Subheading = None
            Elements = [
                NarrativeElement.Paragraph [
                    InlineSpan.Text "Demand is expected to rise: "
                    InlineSpan.Metric("forecast", value, Some reference)
                    InlineSpan.Text "."
                ]
            ]
        }
    ]
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

let private check (w: World) (surface: FactEgressSurface) (document: NarrativeDocument) =
    (gateOver w).Check(w.Scope, "reader", surface, document)
    |> Async.RunSynchronously

let private reasonsOf (verdict: NarrativeGroundingVerdict) : GroundingOffenceReason list =
    match verdict with
    | Ungrounded offences -> offences |> List.map _.Reason
    | other -> failtestf "must be ungrounded, got %A" other

/// The refusal a published report gets for `reference`: the suspension's
/// policy, naming the reason.
let private suspendedAt (w: World) (surface: FactEgressSurface) (record: ModelForecastRecord) =
    let reference = record.Record.Reference

    match
        check w surface (stating record.Record.Points[0].Rendering reference)
        |> reasonsOf
    with
    | [ UndisclosableReference(r, policy) ] when r = reference -> policy
    | other -> failtestf "must be withheld as suspended, got %A" other

let private warningOf (record: ModelForecastRecord) = record.Record.Points[0].Rendering

let private date (t: DateTime) =
    t.ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture)

let suspensionTests =
    testList "suspension" [

        testCase "a breach suspends published use and warns in chat"
        <| fun () ->
            let w, _, _, assessment = breached ModelLineClearance.ByPerson

            Expect.equal assessment.Accuracy ModelLineAccuracyVerdict.OutsideBand "outside the band"
            Expect.equal assessment.FlaggedSince (Some(now w ())) "flagged at the breach"
            Expect.hasLength assessment.Pairs 1 "one landed pair"

            Expect.isTrue
                (assessment.Error |> Option.exists (fun e -> e > 20m))
                "an error of about 25 units, recorded with the evidence"

            let flagged = date w.Clock.Value

            Expect.equal
                (statusOf w 1)
                [ ModelLineSuspension.AccuracyOutsideBand(now w ()) ]
                "the line is suspended for its accuracy"

            let record = compute w "2026-04"

            Expect.stringContains
                (warningOf record)
                (sprintf
                    "warning: model line 'demand' is suspended from published reports: accuracy outside band since %s"
                    flagged)
                "the chat rendering states the warning beside the number"

            let policy = suspendedAt w FactNarrativePublication record

            Expect.stringContains
                policy
                (sprintf "model-line-suspended:demand: accuracy outside band since %s" flagged)
                "a published report refuses it by name, with the reason and the date"

            Expect.equal
                (check w FactToolResult (stating (warningOf record) record.Record.Reference))
                (Grounded [
                    {
                        ReferenceKind = DeclaredForecast.ReferenceKind
                        Reference = record.Record.Reference
                    }
                ])
                "chat admits the forecast stated with its warning"

            let bare = (warningOf record).Split([| "; warning:" |], StringSplitOptions.None)[0]

            match check w FactToolResult (stating bare record.Record.Reference) |> reasonsOf with
            | [ MisstatedValue _ ] -> ()
            | other -> failtestf "a chat statement without the warning must be refused, got %A" other

        testCase "a stale line likewise: refused in a published report and warned of in chat"
        <| fun () ->
            let w, _ = seeded ()

            let policy = {
                ModelLineRefreshPolicy.create lineName "demand-refresh" "demand-slice" {
                    ProviderKind = ComputeFitModelProvider.Kind
                    Spec = ok (ComputeFitModelProvider.spec pipeline)
                    Seed = ComputeFitModelProvider.NoSeed
                    Gates = []
                } with
                    StalenessLimit = Some(TimeSpan.FromDays 30.0)
            }

            at w 2026 2 5
            let fresh = assessWith w [ policy ] (monitorOf ModelLineClearance.ByPerson)
            Expect.isFalse fresh.Stale "21 days after the read: fresh"
            Expect.equal fresh.DataAsOf (Some readAt) "the read instant of the vintage it was fitted on"
            Expect.isEmpty (statusOf w 1) "not suspended"

            // No assessment runs: the clock alone makes the line stale.
            at w 2026 3 5
            Expect.equal (statusOf w 1) [ ModelLineSuspension.Stale(Some readAt) ] "stale by the clock"

            let record = compute w "2026-02"
            let policyRef = suspendedAt w FactNarrativePublication record

            Expect.stringContains
                policyRef
                "model last refreshed 2026-01-15"
                "a published report says when the model was last refreshed"

            Expect.stringContains (warningOf record) "model last refreshed 2026-01-15" "chat warns of it"

            Expect.equal
                (check w FactToolResult (stating (warningOf record) record.Record.Reference))
                (Grounded [
                    {
                        ReferenceKind = DeclaredForecast.ReferenceKind
                        Reference = record.Record.Reference
                    }
                ])
                "chat admits the forecast with its warning"

            let stale = assessWith w [ policy ] (monitorOf ModelLineClearance.ByPerson)
            Expect.isTrue stale.Stale "an assessment records the staleness"

        testCase "a recovered line resumes: by a person's act"
        <| fun () ->
            let w, _, monitor, _ = breached ModelLineClearance.ByPerson

            // Back inside the band, a ByPerson flag stays.
            at w 2026 5 5
            let kept = compute w "2026-03"
            assertFact w "units" "2026-04" kept.Record.Points[0].Display |> ignore
            let inside = assess w monitor
            Expect.equal inside.Accuracy ModelLineAccuracyVerdict.InsideBand "back inside the band"
            Expect.isSome inside.FlaggedSince "a person's flag is not cleared by the accuracy alone"
            Expect.isNonEmpty (statusOf w 1) "still suspended"

            Expect.isError
                (ModelLineMonitoring.clear w.DataObjects w.Audit w.Scope.ScopeId lineName "" "fixed" (now w ())
                 |> Async.RunSynchronously)
                "a clearance names its person"

            ModelLineMonitoring.clear
                w.DataObjects
                w.Audit
                w.Scope.ScopeId
                lineName
                "analyst-1"
                "the March actual was a stock-take error"
                (now w ())
            |> Async.RunSynchronously
            |> ok
            |> ignore

            w.Clock.Value <- w.Clock.Value.AddHours 1.0
            Expect.isEmpty (statusOf w 1) "cleared by a person"

            let record = compute w "2026-04"
            Expect.isFalse ((warningOf record).Contains "warning") "chat states it without a warning"

            Expect.equal
                (check w FactToolResult (stating (warningOf record) record.Record.Reference))
                (Grounded [
                    {
                        ReferenceKind = DeclaredForecast.ReferenceKind
                        Reference = record.Record.Reference
                    }
                ])
                "chat admits it plainly"

            Expect.equal
                (check w FactNarrativePublication (stating (warningOf record) record.Record.Reference)
                 |> reasonsOf)
                [ IncompleteForecast(record.Record.Reference, [ "interval" ]) ]
                "a published report no longer refuses it as suspended: only as any interval-less forecast"

        testCase "a recovered line resumes: by an assessment back inside the band, where declared"
        <| fun () ->
            let w, _, monitor, _ = breached ModelLineClearance.ByPersonOrRecovery
            Expect.isNonEmpty (statusOf w 1) "suspended"

            at w 2026 5 5
            let kept = compute w "2026-03"
            assertFact w "units" "2026-04" kept.Record.Points[0].Display |> ignore
            let inside = assess w monitor

            Expect.equal inside.Accuracy ModelLineAccuracyVerdict.InsideBand "the window holds only the April pair"
            Expect.isNone inside.FlaggedSince "recovery clears the flag"
            Expect.isEmpty (statusOf w 1) "resumed"
    ]

let evolutionTests =
    testList "forecast evolution and supersession" [

        testCase "the evolution query returns one point per as-of"
        <| fun () ->
            let w, artifact = seeded ()

            let monitor = {
                monitorOf ModelLineClearance.ByPerson with
                    Horizon = 2
            }

            at w 2026 3 5
            assess w monitor |> ignore
            // The plan for April is revised, so April's forecast moves.
            at w 2026 3 20
            assertFact w "spend" "2026-04" 15m |> ignore
            at w 2026 3 25
            assess w monitor |> ignore
            // Nothing moved since: the same forecast is kept once.
            at w 2026 3 28
            assess w monitor |> ignore

            let evolution =
                ModelLineAccuracy.evolution
                    (bound w)
                    w.Store
                    w.Disclosure
                    w.Scope
                    "reader"
                    FactToolResult
                    lineName
                    series
                    "2026-04"
                |> Async.RunSynchronously
                |> ok

            Expect.equal evolution.Period "2026-04" "the target period"
            Expect.hasLength evolution.Points 2 "one point per as-of"

            Expect.equal
                (evolution.Points |> List.map _.AsOf |> List.distinct |> List.length)
                2
                "each point a distinct as-of"

            Expect.isTrue
                (evolution.Points |> List.pairwise |> List.forall (fun (a, b) -> a.AsOf < b.AsOf))
                "oldest first"

            let values = evolution.Points |> List.choose _.Value
            Expect.isTrue (values[1] > values[0]) "the revised plan raised April's forecast"

            Expect.isTrue
                (evolution.Points
                 |> List.forall (fun p -> p.InForce && p.ArtifactKey = Some artifact.CompositeKey.Hash))
                "made by the artifact in force"

        testCase "a promotion supersedes the earlier artifact's forecasts by selection, and a rollback restores them"
        <| fun () ->
            let w, first = seeded ()
            let monitor = monitorOf ModelLineClearance.ByPerson

            at w 2026 3 5
            assess w monitor |> ignore

            at w 2026 3 10
            let second = approvedArtifact w 6.0 |> Async.RunSynchronously
            promote w second
            at w 2026 3 12
            assess w monitor |> ignore

            let evolve () =
                ModelLineAccuracy.evolution
                    (bound w)
                    w.Store
                    w.Disclosure
                    w.Scope
                    "reader"
                    FactToolResult
                    lineName
                    series
                    "2026-03"
                |> Async.RunSynchronously
                |> ok

            let byArtifact (evolution: ModelForecastEvolution) =
                evolution.Points |> List.map (fun p -> p.ArtifactKey, p.InForce)

            Expect.equal
                (byArtifact (evolve ()))
                [ Some first.CompositeKey.Hash, false; Some second.CompositeKey.Hash, true ]
                "the earlier artifact's forecast is kept and out of force"

            // The actual lands far from the second artifact's forecast and
            // near the first's: only the forecast in force is measured.
            at w 2026 4 2
            assertFact w "units" "2026-03" 35m |> ignore
            let onSecond = assess w monitor
            Expect.equal onSecond.Accuracy ModelLineAccuracyVerdict.OutsideBand "the second artifact missed"

            Expect.equal
                (onSecond.Pairs |> List.map _.ForecastFactId)
                [ (evolve ()).Points[1].FactId ]
                "only the forecast in force is measured"

            at w 2026 4 3
            promote w first

            Expect.equal
                (byArtifact (evolve ()))
                [ Some first.CompositeKey.Hash, true; Some second.CompositeKey.Hash, false ]
                "a rollback restores the earlier artifact's forecast by the same selection"

            let onFirst = assess w monitor
            Expect.equal onFirst.Accuracy ModelLineAccuracyVerdict.InsideBand "the restored forecast is measured"
            Expect.equal onFirst.ArtifactKey (Some first.CompositeKey.Hash) "the record names the artifact in force"
            Expect.equal onFirst.Promotion (Some 3) "and the promotion that made it current"

        testCase "the assessment is the evaluation record: the artifact, the window and every pair, kept"
        <| fun () ->
            let w, artifact, _, assessment = breached ModelLineClearance.ByPerson

            let history =
                ModelLineMonitoring.history w.DataObjects w.Scope.ScopeId lineName
                |> Async.RunSynchronously

            Expect.hasLength history 2 "both assessments"
            Expect.equal (List.last history).RecordId assessment.RecordId "oldest first"
            Expect.equal assessment.ArtifactKey (Some artifact.CompositeKey.Hash) "the artifact evaluated"
            Expect.equal assessment.WindowFrom (now w () - TimeSpan.FromDays 40.0) "the window"

            let pair = List.exactlyOne assessment.Pairs
            Expect.equal pair.Period "2026-03" "the period paired"
            Expect.isNonEmpty pair.ForecastFactId "the kept forecast fact"
            Expect.isNonEmpty pair.ActualFactId "the actual fact"
            Expect.equal assessment.Error (Some pair.Error) "one pair: its error is the mean"
    ]

let declarationTests =
    testList "monitor declarations" [

        testCase "a malformed monitor is named"
        <| fun () ->
            let bad = {
                monitorOf ModelLineClearance.ByPerson with
                    Line = "no spaces"
                    Series = []
                    Horizon = 0
                    Window = TimeSpan.Zero
                    Band = -1m
                    MinimumPaired = 0
            }

            let problems = ModelLineMonitoring.malformed [ bad; bad ]
            Expect.hasLength problems 13 "six problems each, and the duplicate"

        testCase "an unmonitored deployment suspends nothing, and an assessment needs a store"
        <| fun () ->
            let w, _, _, _ = breached ModelLineClearance.ByPerson

            let unmonitored = {
                bound w with
                    Deps = { deps w with Monitoring = None }
            }

            let record =
                ModelForecasts.compute unmonitored w.Store w.Disclosure w.Scope "analyst" lineName series "2026-04" 1
                |> Async.RunSynchronously
                |> ok

            Expect.isFalse ((warningOf record).Contains "warning") "no monitoring, no warning"

            Expect.isError
                (ModelLineAccuracy.assess
                    {
                        monitoringDeps w [] with
                            Models = unmonitored
                    }
                    w.Scope
                    (monitorOf ModelLineClearance.ByPerson)
                 |> Async.RunSynchronously)
                "an assessment with nowhere to record is refused"
    ]

/// The monitoring rows the world's audit log holds, oldest first, with the
/// subject each is attributed to.
let private monitoringRows (w: World) =
    w.Audit.Records
    |> List.choose (fun r ->
        ModelLineMonitoringAudit.tryRead r.Event
        |> Option.map (fun row -> r.Scope, r.Actor, row))

/// An audit log that refuses every row, as a deployment composed to refuse
/// an act whose row cannot be written answers.
let private refusing =
    { new IAuditLog with
        member _.Record(_, _, _) = async { return Error(AuditWriteError.Refused "test-refuses-every-row") }

        member _.GetAuditTrail(_, _, _) = async { return [] }
    }

let auditTests =
    testList "suspension and clearance reach the audit log" [

        testCase "a monitor's suspension writes one row naming the line, the monitor, the breach and the instant"
        <| fun () ->
            let w, artifact, monitor, assessment = breached ModelLineClearance.ByPerson

            match monitoringRows w with
            | [ scope, actor, ModelLineSuspended row ] ->
                Expect.equal scope (AuditScope.shard w.Scope.ScopeId) "written to the line's scope"
                Expect.equal actor (AuditSubject.system ModelLineAccuracy.Actor) "attributed to the monitor"

                Expect.equal
                    row
                    {
                        ScopeId = w.Scope.ScopeId
                        Line = lineName
                        Monitor = ModelLineAccuracy.Actor
                        AssessmentId = assessment.RecordId
                        ArtifactKey = Some artifact.CompositeKey.Hash
                        Promotion = Some 1
                        Error = assessment.Error
                        Band = 5m
                        Paired = 1
                        SuspendedAt = now w ()
                    }
                    "the row names the line, the monitor, the breach it read and the instant"
            | rows -> failtestf "expected one suspension row; got %A" rows

            // Still flagged: a later assessment holds the suspension and
            // writes no second row.
            at w 2026 4 20
            let held = assess w monitor
            Expect.isSome held.FlaggedSince "the flag holds"
            Expect.hasLength (monitoringRows w) 1 "a held flag is not a second suspension"

        testCase "a person's clearance writes one row naming the line, the person and the instant"
        <| fun () ->
            let w, _, _, _ = breached ModelLineClearance.ByPerson
            let clearedAt = now w ()

            let cleared =
                ModelLineMonitoring.clear
                    w.DataObjects
                    w.Audit
                    w.Scope.ScopeId
                    lineName
                    "analyst-1"
                    "the March actual was a stock-take error"
                    clearedAt
                |> Async.RunSynchronously
                |> ok

            match monitoringRows w with
            | [ _; scope, actor, ModelLineCleared row ] ->
                Expect.equal scope (AuditScope.shard w.Scope.ScopeId) "written to the line's scope"
                Expect.equal actor (AuditSubject.UserAudit(UserId "analyst-1")) "attributed to the person"

                Expect.equal
                    row
                    {
                        ScopeId = w.Scope.ScopeId
                        Line = lineName
                        ClearedBy = "analyst-1"
                        Reason = "the March actual was a stock-take error"
                        ClearanceId = cleared.RecordId
                        ClearedAt = clearedAt
                    }
                    "the row names the line, the person, the reason and the instant"
            | rows -> failtestf "expected the suspension row and one clearance row; got %A" rows

            Expect.isError
                (ModelLineMonitoring.clear w.DataObjects w.Audit w.Scope.ScopeId lineName "analyst-1" "" clearedAt
                 |> Async.RunSynchronously)
                "a refused clearance"

            Expect.hasLength (monitoringRows w) 2 "a refused clearance writes no row"

        testCase "a refused row leaves the line as it was: not suspended, and not cleared"
        <| fun () ->
            let w, _ = seeded ()
            let monitor = monitorOf ModelLineClearance.ByPerson

            let refusingDeps = {
                monitoringDeps w [] with
                    Models = {
                        bound w with
                            Deps = { deps w with Audit = refusing }
                    }
            }

            at w 2026 3 5
            assess w monitor |> ignore
            at w 2026 4 5
            assertFact w "units" "2026-03" 60m |> ignore

            Expect.isError
                (ModelLineAccuracy.assess refusingDeps w.Scope monitor |> Async.RunSynchronously)
                "a suspension whose row is refused is not recorded"

            Expect.isEmpty (statusOf w 1) "the line is not suspended without its row"

            let suspended = assess w monitor
            Expect.isSome suspended.FlaggedSince "suspended once the row can be written"
            Expect.hasLength (monitoringRows w) 1 "one row, for the suspension that was recorded"

            Expect.isError
                (ModelLineMonitoring.clear
                    w.DataObjects
                    refusing
                    w.Scope.ScopeId
                    lineName
                    "analyst-1"
                    "a stock-take error"
                    (now w ())
                 |> Async.RunSynchronously)
                "a clearance whose row is refused is not recorded"

            w.Clock.Value <- w.Clock.Value.AddHours 1.0
            Expect.isNonEmpty (statusOf w 1) "the line is not cleared without its row"
    ]

let tests =
    testList "Model line monitoring" [ suspensionTests; evolutionTests; declarationTests; auditTests ]