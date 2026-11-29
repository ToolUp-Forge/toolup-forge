// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ComputeFitModelProviderTests

open System
open System.IO
open System.Text.RegularExpressions
open Expecto
open Fuaran.Core
open Fuaran.Compute
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Jobs
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.Contracts

// ─── A Compute fit as a governed model artifact ─────────────────────────
//
// The provider over the blob-backed default stack: the fit envelope, the
// model registry, the scorer and the evaluation runner, all as shipped. A
// "host" is one such stack over its own directory; two hosts share nothing
// but the rows they are given.

/// One host: its stores, the provider over them and the shipped machinery.
type private Host = {
    Datasets: IDatasetStore
    Artifacts: IDataObjectStore
    Provider: ComputeFitModelProvider
    Registry: IModelRegistry
    Scorer: IModelScorer
    Runner: IModelEvaluationRunner
    Audit: TestAuditLog
}

let private hostOver (datasets: IDatasetStore option) : Host =
    let dir = TempDir.forRun "compute-fit"
    let blob = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
    let dataObjects = DataObjectStore(blob) :> IDataObjectStore

    let datasets =
        datasets |> Option.defaultWith (fun () -> BlobDatasetStore.create dataObjects)

    let audit = TestAuditLog()
    let registry = BlobModelRegistry.create dataObjects audit
    let provider = ComputeFitModelProvider(datasets, dataObjects)
    let fits = ModelFitProviderRegistry [ provider :> IModelFitProvider ]
    let scores = ModelScoreProviderRegistry [ provider :> IModelScoreProvider ]

    let scorer = ModelScorer.create scores datasets audit ModelScorePolicy.approvedOnly

    // A challenger is evaluated while it is still Fitted, before the gate
    // promotes it, so the runner scores under the permissive policy.
    let evaluationScorer =
        ModelScorer.create scores datasets audit ModelScorePolicy.permissive

    {
        Datasets = datasets
        Artifacts = dataObjects
        Provider = provider
        Registry = registry
        Scorer = scorer
        Runner = ModelEvaluationRunner.create fits registry evaluationScorer datasets dataObjects audit
        Audit = audit
    }

let private freshHost () = hostOver None

let private schema: DatasetSchema = {
    Columns = [
        {
            Name = "region"
            DType = DatasetDType.Categorical
            Nullable = false
            Role = DatasetColumnRole.PanelUnit
        }
        {
            Name = "x"
            DType = DatasetDType.Float
            Nullable = false
            Role = DatasetColumnRole.Plain
        }
        {
            Name = "y"
            DType = DatasetDType.Float
            Nullable = false
            Role = DatasetColumnRole.Target
        }
    ]
}

/// `y = 2 + 3x` with a residual that alternates in sign.
let private rowsFor (xs: int list) : DatasetRow list =
    xs
    |> List.map (fun x -> {
        Cells = [
            DatasetValue.Categorical "north"
            DatasetValue.Float(float x)
            DatasetValue.Float(2.0 + 3.0 * float x + (if x % 2 = 0 then 0.25 else -0.25))
        ]
    })

let private seed (host: Host) (datasetId: string) (xs: int list) : Async<DatasetVersionRef> = async {
    match! host.Datasets.Create("team-1", datasetId, schema, rowsFor xs, "u1", Map.empty, Versioned) with
    | Ok v ->
        return {
            ScopeId = "team-1"
            DatasetId = datasetId
            Version = v.Version
        }
    | Error e -> return failtestf "seed failed: %s" (DatasetError.describe e)
}

let private trainingXs = [ 1..8 ]
let private holdoutXs = [ 9..12 ]

/// `y` on `x`: the model that fits the data.
let private linear: Transform list = [ Fit(FitSpec.ols "y" [ "x", Col "x" ]) ]

/// `y` on `x²`: a model that fits it worse.
let private quadraticOnly: Transform list = [
    Derive("x2", Binary(Mul, Col "x", Col "x"))
    Fit(FitSpec.ols "y" [ "x2", Col "x2" ])
]

