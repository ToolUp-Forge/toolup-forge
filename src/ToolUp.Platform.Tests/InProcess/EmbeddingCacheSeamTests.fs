// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.EmbeddingCacheSeamTests

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IEmbeddingCache
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.Support.EmbeddingCacheComposition

// The embedding-cache seam on `RagOptions`, over a stub cache: which cache a
// deployment composes, and whether its start-up check admits more than one
// replica. The Redis companion runs the same composition live, in its own
// family's pack.

/// An `IEmbeddingCache` that is NOT `InMemoryEmbeddingCache` — structurally
/// what every cross-replica companion (`RedisEmbeddingCache` included) looks
/// like to the composition. Used so the always-on arm can prove the lift
/// without a broker; the live arm below repeats it against the real
/// companion type.
let private crossReplicaStub () =
    { new IEmbeddingCache with
        member _.TryGet _ = async { return None }
        member _.Set _ _ = async { return () }
        member _.HitRate() = async { return 0.0 }
        member _.Clear() = async { return () }
    }

let private composeSeamTests =
    testList "Phase 633 — RagOptions.withEmbeddingCache" [
        testList "the hook" [
            test "unset ⇒ the composition still builds InMemoryEmbeddingCache (GP 11)" {
                let app = newApp ()
                Expect.isNone app.EmbeddingCache "no hook composed ⇒ the field stays None"

                Expect.isTrue
                    (composedCache app :? ToolUp.RAG.InMemoryEmbeddingCache.InMemoryEmbeddingCache)
                    "the pre-633 default must survive unchanged — this is the byte-identical pin"
            }

            test "composed ⇒ the composition resolves THAT instance, not a fresh default" {
                let cache = crossReplicaStub ()
                let app = newApp () |> ToolUp.RAG.RAGCompose.RagOptions.withEmbeddingCache cache

                Expect.isTrue
                    (Object.ReferenceEquals(composedCache app, cache))
                    "withEmbeddingCache must reach composeWithRAG, not merely set a record field"
            }
        ]

        testList "hasCrossReplicaEmbeddingCache — what the lift is conditioned on" [
            test "unset ⇒ false" {
                Expect.isFalse
                    (ToolUp.RAG.RAGCompose.hasCrossReplicaEmbeddingCache (newApp ()))
                    "the default cache is process-local"
            }

            test "a cross-replica companion ⇒ true" {
                let app =
                    newApp ()
                    |> ToolUp.RAG.RAGCompose.RagOptions.withEmbeddingCache (crossReplicaStub ())

                Expect.isTrue
                    (ToolUp.RAG.RAGCompose.hasCrossReplicaEmbeddingCache app)
                    "a fleet-wide cache spans replicas"
            }

            test "InMemoryEmbeddingCache composed BY HAND ⇒ still false" {
                let app =
                    newApp ()
                    |> ToolUp.RAG.RAGCompose.RagOptions.withEmbeddingCache (
                        ToolUp.RAG.InMemoryEmbeddingCache.InMemoryEmbeddingCache() :> IEmbeddingCache
                    )

                Expect.isFalse
                    (ToolUp.RAG.RAGCompose.hasCrossReplicaEmbeddingCache app)
                    "calling the hook is not the point — removing the per-replica divergence is; an operator who wires the process-local cache by hand has changed nothing the validator warns at"
            }
        ]

        testList "513.C — the Team-mode warning is LIFTED by a cross-replica cache, not removed" [
            test "single instance ⇒ Ok (was always fine)" {
                Expect.equal
                    (validate (teamCfg 1 false) false)
                    ToolUp.Platform.ConfigValidation.Ok
                    "one replica cannot diverge from itself"
            }

            test "process-local cache + ReplicaCount = 2 ⇒ Warning (the concern still fires)" {
                match validate (teamCfg 2 false) false with
                | ToolUp.Platform.ConfigValidation.Warning msg ->
                    Expect.stringContains msg "ReplicaCount > 1" "names the multi-replica premise"

                    Expect.stringContains
                        msg
                        "withEmbeddingCache"
                        "points at the fix this phase shipped, not just the escape hatch"

                    Expect.stringContains msg "AcceptSharedEmbeddingCacheInTeamMode" "still documents the escape hatch"
                | other -> failtestf "expected Warning, got %A" other
            }

            test "cross-replica cache + ReplicaCount = 2 ⇒ Ok (the premise no longer holds)" {
                Expect.equal
                    (validate (teamCfg 2 false) true)
                    ToolUp.Platform.ConfigValidation.Ok
                    "every replica reads and writes the same entries, so there is no divergence left to warn about"
            }

            test "the escape hatch still silences it independently of the cache" {
                Expect.equal
                    (validate (teamCfg 2 true) false)
                    ToolUp.Platform.ConfigValidation.Ok
                    "AcceptSharedEmbeddingCacheInTeamMode = true is unchanged by 633"
            }

            test "end to end: compose a cross-replica cache ⇒ Team-mode preflight is silent" {
                let app =
                    newApp ()
                    |> ToolUp.RAG.RAGCompose.RagOptions.withEmbeddingCache (crossReplicaStub ())

                Expect.equal
                    (validate (teamCfg 2 false) (ToolUp.RAG.RAGCompose.hasCrossReplicaEmbeddingCache app))
                    ToolUp.Platform.ConfigValidation.Ok
                    "the acceptance criterion, driven through the same predicate composeWithRAG feeds the validator"
            }

            test "end to end: compose nothing ⇒ Team-mode preflight still warns" {
                let app = newApp ()

                match validate (teamCfg 2 false) (ToolUp.RAG.RAGCompose.hasCrossReplicaEmbeddingCache app) with
                | ToolUp.Platform.ConfigValidation.Warning _ -> ()
                | other -> failtestf "an unchanged deployment must be byte-identical to pre-633; got %A" other
            }
        ]
    ]

let tests = testList "RedisEmbeddingCache" [ composeSeamTests ]