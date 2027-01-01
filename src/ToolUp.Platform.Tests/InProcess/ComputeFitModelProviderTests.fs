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

/// `host` with a provider that admits what `profile` does.
let private admitting (profile: ModelPipelineProfile) (host: Host) : Host = {
    host with
        Provider = ComputeFitModelProvider(host.Datasets, host.Artifacts, Some profile)
}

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

/// The schema with a nullable integer column `name` after its columns.
let private withInteger (name: string) : DatasetSchema = {
    Columns =
        schema.Columns
        @ [
            {
                Name = name
                DType = DatasetDType.Int
                Nullable = true
                Role = DatasetColumnRole.Plain
            }
        ]
}

/// The integer cell `value` names, or a null.
let private integerCell (value: int64 option) : DatasetValue =
    value |> Option.map DatasetValue.Int |> Option.defaultValue DatasetValue.Null

/// `rowsFor xs` with `values`, in turn, in the integer column `withInteger` adds.
let private rowsWith (values: int64 option list) (xs: int list) : DatasetRow list =
    rowsFor xs
    |> List.mapi (fun i r -> {
        Cells = r.Cells @ [ integerCell (List.item (i % List.length values) values) ]
    })

/// A vintage of `xs` with the integer column `name` holding `values`, in turn.
let private seedWith
    (host: Host)
    (datasetId: string)
    (name: string)
    (values: int64 option list)
    (xs: int list)
    : Async<DatasetVersionRef> =
    async {
        match!
            host.Datasets.Create("team-1", datasetId, withInteger name, rowsWith values xs, "u1", Map.empty, Versioned)
        with
        | Ok v ->
            return {
                ScopeId = "team-1"
                DatasetId = datasetId
                Version = v.Version
            }
        | Error e -> return failtestf "seed failed: %s" (DatasetError.describe e)
    }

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

/// `y` on `x` over forty resampled means of both, drawn from `seed`.
let private resampledUnder (seed: Slot<int64>) : Transform list = [
    Bootstrap {
        BootstrapSpec.create
            [
                {
                    Name = "x"
                    Fn = Mean
                    Of = "x"
                    Weight = None
                }
                {
                    Name = "y"
                    Fn = Mean
                    Of = "y"
                    Weight = None
                }
            ]
            40
            0L with
            Seed = seed
    }
    Fit(FitSpec.ols "y" [ "x", Col "x" ])
]

let private resampled (seed: int64) : Transform list = resampledUnder (Slot.Lit seed)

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

/// The compute-core pin this repository declares, read from the central package file.
let private computePin () : string =
    let rec find (dir: DirectoryInfo) =
        match dir with
        | null -> failtest "no Directory.Packages.props above the test's directory"
        | d when File.Exists(Path.Combine(d.FullName, "Directory.Packages.props")) ->
            Path.Combine(d.FullName, "Directory.Packages.props")
        | d -> find d.Parent

    let text = File.ReadAllText(find (DirectoryInfo AppContext.BaseDirectory))
    Regex.Match(text, "<FuaranCoreComputeVersion>([^<]+)</FuaranCoreComputeVersion>").Groups[1].Value

