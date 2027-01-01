// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.ModelProviders.Tests.ModelEvaluationTests

open ToolUp.Platform.Tests.Contracts
open System
open System.Text
open System.Security.Cryptography
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.ModelProviders.Reference
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// ─── Phase 456 — model evaluation & champion-challenger harness ─────────
//
// Bound to the reference provider family over the full blob-backed default
// stack (datasets + data objects + registry + scorer). Asserts:
//   * an evaluation round-trips: holdout scored via Phase 454, metrics
//     provider-computed (plan D10), the run stored + queryable + audited
//     (`ModelEvaluated`), and idempotent per (artifact, vintage);
//   * comparison ordering is a pure float sort in the declared direction;
//     ties and missing/NaN metrics are typed outcomes, never silent
//     orderings;
//   * the promotion gate permits a challenger that beats the champion,
//     refuses (typed + audited) one that does not, fails closed on anything
//     it cannot compare, and NEVER bypasses the human Owner/Admin
//     transition (a Member is refused by Phase 453 even with a winning
//     verdict);
//   * a standing registration accumulates an out-of-time track record
//     across two holdout vintages with no bespoke code, and the sweep is
//     idempotent;
//   * the job handlers map malformed payloads / terminal refusals to
//     `PermanentFailure`;
//   * a provider without `IModelEvaluationMetrics` is a typed
//     `EvaluationUnsupported` refusal — forge never computes a fallback
//     metric (plan D10).

let private t0 = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)

/// The full default modelling stack over one fresh temp dir: blob-backed
/// datasets + data objects, the blob model registry, the reference fit +
/// score providers, the Phase 454 scorer, and the Phase 456 runner. The
/// stack has no teardown, so its directory is not disposed.
type private Stack = {
    Datasets: IDatasetStore
    DataObjects: IDataObjectStore
    Registry: IModelRegistry
    Runner: IModelEvaluationRunner
    Audit: TestAuditLog
}

/// The stack over `fitProvider`, its evaluation runner reading and writing
/// through `runnerStore` applied to the stack's data-object store (so a test
/// can count the runner's reads alone).
let private stackOver (runnerStore: IDataObjectStore -> IDataObjectStore) (fitProvider: IModelFitProvider) : Stack =
    let tempDir = TempDir.forRun "eval-test"
    let blob = LocalFileStorage.LocalFileStorage(tempDir.Path) :> IBlobStorage
    let dataObjects = DataObjectStore(blob) :> IDataObjectStore
    let datasets = BlobDatasetStore.create dataObjects
    let audit = TestAuditLog()
    let registry = BlobModelRegistry.create dataObjects audit

    let fitProviders = ModelFitProviderRegistry [ fitProvider ]

    let scoreProviders =
        ModelScoreProviderRegistry [ ReferenceModelScoreProvider.create () ]

    let scorer =
        ModelScorer.create scoreProviders datasets audit ModelScorePolicy.permissive

    {
        Datasets = datasets
        DataObjects = dataObjects
        Registry = registry
        Runner = ModelEvaluationRunner.create fitProviders registry scorer datasets (runnerStore dataObjects) audit
        Audit = audit
    }

let private stackWith (fitProvider: IModelFitProvider) : Stack = stackOver id fitProvider

let private freshStack () : Stack =
    stackWith (ReferenceModelFitProvider.create ())

// ─── Phase 652 — plan-blind provider (the refusal case) ─────────────────
//
// A provider of the reference family that implements ONLY the Phase 456
// whole-frame metrics seam and declares NO plan kinds. Evaluating a fold
// family through it must be a typed refusal naming the provider and the
// kind — the one behaviour the phase exists to guarantee, because the
// alternative (quietly evaluating the whole frame and storing the answer as
// if the family had been honoured) is wrong in a way nothing downstream can
// detect.

let private planBlindFitProvider () : IModelFitProvider =
    let inner = ReferenceModelFitProvider.create ()

    { new IModelFitProvider with
        member this.Capabilities = {
            ModelFitProviderCapabilities.none with
                Metrics = Some(this :?> IModelEvaluationMetrics)
        }

        member _.Kind = ReferenceModelFitProvider.Kind
        member _.ProviderVersion = ReferenceModelFitProvider.Version
        member _.DeclareGates() = inner.DeclareGates()
        member _.Fit(request) = inner.Fit request
      interface IModelEvaluationMetrics with
          member _.EvaluateMetrics(predictionsSchema, predictions, actualsSchema, actuals) =
              match inner.Capabilities.Metrics with
              | Some metrics -> metrics.EvaluateMetrics(predictionsSchema, predictions, actualsSchema, actuals)
              | None -> async { return Error "the reference provider must declare its metrics" }
    }

/// A small panel schema: unit / period / one plain feature / one target.
let private panelSchema: DatasetSchema = {
    Columns = [
        {
            Name = "region"
            DType = DatasetDType.Categorical
            Nullable = false
            Role = DatasetColumnRole.PanelUnit
        }
        {
            Name = "week"
            DType = DatasetDType.Timestamp
            Nullable = false
            Role = DatasetColumnRole.PanelPeriod
        }
        {
            Name = "spend"
            DType = DatasetDType.Float
            Nullable = false
            Role = DatasetColumnRole.Plain
        }
        {
            Name = "sales"
            DType = DatasetDType.Float
            Nullable = false
            Role = DatasetColumnRole.Target
        }
    ]
}

let private row (region: string) (weekOffset: float) (spend: float) (sales: float) : DatasetRow = {
    Cells = [
        DatasetValue.Categorical region
        DatasetValue.Timestamp(t0.AddDays(7.0 * weekOffset))
        DatasetValue.Float spend
        DatasetValue.Float sales
    ]
}

/// Store `rows` as the next version of `datasetId` under `scope` and return
/// its ref.
let private seedRows (store: IDatasetStore) (scope: string) (datasetId: string) (rows: DatasetRow list) = async {
    match! store.Create(scope, datasetId, panelSchema, rows, "u1", Map.empty, Versioned) with
    | Ok v ->
        return
            ({
                ScopeId = scope
                DatasetId = datasetId
                Version = v.Version
            }
            : DatasetVersionRef)
    | Error e -> return failwithf "seed failed: %s" (DatasetError.describe e)
}

/// Seed one vintage of `datasetId` under `scope` (a new version per call)
/// and return its ref. `salt` varies the content so each vintage is real.
let private seedVintage (store: IDatasetStore) (scope: string) (datasetId: string) (salt: float) =
    seedRows store scope datasetId [
        row "north" 0.0 (100.0 + salt) (1000.0 + salt)
        row "north" 1.0 (120.0 + salt) (1100.0 + salt)
        row "south" 0.0 (80.0 + salt) (900.0 + salt)
    ]

/// Fit the reference provider with `seed` against `vintage` and register the
/// outcome — a governed artifact born `Fitted` whose composite key varies
/// with the seed (so two seeds are two distinct artifacts with distinct
/// predictions and therefore distinct provider metrics).
let private fitAndRegister (stack: Stack) (scope: string) (seed: int64) (vintage: DatasetVersionRef) = async {
    let provider = ReferenceModelFitProvider.create ()

    let request: FitRequest = {
        ScopeId = scope
        DatasetVersion = vintage
        SpecRef = ModelSpecRef.ofPayload "shared-spec"
        ProviderKind = ReferenceModelFitProvider.Kind
        Seed = seed
        Gates = []
        SubmitterClass = SubmitterClass.Human
    }

    let! outcome = provider.Fit request

    match! stack.Registry.Register(scope, outcome, "u1", Map.empty, "") with
    | Ok artifact -> return artifact
    | Error e -> return failwithf "register failed: %s" (ModelRegistryError.describe e)
}

let private evaluatedRows (audit: TestAuditLog) =
    audit.Events
    |> List.choose (fun e ->
        match e with
        | ModelEvaluated p -> Some p
        | _ -> None)

let private deniedRows (audit: TestAuditLog) =
    audit.Events
    |> List.choose (fun e ->
        match e with
        | ModelArtifactTransitionDenied p -> Some p
        | _ -> None)

/// Evaluate an artifact and fail the test on any refusal.
let private evaluateOk (stack: Stack) (scope: string) (keyHash: string) (holdout: DatasetVersionRef) = async {
    let request: EvaluationRequest = {
        ScopeId = scope
        ArtifactKeyHash = keyHash
        Holdout = holdout
        Plan = None
        EvaluatedBy = "u1"
    }

    match! stack.Runner.Evaluate request with
    | Ok run -> return run
    | Error e -> return failwithf "evaluation failed: %s" (EvaluationError.describe e)
}

/// Seed one vintage of `rowCount` observations on a single panel unit —
/// enough of an observation axis for a rolling-origin family to advance
/// through (phase 652).
let private seedWideVintage (store: IDatasetStore) (scope: string) (datasetId: string) (rowCount: int) =
    [ 0 .. rowCount - 1 ]
    |> List.map (fun i -> row "north" (float i) (100.0 + float i) (1000.0 + float i))
    |> seedRows store scope datasetId

/// Evaluate under an explicitly declared plan (phase 652), returning the raw
/// `Result` so a refusal can be asserted on.
let private evaluateUnder
    (stack: Stack)
    (scope: string)
    (keyHash: string)
    (holdout: DatasetVersionRef)
    (plan: EvaluationPlan)
    =
    stack.Runner.Evaluate {
        ScopeId = scope
        ArtifactKeyHash = keyHash
        Holdout = holdout
        Plan = Some plan
        EvaluatedBy = "u1"
    }

/// A three-window rolling-origin family over a 12-observation frame:
/// train[0,4) test[4,6) · train[0,7) test[7,9) · train[0,10) test[10,12).
let private threeWindowRolling =
    EvaluationPlan.RollingOrigin {
        InitialTrainSize = 4
        TestSize = 2
        Step = 3
        FoldCount = 3
        Expanding = true
    }

/// A two-window rolling-origin family over the same frame, sharing no window
/// with `threeWindowRolling`: train[0,6) test[6,8) · train[0,8) test[8,10).
/// Its fold ids are the first two of that family's.
let private twoWindowRolling =
    EvaluationPlan.RollingOrigin {
        InitialTrainSize = 6
        TestSize = 2
        Step = 2
        FoldCount = 2
        Expanding = true
    }

let private threeWindowDescriptors = [ "train[0,4) test[4,6)"; "train[0,7) test[7,9)"; "train[0,10) test[10,12)" ]

let private twoWindowDescriptors = [ "train[0,6) test[6,8)"; "train[0,8) test[8,10)" ]

/// The reference provider, refusing every fold `refuses` selects.
let private foldRefusingProvider (refuses: EvaluationFoldContext -> bool) : IModelFitProvider =
    let inner = ReferenceModelFitProvider.create ()

    { new IModelFitProvider with
        member this.Capabilities = {
            inner.Capabilities with
                PlanMetrics = Some(this :?> IModelEvaluationPlanMetrics)
        }

        member _.Kind = inner.Kind
        member _.ProviderVersion = inner.ProviderVersion
        member _.DeclareGates() = inner.DeclareGates()
        member _.Fit(request) = inner.Fit request
      interface IModelEvaluationPlanMetrics with
          member _.SupportedPlanKinds() = EvaluationPlan.allKindNames

          member _.EvaluateFoldMetrics(context) =
              match inner.Capabilities.PlanMetrics with
              | Some _ when refuses context -> async { return Error $"refused {context.Fold.FoldId}" }
              | Some planned -> planned.EvaluateFoldMetrics context
              | None -> async { return Error "the reference provider must declare its plan metrics" }
    }

/// The data type an evaluation run is stored under.
[<Literal>]
let private RunDataType = "toolup.modelevaluation"

