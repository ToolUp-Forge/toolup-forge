// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Support.EmbeddingCacheComposition

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IEmbeddingCache
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Compose

// A RAG composition with nothing behind it, for the cases that ask which
// embedding cache a deployment ends up with, and what the start-up check says
// about it.

let stubFactory =
    { new ToolUp.AI.IAIProviderFactory with
        member _.Available = []
        member _.PlatformDescriptors = []
        member _.PlatformDescriptor = None

        member _.Resolve _ = async { return Error ToolUp.AI.NoProviderConfigured }

        member _.TryResolveByLabel(_, _) = async { return Error ToolUp.AI.NoProviderConfigured }

        member _.BuildPlatform(_, _, _) = None
    }

let stubProfile =
    { new ToolUp.Platform.Providers.IProviderProfile with
        member _.Get _ = async { return None }
        member _.Set(_, _) = async { return Ok() }
        member _.Clear _ = async { return () }
        member _.ResolveEntry(_, _, _) = async { return None }
        member _.SetEntryHealth(_, _, _) = async { return Ok() }
    }

let stubEmbedder =
    { new IEmbeddingProvider with
        member _.GenerateEmbedding _ = async { return Array.zeroCreate 8 }

        member _.GenerateEmbeddings texts = async {
            return texts |> Seq.map (fun _ -> Array.zeroCreate<float32> 8) |> Seq.toArray
        }

        member _.ProviderId = "stub"
        member _.ModelId = "stub-model"
        member _.Dimensions = 8
    }

let newApp () =
    ToolUp.RAG.RAGCompose.RagOptions.create stubFactory stubProfile stubEmbedder

/// Resolve the `IEmbeddingCache` the composition actually registered —
/// the only evidence that the hook reaches `composeWithRAG` rather than
/// merely landing in the record.
let composedCache (app: ToolUp.RAG.RAGCompose.RagOptions) : IEmbeddingCache =
    let composed =
        ToolUp.Platform.Compose.ServerApp.empty |> ToolUp.RAG.RAGCompose.withRAG app

    let services =
        Microsoft.Extensions.DependencyInjection.ServiceCollection()
        :> Microsoft.Extensions.DependencyInjection.IServiceCollection

    let services =
        ToolUp.Platform.Tests.Support.TestSubstrate.applyServiceConfig composed services

    let provider =
        Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider
            services

    provider.GetService typeof<IEmbeddingCache> :?> IEmbeddingCache

let teamCfg (replicaCount: int) (accepted: bool) : ToolUp.Platform.ServerConfig = {
    ToolUp.Platform.ServerConfig.defaults with
        Surfaces = [ ToolUp.Platform.SurfaceProfile.team ]
        MultiInstance = {
            ToolUp.Platform.ServerConfig.defaults.MultiInstance with
                ReplicaCount = replicaCount
        }
        RiskAcknowledgements = {
            ToolUp.Platform.ServerConfig.defaults.RiskAcknowledgements with
                AcceptSharedEmbeddingCacheInTeamMode = accepted
        }
}

let validate
    (config: ToolUp.Platform.ServerConfig)
    (crossReplicaCache: bool)
    : ToolUp.Platform.ConfigValidation.ValidationResult =
    let v =
        ToolUp.RAG.RagConfigValidator.teamModeSharedEmbeddingCacheValidator (config, crossReplicaCache)

    v.Validate() |> Async.RunSynchronously