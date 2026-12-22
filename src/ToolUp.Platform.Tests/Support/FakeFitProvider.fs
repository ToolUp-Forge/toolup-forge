// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Support.FakeFitProvider

open ToolUp.Platform
open ToolUp.Platform.Infra

// A model-fit provider with no model behind it: every fit succeeds with an empty
// artifact. It is what a core case composes when it asks about the job, the
// budget or the handler around a fit, and nothing about the fit's numbers.

[<Literal>]
let Kind = "fake-fit"

[<Literal>]
let private Version = "1.0.0"

let create () : IModelFitProvider =
    { new IModelFitProvider with
        member _.Kind = Kind
        member _.ProviderVersion = Version
        member _.DeclareGates() = []
        member _.Capabilities = ModelFitProviderCapabilities.none

        member _.Fit request = async {
            let key =
                FitCompositeKey.compute
                    request.SpecRef.SpecHash
                    request.DatasetVersion.DatasetId
                    request.Seed
                    Kind
                    Version

            return {
                CompositeKey = key
                ArtifactRef = {
                    ArtifactId = key.Hash
                    ContentHash = "empty"
                    ByteLength = 0L
                }
                Diagnostics = Map.empty
                DiagnosticUnits = Map.empty
                GateVerdicts = []
                DurationMs = 0L
                CostUnits = 0.0
            }
        }
    }