// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform.Jobs

open ToolUp.Platform
open ToolUp.Platform.Infra

open System

// ─── Model evaluation runner + champion-challenger gate ─────────────────
//
// The evaluation envelope (plan Stage 6): score a holdout vintage through
// the scoring seam, hand predictions + actuals to the provider that
// fitted the artifact (`IModelFitProvider.Evaluate`, dispatching to its
// `IModelEvaluationMetrics`), and store the provider-computed metric map as
// an `EvaluationRun` against the artifact. Comparisons order stored metrics
// (pure float sort — the whole of forge's judgment, plan D10); the
// champion-challenger gate narrows the registry's `Approved` transition
// behind a stored comparison verdict — and never performs it: promotion
// remains the human, Owner/Admin-gated `TransitionStatus`.
//
// **No new storage concept.** Runs, comparisons, and standing registrations
// are data objects over `IDataObjectStore` — the exact `BlobModelRegistry`
// idiom (queryable coordinates mirrored into the metadata sidecar; content
// decoded only for matches). **Nothing here is composed by default
// (GP 13)** — a deployment constructs the runner / gate / job handlers
// explicitly, exactly as it constructs the `ModelScorer`; an
// unconfigured deployment is byte-for-byte unchanged.
//
// **Six portability rules (GP 12).**
// 1. *Identity by value* — artifacts / vintages / runs are keyed by hash
//    strings + value records; no live handles cross the seam.
// 2. *Async at every boundary* — every method returns `Async<_>`.
// 3. *Behaviour as data* — the comparison's metric + direction and the
//    gate's margin are declared values; a refusal is a typed
//    `EvaluationError` / `PromotionError`, never an exception.
// 4. *Stateless between calls* — every call carries its full scope + keys;
//    the runner derives everything from the composed stores and caches
//    nothing across calls.
// 5. *No cross-shard ordering* — runs are independent; the only ordering is
//    a single stored comparison's standings (data, not a promise).
// 6. *Precision at the lower bound* — timestamps are `DateTimeOffset`;
//    identities are exact SHA-256 keys (no approximate matching).
//
// **GP 12 audit of the plan widening** (plans, folds, the plan-aware
// provider seam, per-fold outcomes, declared comparison aggregation):
// 1. *Identity by value* — a plan is a closed DU of primitives; a fold is a
//    string id + int index + an ordinal-valued window; a fold outcome is
//    keyed by a SHA-256 string over `(run, fold)`. Nothing crossing the seam
//    is a handle, a stream, or a cursor into the runner's state.
// 2. *Async at every boundary* — `IModelEvaluationPlanMetrics` and the new
//    `GetFoldOutcomes` query both return `Async<_>`.
// 3. *Behaviour as data* — fold GENERATION is plan parameters; plan support
//    is a declared `SupportedPlanKinds()` list read before the provider is
//    called; comparison aggregation is a declared `FoldAggregation`. Every
//    refusal is a typed `EvaluationError` case, never an exception and never
//    a callback.
// 4. *Stateless between calls* — a fold's provider call carries its plan,
//    its fold, and both whole frames; the provider retains nothing between
//    folds, so a distributed worker may take any fold in any order.
// 5. *No cross-shard ordering* — folds carry an explicit `FoldIndex` and the
//    query sorts by it, so family order is DATA on the records rather than a
//    promise about the store's enumeration.
// 6. *Precision at the lower bound* — fold windows are exact integer
//    observation ordinals (half-open ranges); no fractional split points, no
//    implicit rounding a second implementation could disagree about.

/// A request to evaluate `ArtifactKeyHash` against the `Holdout` vintage.
/// Also the persisted payload for a `_platform.modeleval.run`
/// job — the run references the artifact by composite-key hash, so a
/// scheduled evaluation always reads the artifact's *current* record.
type EvaluationRequest = {
    /// Scope the evaluation runs + writes under (GP 4).
    ScopeId: string
    /// Composite-key hash of the artifact to evaluate.
    ArtifactKeyHash: string
    /// The immutable holdout vintage to evaluate against.
    Holdout: DatasetVersionRef
    /// The evaluation plan to run under. `None` is the
    /// degenerate `TailHoldout` plan — the tail-holdout behaviour, and what a
    /// persisted job payload written before this phase deserialises to.
    Plan: EvaluationPlan option
    /// Actor the run is attributed to.
    EvaluatedBy: string
}

/// A request to compare `Entrants` on one holdout vintage under a declared
/// primary metric + direction.
type ComparisonRequest = {
    /// Scope the comparison runs under (GP 4).
    ScopeId: string
    /// Composite-key hashes of the artifacts to compare, in declared order.
    Entrants: string list
    /// The one holdout vintage whose stored evaluations are compared.
    Holdout: DatasetVersionRef
    /// The provider metric to rank on (a name forge looks up, plan D10).
    PrimaryMetric: string
    /// Which way the metric improves.
    Direction: MetricDirection
    /// How each entrant's metric evidence is reduced to the ranked value
    /// — **declared, never defaulted**: a fold family only means
    /// something once the comparer says which number it is judged by.
    /// `FoldAggregation.AggregateMetric` is the aggregate ranking and keeps
    /// the comparison identity from before fold aggregations, byte-for-byte.
    Aggregation: FoldAggregation
    /// Actor the comparison is attributed to.
    ComparedBy: string
}

