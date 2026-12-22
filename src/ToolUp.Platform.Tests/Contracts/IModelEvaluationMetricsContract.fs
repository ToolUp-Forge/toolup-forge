// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IModelEvaluationMetricsContract

open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra

// ─── IModelEvaluationMetrics contract pack ──────────────────────────────
//
// What every provider-side metric computation promises: the same frames
// give the same metrics, every metric is a finite number under a name the
// provider declares, and a frame it cannot evaluate is refused as data.
// Forge never computes a metric itself; this pack only holds a provider to
// the shape of its answer. An implementation binds it with a subject: the
// metrics, the names it declares, and a scored holdout with its actuals.

/// The metrics under test and a holdout they evaluate.
type Subject = {
    Metrics: IModelEvaluationMetrics
    DeclaredMetrics: string list
    PredictionsSchema: DatasetSchema
    Predictions: DatasetRow list
    ActualsSchema: DatasetSchema
    Actuals: DatasetRow list
}

let private evaluate (s: Subject) =
    s.Metrics.EvaluateMetrics(s.PredictionsSchema, s.Predictions, s.ActualsSchema, s.Actuals)

/// The pack, bound to `label`'s subject.
let tests (label: string) (subject: unit -> Async<Subject>) =
    testList (sprintf "ModelEvaluation — IModelEvaluationMetrics contract (%s)" label) [

        testCaseAsync "the same frames give the same metrics"
        <| async {
            let! s = subject ()
            let! first = evaluate s
            let! second = evaluate s
            Expect.isOk first "the subject's holdout evaluates"
            Expect.equal first second "the metrics are deterministic"
        }

        testCaseAsync "every metric is finite and under a declared name"
        <| async {
            let! s = subject ()

            match! evaluate s with
            | Error reason -> failtestf "the subject's holdout must evaluate: %s" reason
            | Ok metrics ->
                Expect.isNonEmpty (Map.toList metrics) "metrics are reported"

                for KeyValue(name, value) in metrics do
                    Expect.contains s.DeclaredMetrics name (sprintf "'%s' is declared" name)
                    Expect.isTrue (System.Double.IsFinite value) (sprintf "'%s' is finite" name)
        }

        testCaseAsync "a frame with no columns is refused as data"
        <| async {
            let! s = subject ()
            let empty = { Columns = [] }
            let! result = s.Metrics.EvaluateMetrics(empty, [], empty, [])
            Expect.isError result "refused as a reason, never raised and never a metric"
        }
    ]