/// `outcome`'s artifact as the earlier provider stored it: the same tables in
/// the earlier format, with no support, under the key the earlier provider
/// version (the Compute release alone) minted, stored beside the current one.
/// The outcome names it.
let internal earlierFormatOf (artifacts: IDataObjectStore) (scopeId: string) (outcome: FitOutcome) = async {
    match! artifacts.GetContent(scopeId, outcome.ArtifactRef.ContentHash) with
    | Error e -> return failtestf "the artifact is unreadable: %A" e
    | Ok bytes ->
        let members =
            match Json.parse (Text.Encoding.UTF8.GetString bytes) with
            | Ok(JObj members) -> members
            | other -> failtestf "the artifact is not an object: %A" other

        let earlier =
            members
            |> List.filter (fst >> (<>) "support")
            |> List.map (fun (name, value) ->
                if name = "format" then
                    name, JStr ComputeFitModelProvider.EarlierArtifactFormat
                else
                    name, value)
            |> JObj
            |> Canonical.tryWrite Rendering.CrossHost
            |> ok
            |> Text.Encoding.UTF8.GetBytes

        let k = outcome.CompositeKey
        let release = k.ProviderVersion.Substring(0, k.ProviderVersion.IndexOf '+')

        let key =
            FitCompositeKey.compute k.SpecHash k.DatasetVersion k.Seed k.ProviderId release

        let objectId = ComputeFitModelProvider.artifactObjectId key

        match!
            artifacts.Save(
                scopeId,
                objectId,
                earlier,
                ComputeFitModelProvider.ArtifactDataType,
                ComputeFitModelProvider.Kind,
                Map [ "compositeKey", key.Hash ],
                Versioned
            )
        with
        | Error e -> return failtestf "the earlier artifact was not stored: %A" e
        | Ok _ ->
            return {
                outcome with
                    CompositeKey = key
                    ArtifactRef = {
                        ArtifactId = objectId
                        ContentHash = Security.Cryptography.SHA256.HashData earlier |> Convert.ToHexStringLower
                        ByteLength = int64 earlier.Length
                    }
            }
}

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

            Expect.equal
                (provider :> IModelFitProvider).ProviderVersion
                (computePin () + "+" + ComputeFitModelProvider.ArtifactFormat)
                "the key's provider version: the release and the artifact format"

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

        testCaseAsync "an artifact declares its support: exact bounds of a number, the levels of a category"
        <| async {
            let host = freshHost ()
            let! training = seed host "training" trainingXs
            let! outcome, _ = fitAndRegister host training linear

            let! declared = ComputeFitModelProvider.support host.Artifacts "team-1" outcome.ArtifactRef

            Expect.equal
                (declared |> ok)
                (FitSupport.Declared [
                    {
                        Input = "x"
                        Range = FitInputRange.Numeric(DatasetValue.Float 1.0, DatasetValue.Float 8.0)
                    }
                ])
                "the score reads x, which training held from 1 to 8; the target is no input"

            let grouped = [
                Derive("x2", Binary(Mul, Col "x", Col "x"))
                Fit {
                    FitSpec.ols "y" [ "x2", Col "x2" ] with
                        GroupBy = [ "region" ]
                }
            ]

            let! groupedOutcome, _ = fitAndRegister host training grouped
            let! groupedSupport = ComputeFitModelProvider.support host.Artifacts "team-1" groupedOutcome.ArtifactRef

            Expect.equal
                (groupedSupport |> ok)
                (FitSupport.Declared [
                    {
                        Input = "x"
                        Range = FitInputRange.Numeric(DatasetValue.Float 1.0, DatasetValue.Float 8.0)
                    }
                    {
                        Input = "region"
                        Range = FitInputRange.Levels [ "north" ]
                    }
                ])
                "a derived column is read through what it derives from, first; a group key is a category"
        }

        testCaseAsync "an input with no non-missing training value is refused by name"
        <| async {
            let host = freshHost ()

            let sparse: DatasetSchema = {
                Columns =
                    schema.Columns
                    @ [
                        {
                            Name = "z"
                            DType = DatasetDType.Decimal
                            Nullable = true
                            Role = DatasetColumnRole.Plain
                        }
                    ]
            }

            let rows =
                rowsFor trainingXs
                |> List.map (fun r -> {
                    Cells = r.Cells @ [ DatasetValue.Null ]
                })

            match! host.Datasets.Create("team-1", "sparse", sparse, rows, "u1", Map.empty, Versioned) with
            | Error e -> failtestf "seed failed: %s" (DatasetError.describe e)
            | Ok v ->
                let vintage: DatasetVersionRef = {
                    ScopeId = "team-1"
                    DatasetId = "sparse"
                    Version = v.Version
                }

                let reads = [ Fit(FitSpec.ols "y" [ "x", Col "x"; "z", Col "z" ]) ]
                let! refused = ComputeFitModelProvider.fitWith host.Datasets host.Artifacts (requestFor vintage reads)
                Expect.equal refused (Error(ComputeFitRefusal.NoTrainingValues "z")) "the empty input is named"

                let! unread = ComputeFitModelProvider.fitWith host.Datasets host.Artifacts (requestFor vintage linear)
                Expect.isOk unread "an empty column the score does not read is no input"
        }

        testCaseAsync "an artifact in the earlier format still loads and scores, and declares no support"
        <| async {
            let host = freshHost ()
            let! training = seed host "training" trainingXs
            let! holdout = seed host "holdout" holdoutXs
            let! current, _ = fitAndRegister host training linear
            let! earlier = earlierFormatOf host.Artifacts "team-1" current

            Expect.notEqual earlier.CompositeKey.Hash current.CompositeKey.Hash "the formats never share a key"

            let! declared = ComputeFitModelProvider.support host.Artifacts "team-1" earlier.ArtifactRef

            Expect.equal
                (declared |> ok)
                (FitSupport.Undeclared ComputeFitModelProvider.EarlierArtifactFormat)
                "a stated fact about it, never a default range"

            let! registered = host.Registry.Register("team-1", earlier, "u1", Map.empty, "")
            let! approved = approve host (registered |> ok).CompositeKey.Hash
            let! _, fromEarlier = scoreRows host approved holdout
            let! _ = approve host current.CompositeKey.Hash
            let! approvedCurrent = host.Registry.Get("team-1", current.CompositeKey.Hash)
            let! _, fromCurrent = scoreRows host (approvedCurrent |> ok) holdout

            Expect.equal fromEarlier fromCurrent "the provider's own scorer scores it, unchanged"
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

        testCaseAsync "a seeded model pipeline is refused by its seed where the provider has no profile"
        <| async {
            let host = freshHost ()
            let! training = seed host "training" trainingXs
            let request = requestFor training (resampled 7L)

            Expect.equal request.Seed 7L "a request carries the seed its pipeline states"

            let! refused = ComputeFitModelProvider.fitWith host.Datasets host.Artifacts request
            Expect.equal refused (Error(ComputeFitRefusal.SeedNotNone 7L)) "the seed, by name"

            // The pipeline states the seed whatever the request says.
            let! unstated =
                ComputeFitModelProvider.fitWith host.Datasets host.Artifacts {
                    request with
                        Seed = ComputeFitModelProvider.NoSeed
                }

            Expect.equal unstated (Error(ComputeFitRefusal.SeedNotNone 7L)) "and where the request hides it"

            let fits = ModelFitProviderRegistry [ host.Provider :> IModelFitProvider ]

            match! ModelFitEnvelope.runFit fits host.Audit request with
            | Error(ModelFitError.ProviderRefused(_, reason)) ->
                Expect.stringContains reason "seed 7 is not admitted" "the envelope reports the refusal by name"
                Expect.stringContains reason "model-pipeline profile" "and what would admit it"
            | other -> failtestf "expected the provider's refusal; got %A" other
        }

        testCaseAsync "under a profile a seeded model pipeline fits, records its seed and reproduces its bytes"
        <| async {
            let one = freshHost () |> admitting ModelPipelineProfile.bootstrapUnderAnySeed
            let other = freshHost () |> admitting ModelPipelineProfile.bootstrapUnderAnySeed
            let! trainingOne = seed one "training" trainingXs
            let! trainingOther = seed other "training" trainingXs
            let! a, artifact = fitAndRegister one trainingOne (resampled 7L)
            let! b, _ = fitAndRegister other trainingOther (resampled 7L)

            Expect.equal artifact.CompositeKey.Seed 7L "the registered model records its seed"
            Expect.equal a.Diagnostics["n"] 40.0 "the fit is over the forty replicates"
            Expect.equal b.CompositeKey a.CompositeKey "one key on both hosts"
            Expect.equal b.ArtifactRef a.ArtifactRef "and the same bytes"

            let! stored = one.Artifacts.GetContent("team-1", a.ArtifactRef.ContentHash)
            let! storedOther = other.Artifacts.GetContent("team-1", b.ArtifactRef.ContentHash)
            Expect.isGreaterThan (stored |> ok).Length 0 "the artifact is stored"
            Expect.equal (storedOther |> ok) (stored |> ok) "byte for byte"

            let! c, _ = fitAndRegister one trainingOne (resampled 8L)
            Expect.notEqual c.CompositeKey.Hash a.CompositeKey.Hash "another seed is another model"
            Expect.notEqual c.Diagnostics["sigma"] a.Diagnostics["sigma"] "and another fit"

            // Scoring asks no profile: the stored artifact was admitted when
            // it was fitted, and its step draws again over the scored rows.
            let plain = {
                one with
                    Provider = ComputeFitModelProvider(one.Datasets, one.Artifacts)
            }

            let! holdout = seed one "holdout" holdoutXs
            let! approved = approve plain a.CompositeKey.Hash
            let! _, first = scoreRows plain approved holdout
            let! _, again = scoreRows plain approved holdout
            Expect.equal first.Length 40 "a prediction per replicate of the scored rows"
            Expect.equal again first "the same for the same seed"
        }

        testCaseAsync "a profile that fixes its seeds refuses every other, by name"
        <| async {
            let host =
                freshHost () |> admitting (ModelPipelineProfile.bootstrapUnder [ 11L; 13L ])

            let profile = Some(ModelPipelineProfile.bootstrapUnder [ 11L; 13L ])
            let! training = seed host "training" trainingXs

            let fit (request: FitRequest) =
                ComputeFitModelProvider.fitUnder profile host.Datasets host.Artifacts request

            let! admitted = fit (requestFor training (resampled 11L))
            Expect.equal (admitted |> ok).CompositeKey.Seed 11L "a declared seed"

            let! refused = fit (requestFor training (resampled 7L))
            Expect.equal refused (Error(ComputeFitRefusal.SeedNotNone 7L)) "one it does not declare"

            let! crossed =
                fit {
                    requestFor training (resampled 11L) with
                        Seed = 13L
                }

            Expect.equal
                crossed
                (Error(ComputeFitRefusal.SeedNotNone 13L))
                "a key never records a seed the pipeline does not draw from"

            let! undrawn =
                fit {
                    requestFor training linear with
                        Seed = 11L
                }

            Expect.equal undrawn (Error(ComputeFitRefusal.SeedNotNone 11L)) "nor one no step draws from"

            let! plain = fit (requestFor training linear)
            Expect.equal (plain |> ok).CompositeKey.Seed ComputeFitModelProvider.NoSeed "an unseeded fit is unchanged"

            let! zero =
                ComputeFitModelProvider.fitUnder
                    (Some ModelPipelineProfile.bootstrapUnderAnySeed)
                    host.Datasets
                    host.Artifacts
                    (requestFor training (resampled 0L))

            Expect.equal zero (Error(ComputeFitRefusal.SeedNotNone 0L)) "zero spells no seed, so none states it"
        }

        testCaseAsync "a seed no key could record, and a clustering, are refused under every profile"
        <| async {
            let host = freshHost ()
            let! training = seed host "training" trainingXs

            let reasonOf (pipeline: Transform list) =
                match ComputeFitModelProvider.request training pipeline [] SubmitterClass.Human with
                | Error(ComputeFitRefusal.NotAFit reason) -> reason
                | other -> failtestf "expected the pipeline's refusal; got %A" other

            Expect.stringContains (reasonOf (resampledUnder (Slot.Param "s"))) "parameter 's'" "a seed nothing binds"

            Expect.stringContains
                (reasonOf (List.head (resampled 7L) :: resampled 7L))
                "more than one bootstrap"
                "two draws under one recorded seed"

            let clustered = [
                KMeans(KMeansSpec.create [ "x", Col "x" ] 2 7L)
                Fit(FitSpec.ols "y" [ "cluster", Col "cluster" ])
            ]

            Expect.stringContains (reasonOf clustered) "kmeans" "a cluster number means nothing on another frame"

            // A request built around `request` meets the same refusal.
            let! refused =
                ComputeFitModelProvider.fitUnder
                    (Some ModelPipelineProfile.bootstrapUnderAnySeed)
                    host.Datasets
                    host.Artifacts
                    {
                        requestFor training linear with
                            SpecRef = ComputeFitModelProvider.spec clustered |> ok
                            Seed = 7L
                    }

            match refused with
            | Error(ComputeFitRefusal.NotAFit reason) -> Expect.stringContains reason "kmeans" "by name"
            | other -> failtestf "expected the clustering's refusal; got %A" other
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
            | Error(ModelFitError.ProviderRefused(_, reason)) ->
                Expect.stringContains reason "column 'z'" "the envelope reports the refusal by name"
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

        testCaseAsync "a 64-bit integer column the pipeline adds is scored as the integers it holds"
        <| async {
            for value in Int64CellTests.values do
                let host = freshHost ()
                let! training = seed host "training" trainingXs
                let! holdout = seed host "holdout" holdoutXs

                let literal =
                    match value with
                    | Some v -> Derive("big", Lit(Cell.Int64 v))
                    | None ->
                        Derive(
                            "big",
                            Case([ Binary(Gt, Col "x", Lit(Cell.Float 1000.0)), Lit(Cell.Int64 1L) ], Lit Null)
                        )

                let! _, artifact = fitAndRegister host training (literal :: linear)
                let! approved = approve host artifact.CompositeKey.Hash
                let! outputSchema, rows = scoreRows host approved holdout

                let at = outputSchema.Columns |> List.findIndex (fun c -> c.Name = "big")
                Expect.equal (List.item at outputSchema.Columns).DType DatasetDType.Int "a dataset integer"

                let expected =
                    value |> Option.map DatasetValue.Int |> Option.defaultValue DatasetValue.Null

                for row in rows do
                    Expect.equal (List.item at row.Cells) expected "the integer, to its last digit"
        }

        testCase "a dataset integer outside 32 bits is refused by its column's name, not narrowed"
        <| fun () ->
            let integers: DatasetSchema = {
                Columns = [
                    for name, role in [ "y", DatasetColumnRole.Target; "predicted", DatasetColumnRole.Plain ] ->
                        {
                            Name = name
                            DType = DatasetDType.Int
                            Nullable = true
                            Role = role
                        }
                ]
            }

            for value in Int64CellTests.values |> List.choose id do
                let rows: DatasetRow list = [
                    {
                        Cells = [ DatasetValue.Int value; DatasetValue.Int 1L ]
                    }
                ]

                match ComputeFitModelProvider.evaluateMetricsOf integers rows integers with
                | Ok metrics -> failtestf "evaluated %d as %A" value metrics
                | Error reason -> Expect.stringContains reason "'y'" "names the column"

        testCaseAsync "an integer column the model never reads is fitted and scored, every value to its last digit"
        <| async {
            let host = freshHost ()
            let! training = seedWith host "training" "order" Int64CellTests.values trainingXs
            let! holdout = seedWith host "holdout" "order" Int64CellTests.values holdoutXs
            let! _, artifact = fitAndRegister host training linear
            let! approved = approve host artifact.CompositeKey.Hash
            let! outputSchema, rows = scoreRows host approved holdout

            let at = outputSchema.Columns |> List.findIndex (fun c -> c.Name = "order")

            Expect.equal
                (List.item at outputSchema.Columns)
                (List.last (withInteger "order").Columns)
                "the column keeps its declaration"

            Expect.equal
                (rows |> List.map (fun row -> List.item at row.Cells))
                (Int64CellTests.values |> List.map integerCell)
                "2^53 + 1, both ends of the 64-bit range and a null, each exactly"
        }

        testCaseAsync "an integer outside 32 bits in a column the model reads is refused by name, with the remedy"
        <| async {
            let reads = [
                "a term", [ Fit(FitSpec.ols "y" [ "x", Col "x"; "order", Col "order" ]) ]
                "the weights",
                [
                    Fit {
                        FitSpec.ols "y" [ "x", Col "x" ] with
                            Weights = Some "order"
                    }
                ]
                "the target", [ Fit(FitSpec.ols "order" [ "x", Col "x" ]) ]
            ]

            for label, pipeline in reads do
                let host = freshHost ()
                let! training = seedWith host "training" "order" Int64CellTests.values trainingXs

                let! refused =
                    ComputeFitModelProvider.fitWith host.Datasets host.Artifacts (requestFor training pipeline)

                Expect.equal
                    refused
                    (Error(ComputeFitRefusal.ValueOutOfRange "order"))
                    (label + ": the column is named")

                let reason = ComputeFitRefusal.describe (ComputeFitRefusal.ValueOutOfRange "order")
                Expect.stringContains reason "'order'" "the message names the column"
                Expect.stringContains reason "declare it as a decimal" "the message says the remedy"

            // The score reads the column the fit read, so it refuses the same values.
            let host = freshHost ()
            let reading = [ Fit(FitSpec.ols "y" [ "x", Col "x"; "order", Col "order" ]) ]
            let! training = seedWith host "training" "order" [ for i in 1L .. 3L -> Some i ] trainingXs
            let! holdout = seedWith host "holdout" "order" Int64CellTests.values holdoutXs
            let! outcome, _ = fitAndRegister host training reading

            match! DatasetStore.readAll host.Datasets holdout.ScopeId holdout.DatasetId holdout.Version with
            | Error e -> failtestf "holdout unreadable: %s" (DatasetError.describe e)
            | Ok(holdoutSchema, rows) ->
                let context: ScoreContext = {
                    ScopeId = "team-1"
                    CompositeKey = outcome.CompositeKey
                    Artifact = outcome.ArtifactRef
                    Status = ModelArtifactStatus.Approved
                    Spec = None
                    Annotations = Map.empty
                    Input = holdout
                }

                let! scored = ComputeFitModelProvider.predictWith host.Artifacts context holdoutSchema rows
                Expect.equal scored (Error(ComputeFitRefusal.ValueOutOfRange "order")) "the score names the column"
        }

        testCaseAsync "a step that may see a column it does not name counts every column as read"
        <| async {
            let host = freshHost ()
            let! training = seedWith host "training" "order" Int64CellTests.values trainingXs
            let! carried = ComputeFitModelProvider.fitWith host.Datasets host.Artifacts (requestFor training linear)
            Expect.isOk carried "the vintage fits where no step sees the column"

            let seeing = [
                "a step that removes duplicates", Distinct :: linear
                "a sort by a key held in a parameter", Sort [ Slot.Param "key", Asc ] :: linear
                "a rename", Project [ "x", "x"; "y", "y"; "order", "number" ] :: linear
                "a function that does not expand",
                [
                    Derive("z", Call("undefined", [ Col "x" ]))
                    Fit(FitSpec.ols "y" [ "x", Col "x"; "z", Col "z" ])
                ]
            ]

            for label, pipeline in seeing do
                let! refused =
                    ComputeFitModelProvider.fitWith host.Datasets host.Artifacts (requestFor training pipeline)

                Expect.equal refused (Error(ComputeFitRefusal.ValueOutOfRange "order")) label
        }

        testCaseAsync "a derive that only overwrites an integer column's name does not read it"
        <| async {
            let host = freshHost ()
            let! training = seedWith host "training" "order" Int64CellTests.values trainingXs
            let overwrite = Derive("order", Lit(Cell.Float 1.0)) :: linear
            let! fitted = ComputeFitModelProvider.fitWith host.Datasets host.Artifacts (requestFor training overwrite)
            Expect.isOk fitted "the derive replaces the column it never read"

            // A window may not take an input column's name: the kernel's own
            // refusal, over the column carried, not the column's range.
            let window =
                Window {
                    PartitionBy = []
                    OrderBy = [ "x", Asc ]
                    Fn = RowNumber
                    Of = "x"
                    As = "order"
                }
                :: linear

            match! ComputeFitModelProvider.fitWith host.Datasets host.Artifacts (requestFor training window) with
            | Error(ComputeFitRefusal.EvaluationFailed reason) ->
                Expect.stringContains reason "'order'" "the kernel names the column the window would take"
            | other -> failtestf "expected the kernel's refusal; got %A" other
        }

        testCaseAsync
            "a fit that succeeded before stores the same bytes under the same key beside a small integer column"
        <| async {
            let host = freshHost ()
            let! training = seedWith host "training" "small" [ for i in 1L .. 8L -> Some i ] trainingXs
            let! plain = seed host "plain" trainingXs
            let! outcome, _ = fitAndRegister host training linear
            let! without, _ = fitAndRegister host plain linear

            // Recorded on the provider before integer columns it does not read
            // were carried as 64 bits, under the Compute release named here. A
            // Compute release re-keys every fit, so the key is held at the
            // release it was recorded under.
            let recordedRelease = "0.53.0"

            let recordedContent =
                "806ad362b5609a25433dde1060ed6455eaecf8984c9d7122cbb709d50942d974"

            let recordedLength = 1827L
            let recordedKey = "f648b4ebe89376520859a82d207205900384a8fa3dc7852295d9506b3a7d1d6c"

            let k = outcome.CompositeKey

            let underRecorded =
                FitCompositeKey.compute
                    k.SpecHash
                    k.DatasetVersion
                    k.Seed
                    k.ProviderId
                    (recordedRelease + "+" + ComputeFitModelProvider.ArtifactFormat)

            Expect.equal outcome.ArtifactRef.ContentHash recordedContent "the stored bytes are the recorded bytes"
            Expect.equal outcome.ArtifactRef.ByteLength recordedLength "of the recorded length"
            Expect.equal underRecorded.Hash recordedKey "under the recorded key, at the recorded release"
            Expect.equal k.ProviderVersion ComputeFitModelProvider.ProviderVersion "and at the loaded release"
            Expect.equal outcome.ArtifactRef.ContentHash without.ArtifactRef.ContentHash "the column adds no byte"
        }

        IModelScoreProviderContract.tests ComputeFitModelProvider.Kind scoreSubject
        IModelEvaluationMetricsContract.tests ComputeFitModelProvider.Kind metricsSubject
    ]