/// The forge-facing evaluation harness (plan Stage 6). Every method is
/// team-scoped (GP 4); every stored outcome is queryable back out — the
/// per-artifact track record is the read surface downstream decision-level
/// validation builds on.
type IModelEvaluationRunner =
    /// Run one holdout evaluation: score the holdout through the scoring
    /// seam, dispatch predictions + actuals to the artifact's provider for
    /// metric computation (plan D10), and store the outcome as an
    /// `EvaluationRun`. Idempotent per `(artifact, holdout vintage)` — the
    /// run id is deterministic; re-evaluating the same pair records a fresh
    /// outcome under the same id. A re-evaluation, under the same plan or
    /// another, replaces the run's metrics and its fold outcomes together
    /// when it succeeds; one that fails leaves both as they were. Audits
    /// `ModelEvaluated` on success (GP 6).
    abstract Evaluate: request: EvaluationRequest -> Async<Result<EvaluationRun, EvaluationError>>

    /// Every stored evaluation of one artifact in the scope, ascending by
    /// `EvaluatedAt` — the out-of-time metric track record.
    /// Empty when the artifact has never been evaluated.
    abstract GetTrackRecord: scopeId: string * artifactKeyHash: string -> Async<EvaluationRun list>

    /// The **per-fold** outcomes behind one run's current metrics, in family
    /// order: the folds of the plan the run records, and never those of an
    /// earlier plan or of an evaluation that failed. Empty for a
    /// `TailHoldout` run — including every run stored before fold families
    /// existed — because the degenerate family's aggregate row IS its single
    /// fold; and empty when no run is stored under the id. A fold whose
    /// stored outcome cannot be read is left out, so a caller that needs the
    /// whole family compares the count with the run's plan (`Compare` treats
    /// it as a missing metric).
    abstract GetFoldOutcomes: scopeId: string * runId: string -> Async<EvaluationFoldOutcome list>

    /// Compare N artifacts' stored evaluations on one holdout vintage under
    /// the declared primary metric + direction, and store the ordered
    /// verdict. A pure float ordering over provider metrics —
    /// ties and missing metrics are typed outcomes on the stored record.
    abstract Compare: request: ComparisonRequest -> Async<Result<ModelComparison, EvaluationError>>

    /// Fetch one stored comparison by id. `NotFound` when no comparison with
    /// that id exists in the scope.
    abstract GetComparison: scopeId: string * comparisonId: string -> Async<Result<ModelComparison, EvaluationError>>

    /// Register a standing re-evaluation: whenever a new vintage of
    /// `holdoutDatasetId` lands, the re-evaluation sweep evaluates the
    /// artifact against it. **Idempotent**: re-registering an
    /// existing `(artifact, dataset)` pair returns the existing registration
    /// unchanged.
    abstract RegisterReevaluation:
        scopeId: string * artifactKeyHash: string * holdoutDatasetId: string * registeredBy: string ->
            Async<Result<EvaluationRegistration, EvaluationError>>

    /// Every standing re-evaluation registration in the scope.
    abstract ListReevaluationRegistrations: scopeId: string -> Async<EvaluationRegistration list>

/// The evaluation records' data types and sidecar keys. Each record type is
/// one `SidecarStore` over `IDataObjectStore` (no new storage concept, plan
/// Stage 6): runs indexed by artifact, fold outcomes by run.
module private ModelEvaluationStorage =

    [<Literal>]
    let RunDataType = "toolup.modelevaluation"

    [<Literal>]
    let ComparisonDataType = "toolup.modelcomparison"

    /// Per-fold outcomes — their own data type, so the
    /// aggregate-row query surface (`GetTrackRecord`) is untouched by their
    /// arrival and an existing consumer sees exactly what it saw before.
    [<Literal>]
    let FoldDataType = "toolup.modelevaluationfold"

    [<Literal>]
    let FoldRunKey = "evaluationfold.run"

    /// On a run: the content hashes of its fold outcomes, in family order.
    /// Absent for an empty family, and on a run stored by an earlier release.
    [<Literal>]
    let RunFoldsKey = "evaluation.folds"

    [<Literal>]
    let RegistrationDataType = "toolup.modelevalregistration"

    [<Literal>]
    let ArtifactKey = "evaluation.artifact"

    [<Literal>]
    let HoldoutKey = "evaluation.holdout"

    [<Literal>]
    let RegistrationArtifactKey = "registration.artifact"

    [<Literal>]
    let RegistrationDatasetKey = "registration.datasetId"

    let mapDataObjectError (e: DataObjectError) : EvaluationError =
        match e with
        | DataObjectError.NotFound -> EvaluationError.NotFound
        | DataObjectError.VersionNotFound v -> EvaluationError.StorageFailure $"record version {v} not found"
        | DataObjectError.DeleteForbidden -> EvaluationError.StorageFailure "record delete forbidden"
        | DataObjectError.PolicyMismatch _ -> EvaluationError.StorageFailure "record versioning policy mismatch"
        | DataObjectError.StorageFailure m -> EvaluationError.StorageFailure m

    /// How many folds `plan`'s family holds, from its declared parameters
    /// alone: the length of `EvaluationPlan.folds` wherever that succeeds.
    let foldCount (plan: EvaluationPlan) : int =
        match plan with
        | EvaluationPlan.TailHoldout -> 0
        | EvaluationPlan.MaskedObservations { Selection = MaskSelection.Declared _ } -> 1
        | EvaluationPlan.MaskedObservations masked -> masked.FoldCount
        | EvaluationPlan.RollingOrigin rolling -> rolling.FoldCount

    /// Read a vintage's schema + all rows. `Error` is `InputUnavailable`.
    let readFrame
        (datasets: IDatasetStore)
        (input: DatasetVersionRef)
        : Async<Result<DatasetSchema * DatasetRow list, EvaluationError>> =
        async {
            match! datasets.GetVersion(input.ScopeId, input.DatasetId, input.Version) with
            | Error e -> return Error(EvaluationError.InputUnavailable(DatasetError.describe e))
            | Ok version ->
                match! DatasetStore.readAll datasets input.ScopeId input.DatasetId input.Version with
                | Error e -> return Error(EvaluationError.InputUnavailable(DatasetError.describe e))
                | Ok(_, rows) -> return Ok(version.Schema, rows)
        }

