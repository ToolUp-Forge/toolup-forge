// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IModelScoreProviderContract

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.ModelProviders.Reference

// ─── IModelScoreProvider contract pack ──────────────────────────────────
//
// What every score provider promises, whatever its arithmetic: a stable
// identity, a deterministic `Predict`, rows that fit the schema it states,
// and a refusal as data. An implementation binds the pack with a subject: a
// provider and an artifact it can score, over an input frame it accepts.

/// A provider under test, an artifact it can score and an input it accepts.
type Subject = {
    Provider: IModelScoreProvider
    Context: ScoreContext
    Schema: DatasetSchema
    Rows: DatasetRow list
}

let private t0 = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)

/// The reference provider's subject: any artifact of its kind, a small panel.
let referenceSubject () : Async<Subject> = async {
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

let private predictions (subject: Subject) =
    match Async.RunSynchronously(subject.Provider.Predict(subject.Context, subject.Schema, subject.Rows)) with
    | Ok prediction -> prediction
    | Error e -> failtestf "the subject's input must score: %s" (ScoreError.describe e)

/// The pack, bound to `label`'s subject.
let tests (label: string) (subject: unit -> Async<Subject>) =
    testList (sprintf "ModelScore — IModelScoreProvider contract (%s)" label) [

        testCaseAsync "the provider states a kind and a version, the same on every read"
        <| async {
            let! s = subject ()
            Expect.isNotEmpty s.Provider.Kind "a kind"
            Expect.isNotEmpty s.Provider.ProviderVersion "a version"
            Expect.equal s.Provider.Kind s.Provider.Kind "a stable kind"
            Expect.equal (s.Provider.RequiredInputColumns()) (s.Provider.RequiredInputColumns()) "a stable requirement"
        }

        testCaseAsync "every column the provider requires is one the subject's input carries"
        <| async {
            let! s = subject ()
            let carried = s.Schema.Columns |> List.map _.Name |> Set.ofList

            for column in s.Provider.RequiredInputColumns() do
                Expect.isTrue (carried.Contains column) (sprintf "the input carries '%s'" column)
        }

        testCaseAsync "the same artifact and input score to the same predictions"
        <| async {
            let! s = subject ()
            Expect.equal (predictions s) (predictions s) "Predict is deterministic"
        }

        testCaseAsync "every predicted row fits the schema the prediction states"
        <| async {
            let! s = subject ()
            let p = predictions s
            Expect.isNonEmpty p.Rows "the input's rows are scored"

            for row in p.Rows do
                match DatasetSchema.validateRow p.Schema row with
                | Ok() -> ()
                | Error reason -> failtestf "a predicted row does not fit its schema: %s" reason
        }

        testCaseAsync "an input carrying none of the columns the model reads is refused as data"
        <| async {
            let! s = subject ()
            let rows = s.Rows |> List.map (fun _ -> { Cells = [] })
            let! result = s.Provider.Predict(s.Context, { Columns = [] }, rows)
            Expect.isError result "refused as a typed score error, never raised and never scored"
        }
    ]