/// A data-object store refusing every save whose data type `refuses` selects.
type private SaveRefusingStore(inner: IDataObjectStore, refuses: string -> bool) =
    interface IDataObjectStore with
        member _.Save(scopeId, objectId, content, dataType, createdBy, metadata, policy) =
            if refuses dataType then
                async { return Error(DataObjectError.StorageFailure $"refused {dataType}") }
            else
                inner.Save(scopeId, objectId, content, dataType, createdBy, metadata, policy)

        member _.Get(scopeId, objectId) = inner.Get(scopeId, objectId)

        member _.GetVersion(scopeId, objectId, version) =
            inner.GetVersion(scopeId, objectId, version)

        member _.GetContent(scopeId, contentHash) = inner.GetContent(scopeId, contentHash)
        member _.ListVersions(scopeId, objectId) = inner.ListVersions(scopeId, objectId)
        member _.ListObjects scopeId = inner.ListObjects scopeId

        member _.Recover(scopeId, objectId, version, createdBy) =
            inner.Recover(scopeId, objectId, version, createdBy)

        member _.Delete(scopeId, objectId) = inner.Delete(scopeId, objectId)
        member _.Evict(scopeId, objectId) = inner.Evict(scopeId, objectId)
        member _.Purge scopeId = inner.Purge scopeId

        member _.Erase(scopeId, subjectUserId, policy, dryRun) =
            inner.Erase(scopeId, subjectUserId, policy, dryRun)

/// Evaluate under `plan` and fail the test on any refusal.
let private evaluateUnderOk stack scope keyHash holdout plan = async {
    match! evaluateUnder stack scope keyHash holdout plan with
    | Ok run -> return run
    | Error e -> return failwithf "evaluation failed: %s" (EvaluationError.describe e)
}

/// What a reader sees of one artifact's single evaluated run: its stored
/// record and its fold outcomes.
let private readRunAndFolds (stack: Stack) (scope: string) (keyHash: string) = async {
    match! stack.Runner.GetTrackRecord(scope, keyHash) with
    | [ run ] ->
        let! folds = stack.Runner.GetFoldOutcomes(scope, run.RunId)
        return run, folds
    | track -> return failwithf "expected one stored run, found %d" (List.length track)
}

/// Rank one entrant on the mean of its folds' `mean_prediction`.
let private compareOnFolds (stack: Stack) (scope: string) (keyHash: string) (holdout: DatasetVersionRef) = async {
    let! result =
        stack.Runner.Compare {
            ScopeId = scope
            Entrants = [ keyHash ]
            Holdout = holdout
            PrimaryMetric = "mean_prediction"
            Direction = MetricDirection.HigherIsBetter
            Aggregation = FoldAggregation.MeanAcrossFolds
            ComparedBy = "u1"
        }

    match result with
    | Ok comparison -> return comparison
    | Error e -> return failwithf "the comparison failed: %s" (EvaluationError.describe e)
}

/// Re-save a run as a release that recorded no fold list stored it: the same
/// record, its sidecar reduced to the artifact and the holdout.
let private stripRunSidecar (stack: Stack) (scope: string) (runId: string) = async {
    match! stack.DataObjects.Get(scope, runId) with
    | Error e -> return failwithf "the run object must be readable: %A" e
    | Ok(stored, bytes) ->
        let coordinates =
            stored.Metadata
            |> Map.filter (fun key _ -> key = "evaluation.artifact" || key = "evaluation.holdout")

        match!
            stack.DataObjects.Save(scope, runId, bytes, stored.DataType, stored.CreatedBy, coordinates, stored.Policy)
        with
        | Ok _ -> return ()
        | Error e -> return failwithf "the run object must be writable: %A" e
}

// ─── Phase 641 — a provider that RESOLVES its artifact through the context ──
//
// The reference provider deliberately resolves nothing: its predictions are
// a pure function of the artifact's content hash. That proves the envelope,
// but it cannot prove the thing Phase 641 exists for — that a provider
// composed *outside* forge can find the model it is being asked to score.
// This provider is written the way a real one is: it persists its fitted
// parameters and its specification at `Fit` time, and at `Predict` time it
// resolves both back through the `ScoreContext` alone — the caller's scope,
// the artifact reference, the resolved spec, and the training vintage
// recovered from the composite key. Nothing reaches it by a side channel.

[<Literal>]
let private ResolvingKind = "resolving"

[<Literal>]
let private ResolvingVersion = "1.0.0"

/// The object id a fitted-parameter blob lands under, within the fit's scope.
let private paramsObjectId (specHash: string) (seed: int64) =
    sprintf "resolving-params-%s-%d" specHash seed

/// The object id the provider's specification lands under.
let private specObjectId (specHash: string) = "resolving-spec-" + specHash

/// `IModelSpecStore` backed by the same data-object store the provider wrote
/// its specification to — so the spec the context carries is the spec the fit
/// actually read, recovered by content hash rather than remembered by a test.
type private ResolvingSpecStore(dataObjects: IDataObjectStore) =
    interface IModelSpecStore with
        member _.TryGet(scopeId, specHash) = async {
            match! dataObjects.Get(scopeId, specObjectId specHash) with
            | Ok(_, bytes) -> return Some(ModelSpecRef.ofPayload (Encoding.UTF8.GetString bytes))
            | Error _ -> return None
        }

/// A provider family that fits, scores and evaluates one `Kind` — the shape
/// a consumer application ships. It holds only substrate handed to it at
/// construction (the companion convention); everything per-call arrives as
/// values.
type private ResolvingProvider(dataObjects: IDataObjectStore) =

    /// The coefficient a seed fits to — deterministic, and emphatically not
    /// statistics: the point is that the *stored* value is what `Predict`
    /// later recovers, not how it was chosen.
    static member CoefficientOf(seed: int64) : float = 1.5 + float seed

    /// Index of a named column, or `None`.
    static member private ColumnIndex (schema: DatasetSchema) (name: string) =
        schema.Columns |> List.tryFindIndex (fun c -> c.Name = name)

    static member private FloatAt (row: DatasetRow) (index: int) =
        match List.item index row.Cells with
        | DatasetValue.Float f -> Some f
        | _ -> None

    interface IModelFitProvider with
        member this.Capabilities = {
            ModelFitProviderCapabilities.none with
                Metrics = Some(this :> IModelEvaluationMetrics)
        }

        member _.Kind = ResolvingKind
        member _.ProviderVersion = ResolvingVersion
        member _.DeclareGates() = []

        member _.Fit(request: FitRequest) = async {
            let coefficient = ResolvingProvider.CoefficientOf request.Seed
            let payload = sprintf "coefficient=%.6f" coefficient
            let bytes = Encoding.UTF8.GetBytes payload

            let contentHash = SHA256.HashData bytes |> Convert.ToHexStringLower

            let artifactId = paramsObjectId request.SpecRef.SpecHash request.Seed

            // A real provider persists its fitted parameters and returns a
            // reference to them. Both land in the fit's own scope.
            let! saved =
                dataObjects.Save(
                    request.ScopeId,
                    artifactId,
                    bytes,
                    "test.resolving.params",
                    "fit",
                    Map.empty,
                    Versioned
                )

            match saved with
            | Error e -> return failwithf "the test provider could not persist its parameters: %A" e
            | Ok _ ->
                let! specSaved =
                    dataObjects.Save(
                        request.ScopeId,
                        specObjectId request.SpecRef.SpecHash,
                        Encoding.UTF8.GetBytes request.SpecRef.Payload,
                        "test.resolving.spec",
                        "fit",
                        Map.empty,
                        Versioned
                    )

                match specSaved with
                | Error e -> return failwithf "the test provider could not persist its specification: %A" e
                | Ok _ ->
                    return {
                        CompositeKey =
                            FitCompositeKey.compute
                                request.SpecRef.SpecHash
                                (DatasetVersionRef.key request.DatasetVersion)
                                request.Seed
                                ResolvingKind
                                ResolvingVersion
                        ArtifactRef = {
                            ArtifactId = artifactId
                            ContentHash = contentHash
                            ByteLength = int64 bytes.Length
                        }
                        Diagnostics = Map [ "coefficient", coefficient ]
                        DiagnosticUnits = Map.empty
                        GateVerdicts = []
                        DurationMs = 0L
                        CostUnits = 0.0
                    }
        }

    interface IModelScoreProvider with
        member _.Kind = ResolvingKind
        member _.ProviderVersion = ResolvingVersion
        member _.RequiredInputColumns() = [ "spend" ]

        member _.Predict(context: ScoreContext, schema: DatasetSchema, rows: DatasetRow list) = async {
            // 1. The specification the fit read — resolvable only because the
            //    context carries it (or the scope to find it under).
            match context.Spec with
            | None ->
                return
                    Error(
                        ScoreError.ProviderFailed(ResolvingKind, "no specification was resolvable through the context")
                    )
            | Some spec ->
                // 2. The training vintage, recovered from the composite key —
                //    no hand-rolled parser.
                match ScoreContext.trainingVintage context with
                | None ->
                    return
                        Error(ScoreError.ProviderFailed(ResolvingKind, "the composite key names no training vintage"))
                | Some _training ->
                    // 3. The fitted parameters, read under the CALLER's scope
                    //    with the artifact reference the context carries. This
                    //    is the read that was impossible before Phase 641.
                    match! dataObjects.Get(context.ScopeId, context.Artifact.ArtifactId) with
                    | Error _ ->
                        return
                            Error(
                                ScoreError.ProviderFailed(
                                    ResolvingKind,
                                    sprintf
                                        "fitted parameters '%s' are not resolvable in scope '%s'"
                                        context.Artifact.ArtifactId
                                        context.ScopeId
                                )
                            )
                    | Ok(_, bytes) ->
                        let stored = Encoding.UTF8.GetString bytes

                        let coefficient =
                            Double.Parse(
                                stored.Substring("coefficient=".Length),
                                Globalization.CultureInfo.InvariantCulture
                            )

                        // The spec is genuinely the one that was fitted.
                        if spec.SpecHash <> context.CompositeKey.SpecHash then
                            return
                                Error(
                                    ScoreError.ProviderFailed(
                                        ResolvingKind,
                                        "the resolved specification does not match the artifact's identity"
                                    )
                                )
                        else
                            match ResolvingProvider.ColumnIndex schema "spend" with
                            | None ->
                                return Error(ScoreError.InputSchemaMismatch "the input frame carries no 'spend' column")
                            | Some spendIndex ->
                                let keyColumns =
                                    schema.Columns
                                    |> List.filter (fun c ->
                                        c.Role = DatasetColumnRole.PanelUnit || c.Role = DatasetColumnRole.PanelPeriod)

                                let keyIndexes =
                                    keyColumns
                                    |> List.map (fun c -> schema.Columns |> List.findIndex (fun x -> x.Name = c.Name))

                                let outputSchema: DatasetSchema = {
                                    Columns =
                                        keyColumns
                                        @ [
                                            {
                                                Name = "prediction"
                                                DType = DatasetDType.Float
                                                Nullable = false
                                                Role = DatasetColumnRole.Target
                                            }
                                        ]
                                }

                                let outputRows =
                                    rows
                                    |> List.map (fun r ->
                                        let keyCells = keyIndexes |> List.map (fun i -> List.item i r.Cells)

                                        let predicted =
                                            match ResolvingProvider.FloatAt r spendIndex with
                                            | Some spend -> coefficient * spend
                                            | None -> 0.0

                                        {
                                            Cells = keyCells @ [ DatasetValue.Float predicted ]
                                        })

                                return
                                    Ok {
                                        Schema = outputSchema
                                        Rows = outputRows
                                    }
        }

    interface IModelEvaluationMetrics with
        member _.EvaluateMetrics(predictionsSchema, predictions, actualsSchema, actuals) = async {
            match
                ResolvingProvider.ColumnIndex predictionsSchema "prediction",
                ResolvingProvider.ColumnIndex actualsSchema "sales"
            with
            | Some predictionIndex, Some salesIndex ->
                let paired =
                    List.zip predictions actuals
                    |> List.choose (fun (p, a) ->
                        match ResolvingProvider.FloatAt p predictionIndex, ResolvingProvider.FloatAt a salesIndex with
                        | Some pv, Some av -> Some(abs (pv - av))
                        | _ -> None)

                return
                    Ok(
                        Map [
                            "n_scored", float (List.length predictions)
                            "n_actuals", float (List.length actuals)
                            "mean_abs_error", (if List.isEmpty paired then 0.0 else List.average paired)
                        ]
                    )
            | _ -> return Error "the frames lack a 'prediction' / 'sales' column pair"
        }