/// Default `IModelEvaluationRunner` over the composed modelling substrate.
/// Providers are resolved from the fit-provider registry by the
/// artifact's `ProviderId` — the provider that fitted an artifact evaluates
/// it. Construct via `ModelEvaluationRunner.create`.
type ModelEvaluationRunner
    (
        fitProviders: ModelFitProviderRegistry,
        registry: IModelRegistry,
        scorer: IModelScorer,
        datasets: IDatasetStore,
        dataObjects: IDataObjectStore,
        audit: IAuditLog
    ) =

    let runStore =
        SidecarStore<EvaluationRun>(
            dataObjects,
            SidecarStore.json ModelEvaluationStorage.RunDataType Versioned [ ModelEvaluationStorage.ArtifactKey ]
        )

    /// Filed by run although the runner reads a run's folds through the run: an
    /// earlier release reads them through this index, so a rollback must find it
    /// complete.
    let foldStore =
        SidecarStore<EvaluationFoldOutcome>(
            dataObjects,
            SidecarStore.json ModelEvaluationStorage.FoldDataType Versioned [ ModelEvaluationStorage.FoldRunKey ]
        )

    let comparisonStore =
        SidecarStore<ModelComparison>(
            dataObjects,
            SidecarStore.json ModelEvaluationStorage.ComparisonDataType Versioned []
        )

    let registrationStore =
        SidecarStore<EvaluationRegistration>(
            dataObjects,
            SidecarStore.json ModelEvaluationStorage.RegistrationDataType Versioned []
        )

    /// Persist a record under `objectId` with the given sidecar. `Versioned`
    /// — a re-run of the same deterministic id appends a fresh version;
    /// reads return the latest. Returns the version the store assigned.
    let saveTo
        (store: SidecarStore<'T>)
        (scopeId: string)
        (objectId: string)
        (createdBy: string)
        (sidecar: Map<string, string>)
        (record: 'T)
        : Async<Result<DataObject, EvaluationError>> =
        async {
            let! saved = store.Save(scopeId, objectId, SidecarStore.encode record, createdBy, sidecar)
            return saved |> Result.mapError ModelEvaluationStorage.mapDataObjectError
        }

    /// One stored evaluation and its sidecar — `None` when no run is stored
    /// under the id (or the record is unreadable).
    let tryGetRun (scopeId: string) (runId: string) : Async<(EvaluationRun * Map<string, string>) option> = async {
        match! dataObjects.Get(scopeId, runId) with
        | Ok(stored, bytes) when stored.DataType = ModelEvaluationStorage.RunDataType ->
            return
                SidecarStore.decode<EvaluationRun> bytes
                |> Result.toOption
                |> Option.map (fun run -> run, stored.Metadata)
        | _ -> return None
    }

    /// One fold outcome by the hash of its content.
    let tryGetFold (scopeId: string) (contentHash: string) : Async<EvaluationFoldOutcome option> = async {
        match! dataObjects.GetContent(scopeId, contentHash) with
        | Ok bytes -> return SidecarStore.decode<EvaluationFoldOutcome> bytes |> Result.toOption
        | Error _ -> return None
    }

    /// The newest version of one fold recorded no later than `recordedBy`.
    /// A version that cannot be read ends the search: it may be the one.
    let foldRecordedBy (scopeId: string) (recordedBy: DateTimeOffset) (outcomeId: string) = async {
        let! versions = dataObjects.ListVersions(scopeId, outcomeId)

        let rec newest (remaining: DataObject list) = async {
            match remaining with
            | [] -> return None
            | version :: older ->
                match! tryGetFold scopeId version.ContentHash with
                | Some outcome when outcome.RecordedAt > recordedBy -> return! newest older
                | found -> return found
        }

        return! newest (versions |> List.sortByDescending _.Version)
    }

    /// The fold outcomes behind one stored run's metrics, in family order —
    /// one entry per fold of its plan, `None` where the stored outcome cannot
    /// be read.
    ///
    /// **The run is the commit point.** Every plan names its folds
    /// `fold-<index>`, so a re-evaluation writes new versions over the
    /// earlier plan's, and one that fails has already written some. The run is
    /// stored last and lists the content it was committed with, so what other
    /// evaluations wrote, before, after or beside it, is never read as its own.
    ///
    /// A run stored without the list was recorded after the last of its folds,
    /// so its family is each fold's newest outcome up to that time.
    let foldOutcomesOf (scopeId: string) (run: EvaluationRun, sidecar: Map<string, string>) = async {
        let listed =
            sidecar
            |> Map.tryFind ModelEvaluationStorage.RunFoldsKey
            |> Option.map (fun hashes -> hashes.Split ',' |> List.ofArray)

        let reads =
            match listed with
            | Some hashes -> hashes |> List.map (tryGetFold scopeId)
            | None ->
                List.init (ModelEvaluationStorage.foldCount (EvaluationRun.plan run)) (fun index ->
                    let fold = EvaluationFold.at index FoldWindow.WholeHoldout
                    foldRecordedBy scopeId run.EvaluatedAt (EvaluationFoldOutcome.id run.RunId fold.FoldId))

        let! outcomes = Async.Sequential reads
        return List.ofArray outcomes
    }

    /// Run the declared plan: derive its fold family, evaluate
    /// the **aggregate** row and every fold through the provider, persist the
    /// per-fold outcomes, and return the aggregate metric map (the run's
    /// `Metrics`, unchanged in meaning by a plan) with the content hash of
    /// each stored fold, in family order.
    ///
    /// Three properties are load-bearing here:
    ///
    /// * *Fold generation is enumeration, not statistics.* The family is
    ///   derived from the observation COUNT and the plan's own declared
    ///   parameters; no row value is read (plan D10).
    /// * *Forge slices nothing.* Every fold's provider call receives the
    ///   WHOLE predictions + holdout frames plus the fold's window/mask
    ///   descriptor, so a provider whose feature construction needs
    ///   contiguity keeps the series intact.
    /// * *A `TailHoldout` run is byte-for-byte what it was.* Its family is
    ///   empty, so it makes exactly one provider call and stores exactly one
    ///   record — the aggregate row.
    let evaluatePlanFolds
        (provider: IModelFitProvider)
        (request: EvaluationRequest)
        (runId: string)
        (plan: EvaluationPlan)
        (predictionsSchema: DatasetSchema, predictions: DatasetRow list)
        (actualsSchema: DatasetSchema, actuals: DatasetRow list)
        : Async<Result<Map<string, float> * string list, EvaluationError>> =
        async {
            let evaluateFold (fold: EvaluationFold) = async {
                try
                    return!
                        provider.EvaluateFold {
                            Plan = plan
                            Fold = fold
                            PredictionsSchema = predictionsSchema
                            Predictions = predictions
                            ActualsSchema = actualsSchema
                            Actuals = actuals
                        }
                with
                | :? ModelProviderRefusedException as refused ->
                    return Error(EvaluationError.ProviderRefused(provider.Kind, refused.Reason))
                | ex -> return Error(EvaluationError.ProviderFailed(provider.Kind, ex.Message))
            }

            match EvaluationPlan.folds plan (List.length actuals) with
            | Error reason -> return Error(EvaluationError.PlanInvalid reason)
            | Ok folds ->
                match! evaluateFold EvaluationFold.aggregate with
                | Error e -> return Error e
                | Ok aggregateMetrics ->
                    // A fold refusal fails the WHOLE run: a partially
                    // evaluated family would read as a complete one at the
                    // comparison, a wrong number with nothing to show it.
                    let mutable failure: EvaluationError option = None
                    let stored = ResizeArray<string>()

                    for fold in folds do
                        if Option.isNone failure then
                            match! evaluateFold fold with
                            | Error e -> failure <- Some e
                            | Ok foldMetrics ->
                                let outcome: EvaluationFoldOutcome = {
                                    OutcomeId = EvaluationFoldOutcome.id runId fold.FoldId
                                    RunId = runId
                                    ScopeId = request.ScopeId
                                    ArtifactKeyHash = request.ArtifactKeyHash
                                    FoldId = fold.FoldId
                                    FoldIndex = fold.Index
                                    Descriptor = FoldWindow.describe fold.Window
                                    Window = fold.Window
                                    Metrics = foldMetrics
                                    RecordedAt = DateTimeOffset.UtcNow
                                }

                                let foldSidecar =
                                    Map [
                                        ModelEvaluationStorage.FoldRunKey, runId
                                        ModelEvaluationStorage.ArtifactKey, request.ArtifactKeyHash
                                    ]

                                match!
                                    saveTo
                                        foldStore
                                        request.ScopeId
                                        outcome.OutcomeId
                                        request.EvaluatedBy
                                        foldSidecar
                                        outcome
                                with
                                | Error e -> failure <- Some e
                                | Ok saved -> stored.Add saved.ContentHash

                    match failure with
                    | Some e -> return Error e
                    | None -> return Ok(aggregateMetrics, List.ofSeq stored)
        }

    interface IModelEvaluationRunner with
        member _.Evaluate(request: EvaluationRequest) : Async<Result<EvaluationRun, EvaluationError>> = async {
            match! registry.Get(request.ScopeId, request.ArtifactKeyHash) with
            | Error ModelRegistryError.NotFound -> return Error EvaluationError.ArtifactNotFound
            | Error e -> return Error(EvaluationError.RegistryFailure(ModelRegistryError.describe e))
            | Ok artifact ->
                let providerId = artifact.CompositeKey.ProviderId

                match fitProviders.TryResolve providerId with
                | None -> return Error(EvaluationError.ProviderNotFound providerId)
                | Some provider ->
                    let runId = EvaluationRun.id request.ArtifactKeyHash request.Holdout

                    // The predictions vintage lands under a run-derived
                    // dataset id, so re-evaluating the same pair appends
                    // versions of one predictions dataset rather than
                    // scattering new ids.
                    let scoreRequest: ScoreRequest = {
                        ScopeId = request.ScopeId
                        Artifact = artifact
                        Input = request.Holdout
                        OutputDatasetId = "_eval-" + runId.Substring(0, 16)
                        ScoredBy = request.EvaluatedBy
                    }

                    match! scorer.Score scoreRequest with
                    | Error e -> return Error(EvaluationError.ScoreFailed e)
                    | Ok predictionsRef ->
                        match! ModelEvaluationStorage.readFrame datasets predictionsRef with
                        | Error e -> return Error e
                        | Ok(predictionsSchema, predictions) ->
                            match! ModelEvaluationStorage.readFrame datasets request.Holdout with
                            | Error e -> return Error e
                            | Ok(actualsSchema, actuals) ->
                                let plan = EvaluationPlan.resolve request.Plan

                                match!
                                    evaluatePlanFolds
                                        provider
                                        request
                                        runId
                                        plan
                                        (predictionsSchema, predictions)
                                        (actualsSchema, actuals)
                                with
                                | Error e -> return Error e
                                | Ok(metrics, folds) ->
                                    let run: EvaluationRun = {
                                        RunId = runId
                                        ScopeId = request.ScopeId
                                        ArtifactKeyHash = request.ArtifactKeyHash
                                        ProviderId = providerId
                                        ProviderVersion = artifact.CompositeKey.ProviderVersion
                                        Holdout = request.Holdout
                                        Predictions = predictionsRef
                                        Metrics = metrics
                                        Plan = Some plan
                                        EvaluatedBy = request.EvaluatedBy
                                        EvaluatedAt = DateTimeOffset.UtcNow
                                    }

                                    let sidecar =
                                        Map [
                                            ModelEvaluationStorage.ArtifactKey, request.ArtifactKeyHash
                                            ModelEvaluationStorage.HoldoutKey, DatasetVersionRef.key request.Holdout
                                            if not (List.isEmpty folds) then
                                                ModelEvaluationStorage.RunFoldsKey, String.concat "," folds
                                        ]

                                    match! saveTo runStore request.ScopeId runId request.EvaluatedBy sidecar run with
                                    | Error e -> return Error e
                                    | Ok _ ->
                                        do!
                                            audit.Record(
                                                AuditScope.shard request.ScopeId,
                                                AuditSubject.system "ModelEvaluation",
                                                ModelEvaluated {
                                                    CompositeKeyHash = request.ArtifactKeyHash
                                                    ProviderId = providerId
                                                    ProviderVersion = artifact.CompositeKey.ProviderVersion
                                                    HoldoutVersion = DatasetVersionRef.key request.Holdout
                                                    PredictionsVersion = DatasetVersionRef.key predictionsRef
                                                    MetricCount = Map.count metrics
                                                    ScopeId = request.ScopeId
                                                }
                                            )
                                            |> AuditRow.orRefuse

                                        return Ok run
        }

        member _.GetTrackRecord(scopeId, artifactKeyHash) = async {
            let! track = runStore.QueryBy(scopeId, ModelEvaluationStorage.ArtifactKey, artifactKeyHash)
            return track |> List.sortBy _.EvaluatedAt
        }

        member _.GetFoldOutcomes(scopeId, runId) = async {
            match! tryGetRun scopeId runId with
            | None -> return []
            | Some stored ->
                let! outcomes = foldOutcomesOf scopeId stored
                return List.choose id outcomes
        }

        member _.Compare(request: ComparisonRequest) : Async<Result<ModelComparison, EvaluationError>> = async {
            let metrics = ResizeArray<string * float option>()

            for entrant in request.Entrants do
                let! stored = tryGetRun request.ScopeId (EvaluationRun.id entrant request.Holdout)

                let aggregate =
                    stored
                    |> Option.bind (fun (run, _) -> Map.tryFind request.PrimaryMetric run.Metrics)

                // The fold evidence is read only when the
                // declared aggregation ranks on it. `AggregateMetric` (the
                // aggregate ranking) touches no fold store at all, so an
                // existing comparison does exactly the reads it always did.
                let! foldMetrics =
                    match request.Aggregation, stored with
                    | FoldAggregation.AggregateMetric, _
                    | _, None -> async { return [] }
                    | _, Some run -> async {
                        let! outcomes = foldOutcomesOf request.ScopeId run

                        return
                            outcomes
                            |> List.map (Option.bind (fun o -> Map.tryFind request.PrimaryMetric o.Metrics))
                      }

                metrics.Add(
                    entrant,
                    FoldAggregation.resolve request.Aggregation request.Direction aggregate foldMetrics
                )

            let standings, missing, result =
                ModelComparison.order request.Direction (List.ofSeq metrics)

            let comparisonId =
                ModelComparison.idFor
                    request.ScopeId
                    request.Entrants
                    request.Holdout
                    request.PrimaryMetric
                    request.Direction
                    request.Aggregation

            let comparison: ModelComparison = {
                ComparisonId = comparisonId
                ScopeId = request.ScopeId
                Entrants = request.Entrants
                Holdout = request.Holdout
                PrimaryMetric = request.PrimaryMetric
                Direction = request.Direction
                Aggregation = Some request.Aggregation
                Standings = standings
                MissingMetric = missing
                Result = result
                ComparedBy = request.ComparedBy
                ComparedAt = DateTimeOffset.UtcNow
            }

            let sidecar =
                Map [ ModelEvaluationStorage.HoldoutKey, DatasetVersionRef.key request.Holdout ]

            match! saveTo comparisonStore request.ScopeId comparisonId request.ComparedBy sidecar comparison with
            | Error e -> return Error e
            | Ok _ -> return Ok comparison
        }

        member _.GetComparison(scopeId, comparisonId) = async {
            match! comparisonStore.Get(scopeId, comparisonId) with
            | Error DataObjectError.NotFound -> return Error EvaluationError.NotFound
            | Error e -> return Error(ModelEvaluationStorage.mapDataObjectError e)
            | Ok comparison -> return Ok comparison
        }

        member _.RegisterReevaluation(scopeId, artifactKeyHash, holdoutDatasetId, registeredBy) = async {
            let registrationId = EvaluationRegistration.id artifactKeyHash holdoutDatasetId

            // Idempotent: an existing (artifact, dataset) registration is
            // returned unchanged — no new version, nothing re-declared.
            match! registrationStore.Get(scopeId, registrationId) with
            | Ok registration -> return Ok registration
            | Error DataObjectError.NotFound ->
                let registration: EvaluationRegistration = {
                    RegistrationId = registrationId
                    ScopeId = scopeId
                    ArtifactKeyHash = artifactKeyHash
                    HoldoutDatasetId = holdoutDatasetId
                    RegisteredBy = registeredBy
                    RegisteredAt = DateTimeOffset.UtcNow
                }

                let sidecar =
                    Map [
                        ModelEvaluationStorage.RegistrationArtifactKey, artifactKeyHash
                        ModelEvaluationStorage.RegistrationDatasetKey, holdoutDatasetId
                    ]

                match! saveTo registrationStore scopeId registrationId registeredBy sidecar registration with
                | Error e -> return Error e
                | Ok _ -> return Ok registration
            | Error e -> return Error(ModelEvaluationStorage.mapDataObjectError e)
        }

        member _.ListReevaluationRegistrations(scopeId) = registrationStore.Sweep scopeId

module ModelEvaluationRunner =
    /// Construct the default evaluation runner over the composed modelling
    /// substrate (fit providers, the registry, the
    /// scorer, datasets). Nothing is registered by default —
    /// deployments compose this explicitly (GP 13).
    let create
        (fitProviders: ModelFitProviderRegistry)
        (registry: IModelRegistry)
        (scorer: IModelScorer)
        (datasets: IDatasetStore)
        (dataObjects: IDataObjectStore)
        (audit: IAuditLog)
        : IModelEvaluationRunner =
        ModelEvaluationRunner(fitProviders, registry, scorer, datasets, dataObjects, audit) :> IModelEvaluationRunner

// ─── Shadow comparison — a candidate beside the artifact it would replace ──
//
// Before a candidate can displace the artifact in use, both are evaluated on
// the same holdout through the runner above, and the comparison records two
// things: each one's provider-computed metrics, and a stability report — how
// far each holdout row's prediction moved between them, and how far each
// fit-reported diagnostic moved. The comparison is stored by the candidate's
// key, so every promotion of that candidate, by a rule or by a person, finds
// the same evidence. Forge computes no statistic here: the metrics are the
// provider's, and the movement is a difference between two stored
// prediction frames.

/// How far one holdout row's prediction moved between the incumbent and the
/// candidate, in one predicted column.
type PredictionMovement = {
    /// The row's 0-based position in the holdout.
    Row: int
    /// The predicted column (a column the scored frame added to the holdout).
    Column: string
    Incumbent: float
    Candidate: float
    /// `|Candidate - Incumbent|`.
    Shift: float
}

/// A candidate evaluated beside an incumbent on one holdout, with the
/// stability report between them.
type ShadowComparison = {
    /// Deterministic over `(scope, candidate, incumbent, holdout)`.
    ComparisonId: string
    ScopeId: string
    CandidateKeyHash: string
    IncumbentKeyHash: string
    /// The holdout both were evaluated on.
    Holdout: DatasetVersionRef
    /// The candidate's holdout metrics, and its diagnostics under
    /// `diagnostic.<name>`.
    Candidate: Map<string, float>
    /// The incumbent's, in the same names.
    Incumbent: Map<string, float>
    /// Every row's movement, per predicted column, in holdout order.
    Movements: PredictionMovement list
    /// The movement summarised under `stability.*` names a tolerance can
    /// read (`ShadowComparison.MaxShift` and its siblings).
    Stability: Map<string, float>
    ComparedBy: string
    ComparedAt: DateTimeOffset
}

/// A request to compare `CandidateKeyHash` with `IncumbentKeyHash` on `Holdout`.
type ShadowComparisonRequest = {
    ScopeId: string
    CandidateKeyHash: string
    IncumbentKeyHash: string
    Holdout: DatasetVersionRef
    ComparedBy: string
}

[<RequireQualifiedAccess>]
module ShadowComparison =

    /// The largest absolute movement of any row's prediction.
    [<Literal>]
    let MaxShift = "stability.maxShift"

    /// The mean absolute movement over every row.
    [<Literal>]
    let MeanShift = "stability.meanShift"

    /// The largest movement relative to the incumbent's prediction, over the
    /// rows whose incumbent prediction is not zero.
    [<Literal>]
    let MaxRelativeShift = "stability.maxRelativeShift"

    /// The prefix a fit-reported diagnostic carries in `Candidate` and
    /// `Incumbent`.
    [<Literal>]
    let DiagnosticPrefix = "diagnostic."

    /// Lowercase SHA-256 hex over the comparison's coordinates.
    let id (scopeId: string) (candidate: string) (incumbent: string) (holdout: DatasetVersionRef) : string =
        Sha256.hexOfUtf8 (
            sprintf
                "shadow|scope=%s|candidate=%s|incumbent=%s|holdout=%s"
                scopeId
                candidate
                incumbent
                (DatasetVersionRef.key holdout)
        )

    /// What a promotion tolerance reads as the candidate's observed values:
    /// its metrics and diagnostics, and the stability report.
    let observed (comparison: ShadowComparison) : Map<string, float> =
        Map.fold (fun acc key value -> Map.add key value acc) comparison.Candidate comparison.Stability

    /// A cell's value as a float, where it holds a number.
    let numberOf (value: DatasetValue) : float option =
        match value with
        | DatasetValue.Float f -> Some f
        | DatasetValue.Int i -> Some(float i)
        | DatasetValue.Decimal digits ->
            match
                Double.TryParse(digits, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture)
            with
            | true, f -> Some f
            | _ -> None
        | _ -> None

    /// The stability report from two prediction frames over one holdout.
    /// `Error` when the frames do not line up row for row, or name no
    /// predicted column in common.
    let movement
        (holdout: DatasetSchema)
        (incumbent: DatasetSchema * DatasetRow list)
        (candidate: DatasetSchema * DatasetRow list)
        : Result<PredictionMovement list * Map<string, float>, string> =
        let incumbentSchema, incumbentRows = incumbent
        let candidateSchema, candidateRows = candidate

        let held = holdout.Columns |> List.map (fun c -> c.Name) |> Set.ofList

        let added (schema: DatasetSchema) =
            schema.Columns
            |> List.indexed
            |> List.filter (fun (_, c) -> not (held.Contains c.Name))
            |> List.map (fun (i, c) -> c.Name, i)
            |> Map.ofList

        let incumbentColumns = added incumbentSchema
        let candidateColumns = added candidateSchema

        let shared =
            candidateColumns
            |> Map.toList
            |> List.choose (fun (name, ci) -> Map.tryFind name incumbentColumns |> Option.map (fun ii -> name, ii, ci))

        if List.length incumbentRows <> List.length candidateRows then
            Error(
                sprintf
                    "the incumbent scored %d rows and the candidate %d"
                    (List.length incumbentRows)
                    (List.length candidateRows)
            )
        elif List.isEmpty shared then
            Error "the two prediction frames add no column in common"
        else
            let movements =
                List.zip incumbentRows candidateRows
                |> List.indexed
                |> List.collect (fun (row, (i, c)) ->
                    shared
                    |> List.choose (fun (name, ii, ci) ->
                        match numberOf (List.item ii i.Cells), numberOf (List.item ci c.Cells) with
                        | Some before, Some after ->
                            Some {
                                Row = row
                                Column = name
                                Incumbent = before
                                Candidate = after
                                Shift = abs (after - before)
                            }
                        | _ -> None))

            match movements with
            | [] -> Error "no row carries a numeric prediction in both frames"
            | _ ->
                let relative =
                    movements
                    |> List.filter (fun m -> m.Incumbent <> 0.0)
                    |> List.map (fun m -> m.Shift / abs m.Incumbent)

                let stability =
                    Map.ofList [
                        MaxShift, movements |> List.map _.Shift |> List.max
                        MeanShift, movements |> List.averageBy _.Shift
                        if not (List.isEmpty relative) then
                            MaxRelativeShift, List.max relative
                    ]

                Ok(movements, stability)

/// Run, store and read shadow comparisons over a composed evaluation runner.
[<RequireQualifiedAccess>]
module ShadowComparisons =

    [<Literal>]
    let DataType = "toolup.modelshadowcomparison"

    [<Literal>]
    let CandidateKey = "shadow.candidate"

    let private store (dataObjects: IDataObjectStore) =
        SidecarStore<ShadowComparison>(dataObjects, SidecarStore.json DataType Versioned [ CandidateKey ])

    let private prefixed (diagnostics: Map<string, float>) =
        diagnostics
        |> Map.toList
        |> List.map (fun (name, value) -> ShadowComparison.DiagnosticPrefix + name, value)

    let private judged (run: EvaluationRun) (artifact: ModelArtifact) : Map<string, float> =
        Map.ofList (Map.toList run.Metrics @ prefixed artifact.Diagnostics)

    /// Evaluate both artifacts on the holdout through `runner`, read the two
    /// prediction frames it stored, and store the comparison. Every failure
    /// is the runner's typed error; nothing is stored unless both evaluations
    /// and the movement were read.
    let compare
        (runner: IModelEvaluationRunner)
        (registry: IModelRegistry)
        (datasets: IDatasetStore)
        (dataObjects: IDataObjectStore)
        (now: unit -> DateTimeOffset)
        (request: ShadowComparisonRequest)
        : Async<Result<ShadowComparison, EvaluationError>> =
        let evaluate (key: string) =
            runner.Evaluate {
                ScopeId = request.ScopeId
                ArtifactKeyHash = key
                Holdout = request.Holdout
                Plan = None
                EvaluatedBy = request.ComparedBy
            }

        let artifact (key: string) = async {
            match! registry.Get(request.ScopeId, key) with
            | Ok artifact -> return Ok artifact
            | Error ModelRegistryError.NotFound -> return Error EvaluationError.ArtifactNotFound
            | Error e -> return Error(EvaluationError.RegistryFailure(ModelRegistryError.describe e))
        }

        async {
            match! evaluate request.CandidateKeyHash with
            | Error e -> return Error e
            | Ok candidateRun ->
                match! evaluate request.IncumbentKeyHash with
                | Error e -> return Error e
                | Ok incumbentRun ->
                    let! candidate = artifact request.CandidateKeyHash
                    let! incumbent = artifact request.IncumbentKeyHash
                    let! holdout = ModelEvaluationStorage.readFrame datasets request.Holdout
                    let! candidateFrame = ModelEvaluationStorage.readFrame datasets candidateRun.Predictions
                    let! incumbentFrame = ModelEvaluationStorage.readFrame datasets incumbentRun.Predictions

                    match candidate, incumbent, holdout, candidateFrame, incumbentFrame with
                    | Ok candidate, Ok incumbent, Ok(holdoutSchema, _), Ok candidateFrame, Ok incumbentFrame ->
                        match ShadowComparison.movement holdoutSchema incumbentFrame candidateFrame with
                        | Error reason -> return Error(EvaluationError.InputUnavailable reason)
                        | Ok(movements, stability) ->
                            let comparison = {
                                ComparisonId =
                                    ShadowComparison.id
                                        request.ScopeId
                                        request.CandidateKeyHash
                                        request.IncumbentKeyHash
                                        request.Holdout
                                ScopeId = request.ScopeId
                                CandidateKeyHash = request.CandidateKeyHash
                                IncumbentKeyHash = request.IncumbentKeyHash
                                Holdout = request.Holdout
                                Candidate = judged candidateRun candidate
                                Incumbent = judged incumbentRun incumbent
                                Movements = movements
                                Stability = stability
                                ComparedBy = request.ComparedBy
                                ComparedAt = now ()
                            }

                            match!
                                (store dataObjects)
                                    .Save(
                                        request.ScopeId,
                                        comparison.ComparisonId,
                                        SidecarStore.encode comparison,
                                        request.ComparedBy,
                                        Map [ CandidateKey, request.CandidateKeyHash ]
                                    )
                            with
                            | Ok _ -> return Ok comparison
                            | Error e -> return Error(EvaluationError.StorageFailure(sprintf "%A" e))
                    | Error e, _, _, _, _
                    | _, Error e, _, _, _
                    | _, _, Error e, _, _
                    | _, _, _, Error e, _
                    | _, _, _, _, Error e -> return Error e
        }

    /// The most recent stored comparison of `candidateKeyHash`, against
    /// whichever incumbent it was compared with.
    let latestFor
        (dataObjects: IDataObjectStore)
        (scopeId: string)
        (candidateKeyHash: string)
        : Async<ShadowComparison option> =
        async {
            let! comparisons = (store dataObjects).QueryBy(scopeId, CandidateKey, candidateKeyHash)

            return
                comparisons
                |> List.filter (fun c -> c.CandidateKeyHash = candidateKeyHash)
                |> List.sortByDescending _.ComparedAt
                |> List.tryHead
        }

/// Typed failure of a gated promotion. A refused promotion is
/// data, never an exception — and never a silent fallback to the ungated
/// transition.
[<RequireQualifiedAccess>]
type PromotionError =
    /// No stored comparison with the given id exists in the scope.
    | ComparisonNotFound
    /// The gate's verdict does not permit promotion — carries the typed
    /// verdict (fail-closed cases included).
    | GateRefused of PromotionVerdict
    /// Reading an entrant's registry record failed.
    | RegistryReadFailed of reason: string
    /// The registry transition itself was refused (role gate, illegal
    /// edge) or failed — the human gate is intact underneath this policy.
    | TransitionFailed of ModelRegistryError
    /// Reading the stored comparison failed.
    | StorageFailure of reason: string

module PromotionError =
    /// Human-readable one-line description for logs.
    let describe =
        function
        | PromotionError.ComparisonNotFound -> "comparison not found"
        | PromotionError.GateRefused v -> sprintf "promotion gate refused: %s" (PromotionVerdict.describe v)
        | PromotionError.RegistryReadFailed r -> sprintf "registry read failed: %s" r
        | PromotionError.TransitionFailed e -> sprintf "artifact transition failed: %s" (ModelRegistryError.describe e)
        | PromotionError.StorageFailure r -> sprintf "promotion storage failure: %s" r

/// The opt-in champion/challenger promotion gate: a challenger
/// may transition to `Approved` only with a stored comparison verdict
/// beating the current champion on the declared metric by the policy margin.
/// **The gate narrows; it never promotes** — the transition it permits is
/// still the human-initiated, Owner/Admin-gated registry
/// `TransitionStatus`, and the gate is a separate service a governed
/// deployment composes explicitly (GP 13: deployments without it are
/// unchanged, and nothing anywhere calls it automatically).
type ChampionChallengerGate
    (registry: IModelRegistry, runner: IModelEvaluationRunner, audit: IAuditLog, policy: ChampionChallengerPolicy) =

    /// The current champion among the comparison's entrants: the
    /// best-standing entrant (per the comparison's own stored ordering —
    /// pure data, no fresh judgment) whose registry status is currently
    /// `Approved`, falling back to any `Approved` entrant in the missing
    /// list (whose metriclessness the gate then fails closed on). `None`
    /// when no entrant is `Approved`.
    let findChampion (scopeId: string) (comparison: ModelComparison) (challenger: string) = async {
        let ordered =
            (comparison.Standings |> List.map _.ArtifactKeyHash) @ comparison.MissingMetric
            |> List.filter (fun key -> key <> challenger)

        let mutable champion = None
        let mutable failure = None

        for key in ordered do
            if Option.isNone champion && Option.isNone failure then
                match! registry.Get(scopeId, key) with
                | Ok artifact when artifact.Status = ModelArtifactStatus.Approved -> champion <- Some key
                | Ok _ -> ()
                // A vanished entrant cannot be the champion; skip it.
                | Error ModelRegistryError.NotFound -> ()
                | Error e -> failure <- Some(ModelRegistryError.describe e)

        match failure with
        | Some reason -> return Error(PromotionError.RegistryReadFailed reason)
        | None -> return Ok champion
    }

    /// Attempt the gated promotion of `challengerKeyHash` to `Approved`
    /// under the stored comparison `comparisonId`. The gate checks the
    /// stored verdict (pure float comparison + policy margin, plan D10);
    /// only a permitted verdict reaches the registry transition — which
    /// still enforces the Owner/Admin role itself, so a policy pass never
    /// bypasses the human gate. A refusal is typed and audited as a denied
    /// transition (GP 6).
    member _.PromoteChallenger
        (scopeId: string, comparisonId: string, challengerKeyHash: string, callerRole: TeamRole, actorUserId: string)
        : Async<Result<ModelArtifact, PromotionError>> =
        async {
            match! runner.GetComparison(scopeId, comparisonId) with
            | Error EvaluationError.NotFound -> return Error PromotionError.ComparisonNotFound
            | Error e -> return Error(PromotionError.StorageFailure(EvaluationError.describe e))
            | Ok comparison ->
                match! findChampion scopeId comparison challengerKeyHash with
                | Error e -> return Error e
                | Ok champion ->
                    let verdict = PromotionGate.check policy comparison champion challengerKeyHash

                    if PromotionVerdict.permitsPromotion verdict then
                        match!
                            registry.TransitionStatus(
                                scopeId,
                                challengerKeyHash,
                                ModelArtifactStatus.Approved,
                                callerRole,
                                (UserId actorUserId)
                            )
                        with
                        | Ok artifact -> return Ok artifact
                        | Error e -> return Error(PromotionError.TransitionFailed e)
                    else
                        // The refusal is itself audit-worthy — a denied
                        // promotion, in the registry's denied-transition
                        // shape (no new audit vocabulary needed).
                        do!
                            audit.Record(
                                AuditScope.shard scopeId,
                                AuditSubject.system "ModelEvaluation",
                                ModelArtifactTransitionDenied {
                                    CompositeKeyHash = challengerKeyHash
                                    AttemptedStatus = ModelArtifactStatus.name ModelArtifactStatus.Approved
                                    ActorUserId = UserId actorUserId
                                    Reason = "champion-challenger gate: " + PromotionVerdict.describe verdict
                                    ScopeId = scopeId
                                }
                            )
                            |> AuditRow.orRefuse

                        return Error(PromotionError.GateRefused verdict)
        }

module ChampionChallengerGate =
    /// Construct the opt-in promotion gate. Deployments that never construct
    /// it keep ungated (but still role-gated) registry transitions (GP 13).
    let create
        (registry: IModelRegistry)
        (runner: IModelEvaluationRunner)
        (audit: IAuditLog)
        (policy: ChampionChallengerPolicy)
        : ChampionChallengerGate =
        ChampionChallengerGate(registry, runner, audit, policy)

/// The evaluation job, bound to `_platform.modeleval.run` (runs are jobs):
/// parse an `EvaluationRequest` and run it through the evaluation runner.
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ModelEvaluationJobHandler =
    /// Reserved scheduler handler name for the evaluation job.
    [<Literal>]
    let HandlerName = "_platform.modeleval.run"

    /// An evaluation failure as the scheduler acts on it. A refusal that no
    /// retry recovers — a missing artifact or provider, an unsupported or
    /// invalid plan (the plan is data, and the holdout frame an immutable
    /// vintage), a provider's refusal to evaluate or to score — is terminal;
    /// a registry, input, storage or provider fault may clear.
    let failureOf (error: EvaluationError) : RunFailure =
        let described = EvaluationError.describe error

        match error with
        | EvaluationError.ArtifactNotFound
        | EvaluationError.ProviderNotFound _
        | EvaluationError.EvaluationUnsupported _
        | EvaluationError.ProviderRefused _
        | EvaluationError.PlanUnsupported _
        | EvaluationError.PlanInvalid _
        | EvaluationError.NotFound
        | EvaluationError.ScoreFailed(ScoreError.ProviderNotFound _)
        | EvaluationError.ScoreFailed(ScoreError.NotApproved _)
        | EvaluationError.ScoreFailed(ScoreError.InputSchemaMismatch _)
        | EvaluationError.ScoreFailed(ScoreError.ProviderRefused _) -> RunFailure.Terminal described
        | EvaluationError.ScoreFailed _
        | EvaluationError.RegistryFailure _
        | EvaluationError.ProviderFailed _
        | EvaluationError.InputUnavailable _
        | EvaluationError.StorageFailure _ -> RunFailure.Retryable described

    /// The evaluation job.
    let job (runner: IModelEvaluationRunner) : RunJob<EvaluationRequest> =
        RunJob.ofPayload HandlerName (fun _ request -> async {
            match! runner.Evaluate request with
            | Ok _ -> return Ok()
            | Error e -> return Error(failureOf e)
        })

    /// Construct the evaluation job handler.
    let create (runner: IModelEvaluationRunner) (logger: ILogger) : IJobHandler = RunJob.handler logger (job runner)

/// The persisted payload for a `_platform.modeleval.revintage` sweep: which
/// scope to sweep and who the resulting runs are attributed to.
type ReevaluationSweepRequest = {
    /// Scope whose standing registrations are swept (GP 4).
    ScopeId: string
    /// Actor the sweep's evaluation runs are attributed to.
    EvaluatedBy: string
}

/// The job bound to `_platform.modeleval.revintage` — the standing
/// re-evaluation sweep. For each standing registration in the
/// scope: resolve the holdout dataset's latest vintage and, if the artifact
/// has not yet been evaluated against it, run the evaluation — so the
/// out-of-time track record accumulates per artifact with no bespoke code.
/// Idempotent by construction (the deterministic `EvaluationRun.id` makes an
/// already-evaluated vintage a skip), so a deployment schedules this as an
/// ordinary recurring job at whatever cadence vintages land.
///
/// Failure posture: a registration whose evaluation fails *terminally*
/// (e.g. its provider was uncomposed) is logged and skipped — one broken
/// registration must not wedge the standing sweep; a *transient* failure
/// fails the sweep as retryable, so the scheduler retries and the
/// idempotent skip re-runs only what is still missing.
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module VintageReevaluationJobHandler =
    /// Reserved scheduler handler name for the standing re-evaluation sweep.
    [<Literal>]
    let HandlerName = "_platform.modeleval.revintage"

    /// The standing re-evaluation sweep.
    let job
        (runner: IModelEvaluationRunner)
        (datasets: IDatasetStore)
        (logger: ILogger)
        : RunJob<ReevaluationSweepRequest> =
        RunJob.ofPayload HandlerName (fun _ request -> async {
            let! registrations = runner.ListReevaluationRegistrations request.ScopeId

            let mutable evaluated = 0
            let mutable retryable: string list = []

            for registration in registrations do
                match! datasets.GetLatest(request.ScopeId, registration.HoldoutDatasetId) with
                | Error DatasetError.NotFound ->
                    // No vintage has landed yet — the registration is simply
                    // waiting; nothing to do this sweep.
                    ()
                | Error e ->
                    retryable <-
                        sprintf "dataset '%s' unreadable: %s" registration.HoldoutDatasetId (DatasetError.describe e)
                        :: retryable
                | Ok latest ->
                    let latestRef: DatasetVersionRef = {
                        ScopeId = request.ScopeId
                        DatasetId = registration.HoldoutDatasetId
                        Version = latest.Version
                    }

                    // The track record is one indexed read per registration.
                    let! trackRecord = runner.GetTrackRecord(request.ScopeId, registration.ArtifactKeyHash)

                    if not (trackRecord |> List.exists (fun run -> run.Holdout = latestRef)) then
                        let evaluation: EvaluationRequest = {
                            ScopeId = request.ScopeId
                            ArtifactKeyHash = registration.ArtifactKeyHash
                            Holdout = latestRef
                            // A standing registration declares an artifact
                            // and a dataset, not a fold family, so the sweep
                            // runs the degenerate plan.
                            Plan = None
                            EvaluatedBy = request.EvaluatedBy
                        }

                        match! runner.Evaluate evaluation with
                        | Ok _ -> evaluated <- evaluated + 1
                        | Error e ->
                            match ModelEvaluationJobHandler.failureOf e with
                            | RunFailure.Terminal reason ->
                                logger.Warn(
                                    sprintf
                                        "%s: registration for artifact '%s' skipped (terminal): %s"
                                        HandlerName
                                        registration.ArtifactKeyHash
                                        reason
                                )
                            | RunFailure.Retryable reason -> retryable <- reason :: retryable

            if List.isEmpty retryable then
                logger.Info(
                    sprintf
                        "%s: swept %d registration(s), %d new evaluation(s)"
                        HandlerName
                        registrations.Length
                        evaluated
                )

                return Ok()
            else
                return
                    Error(
                        RunFailure.Retryable(
                            sprintf
                                "%d registration(s) failed transiently: %s"
                                retryable.Length
                                (String.concat "; " (List.rev retryable))
                        )
                    )
        })

    /// Construct the standing re-evaluation sweep handler.
    let create (runner: IModelEvaluationRunner) (datasets: IDatasetStore) (logger: ILogger) : IJobHandler =
        RunJob.handler logger (job runner datasets logger)