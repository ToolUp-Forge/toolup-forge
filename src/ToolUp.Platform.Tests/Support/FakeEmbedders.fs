// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Support.FakeEmbedders

open System.Collections.Concurrent
open ToolUp.Platform
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra
open ToolUp.Platform.VectorKnowledgeTypes

// Embedders that accumulate state from what they embed, for a core case that
// asks what happens to that state. No shipped provider is needed: what the core
// reads is the capability, not the vectors.

/// An embedder with one vocabulary for every caller: a text's vector moves as
/// more text is embedded, so a vocabulary somebody dropped is visible.
type VocabularyEmbedder(modelId: string) =
    let seen = ConcurrentDictionary<string, int>()

    /// The number of distinct words embedded so far.
    member _.Words = seen.Count

    interface IEmbeddingProvider with
        member _.GenerateEmbedding text = async {
            let words = text.Split ' '
            let known = words |> Array.sumBy (fun w -> seen.GetOrAdd(w, 0))

            for w in words do
                seen.AddOrUpdate(w, 1, (fun _ n -> min 1 (n + 1))) |> ignore

            return [| float32 words.Length; float32 known; float32 seen.Count |]
        }

        member this.GenerateEmbeddings texts =
            batchedFallback (this :> IEmbeddingProvider).GenerateEmbedding texts

        member _.Dimensions = 3
        member _.ProviderId = "fake"
        member _.ModelId = modelId

/// A family of `VocabularyEmbedder`s, one per scope: the scope-keyed capability
/// with nothing behind it.
type ScopedVocabularyEmbedders() =
    let scopes = ConcurrentDictionary<VectorScope, IEmbeddingProvider>()

    let forScope scope =
        scopes.GetOrAdd(scope, fun s -> VocabularyEmbedder(sprintf "fake-vocabulary#%A" s) :> IEmbeddingProvider)

    /// The scopes that hold a vocabulary.
    member _.KnownScopes = scopes.Keys |> Set.ofSeq
    member _.For scope = forScope scope

    interface IEmbeddingProvider with
        member _.GenerateEmbedding text =
            (forScope VectorScope.Deployment).GenerateEmbedding text

        member _.GenerateEmbeddings texts =
            (forScope VectorScope.Deployment).GenerateEmbeddings texts

        member _.Dimensions = 3
        member _.ProviderId = "fake"
        member _.ModelId = "fake-vocabulary"

    interface IScopedEmbeddingProviderFactory with
        member _.For scope = forScope scope
        member _.ResetScope scope = async { scopes.TryRemove scope |> ignore }