/// The full default modelling stack composed around the resolving provider,
/// with an `IModelSpecStore` so `ScoreContext.Spec` is populated.
type private ResolvingStack = {
    Datasets: IDatasetStore
    DataObjects: IDataObjectStore
    Registry: IModelRegistry
    Runner: IModelEvaluationRunner
    Provider: ResolvingProvider
}

let private freshResolvingStack () : ResolvingStack =
    let tempDir = TempDir.forRun "eval-resolve"
    let blob = LocalFileStorage.LocalFileStorage(tempDir.Path) :> IBlobStorage
    let dataObjects = DataObjectStore(blob) :> IDataObjectStore
    let datasets = BlobDatasetStore.create dataObjects
    let audit = TestAuditLog()
    let registry = BlobModelRegistry.create dataObjects audit
    let provider = ResolvingProvider(dataObjects)

    let scorer =
        ModelScorer.createWithSpecStore
            (ModelScoreProviderRegistry [ provider ])
            datasets
            audit
            ModelScorePolicy.permissive
            (ResolvingSpecStore dataObjects)

    {
        Datasets = datasets
        DataObjects = dataObjects
        Registry = registry
        Runner =
            ModelEvaluationRunner.create
                (ModelFitProviderRegistry [ provider ])
                registry
                scorer
                datasets
                dataObjects
                audit
        Provider = provider
    }

/// A job context carrying `payload` (the scorer-contract idiom).
let private jobCtx (payload: string) : JobContext = {
    JobId = Guid.NewGuid()
    ScopeId = "team-1"
    AccessContext = AccessContexts.forSubject (AuthenticatedUser "system")
    Attempt = 1
    Trigger = Manual
    Scope = ToolUp.Platform.ResolvedScope.anonymous
    TriggerSource = ScheduledManually(UserId "system")
    ScheduledAt = DateTime.UtcNow
    RunningAt = DateTime.UtcNow
    Payload = payload
    DeadLetterDestination = None
}