/// `y` on a host function the pipeline does not define: not exactly classified.
let private opaque: Transform list = [
    Derive("z", Call("hostModel", [ Col "x" ]))
    Fit(FitSpec.ols "y" [ "z", Col "z" ])
]

let private ok =
    function
    | Ok v -> v
    | Error e -> failtestf "expected Ok; got %A" e

let private requestFor (vintage: DatasetVersionRef) (pipeline: Transform list) : FitRequest =
    ComputeFitModelProvider.request vintage pipeline [] SubmitterClass.Human |> ok

/// Fit through the shipped envelope and register the outcome.
let private fitAndRegister (host: Host) (vintage: DatasetVersionRef) (pipeline: Transform list) = async {
    let fits = ModelFitProviderRegistry [ host.Provider :> IModelFitProvider ]

    match! ModelFitEnvelope.runFit fits host.Audit (requestFor vintage pipeline) with
    | Error e -> return failtestf "fit failed: %s" (ModelFitError.describe e)
    | Ok outcome ->
        match! host.Registry.Register("team-1", outcome, "u1", Map.empty, "") with
        | Ok artifact -> return outcome, artifact
        | Error e -> return failtestf "register failed: %s" (ModelRegistryError.describe e)
}

let private approve (host: Host) (keyHash: string) = async {
    match! host.Registry.TransitionStatus("team-1", keyHash, ModelArtifactStatus.Approved, Owner, UserId "alice") with
    | Ok artifact -> return artifact
    | Error e -> return failtestf "approval failed: %s" (ModelRegistryError.describe e)
}

let private scoreRows (host: Host) (artifact: ModelArtifact) (input: DatasetVersionRef) = async {
    let request: ScoreRequest = {
        ScopeId = "team-1"
        Artifact = artifact
        Input = input
        OutputDatasetId = "scored"
        ScoredBy = "u1"
    }

    match! host.Scorer.Score request with
    | Error e -> return failtestf "score failed: %s" (ScoreError.describe e)
    | Ok output ->
        match! DatasetStore.readAll host.Datasets output.ScopeId output.DatasetId output.Version with
        | Ok(outputSchema, rows) -> return outputSchema, rows
        | Error e -> return failtestf "scored output unreadable: %s" (DatasetError.describe e)
}

let private evaluate (host: Host) (keyHash: string) (holdout: DatasetVersionRef) = async {
    match!
        host.Runner.Evaluate {
            ScopeId = "team-1"
            ArtifactKeyHash = keyHash
            Holdout = holdout
            Plan = None
            EvaluatedBy = "u1"
        }
    with
    | Ok run -> return run
    | Error e -> return failtestf "evaluation failed: %s" (EvaluationError.describe e)
}

/// The Compute pin this repository declares, read from the central package file.
let private computePin () : string =
    let rec find (dir: DirectoryInfo) =
        match dir with
        | null -> failtest "no Directory.Packages.props above the test's directory"
        | d when File.Exists(Path.Combine(d.FullName, "Directory.Packages.props")) ->
            Path.Combine(d.FullName, "Directory.Packages.props")
        | d -> find d.Parent

    let text = File.ReadAllText(find (DirectoryInfo AppContext.BaseDirectory))
    Regex.Match(text, "<FuaranComputeVersion>([^<]+)</FuaranComputeVersion>").Groups[1].Value

/// The provider's subject for the score-provider pack: a fitted artifact and a holdout.
let private scoreSubject () : Async<IModelScoreProviderContract.Subject> = async {
    let host = freshHost ()
    let! training = seed host "training" trainingXs
    let! holdout = seed host "holdout" holdoutXs
    let! outcome, artifact = fitAndRegister host training linear

    match! DatasetStore.readAll host.Datasets holdout.ScopeId holdout.DatasetId holdout.Version with
    | Error e -> return failtestf "holdout unreadable: %s" (DatasetError.describe e)
    | Ok(holdoutSchema, rows) ->
        return {
            Provider = host.Provider :> IModelScoreProvider
            Context = {
                ScopeId = "team-1"
                CompositeKey = outcome.CompositeKey
                Artifact = outcome.ArtifactRef
                Status = artifact.Status
                Spec = None
                Annotations = Map.empty
                Input = holdout
            }
            Schema = holdoutSchema
            Rows = rows
        }
}

