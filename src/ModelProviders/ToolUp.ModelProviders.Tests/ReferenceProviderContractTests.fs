// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.ModelProviders.Tests.ReferenceProviderContractTests

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.ModelProviders.Reference
open ToolUp.Platform.Tests.Contracts

// The reference provider, held to the scoring and the evaluation-metrics
// contracts. The Platform pack binds the same two for the compute-backed
// provider it ships.

let private t0 = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)

let private column name dtype role : DatasetColumn = {
    Name = name
    DType = dtype
    Nullable = false
    Role = role
}

/// The reference provider's subject: a scored frame with a float target.
let private metricsSubject () : Async<IModelEvaluationMetricsContract.Subject> = async {
    let metrics =
        match (ReferenceModelFitProvider.create ()).Capabilities.Metrics with
        | Some m -> m
        | None -> failtest "the reference provider declares its metrics"

    let predictionsSchema = {
        Columns = [
            column "region" DatasetDType.Categorical DatasetColumnRole.PanelUnit
            column ReferenceModelScoreProvider.PredictionColumn DatasetDType.Float DatasetColumnRole.Target
        ]
    }

    let actualsSchema = {
        Columns = [
            column "region" DatasetDType.Categorical DatasetColumnRole.PanelUnit
            column "sales" DatasetDType.Float DatasetColumnRole.Target
        ]
    }

    let rows values =
        values
        |> List.map (fun (v: float) -> {
            Cells = [ DatasetValue.Categorical "north"; DatasetValue.Float v ]
        })

    return {
        Metrics = metrics
        DeclaredMetrics = ReferenceModelFitProvider.DeclaredMetrics
        PredictionsSchema = predictionsSchema
        Predictions = rows [ 0.25; 0.5; 0.75 ]
        ActualsSchema = actualsSchema
        Actuals = rows [ 1.0; 2.0; 3.0 ]
    }
}

/// The reference provider's subject: any artifact of its kind, a small panel.
let private scoreSubject () : Async<IModelScoreProviderContract.Subject> = async {
    let key =
        FitCompositeKey.compute "spec-hash-x" "team-1/input@v1" 42L ReferenceModelScoreProvider.Kind "1.0.0"

    let schema = {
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
        ]
    }

    return {
        Provider = ReferenceModelScoreProvider.createRequiring [ "spend" ]
        Context = {
            ScopeId = "team-1"
            CompositeKey = key
            Artifact = {
                ArtifactId = key.Hash
                ContentHash = "content-hash-abc"
                ByteLength = 16L
            }
            Status = ModelArtifactStatus.Approved
            Spec = None
            Annotations = Map.empty
            Input = {
                ScopeId = "team-1"
                DatasetId = "input"
                Version = 1
            }
        }
        Schema = schema
        Rows = [
            for i in 0..2 ->
                {
                    Cells = [
                        DatasetValue.Categorical "north"
                        DatasetValue.Timestamp(t0.AddDays(7.0 * float i))
                        DatasetValue.Float(100.0 + float i)
                    ]
                }
        ]
    }
}

let scoreTests = IModelScoreProviderContract.tests "reference" scoreSubject

let metricsTests = IModelEvaluationMetricsContract.tests "reference" metricsSubject