let tests =
    testList "ModelEvaluation — evaluation & champion-challenger harness" [

        // ── 456.A — evaluation round-trip ─────────────────────────────

        testCaseAsync "an evaluation round-trips: provider metrics stored against the artifact, queryable, audited"
        <| async {
            let stack = freshStack ()
            let! holdout = seedVintage stack.Datasets "team-1" "holdout" 0.0
            let! artifact = fitAndRegister stack "team-1" 1L holdout

            let! run = evaluateOk stack "team-1" artifact.CompositeKey.Hash holdout

            // The run identity is deterministic per (artifact, vintage).
            Expect.equal run.RunId (EvaluationRun.id artifact.CompositeKey.Hash holdout) "deterministic run id"
            Expect.equal run.ArtifactKeyHash artifact.CompositeKey.Hash "the run names the artifact"
            Expect.equal run.ProviderId ReferenceModelFitProvider.Kind "the run names the provider"

            // Provider-computed metrics stored verbatim (plan D10): the
            // reference evaluator always reports its declared metric set.
            for metric in ReferenceModelFitProvider.DeclaredMetrics do
                Expect.isTrue (Map.containsKey metric run.Metrics) (sprintf "metric '%s' is stored" metric)

            Expect.equal (Map.find "n_scored" run.Metrics) 3.0 "one prediction per holdout row"
            Expect.equal (Map.find "n_actuals" run.Metrics) 3.0 "actuals cardinality reported"

            // The predictions vintage is an ordinary, readable dataset.
            let! predictions =
                stack.Datasets.GetVersion(run.Predictions.ScopeId, run.Predictions.DatasetId, run.Predictions.Version)

            Expect.isTrue (Result.isOk predictions) "the predictions vintage is readable"

            // The track record surfaces the stored run.
            let! trackRecord = stack.Runner.GetTrackRecord("team-1", artifact.CompositeKey.Hash)
            Expect.equal (List.length trackRecord) 1 "one evaluation in the track record"
            Expect.equal (List.head trackRecord).Metrics run.Metrics "the stored metrics round-trip"

            // Exactly one ModelEvaluated audit row, carrying identity +
            // cardinality (GP 6).
            let evaluated = evaluatedRows stack.Audit
            Expect.equal evaluated.Length 1 "one ModelEvaluated audit row"
            Expect.equal evaluated.[0].CompositeKeyHash artifact.CompositeKey.Hash "audit names the artifact"
            Expect.equal evaluated.[0].HoldoutVersion (DatasetVersionRef.key holdout) "audit names the holdout"
            Expect.equal evaluated.[0].MetricCount (Map.count run.Metrics) "audit carries cardinality only"
        }

        testCaseAsync "an evaluation's predictions dataset is told apart from the datasets a person stored"
        <| async {
            let stack = freshStack ()
            let! training = seedVintage stack.Datasets "team-1" "training" 0.0
            let! holdout = seedVintage stack.Datasets "team-1" "holdout" 5.0
            let! artifact = fitAndRegister stack "team-1" 1L training

            let! run = evaluateOk stack "team-1" artifact.CompositeKey.Hash holdout

            Expect.isTrue
                (EvaluationRun.isPredictionsDataset run.Predictions.DatasetId)
                "the predictions are identified"

            Expect.isFalse (EvaluationRun.isPredictionsDataset holdout.DatasetId) "the holdout is not"
            Expect.isFalse (EvaluationRun.isPredictionsDataset training.DatasetId) "the training dataset is not"

            Expect.equal
                (EvaluationRun.predictionsDatasetId artifact.CompositeKey.Hash holdout)
                run.Predictions.DatasetId
                "the public name is the id the runner stored under"

            // The literal form: datasets stored by every earlier release carry it.
            Expect.equal run.Predictions.DatasetId ("_eval-" + run.RunId.Substring(0, 16)) "the stored id is unchanged"
        }

        test "a predictions dataset is identified by the whole id, never by its prefix alone" {
            Expect.isTrue
                (EvaluationRun.isPredictionsDataset "_eval-0123456789abcdef")
                "an id an earlier release stored"

            for other in
                [
                    ""
                    "_eval-"
                    "_eval-notes"
                    "_eval-0123456789abcde"
                    "_eval-0123456789abcdef0"
                    "_eval-0123456789ABCDEF"
                    "_eval-0123456789abcdeg"
                    "_EVAL-0123456789abcdef"
                    "my_eval-0123456789abcdef"
                    "0123456789abcdef"
                ] do
                Expect.isFalse
                    (EvaluationRun.isPredictionsDataset other)
                    $"'{other}' is not an evaluation's predictions"
        }

        // ── Phase 641 — the runner path, end to end, for a resolving provider ──

        testCaseAsync
            "Phase 641 — a provider that resolves its artifact through the score context runs the whole evaluation path, predictions landing as a vintage"
        <| async {
            let stack = freshResolvingStack ()
            let scope = "team-1"
            let seed = 3L

            let! training = seedVintage stack.Datasets scope "training" 0.0
            let! holdout = seedVintage stack.Datasets scope "holdout" 5.0

            let specPayload = "an opaque provider specification the fit read"

            let fitRequest: FitRequest = {
                ScopeId = scope
                DatasetVersion = training
                SpecRef = ModelSpecRef.ofPayload specPayload
                ProviderKind = ResolvingKind
                Seed = seed
                Gates = []
                SubmitterClass = SubmitterClass.Human
            }

            let! outcome = (stack.Provider :> IModelFitProvider).Fit fitRequest

            let! registered = stack.Registry.Register(scope, outcome, "u1", Map.empty, "")

            let artifact =
                match registered with
                | Ok a -> a
                | Error e -> failwithf "register failed: %s" (ModelRegistryError.describe e)

            // The whole point: the runner's own path — score the holdout
            // through the Phase 454 seam into a predictions VINTAGE, then
            // hand predictions + actuals to the provider for metrics.
            let request: EvaluationRequest = {
                ScopeId = scope
                ArtifactKeyHash = artifact.CompositeKey.Hash
                Holdout = holdout
                Plan = None
                EvaluatedBy = "u1"
            }

            match! stack.Runner.Evaluate request with
            | Error e ->
                failtestf "the runner must now complete for a resolving provider; got %s" (EvaluationError.describe e)
            | Ok run ->
                Expect.equal run.ProviderId ResolvingKind "the run names the resolving provider"

                // 454's own law: predictions land as a dataset version. The
                // consumer that bypassed the runner skipped exactly this.
                let! predictionsVersion =
                    stack.Datasets.GetVersion(
                        run.Predictions.ScopeId,
                        run.Predictions.DatasetId,
                        run.Predictions.Version
                    )

                match predictionsVersion with
                | Error e -> failtestf "the predictions vintage must be readable: %s" (DatasetError.describe e)
                | Ok version ->
                    Expect.equal version.ScopeId scope "the predictions vintage lands in the caller's scope"
                    Expect.equal version.RowCount 3L "one prediction row per holdout row"

                    Expect.equal
                        (version.Schema.Columns |> List.map _.Name)
                        [ "region"; "week"; "prediction" ]
                        "panel keys carried forward + the prediction column"

                    // Provenance names the artifact + the holdout it read.
                    Expect.equal
                        (Map.tryFind ScoreProvenance.ScoredByKey version.Metadata)
                        (Some artifact.CompositeKey.Hash)
                        "the predictions vintage names the artifact that produced it"

                    Expect.equal
                        (Map.tryFind ScoreProvenance.InputVersionKey version.Metadata)
                        (Some(DatasetVersionRef.key holdout))
                        "the predictions vintage names the holdout it scored"

                // The predictions are the RESOLVED coefficient applied to the
                // holdout's spend — proof the provider really read its stored
                // parameters through the context, rather than producing a
                // number from the reference alone.
                let! page =
                    stack.Datasets.ReadPage(
                        run.Predictions.ScopeId,
                        run.Predictions.DatasetId,
                        run.Predictions.Version,
                        DatasetPageQuery.firstPage 100
                    )

                let coefficient = ResolvingProvider.CoefficientOf seed

                match page with
                | Error e -> failtestf "predictions unreadable: %s" (DatasetError.describe e)
                | Ok p ->
                    let predicted =
                        p.Rows
                        |> List.map (fun r ->
                            match List.last r.Cells with
                            | DatasetValue.Float f -> f
                            | other -> failwithf "expected a float prediction; got %A" other)

                    // seedVintage salt 5.0 ⇒ spend of 105 / 125 / 85.
                    Expect.equal
                        predicted
                        [ coefficient * 105.0; coefficient * 125.0; coefficient * 85.0 ]
                        "predictions are the stored coefficient applied to the holdout's spend"

                // Provider-computed metrics, stored verbatim (plan D10).
                Expect.equal (Map.find "n_scored" run.Metrics) 3.0 "the provider reports its own cardinality"
                Expect.isTrue (Map.containsKey "mean_abs_error" run.Metrics) "the provider's own metric is stored"

                // …and the run is queryable back out as an ordinary track record.
                let! trackRecord = stack.Runner.GetTrackRecord(scope, artifact.CompositeKey.Hash)
                Expect.equal (List.length trackRecord) 1 "the run is in the artifact's track record"
        }

        testCaseAsync
            "Phase 641 — without a resolvable artifact the same provider refuses typed, and the runner surfaces it (no silent fallback)"
        <| async {
            let stack = freshResolvingStack ()
            let scope = "team-1"
            let! holdout = seedVintage stack.Datasets scope "holdout" 5.0

            // An artifact registered from an outcome the provider never fit —
            // so nothing was persisted for it to resolve.
            let unresolvable: FitOutcome = {
                CompositeKey =
                    FitCompositeKey.compute
                        (ModelSpecRef.ofPayload "never fitted").SpecHash
                        (DatasetVersionRef.key holdout)
                        99L
                        ResolvingKind
                        ResolvingVersion
                ArtifactRef = {
                    ArtifactId = "resolving-params-missing"
                    ContentHash = "none"
                    ByteLength = 0L
                }
                Diagnostics = Map.empty
                DiagnosticUnits = Map.empty
                GateVerdicts = []
                DurationMs = 0L
                CostUnits = 0.0
            }

            let! registered = stack.Registry.Register(scope, unresolvable, "u1", Map.empty, "")

            let artifact =
                match registered with
                | Ok a -> a
                | Error e -> failwithf "register failed: %s" (ModelRegistryError.describe e)

            let request: EvaluationRequest = {
                ScopeId = scope
                ArtifactKeyHash = artifact.CompositeKey.Hash
                Holdout = holdout
                Plan = None
                EvaluatedBy = "u1"
            }

            match! stack.Runner.Evaluate request with
            | Error(EvaluationError.ScoreFailed(ScoreError.ProviderFailed(kind, _))) ->
                Expect.equal kind ResolvingKind "the refusing provider is named"
            | other -> failtestf "expected a typed provider refusal; got %A" other

            // No predictions vintage was written for a refused score.
            let! any = stack.Runner.GetTrackRecord(scope, artifact.CompositeKey.Hash)
            Expect.isEmpty any "a refused evaluation stores no run"
        }

        testCaseAsync "re-evaluating the same (artifact, vintage) is idempotent — the track record does not grow"
        <| async {
            let stack = freshStack ()
            let! holdout = seedVintage stack.Datasets "team-1" "holdout" 0.0
            let! artifact = fitAndRegister stack "team-1" 1L holdout

            let! first = evaluateOk stack "team-1" artifact.CompositeKey.Hash holdout
            let! second = evaluateOk stack "team-1" artifact.CompositeKey.Hash holdout

            Expect.equal second.RunId first.RunId "same pair, same run id"
            Expect.equal second.Metrics first.Metrics "a deterministic provider reproduces its metrics"

            let! trackRecord = stack.Runner.GetTrackRecord("team-1", artifact.CompositeKey.Hash)
            Expect.equal (List.length trackRecord) 1 "re-evaluation does not duplicate the track record"
        }

        testCaseAsync "a provider without IModelEvaluationMetrics is a typed EvaluationUnsupported refusal (plan D10)"
        <| async {
            // The extension member dispatches to the provider's own metric
            // computation; a provider that has none is refused — forge never
            // computes a fallback metric.
            let bare =
                { new IModelFitProvider with
                    member _.Capabilities = ModelFitProviderCapabilities.none
                    member _.Kind = "bare"
                    member _.ProviderVersion = "1.0.0"
                    member _.DeclareGates() = []
                    member _.Fit(_) = failwith "not exercised"
                }

            let! result = bare.Evaluate(panelSchema, [], panelSchema, [])

            match result with
            | Error(EvaluationError.EvaluationUnsupported k) -> Expect.equal k "bare" "the provider is named"
            | other -> failtestf "expected EvaluationUnsupported; got %A" other
        }

        // ── 456.B — comparison ordering, ties, missing ────────────────

        test "comparison ordering is a pure float sort in the declared direction" {
            let entrants = [ "a", Some 0.1; "b", Some 0.9; "c", Some 0.5 ]

            let standings, missing, result =
                ModelComparison.order MetricDirection.HigherIsBetter entrants

            Expect.equal
                (standings |> List.map _.ArtifactKeyHash)
                [ "b"; "c"; "a" ]
                "higher-is-better orders descending"

            Expect.isEmpty missing "no missing metrics"
            Expect.equal result (ComparisonResult.DecisiveWinner "b") "the best entrant wins"

            let standings, _, result =
                ModelComparison.order MetricDirection.LowerIsBetter entrants

            Expect.equal (standings |> List.map _.ArtifactKeyHash) [ "a"; "c"; "b" ] "lower-is-better orders ascending"
            Expect.equal result (ComparisonResult.DecisiveWinner "a") "the direction flips the winner"
        }

        test "exact ties are a typed TiedAtBest outcome, never silently broken" {
            let entrants = [ "a", Some 0.5; "b", Some 0.5; "c", Some 0.1 ]

            let standings, _, result =
                ModelComparison.order MetricDirection.HigherIsBetter entrants

            Expect.equal result (ComparisonResult.TiedAtBest [ "a"; "b" ]) "the tie is typed, declared order kept"

            Expect.equal
                (standings |> List.map _.ArtifactKeyHash)
                [ "a"; "b"; "c" ]
                "the stable sort keeps declared order within the tie"
        }

        test "missing and NaN metrics are typed outcomes, never silent orderings" {
            let entrants = [ "a", None; "b", Some 0.2; "c", Some nan ]

            let standings, missing, result =
                ModelComparison.order MetricDirection.HigherIsBetter entrants

            Expect.equal missing [ "a"; "c" ] "absent + NaN metrics land in the missing list, declared order"
            Expect.equal (standings |> List.map _.ArtifactKeyHash) [ "b" ] "only rankable entrants are ranked"
            Expect.equal result (ComparisonResult.DecisiveWinner "b") "the sole rankable entrant wins"

            let _, missing, result =
                ModelComparison.order MetricDirection.HigherIsBetter [ "a", None; "b", None ]

            Expect.equal missing [ "a"; "b" ] "every entrant can be missing"
            Expect.equal result ComparisonResult.NoComparableMetrics "nothing to compare is a typed outcome"
        }

        testCaseAsync "an integrated comparison yields a stored, queryable verdict over provider metrics"
        <| async {
            let stack = freshStack ()
            let! holdout = seedVintage stack.Datasets "team-1" "holdout" 0.0
            let! a = fitAndRegister stack "team-1" 1L holdout
            let! b = fitAndRegister stack "team-1" 2L holdout

            let! runA = evaluateOk stack "team-1" a.CompositeKey.Hash holdout
            let! runB = evaluateOk stack "team-1" b.CompositeKey.Hash holdout

            // A third artifact is registered but never evaluated — it must
            // surface as a typed missing-metric outcome.
            let! c = fitAndRegister stack "team-1" 3L holdout

            let request: ComparisonRequest = {
                ScopeId = "team-1"
                Entrants = [ a.CompositeKey.Hash; b.CompositeKey.Hash; c.CompositeKey.Hash ]
                Holdout = holdout
                PrimaryMetric = "mean_prediction"
                Direction = MetricDirection.HigherIsBetter
                Aggregation = FoldAggregation.AggregateMetric
                ComparedBy = "u1"
            }

            match! stack.Runner.Compare request with
            | Error e -> failtestf "comparison failed: %s" (EvaluationError.describe e)
            | Ok comparison ->
                // The expected winner is derivable from the stored provider
                // metrics — forge only ordered the floats (plan D10).
                let metricA = Map.find "mean_prediction" runA.Metrics
                let metricB = Map.find "mean_prediction" runB.Metrics

                let expectedWinner =
                    if metricA > metricB then
                        a.CompositeKey.Hash
                    else
                        b.CompositeKey.Hash

                Expect.equal comparison.Result (ComparisonResult.DecisiveWinner expectedWinner) "the better metric wins"
                Expect.equal comparison.MissingMetric [ c.CompositeKey.Hash ] "the unevaluated entrant is typed missing"
                Expect.equal (List.length comparison.Standings) 2 "two rankable entrants"

                // The verdict is stored and queryable by its id.
                match! stack.Runner.GetComparison("team-1", comparison.ComparisonId) with
                | Error e -> failtestf "stored comparison not readable: %s" (EvaluationError.describe e)
                | Ok stored ->
                    Expect.equal stored.Result comparison.Result "the stored verdict round-trips"
                    Expect.equal stored.Standings comparison.Standings "the stored standings round-trip"
        }

        // ── 456.C — promotion gate ────────────────────────────────────

        test "the pure gate check fails closed on everything it cannot compare" {
            let holdout: DatasetVersionRef = {
                ScopeId = "team-1"
                DatasetId = "holdout"
                Version = 1
            }

            let comparison: ModelComparison = {
                ComparisonId = "cmp"
                ScopeId = "team-1"
                Entrants = [ "champ"; "chall"; "unranked" ]
                Holdout = holdout
                PrimaryMetric = "m"
                Direction = MetricDirection.HigherIsBetter
                Aggregation = Some FoldAggregation.AggregateMetric
                Standings = [
                    {
                        ArtifactKeyHash = "chall"
                        Metric = 0.6
                    }
                    {
                        ArtifactKeyHash = "champ"
                        Metric = 0.5
                    }
                ]
                MissingMetric = [ "unranked" ]
                Result = ComparisonResult.DecisiveWinner "chall"
                ComparedBy = "u1"
                ComparedAt = t0
            }

            let strict = ChampionChallengerPolicy.strictImprovement

            Expect.equal
                (PromotionGate.check strict comparison (Some "champ") "chall")
                (PromotionVerdict.BeatsChampion("champ", 0.6, 0.5))
                "a strict improvement beats the champion"

            Expect.equal
                (PromotionGate.check strict comparison (Some "chall") "champ")
                (PromotionVerdict.DoesNotBeatChampion("chall", 0.5, 0.6))
                "the loser does not beat the winner"

            Expect.equal
                (PromotionGate.check (ChampionChallengerPolicy.withMargin 0.2) comparison (Some "champ") "chall")
                (PromotionVerdict.DoesNotBeatChampion("champ", 0.6, 0.5))
                "an optional margin narrows further"

            Expect.equal
                (PromotionGate.check strict comparison None "chall")
                PromotionVerdict.NoChampion
                "no approved entrant means the policy narrows nothing"

            Expect.equal
                (PromotionGate.check strict comparison (Some "champ") "outsider")
                PromotionVerdict.ChallengerNotCompared
                "an uncompared challenger fails closed"

            Expect.equal
                (PromotionGate.check strict comparison (Some "champ") "unranked")
                PromotionVerdict.ChallengerMetricMissing
                "a metricless challenger fails closed"

            Expect.equal
                (PromotionGate.check strict comparison (Some "unranked") "chall")
                (PromotionVerdict.ChampionMetricMissing "unranked")
                "a metricless champion fails closed"
        }

        testCaseAsync "the promotion gate permits a beating challenger and refuses (typed + audited) a losing one"
        <| async {
            let stack = freshStack ()
            let! holdout = seedVintage stack.Datasets "team-1" "holdout" 0.0
            let! a = fitAndRegister stack "team-1" 1L holdout
            let! b = fitAndRegister stack "team-1" 2L holdout
            let! _ = evaluateOk stack "team-1" a.CompositeKey.Hash holdout
            let! _ = evaluateOk stack "team-1" b.CompositeKey.Hash holdout

            let request: ComparisonRequest = {
                ScopeId = "team-1"
                Entrants = [ a.CompositeKey.Hash; b.CompositeKey.Hash ]
                Holdout = holdout
                PrimaryMetric = "mean_prediction"
                Direction = MetricDirection.HigherIsBetter
                Aggregation = FoldAggregation.AggregateMetric
                ComparedBy = "u1"
            }

            let! compared = stack.Runner.Compare request

            let comparison =
                match compared with
                | Ok c -> c
                | Error e -> failtestf "comparison failed: %s" (EvaluationError.describe e)

            let winner, loser =
                match comparison.Result with
                | ComparisonResult.DecisiveWinner w -> w, (comparison.Entrants |> List.find (fun e -> e <> w))
                | other -> failtestf "expected a decisive winner between two seeds; got %A" other

            let gate =
                ChampionChallengerGate.create
                    stack.Registry
                    stack.Runner
                    stack.Audit
                    ChampionChallengerPolicy.strictImprovement

            // Approve the LOSER as the incumbent champion (Owner — the human
            // gate), then promote the winner through the gate: permitted.
            match!
                stack.Registry.TransitionStatus("team-1", loser, ModelArtifactStatus.Approved, Owner, UserId "alice")
            with
            | Error e -> failtestf "champion approval failed: %s" (ModelRegistryError.describe e)
            | Ok _ -> ()

            match! gate.PromoteChallenger("team-1", comparison.ComparisonId, winner, Owner, "alice") with
            | Error e -> failtestf "a beating challenger must be promotable: %s" (PromotionError.describe e)
            | Ok promoted -> Expect.equal promoted.Status ModelArtifactStatus.Approved "the challenger is Approved"
        }

        testCaseAsync "the promotion gate blocks a challenger that does not beat the champion"
        <| async {
            let stack = freshStack ()
            let! holdout = seedVintage stack.Datasets "team-1" "holdout" 0.0
            let! a = fitAndRegister stack "team-1" 1L holdout
            let! b = fitAndRegister stack "team-1" 2L holdout
            let! _ = evaluateOk stack "team-1" a.CompositeKey.Hash holdout
            let! _ = evaluateOk stack "team-1" b.CompositeKey.Hash holdout

            let request: ComparisonRequest = {
                ScopeId = "team-1"
                Entrants = [ a.CompositeKey.Hash; b.CompositeKey.Hash ]
                Holdout = holdout
                PrimaryMetric = "mean_prediction"
                Direction = MetricDirection.HigherIsBetter
                Aggregation = FoldAggregation.AggregateMetric
                ComparedBy = "u1"
            }

            let! compared = stack.Runner.Compare request

            let comparison =
                match compared with
                | Ok c -> c
                | Error e -> failtestf "comparison failed: %s" (EvaluationError.describe e)

            let winner, loser =
                match comparison.Result with
                | ComparisonResult.DecisiveWinner w -> w, (comparison.Entrants |> List.find (fun e -> e <> w))
                | other -> failtestf "expected a decisive winner between two seeds; got %A" other

            let gate =
                ChampionChallengerGate.create
                    stack.Registry
                    stack.Runner
                    stack.Audit
                    ChampionChallengerPolicy.strictImprovement

            // Approve the WINNER as champion; the loser cannot pass the gate.
            match!
                stack.Registry.TransitionStatus("team-1", winner, ModelArtifactStatus.Approved, Owner, UserId "alice")
            with
            | Error e -> failtestf "champion approval failed: %s" (ModelRegistryError.describe e)
            | Ok _ -> ()

            let deniedBefore = (deniedRows stack.Audit).Length

            match! gate.PromoteChallenger("team-1", comparison.ComparisonId, loser, Owner, "alice") with
            | Error(PromotionError.GateRefused(PromotionVerdict.DoesNotBeatChampion(champion, _, _))) ->
                Expect.equal champion winner "the refusal names the champion"
            | other -> failtestf "expected a GateRefused DoesNotBeatChampion; got %A" other

            // The refusal is audited as a denied transition (GP 6)…
            let denied = deniedRows stack.Audit
            Expect.equal denied.Length (deniedBefore + 1) "the gate refusal is audited"

            Expect.stringContains
                denied.[denied.Length - 1].Reason
                "champion-challenger gate"
                "the reason names the gate"

            // …and the loser's status is untouched.
            match! stack.Registry.Get("team-1", loser) with
            | Ok artifact -> Expect.equal artifact.Status ModelArtifactStatus.Fitted "the challenger stays Fitted"
            | Error e -> failtestf "challenger not readable: %s" (ModelRegistryError.describe e)
        }

        testCaseAsync "the gate never bypasses the human role gate, and narrows nothing when no champion exists"
        <| async {
            let stack = freshStack ()
            let! holdout = seedVintage stack.Datasets "team-1" "holdout" 0.0
            let! a = fitAndRegister stack "team-1" 1L holdout
            let! b = fitAndRegister stack "team-1" 2L holdout
            let! _ = evaluateOk stack "team-1" a.CompositeKey.Hash holdout
            let! _ = evaluateOk stack "team-1" b.CompositeKey.Hash holdout

            let request: ComparisonRequest = {
                ScopeId = "team-1"
                Entrants = [ a.CompositeKey.Hash; b.CompositeKey.Hash ]
                Holdout = holdout
                PrimaryMetric = "mean_prediction"
                Direction = MetricDirection.HigherIsBetter
                Aggregation = FoldAggregation.AggregateMetric
                ComparedBy = "u1"
            }

            let! compared = stack.Runner.Compare request

            let comparison =
                match compared with
                | Ok c -> c
                | Error e -> failtestf "comparison failed: %s" (EvaluationError.describe e)

            let winner =
                match comparison.Result with
                | ComparisonResult.DecisiveWinner w -> w
                | other -> failtestf "expected a decisive winner; got %A" other

            let gate =
                ChampionChallengerGate.create
                    stack.Registry
                    stack.Runner
                    stack.Audit
                    ChampionChallengerPolicy.strictImprovement

            // No entrant is Approved → NoChampion → the gate permits — but a
            // Member still cannot Approve: the Phase 453 human gate holds.
            // The policy narrows; it never widens and never auto-promotes.
            match! gate.PromoteChallenger("team-1", comparison.ComparisonId, winner, Member, "mallory") with
            | Error(PromotionError.TransitionFailed(ModelRegistryError.Forbidden _)) -> ()
            | other -> failtestf "a Member must be refused by the role gate; got %A" other

            match! stack.Registry.Get("team-1", winner) with
            | Ok artifact -> Expect.equal artifact.Status ModelArtifactStatus.Fitted "nothing was promoted"
            | Error e -> failtestf "artifact not readable: %s" (ModelRegistryError.describe e)

            // The same promotion by an Owner proceeds (no champion to beat).
            match! gate.PromoteChallenger("team-1", comparison.ComparisonId, winner, Owner, "alice") with
            | Ok promoted -> Expect.equal promoted.Status ModelArtifactStatus.Approved "an Owner promotion proceeds"
            | Error e -> failtestf "a no-champion Owner promotion must proceed: %s" (PromotionError.describe e)
        }

        // ── 456.D — standing re-evaluation across vintages ────────────

        testCaseAsync "a re-evaluation sweep over N registrations lists the scope once, not once per registration"
        <| async {
            let mutable counting =
                Unchecked.defaultof<ToolUp.Platform.Tests.Contracts.IModelRegistryContract.CountingDataObjectStore>

            let stack =
                stackOver
                    (fun inner ->
                        counting <-
                            ToolUp.Platform.Tests.Contracts.IModelRegistryContract.CountingDataObjectStore(inner)

                        counting :> IDataObjectStore)
                    (ReferenceModelFitProvider.create ())

            let! training = seedVintage stack.Datasets "team-1" "training" 0.0

            for seed in 1L .. 4L do
                let! artifact = fitAndRegister stack "team-1" seed training

                match! stack.Runner.RegisterReevaluation("team-1", artifact.CompositeKey.Hash, "holdout", "u1") with
                | Ok _ -> ()
                | Error e -> failtestf "registration failed: %s" (EvaluationError.describe e)

            let! _ = seedVintage stack.Datasets "team-1" "holdout" 0.0

            let sweep =
                VintageReevaluationJobHandler.create stack.Runner stack.Datasets Logger.silent

            let payload =
                JobPayload.serialise<ReevaluationSweepRequest> {
                    ScopeId = "team-1"
                    EvaluatedBy = "system"
                }

            let! first = sweep.Execute(jobCtx payload)
            Expect.equal first Success "the first sweep evaluates every registration"
            counting.Reset()

            let! again = sweep.Execute(jobCtx payload)
            Expect.equal again Success "a sweep with nothing new succeeds"
            Expect.equal counting.Listings 1 "one listing, for the registrations; each track record is an indexed read"
        }

        testCaseAsync "a standing registration accumulates an out-of-time track record across two vintages"
        <| async {
            let stack = freshStack ()

            // Fit against a training vintage; the holdout dataset does not
            // exist yet — the registration waits.
            let! training = seedVintage stack.Datasets "team-1" "training" 0.0
            let! artifact = fitAndRegister stack "team-1" 1L training

            match! stack.Runner.RegisterReevaluation("team-1", artifact.CompositeKey.Hash, "holdout", "u1") with
            | Error e -> failtestf "registration failed: %s" (EvaluationError.describe e)
            | Ok registration ->
                Expect.equal registration.HoldoutDatasetId "holdout" "the registration names the dataset"

            // Registration is idempotent.
            match! stack.Runner.RegisterReevaluation("team-1", artifact.CompositeKey.Hash, "holdout", "u2") with
            | Ok again -> Expect.equal again.RegisteredBy "u1" "re-registering returns the existing registration"
            | Error e -> failtestf "idempotent re-registration failed: %s" (EvaluationError.describe e)

            let sweep =
                VintageReevaluationJobHandler.create stack.Runner stack.Datasets Logger.silent

            let payload =
                JobPayload.serialise<ReevaluationSweepRequest> {
                    ScopeId = "team-1"
                    EvaluatedBy = "system"
                }

            // Sweep before any vintage exists: nothing to do, not a failure.
            let! result = sweep.Execute(jobCtx payload)
            Expect.equal result Success "a waiting registration is not a failure"

            let! trackRecord = stack.Runner.GetTrackRecord("team-1", artifact.CompositeKey.Hash)
            Expect.isEmpty trackRecord "no vintage, no evaluation"

            // First holdout vintage lands → the sweep evaluates it.
            let! _ = seedVintage stack.Datasets "team-1" "holdout" 0.0
            let! result = sweep.Execute(jobCtx payload)
            Expect.equal result Success "the first sweep succeeds"

            let! trackRecord = stack.Runner.GetTrackRecord("team-1", artifact.CompositeKey.Hash)
            Expect.equal (trackRecord |> List.map _.Holdout.Version) [ 1 ] "one evaluation, vintage v1"

            // Second vintage lands → the track record accumulates.
            let! _ = seedVintage stack.Datasets "team-1" "holdout" 50.0
            let! result = sweep.Execute(jobCtx payload)
            Expect.equal result Success "the second sweep succeeds"

            let! trackRecord = stack.Runner.GetTrackRecord("team-1", artifact.CompositeKey.Hash)

            Expect.equal
                (trackRecord |> List.map _.Holdout.Version |> List.sort)
                [ 1; 2 ]
                "the out-of-time track record spans both vintages"

            // A third sweep with no new vintage is a no-op (idempotent).
            let evaluatedBefore = (evaluatedRows stack.Audit).Length
            let! result = sweep.Execute(jobCtx payload)
            Expect.equal result Success "an up-to-date sweep succeeds"

            let! trackRecord = stack.Runner.GetTrackRecord("team-1", artifact.CompositeKey.Hash)
            Expect.equal (List.length trackRecord) 2 "no new vintage, no new evaluation"
            Expect.equal (evaluatedRows stack.Audit).Length evaluatedBefore "no new ModelEvaluated audit row"
        }

        // ── job-handler failure mapping ───────────────────────────────

        testCaseAsync "the evaluation job handler maps payloads and refusals to the right JobResult"
        <| async {
            let stack = freshStack ()
            let! holdout = seedVintage stack.Datasets "team-1" "holdout" 0.0
            let! artifact = fitAndRegister stack "team-1" 1L holdout

            let handler = ModelEvaluationJobHandler.create stack.Runner Logger.silent

            let goodPayload =
                JobPayload.serialise<EvaluationRequest> {
                    ScopeId = "team-1"
                    ArtifactKeyHash = artifact.CompositeKey.Hash
                    Holdout = holdout
                    Plan = None
                    EvaluatedBy = "system"
                }

            let! ok = handler.Execute(jobCtx goodPayload)
            Expect.equal ok Success "a well-formed EvaluationRequest runs to Success"

            let! malformed = handler.Execute(jobCtx "{ not json")

            match malformed with
            | PermanentFailure _ -> ()
            | other -> failtestf "a malformed payload must be a PermanentFailure; got %A" other

            let unknownArtifact =
                JobPayload.serialise<EvaluationRequest> {
                    ScopeId = "team-1"
                    ArtifactKeyHash = "no-such-artifact"
                    Holdout = holdout
                    Plan = None
                    EvaluatedBy = "system"
                }

            let! missing = handler.Execute(jobCtx unknownArtifact)

            match missing with
            | PermanentFailure _ -> ()
            | other -> failtestf "an unknown artifact is terminal; expected PermanentFailure, got %A" other
        }

        // ── phase 652 — fold families: derivation ─────────────────────

        testCase "the degenerate TailHoldout plan generates NO separate folds — its aggregate row is its fold"
        <| fun _ ->
            match EvaluationPlan.folds EvaluationPlan.TailHoldout 12 with
            | Ok [] -> ()
            | other -> failtestf "TailHoldout must generate an empty family; got %A" other

        testCase "a rolling-origin family is exact half-open observation windows, advancing by the declared step"
        <| fun _ ->
            match EvaluationPlan.folds threeWindowRolling 12 with
            | Error reason -> failtestf "the family must derive over 12 observations: %s" reason
            | Ok folds ->
                Expect.equal (List.length folds) 3 "three declared folds"

                Expect.equal
                    (folds |> List.map _.Window)
                    [
                        FoldWindow.TrainTestWindow(0, 4, 4, 6)
                        FoldWindow.TrainTestWindow(0, 7, 7, 9)
                        FoldWindow.TrainTestWindow(0, 10, 10, 12)
                    ]
                    "an expanding origin advances the train end and the test window by the step"

                Expect.equal (folds |> List.map _.FoldId) [ "fold-0"; "fold-1"; "fold-2" ] "stable per-fold ids"

        testCase "a sliding rolling-origin family keeps the training window at fixed width"
        <| fun _ ->
            let sliding =
                EvaluationPlan.RollingOrigin {
                    InitialTrainSize = 4
                    TestSize = 2
                    Step = 3
                    FoldCount = 2
                    Expanding = false
                }

            match EvaluationPlan.folds sliding 12 with
            | Error reason -> failtestf "the family must derive: %s" reason
            | Ok folds ->
                Expect.equal
                    (folds |> List.map _.Window)
                    [
                        FoldWindow.TrainTestWindow(0, 4, 4, 6)
                        FoldWindow.TrainTestWindow(3, 7, 7, 9)
                    ]
                    "the train window slides at width 4 rather than growing"

        testCase "a rolling family longer than the frame is a typed refusal, never a truncated family"
        <| fun _ ->
            match EvaluationPlan.folds threeWindowRolling 8 with
            | Error reason ->
                Expect.stringContains reason "12" "the refusal says how many observations the family needs"
            | Ok folds -> failtestf "a family that does not fit must refuse, not truncate to %d fold(s)" folds.Length

        testCase "a seeded blocked mask re-derives the IDENTICAL fold set, and its blocks are contiguous"
        <| fun _ ->
            let plan =
                EvaluationPlan.MaskedObservations {
                    Selection = MaskSelection.SeededBlocked(42L, 2, 2)
                    FoldCount = 3
                }

            match EvaluationPlan.folds plan 12, EvaluationPlan.folds plan 12 with
            | Ok first, Ok second ->
                Expect.equal first second "the same plan over the same frame re-derives the identical family"
                Expect.equal (List.length first) 3 "three folds"

                // Each fold masks two blocks of two — 3 or 4 distinct
                // ordinals, depending on whether the two blocks abut.
                for fold in first do
                    match fold.Window with
                    | FoldWindow.MaskedOrdinals ordinals ->
                        Expect.equal ordinals (List.sort (List.distinct ordinals)) "mask ordinals are sorted + distinct"
                        Expect.isTrue (ordinals.Length >= 3 && ordinals.Length <= 4) "two blocks of length two"

                        Expect.all
                            ordinals
                            (fun o -> o >= 0 && o < 12)
                            "every masked ordinal is inside the observation axis"
                    | other -> failtestf "a masked family must produce masked windows; got %A" other

                Expect.isTrue
                    (first |> List.map _.Window |> List.distinct |> List.length > 1)
                    "distinct fold indices draw distinct masks"
            | a, b -> failtestf "the seeded family must derive twice; got %A / %A" a b

        testCase "a different seed draws a different mask — the seed is load-bearing, not decoration"
        <| fun _ ->
            let familyFor (seed: int64) =
                EvaluationPlan.folds
                    (EvaluationPlan.MaskedObservations {
                        Selection = MaskSelection.SeededRandom(seed, 4)
                        FoldCount = 2
                    })
                    12

            match familyFor 1L, familyFor 2L with
            | Ok a, Ok b -> Expect.notEqual (a |> List.map _.Window) (b |> List.map _.Window) "seeds separate the draws"
            | a, b -> failtestf "both families must derive; got %A / %A" a b

        testCase "a declared mask is one fold of exactly the declared ordinals; an out-of-range ordinal refuses"
        <| fun _ ->
            let declared (ordinals: int list) =
                EvaluationPlan.folds
                    (EvaluationPlan.MaskedObservations {
                        Selection = MaskSelection.Declared ordinals
                        FoldCount = 5
                    })
                    12

            match declared [ 7; 2; 2 ] with
            | Ok [ fold ] ->
                Expect.equal fold.Window (FoldWindow.MaskedOrdinals [ 2; 7 ]) "declared ordinals, deduplicated + sorted"
            | other -> failtestf "a declared mask is exactly one fold; got %A" other

            match declared [ 2; 99 ] with
            | Error reason -> Expect.stringContains reason "99" "the refusal names the offending ordinal"
            | Ok _ -> failtest "an ordinal outside the frame must refuse"

        // ── phase 652 — fold families: stored outcomes ────────────────

        testCaseAsync "a three-window rolling-origin run stores three fold outcomes PLUS the unchanged aggregate"
        <| async {
            let stack = freshStack ()
            let! holdout = seedWideVintage stack.Datasets "team-1" "holdout" 12
            let! artifact = fitAndRegister stack "team-1" 1L holdout

            match! evaluateUnder stack "team-1" artifact.CompositeKey.Hash holdout threeWindowRolling with
            | Error e -> failtestf "the rolling-origin run must succeed: %s" (EvaluationError.describe e)
            | Ok run ->
                Expect.equal run.Plan (Some threeWindowRolling) "the run carries the plan it ran under"

                Expect.equal
                    (EvaluationRun.plan run)
                    threeWindowRolling
                    "and reads it back through the no-migration accessor"

                // The aggregate row is the whole-frame evaluation — the same
                // shape a Phase 456 run stored.
                Expect.equal
                    (run.Metrics |> Map.toList |> List.map fst |> List.sort)
                    [ "mean_prediction"; "n_actuals"; "n_scored" ]
                    "the aggregate row is the whole-frame metric map, unchanged"

                Expect.equal (Map.find "n_scored" run.Metrics) 12.0 "the aggregate measured all twelve observations"

                let! folds = stack.Runner.GetFoldOutcomes("team-1", run.RunId)
                Expect.equal (List.length folds) 3 "three stored fold outcomes"
                Expect.equal (folds |> List.map _.FoldIndex) [ 0; 1; 2 ] "queried back in family order"

                Expect.equal
                    (folds |> List.map _.Descriptor)
                    [ "train[0,4) test[4,6)"; "train[0,7) test[7,9)"; "train[0,10) test[10,12)" ]
                    "each outcome carries its window descriptor"

                Expect.all
                    folds
                    (fun f -> Map.tryFind "n_fold_rows" f.Metrics = Some 2.0)
                    "each fold measured its own two-observation test window, not the whole frame"

                Expect.all folds (fun f -> f.RunId = run.RunId) "every outcome names its run"

                // Re-running the same (artifact, vintage) is idempotent per
                // fold, exactly as it already is per run.
                match! evaluateUnder stack "team-1" artifact.CompositeKey.Hash holdout threeWindowRolling with
                | Error e -> failtestf "the re-run must succeed: %s" (EvaluationError.describe e)
                | Ok rerun ->
                    let! refolds = stack.Runner.GetFoldOutcomes("team-1", rerun.RunId)
                    Expect.equal (List.length refolds) 3 "the family does not accumulate duplicates on a re-run"

                    Expect.equal
                        (refolds |> List.map _.Metrics)
                        (folds |> List.map _.Metrics)
                        "and reproduces identical per-fold metrics (plan D4)"
        }

        testCaseAsync "a seeded masked run reproduces the identical fold set on re-run"
        <| async {
            let stack = freshStack ()
            let! holdout = seedWideVintage stack.Datasets "team-1" "holdout" 12
            let! artifact = fitAndRegister stack "team-1" 1L holdout

            let plan =
                EvaluationPlan.MaskedObservations {
                    Selection = MaskSelection.SeededBlocked(42L, 2, 2)
                    FoldCount = 3
                }

            let evaluateAndReadFolds () = async {
                match! evaluateUnder stack "team-1" artifact.CompositeKey.Hash holdout plan with
                | Error e -> return failtestf "the masked run must succeed: %s" (EvaluationError.describe e)
                | Ok run -> return! stack.Runner.GetFoldOutcomes("team-1", run.RunId)
            }

            let! first = evaluateAndReadFolds ()
            let! second = evaluateAndReadFolds ()

            Expect.equal (List.length first) 3 "three masked folds"

            Expect.equal
                (first |> List.map _.Window)
                (second |> List.map _.Window)
                "the seeded fold set is reproduced byte-identically on re-run"

            Expect.equal
                (first |> List.map _.Metrics)
                (second |> List.map _.Metrics)
                "and so are the provider metrics for each fold"

            Expect.all
                first
                (fun f -> Map.tryFind "n_fold_rows" f.Metrics |> Option.exists (fun n -> n < 12.0))
                "a masked fold measures fewer observations than the frame it was handed"
        }

        testCaseAsync "a plan the provider does not declare is refused BY NAME — never a tail-holdout fallback"
        <| async {
            let stack = stackWith (planBlindFitProvider ())
            let! holdout = seedWideVintage stack.Datasets "team-1" "holdout" 12
            let! artifact = fitAndRegister stack "team-1" 1L holdout

            match! evaluateUnder stack "team-1" artifact.CompositeKey.Hash holdout threeWindowRolling with
            | Error(EvaluationError.PlanUnsupported(providerId, planKind)) ->
                Expect.equal providerId ReferenceModelFitProvider.Kind "the refusal names the provider"
                Expect.equal planKind "RollingOrigin" "and the plan kind it does not declare"
            | other -> failtestf "an undeclared plan kind must refuse; got %A" other

            // The refusal is total: nothing was stored, so nothing downstream
            // can mistake a tail-holdout number for a fold family's.
            let! trackRecord = stack.Runner.GetTrackRecord("team-1", artifact.CompositeKey.Hash)
            Expect.isEmpty trackRecord "a refused plan stores no run"

            // The SAME provider still evaluates the degenerate plan — the
            // Phase 456 path is untouched.
            match! evaluateUnder stack "team-1" artifact.CompositeKey.Hash holdout EvaluationPlan.TailHoldout with
            | Ok run ->
                Expect.isTrue (Map.containsKey "mean_prediction" run.Metrics) "the tail-holdout path still works"
            | Error e ->
                failtestf "TailHoldout must still evaluate through the Phase 456 seam: %s" (EvaluationError.describe e)
        }

        testCaseAsync "a plan that cannot fold over the holdout frame is a typed PlanInvalid refusal"
        <| async {
            let stack = freshStack ()
            let! holdout = seedVintage stack.Datasets "team-1" "holdout" 0.0
            let! artifact = fitAndRegister stack "team-1" 1L holdout

            match! evaluateUnder stack "team-1" artifact.CompositeKey.Hash holdout threeWindowRolling with
            | Error(EvaluationError.PlanInvalid reason) ->
                Expect.stringContains reason "12" "the refusal says what the family needed"

                Expect.equal
                    (ModelEvaluationJobHandler.failureOf (EvaluationError.PlanInvalid reason))
                    (RunFailure.Terminal(EvaluationError.describe (EvaluationError.PlanInvalid reason)))
                    "and is terminal"
            | other -> failtestf "a family longer than the frame must refuse; got %A" other
        }

        testCaseAsync "a TailHoldout run stores NO fold outcomes and is byte-for-byte the pre-plan behaviour"
        <| async {
            let stack = freshStack ()
            let! holdout = seedVintage stack.Datasets "team-1" "holdout" 0.0
            let! artifact = fitAndRegister stack "team-1" 1L holdout

            // `Plan = None` is what a run stored (or a job payload persisted)
            // before this phase deserialises to.
            let! implicitRun = evaluateOk stack "team-1" artifact.CompositeKey.Hash holdout
            Expect.equal implicitRun.Plan (Some EvaluationPlan.TailHoldout) "an unstated plan resolves to TailHoldout"

            let! folds = stack.Runner.GetFoldOutcomes("team-1", implicitRun.RunId)
            Expect.isEmpty folds "the degenerate family stores no separate fold outcome"

            match! evaluateUnder stack "team-1" artifact.CompositeKey.Hash holdout EvaluationPlan.TailHoldout with
            | Error e -> failtestf "an explicit TailHoldout must succeed: %s" (EvaluationError.describe e)
            | Ok explicitRun ->
                Expect.equal
                    explicitRun.Metrics
                    implicitRun.Metrics
                    "declaring the plan explicitly changes no stored metric"

                Expect.equal explicitRun.RunId implicitRun.RunId "and does not change the run identity"
        }

        // ── phase 652 — declared comparison aggregation ───────────────

        testCase "an AggregateMetric comparison keeps the pre-plan identity; another aggregation gets its own"
        <| fun _ ->
            let holdout: DatasetVersionRef = {
                ScopeId = "team-1"
                DatasetId = "holdout"
                Version = 1
            }

            let entrants = [ "a"; "b" ]

            Expect.equal
                (ModelComparison.idFor
                    "team-1"
                    entrants
                    holdout
                    "m"
                    MetricDirection.HigherIsBetter
                    FoldAggregation.AggregateMetric)
                (ModelComparison.id "team-1" entrants holdout "m" MetricDirection.HigherIsBetter)
                "the Phase 456 ranking keeps the id it was stored under"

            Expect.notEqual
                (ModelComparison.idFor
                    "team-1"
                    entrants
                    holdout
                    "m"
                    MetricDirection.HigherIsBetter
                    FoldAggregation.WorstFold)
                (ModelComparison.id "team-1" entrants holdout "m" MetricDirection.HigherIsBetter)
                "a differently-ranked verdict never overwrites it"

        testCase "a fold aggregation refuses partial or unusable evidence rather than laundering it"
        <| fun _ ->
            let resolve aggregation folds =
                FoldAggregation.resolve aggregation MetricDirection.HigherIsBetter (Some 0.5) folds

            Expect.equal
                (resolve FoldAggregation.MeanAcrossFolds [ Some 0.2; Some 0.4 ])
                (Some 0.30000000000000004)
                "a complete family means to the arithmetic mean of the provider's own numbers"

            Expect.equal
                (resolve FoldAggregation.MeanAcrossFolds [ Some 0.2; None ])
                None
                "a fold missing the metric makes the entrant unrankable — not a mean over the rest"

            Expect.equal
                (resolve FoldAggregation.MeanAcrossFolds [ Some 0.2; Some nan ])
                None
                "a NaN fold is unusable, not zero"

            Expect.equal (resolve FoldAggregation.MeanAcrossFolds []) None "an empty family ranks nothing"

            Expect.equal
                (resolve FoldAggregation.WorstFold [ Some 0.2; Some 0.9 ])
                (Some 0.2)
                "HigherIsBetter: the worst fold is the smallest"

            Expect.equal
                (FoldAggregation.resolve FoldAggregation.WorstFold MetricDirection.LowerIsBetter (Some 0.5) [
                    Some 0.2
                    Some 0.9
                ])
                (Some 0.9)
                "LowerIsBetter: the worst fold is the largest"

            Expect.equal
                (resolve FoldAggregation.AggregateMetric [])
                (Some 0.5)
                "the aggregate ranking reads the aggregate row and ignores the family"

        testCaseAsync "a comparison ranks on the DECLARED fold aggregation over the stored fold outcomes"
        <| async {
            let stack = freshStack ()
            let! holdout = seedWideVintage stack.Datasets "team-1" "holdout" 12
            let! a = fitAndRegister stack "team-1" 1L holdout
            let! b = fitAndRegister stack "team-1" 2L holdout

            for artifact in [ a; b ] do
                match! evaluateUnder stack "team-1" artifact.CompositeKey.Hash holdout threeWindowRolling with
                | Ok _ -> ()
                | Error e -> failtestf "the rolling run must succeed: %s" (EvaluationError.describe e)

            let compareUnder aggregation =
                stack.Runner.Compare {
                    ScopeId = "team-1"
                    Entrants = [ a.CompositeKey.Hash; b.CompositeKey.Hash ]
                    Holdout = holdout
                    PrimaryMetric = "mean_prediction"
                    Direction = MetricDirection.HigherIsBetter
                    Aggregation = aggregation
                    ComparedBy = "u1"
                }

            /// The entrant's own stored fold metrics — the evidence forge
            /// reduced. The assertions below re-derive the ranked value from
            /// these, so what is proven is that forge SELECTED provider
            /// numbers, not that it computed a statistic.
            let foldMetricsOf (keyHash: string) = async {
                let runId = EvaluationRun.id keyHash holdout
                let! outcomes = stack.Runner.GetFoldOutcomes("team-1", runId)
                return outcomes |> List.map (fun o -> Map.find "mean_prediction" o.Metrics)
            }

            let! foldsA = foldMetricsOf a.CompositeKey.Hash
            let! foldsB = foldMetricsOf b.CompositeKey.Hash
            Expect.equal (List.length foldsA) 3 "three fold metrics for the first entrant"

            match! compareUnder FoldAggregation.MeanAcrossFolds with
            | Error e -> failtestf "the mean-aggregated comparison failed: %s" (EvaluationError.describe e)
            | Ok comparison ->
                Expect.equal
                    comparison.Aggregation
                    (Some FoldAggregation.MeanAcrossFolds)
                    "the stored verdict records the aggregation it was declared under"

                let ranked (keyHash: string) =
                    comparison.Standings
                    |> List.find (fun s -> s.ArtifactKeyHash = keyHash)
                    |> _.Metric

                Expect.floatClose
                    Accuracy.high
                    (ranked a.CompositeKey.Hash)
                    (List.sum foldsA / 3.0)
                    "the ranked value is the mean of the entrant's own stored fold metrics"

                Expect.floatClose
                    Accuracy.high
                    (ranked b.CompositeKey.Hash)
                    (List.sum foldsB / 3.0)
                    "…for every entrant"

            match! compareUnder FoldAggregation.WorstFold with
            | Error e -> failtestf "the worst-fold comparison failed: %s" (EvaluationError.describe e)
            | Ok comparison ->
                let ranked (keyHash: string) =
                    comparison.Standings
                    |> List.find (fun s -> s.ArtifactKeyHash = keyHash)
                    |> _.Metric

                Expect.floatClose
                    Accuracy.high
                    (ranked a.CompositeKey.Hash)
                    (List.min foldsA)
                    "HigherIsBetter ranks the entrant on its worst fold"

                match! compareUnder FoldAggregation.MeanAcrossFolds with
                | Ok meaned ->
                    Expect.notEqual
                        meaned.ComparisonId
                        comparison.ComparisonId
                        "two aggregations of one entrant set are two stored verdicts, not one overwritten"
                | Error e -> failtestf "the mean comparison failed: %s" (EvaluationError.describe e)
        }

        // ── fold outcomes belong to the run's current plan ────────────

        testCaseAsync "re-evaluating under another plan leaves only that plan's folds, to a read and to a comparison"
        <| async {
            let stack = freshStack ()
            let! holdout = seedWideVintage stack.Datasets "team-1" "holdout" 12
            let! artifact = fitAndRegister stack "team-1" 1L holdout
            let hash = artifact.CompositeKey.Hash

            let! first = evaluateUnderOk stack "team-1" hash holdout threeWindowRolling
            let! second = evaluateUnderOk stack "team-1" hash holdout twoWindowRolling
            Expect.equal second.RunId first.RunId "both plans evaluate the one run"

            let! run, folds = readRunAndFolds stack "team-1" hash
            Expect.equal run.Plan (Some twoWindowRolling) "the run records the second plan"
            Expect.equal (folds |> List.map _.Descriptor) twoWindowDescriptors "and only its folds are read"

            let! comparison = compareOnFolds stack "team-1" hash holdout

            let expected =
                folds |> List.averageBy (fun f -> Map.find "mean_prediction" f.Metrics)

            match comparison.Standings with
            | [ standing ] ->
                Expect.floatClose Accuracy.high standing.Metric expected "the comparison ranks on the same two folds"
            | other -> failtestf "the entrant must rank on its two folds; got %A" other

            // The earlier plan's outcomes are superseded, not removed.
            let! history = stack.DataObjects.ListVersions("team-1", EvaluationFoldOutcome.id run.RunId "fold-0")
            Expect.equal (List.length history) 2 "the store keeps both plans' first fold"

            // The same plan again: its folds, once each.
            let! _ = evaluateUnderOk stack "team-1" hash holdout twoWindowRolling
            let! _, refolds = readRunAndFolds stack "team-1" hash
            Expect.equal (refolds |> List.map _.Descriptor) twoWindowDescriptors "a re-run accumulates nothing"

            // A longer family over a shorter one.
            let! _ = evaluateUnderOk stack "team-1" hash holdout threeWindowRolling
            let! _, longer = readRunAndFolds stack "team-1" hash
            Expect.equal (longer |> List.map _.Descriptor) threeWindowDescriptors "the longer family is whole"

            // A plan with no fold family.
            let! _ = evaluateUnderOk stack "team-1" hash holdout EvaluationPlan.TailHoldout
            let! _, none = readRunAndFolds stack "team-1" hash
            Expect.isEmpty none "a tail-holdout run has no folds, whatever was evaluated before it"
        }

        testCaseAsync "a re-evaluation refused part-way leaves the earlier metrics WITH the earlier folds"
        <| async {
            let stack =
                stackWith (
                    foldRefusingProvider (fun context ->
                        context.Plan = twoWindowRolling && context.Fold.FoldId = "fold-1")
                )

            let! holdout = seedWideVintage stack.Datasets "team-1" "holdout" 12
            let! artifact = fitAndRegister stack "team-1" 1L holdout
            let hash = artifact.CompositeKey.Hash

            let! _ = evaluateUnderOk stack "team-1" hash holdout threeWindowRolling
            let! before = readRunAndFolds stack "team-1" hash
            Expect.equal (snd before |> List.map _.Descriptor) threeWindowDescriptors "the first plan's family"
            let! rankedBefore = compareOnFolds stack "team-1" hash holdout

            match! evaluateUnder stack "team-1" hash holdout twoWindowRolling with
            | Error(EvaluationError.ProviderRefused(_, reason)) ->
                Expect.stringContains reason "fold-1" "the second fold is the one refused"
            | other -> failtestf "the refused fold must fail the run; got %A" other

            let! after = readRunAndFolds stack "team-1" hash
            Expect.equal after before "the run and its folds read exactly as before the failed attempt"

            let! rankedAfter = compareOnFolds stack "team-1" hash holdout
            Expect.equal rankedAfter.Standings rankedBefore.Standings "and rank as they did"
        }

        testCaseAsync
            "a re-evaluation whose run record cannot be stored leaves the earlier metrics WITH the earlier folds"
        <| async {
            let mutable refusing = false

            let stack =
                stackOver
                    (fun inner ->
                        SaveRefusingStore(inner, fun dataType -> refusing && dataType = RunDataType)
                        :> IDataObjectStore)
                    (ReferenceModelFitProvider.create ())

            let! holdout = seedWideVintage stack.Datasets "team-1" "holdout" 12
            let! artifact = fitAndRegister stack "team-1" 1L holdout
            let hash = artifact.CompositeKey.Hash

            let! _ = evaluateUnderOk stack "team-1" hash holdout twoWindowRolling
            let! before = readRunAndFolds stack "team-1" hash

            // Every fold of the second plan is stored; the run is not.
            refusing <- true

            match! evaluateUnder stack "team-1" hash holdout threeWindowRolling with
            | Error(EvaluationError.StorageFailure _) -> ()
            | other -> failtestf "a refused run save must fail the evaluation; got %A" other

            let! after = readRunAndFolds stack "team-1" hash
            Expect.equal after before "the run and its folds read exactly as before the failed attempt"
        }

        testCaseAsync "a run committed after another evaluation overlapped it reads its own folds, not the other's"
        <| async {
            // The two-window evaluation runs whole between the first and the
            // second fold of the three-window one, and commits first.
            let mutable overlap = ignore

            let stack =
                stackWith (
                    foldRefusingProvider (fun context ->
                        if context.Plan = threeWindowRolling && context.Fold.FoldId = "fold-1" then
                            overlap ()

                        false)
                )

            let! holdout = seedWideVintage stack.Datasets "team-1" "holdout" 12
            let! artifact = fitAndRegister stack "team-1" 1L holdout
            let hash = artifact.CompositeKey.Hash

            overlap <-
                fun () ->
                    evaluateUnderOk stack "team-1" hash holdout twoWindowRolling
                    |> Async.RunSynchronously
                    |> ignore

            let! _ = evaluateUnderOk stack "team-1" hash holdout threeWindowRolling
            let! run, folds = readRunAndFolds stack "team-1" hash
            Expect.equal run.Plan (Some threeWindowRolling) "the later commit is the run"
            Expect.equal (folds |> List.map _.Descriptor) threeWindowDescriptors "with every fold its own"
        }

        testCaseAsync "a first evaluation that fails part-way has no run, and no folds to read"
        <| async {
            let stack =
                stackWith (foldRefusingProvider (fun context -> context.Fold.FoldId = "fold-1"))

            let! holdout = seedWideVintage stack.Datasets "team-1" "holdout" 12
            let! artifact = fitAndRegister stack "team-1" 1L holdout
            let hash = artifact.CompositeKey.Hash

            match! evaluateUnder stack "team-1" hash holdout threeWindowRolling with
            | Error(EvaluationError.ProviderRefused _) -> ()
            | other -> failtestf "the refused fold must fail the run; got %A" other

            let! folds = stack.Runner.GetFoldOutcomes("team-1", EvaluationRun.id hash holdout)
            Expect.isEmpty folds "part of a family is never read as a run's folds"
        }

        testCaseAsync "a run stored without its fold list reads the folds recorded by the time it was"
        <| async {
            let mutable refusing = false

            let stack =
                stackWith (foldRefusingProvider (fun context -> refusing && context.Fold.FoldId = "fold-1"))

            let! holdout = seedWideVintage stack.Datasets "team-1" "holdout" 12
            let! artifact = fitAndRegister stack "team-1" 1L holdout
            let hash = artifact.CompositeKey.Hash

            let! _ = evaluateUnderOk stack "team-1" hash holdout threeWindowRolling
            let! run = evaluateUnderOk stack "team-1" hash holdout twoWindowRolling
            do! stripRunSidecar stack "team-1" run.RunId

            let! _, folds = readRunAndFolds stack "team-1" hash

            Expect.equal
                (folds |> List.map _.Descriptor)
                twoWindowDescriptors
                "the recorded plan's folds, and no others"

            // A later attempt overwrites fold-0 and stops.
            refusing <- true
            let! failed = evaluateUnder stack "team-1" hash holdout threeWindowRolling
            Expect.isError failed "the later attempt fails part-way"

            let! _, unchanged = readRunAndFolds stack "team-1" hash
            Expect.equal unchanged folds "and the run still reads its own"

            // A declared mask is one fold, whatever count its plan states.
            refusing <- false

            let! masked =
                evaluateUnderOk
                    stack
                    "team-1"
                    hash
                    holdout
                    (EvaluationPlan.MaskedObservations {
                        Selection = MaskSelection.Declared [ 2; 5 ]
                        FoldCount = 2
                    })

            do! stripRunSidecar stack "team-1" masked.RunId
            let! _, maskedFolds = readRunAndFolds stack "team-1" hash
            Expect.equal (maskedFolds |> List.map _.Descriptor) [ "masked[2,5]" ] "the one declared fold"
        }

        testCaseAsync "a run whose stored fold is gone is not ranked on the folds that remain"
        <| async {
            let stack = freshStack ()
            let! holdout = seedWideVintage stack.Datasets "team-1" "holdout" 12
            let! artifact = fitAndRegister stack "team-1" 1L holdout
            let hash = artifact.CompositeKey.Hash
            let! run = evaluateUnderOk stack "team-1" hash holdout threeWindowRolling

            let! deleted = stack.DataObjects.Delete("team-1", EvaluationFoldOutcome.id run.RunId "fold-2")
            Expect.isOk deleted "the fold object is deleted"

            let! comparison = compareOnFolds stack "team-1" hash holdout
            Expect.equal comparison.MissingMetric [ hash ] "part of a family is a missing metric, never a mean"
        }

        testCaseAsync "reading a run's folds leaves out one that cannot be read and returns the others in order"
        <| async {
            let stack = freshStack ()
            let! holdout = seedWideVintage stack.Datasets "team-1" "holdout" 12
            let! artifact = fitAndRegister stack "team-1" 1L holdout
            let hash = artifact.CompositeKey.Hash
            let! run = evaluateUnderOk stack "team-1" hash holdout threeWindowRolling
            let! _, whole = readRunAndFolds stack "team-1" hash

            let! deleted = stack.DataObjects.Delete("team-1", EvaluationFoldOutcome.id run.RunId "fold-1")
            Expect.isOk deleted "the fold object is deleted"

            let! _, remaining = readRunAndFolds stack "team-1" hash
            Expect.equal remaining [ whole[0]; whole[2] ] "the first and the third fold, as they were"
        }

        testCase "a record written BEFORE the plan fields existed deserialises to the old meaning — no migration"
        <| fun _ ->
            // The no-migration claim is only worth as much as the
            // deserialiser's actual behaviour on a record that lacks the
            // field, so this round-trips through the real wire options with
            // the new properties physically removed, rather than asserting
            // the intent.
            let options = PlatformJson.options

            let strip (property: string) (value: 'T) : string =
                let node = JsonNode.Parse(JsonSerializer.Serialize(value, options))
                node.AsObject().Remove property |> ignore
                node.ToJsonString()

            let holdoutRef: DatasetVersionRef = {
                ScopeId = "team-1"
                DatasetId = "holdout"
                Version = 1
            }

            let run: EvaluationRun = {
                RunId = "r1"
                ScopeId = "team-1"
                ArtifactKeyHash = "a1"
                ProviderId = "reference"
                ProviderVersion = "1.0.0"
                Holdout = holdoutRef
                Predictions = holdoutRef
                Metrics = Map [ "mean_prediction", 0.5 ]
                Plan = Some threeWindowRolling
                EvaluatedBy = "u1"
                EvaluatedAt = t0
            }

            let legacyRun = JsonSerializer.Deserialize<EvaluationRun>(strip "Plan" run, options)

            Expect.equal legacyRun.Plan None "an absent plan field deserialises to None, not a throw"

            Expect.equal
                (EvaluationRun.plan legacyRun)
                EvaluationPlan.TailHoldout
                "and reads as the degenerate plan it was run under"

            Expect.equal
                (Map.find "mean_prediction" legacyRun.Metrics)
                0.5
                "the aggregate row survives the round trip untouched"

            let comparison: ModelComparison = {
                ComparisonId = "c1"
                ScopeId = "team-1"
                Entrants = [ "a1" ]
                Holdout = holdoutRef
                PrimaryMetric = "mean_prediction"
                Direction = MetricDirection.HigherIsBetter
                Aggregation = Some FoldAggregation.WorstFold
                Standings = []
                MissingMetric = [ "a1" ]
                Result = ComparisonResult.NoComparableMetrics
                ComparedBy = "u1"
                ComparedAt = t0
            }

            let legacyComparison =
                JsonSerializer.Deserialize<ModelComparison>(strip "Aggregation" comparison, options)

            Expect.equal legacyComparison.Aggregation None "an absent aggregation deserialises to None"

            Expect.equal
                (FoldAggregation.resolveStored legacyComparison.Aggregation)
                FoldAggregation.AggregateMetric
                "and reads as the ranking such a record was actually stored under"

        testCaseAsync "a fold aggregation over a TailHoldout entrant is a typed missing metric, never the aggregate row"
        <| async {
            let stack = freshStack ()
            let! holdout = seedVintage stack.Datasets "team-1" "holdout" 0.0
            let! artifact = fitAndRegister stack "team-1" 1L holdout
            let! _ = evaluateOk stack "team-1" artifact.CompositeKey.Hash holdout

            match!
                stack.Runner.Compare {
                    ScopeId = "team-1"
                    Entrants = [ artifact.CompositeKey.Hash ]
                    Holdout = holdout
                    PrimaryMetric = "mean_prediction"
                    Direction = MetricDirection.HigherIsBetter
                    Aggregation = FoldAggregation.MeanAcrossFolds
                    ComparedBy = "u1"
                }
            with
            | Error e -> failtestf "the comparison itself must not fail: %s" (EvaluationError.describe e)
            | Ok comparison ->
                Expect.equal
                    comparison.MissingMetric
                    [ artifact.CompositeKey.Hash ]
                    "an entrant with no fold family cannot satisfy a fold aggregation"

                Expect.equal comparison.Result ComparisonResult.NoComparableMetrics "and the verdict says so"
        }
    ]