/// The provider's subject for the evaluation-metrics pack: the holdout scored.
let private metricsSubject () : Async<IModelEvaluationMetricsContract.Subject> = async {
    let! s = scoreSubject ()

    match! s.Provider.Predict(s.Context, s.Schema, s.Rows) with
    | Error e -> return failtestf "the holdout must score: %s" (ScoreError.describe e)
    | Ok prediction ->
        let provider = s.Provider :?> ComputeFitModelProvider

        return {
            Metrics = (provider :> IModelFitProvider).Capabilities.Metrics.Value
            DeclaredMetrics = ComputeFitModelProvider.DeclaredMetrics
            PredictionsSchema = prediction.Schema
            Predictions = prediction.Rows
            ActualsSchema = s.Schema
            Actuals = s.Rows
        }
}

let tests =
    testList "ComputeFitModelProvider — a Compute fit as a governed model artifact" [

        testCase "the spec hash is the pipeline's content address, prefixed, over the bytes the unprefixed hash reads"
        <| fun () ->
            let spec = ComputeFitModelProvider.spec linear |> ok

            Expect.isTrue
                (Regex.IsMatch(spec.SpecHash, "^sha256:[0-9a-f]{64}$"))
                "the key carries sha256: and 64 lowercase hex"

            Expect.equal
                spec.SpecHash
                ("sha256:" + IncrementalCodec.pipelineHash linear)
                "the prefixed form names the same bytes as the unprefixed pipeline hash"

            Expect.equal spec.SpecHashAlgorithm Pipeline.hashAlgorithm "the minting rule travels beside the hash"
            Expect.equal spec.Payload (Pipeline.canonicalText linear |> ok) "the payload is the canonical text"

        testCase "the provider version is the Compute pin, read from the loaded kernel"
        <| fun () ->
            let provider =
                ComputeFitModelProvider(Unchecked.defaultof<IDatasetStore>, Unchecked.defaultof<IDataObjectStore>)

            Expect.equal (provider :> IModelFitProvider).ProviderVersion (computePin ()) "the key's provider version"
            Expect.equal (provider :> IModelFitProvider).Kind "fuaran.compute.fit" "the key's provider id"

        testCaseAsync "a fit registers under the composite key with no seed, born Fitted and approvable"
        <| async {
            let host = freshHost ()
            let! training = seed host "training" trainingXs
            let! outcome, artifact = fitAndRegister host training linear

            let key = outcome.CompositeKey
            Expect.equal key.SpecHash (ComputeFitModelProvider.spec linear |> ok).SpecHash "the pipeline hash"
            Expect.equal key.DatasetVersion (DatasetVersionRef.key training) "the vintage"
            Expect.equal key.Seed ComputeFitModelProvider.NoSeed "no seed"
            Expect.equal key.ProviderId ComputeFitModelProvider.Kind "the provider"
            Expect.equal key.ProviderVersion ComputeFitModelProvider.ProviderVersion "the Compute release"
            Expect.equal artifact.Status ModelArtifactStatus.Fitted "every registered artifact is born Fitted"
            Expect.equal outcome.Diagnostics["n"] 8.0 "the summary's row count is a diagnostic"
            Expect.isGreaterThan outcome.Diagnostics["r2"] 0.99 "the line fits"

            match!
                host.Registry.TransitionStatus(
                    "team-1",
                    key.Hash,
                    ModelArtifactStatus.Approved,
                    Member,
                    UserId "mallory"
                )
            with
            | Ok _ -> failtest "a member must not approve a model"
            | Error _ -> ()

            let! approved = approve host key.Hash
            Expect.equal approved.Status ModelArtifactStatus.Approved "an Owner approves it"
        }

        testCaseAsync "a seed is refused: the fit is deterministic"
        <| async {
            let host = freshHost ()
            let! training = seed host "training" trainingXs

            let! refused =
                ComputeFitModelProvider.fitWith host.Datasets host.Artifacts {
                    requestFor training linear with
                        Seed = 7L
                }

            Expect.equal refused (Error(ComputeFitRefusal.SeedNotNone 7L)) "a seed would split one model into many keys"
        }

        testCaseAsync "a pipeline reading a host function is refused, naming the column"
        <| async {
            let host = freshHost ()
            let! training = seed host "training" trainingXs
            let! refused = ComputeFitModelProvider.fitWith host.Datasets host.Artifacts (requestFor training opaque)
            Expect.equal refused (Error(ComputeFitRefusal.NotExact "z")) "the Opaque column is named"

            let unread = [
                Derive("z", Call("hostModel", [ Col "x" ]))
                Fit(FitSpec.ols "y" [ "x", Col "x" ])
            ]

            let! refusedUnread =
                ComputeFitModelProvider.fitWith host.Datasets host.Artifacts (requestFor training unread)

            Expect.equal
                refusedUnread
                (Error(ComputeFitRefusal.NotExact "z"))
                "a host column the fit does not read would still reach the scored frame"

            let inTerm = [ Fit(FitSpec.ols "y" [ "h", Call("hostModel", [ Col "x" ]) ]) ]
            let! refusedTerm = ComputeFitModelProvider.fitWith host.Datasets host.Artifacts (requestFor training inTerm)
            Expect.equal refusedTerm (Error(ComputeFitRefusal.NotExact "h")) "a host function in a term is named"

            let fits = ModelFitProviderRegistry [ host.Provider :> IModelFitProvider ]

            match! ModelFitEnvelope.runFit fits host.Audit (requestFor training opaque) with
            | Error(ModelFitError.ProviderFailed(_, message)) ->
                Expect.stringContains message "column 'z'" "the envelope reports the refusal by name"
            | other -> failtestf "expected the provider's refusal; got %A" other
        }

        testCase "a pipeline that is not one fit, last, is refused"
        <| fun () ->
            let notAFit =
                function
                | Error(ComputeFitRefusal.NotAFit _) -> true
                | _ -> false

            Expect.isTrue (notAFit (ComputeFitModelProvider.spec [ Derive("a", Col "x") ])) "no fit step"

            Expect.isTrue
                (notAFit (ComputeFitModelProvider.spec (linear @ [ Derive("a", Col "x") ])))
                "a step after the fit"

            Expect.isTrue (notAFit (ComputeFitModelProvider.spec (linear @ linear))) "two fits"

        testCaseAsync "an unchanged refit is the stored artifact, not a second fit"
        <| async {
            let host = freshHost ()
            let! training = seed host "training" trainingXs
            let! first, _ = fitAndRegister host training linear

            // A provider over an EMPTY dataset store and the same artifact
            // store: it can only answer from the stored artifact.
            let empty =
                BlobDatasetStore.create (
                    DataObjectStore(LocalFileStorage.LocalFileStorage((TempDir.forRun "empty").Path))
                )

            let! again = ComputeFitModelProvider.fitWith empty host.Artifacts (requestFor training linear)

            Expect.equal (again |> ok) first "the refit is the stored outcome"

            match! host.Registry.Register("team-1", first, "u1", Map.empty, "") with
            | Ok replayed -> Expect.equal replayed.Version 1 "the registry replays the same key"
            | Error e -> failtestf "replay failed: %s" (ModelRegistryError.describe e)
        }

        testCaseAsync "a refit on another host reproduces the artifact, and its scores, bit for bit"
        <| async {
            let one = freshHost ()
            let other = freshHost ()
            let! trainingOne = seed one "training" trainingXs
            let! trainingOther = seed other "training" trainingXs
            let! holdoutOne = seed one "holdout" holdoutXs
            let! holdoutOther = seed other "holdout" holdoutXs
            let! a, artifactA = fitAndRegister one trainingOne linear
            let! b, artifactB = fitAndRegister other trainingOther linear

            Expect.equal a.CompositeKey b.CompositeKey "one composite key"
            Expect.equal a.ArtifactRef b.ArtifactRef "one artifact: the same content hash and length"
            let! bytesA = one.Artifacts.GetContent("team-1", a.ArtifactRef.ContentHash)
            let! bytesB = other.Artifacts.GetContent("team-1", b.ArtifactRef.ContentHash)
            Expect.equal (bytesA |> ok) (bytesB |> ok) "the same bytes"

            let! _ = approve one artifactA.CompositeKey.Hash
            let! _ = approve other artifactB.CompositeKey.Hash
            let! approvedA = one.Registry.Get("team-1", artifactA.CompositeKey.Hash)
            let! approvedB = other.Registry.Get("team-1", artifactB.CompositeKey.Hash)
            let! schemaA, scoredA = scoreRows one (approvedA |> ok) holdoutOne
            let! schemaB, scoredB = scoreRows other (approvedB |> ok) holdoutOther

            Expect.equal scoredA scoredB "the same scores"
            Expect.equal schemaA schemaB "the same scored schema"

            let predicted =
                schemaA.Columns
                |> List.findIndex (fun c -> c.Name = ComputeFitModelProvider.PredictedColumn)

            let first =
                match List.item predicted scoredA.Head.Cells with
                | DatasetValue.Float f -> f
                | other -> failtestf "expected a float prediction; got %A" other

            Expect.isLessThan (abs (first - (2.0 + 3.0 * 9.0))) 0.5 "the stored coefficients score the holdout"
        }

        testCaseAsync "a Fitted artifact is not scored under the approved-only policy"
        <| async {
            let host = freshHost ()
            let! training = seed host "training" trainingXs
            let! _, artifact = fitAndRegister host training linear

            match!
                host.Scorer.Score {
                    ScopeId = "team-1"
                    Artifact = artifact
                    Input = training
                    OutputDatasetId = "scored"
                    ScoredBy = "u1"
                }
            with
            | Error(ScoreError.NotApproved _) -> ()
            | other -> failtestf "expected NotApproved; got %A" other
        }

        testCaseAsync
            "the shipped evaluation ranks two Compute fits, and the champion-challenger gate promotes the better"
        <| async {
            let host = freshHost ()
            let! training = seed host "training" trainingXs
            let! holdout = seed host "holdout" holdoutXs
            let! _, good = fitAndRegister host training linear
            let! _, worse = fitAndRegister host training quadraticOnly
            let! goodRun = evaluate host good.CompositeKey.Hash holdout
            let! worseRun = evaluate host worse.CompositeKey.Hash holdout

            Expect.isLessThan goodRun.Metrics["mae"] worseRun.Metrics["mae"] "the line errs less on the holdout"
            Expect.equal goodRun.Metrics["n"] 4.0 "every holdout row is measured"

            let! compared =
                host.Runner.Compare {
                    ScopeId = "team-1"
                    Entrants = [ worse.CompositeKey.Hash; good.CompositeKey.Hash ]
                    Holdout = holdout
                    PrimaryMetric = "mae"
                    Direction = MetricDirection.LowerIsBetter
                    Aggregation = FoldAggregation.AggregateMetric
                    ComparedBy = "u1"
                }

            let comparison = compared |> ok

            match comparison.Result with
            | ComparisonResult.DecisiveWinner w -> Expect.equal w good.CompositeKey.Hash "the line wins"
            | other -> failtestf "expected a decisive winner; got %A" other

            let gate =
                ChampionChallengerGate.create
                    host.Registry
                    host.Runner
                    host.Audit
                    ChampionChallengerPolicy.strictImprovement

            let! _ = approve host worse.CompositeKey.Hash

            match!
                gate.PromoteChallenger("team-1", comparison.ComparisonId, good.CompositeKey.Hash, Owner, "alice")
            with
            | Ok promoted -> Expect.equal promoted.Status ModelArtifactStatus.Approved "the challenger is promoted"
            | Error e -> failtestf "promotion failed: %s" (PromotionError.describe e)
        }

        IModelScoreProviderContract.tests ComputeFitModelProvider.Kind scoreSubject
        IModelEvaluationMetricsContract.tests ComputeFitModelProvider.Kind metricsSubject
    ]