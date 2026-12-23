// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IVectorStoreErasureContract

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Audit.IDataExporter
open ToolUp.Platform.Audit.ErasurePipeline
open ToolUp.Platform.DataSubjectRequestApi
open ToolUp.Platform.Audit.DataSubjectRequestApiHandler
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose

// What erasing a data subject does to a vector store's chunks: a tombstone
// takes them out of retrieval, a hard delete purges them, another scope's are
// untouched, and a blank subject erases nothing. One case per name, so a pack
// places each where its own list wants it.

let tombstone (create: unit -> IVectorStore) =
    testCaseAsync "VectorStore Tombstone removes subject chunks from retrieval; scope-isolated"
    <| async {
        let store: IVectorStore = create ()

        let chunk (c: string) : TextChunk = { Content = c; Metadata = Map.empty }
        let vec = [| 1.0f; 0.0f |]

        do! store.Upsert (Team "1") "c1" vec (chunk "report about u1 activity")
        do! store.Upsert (Team "1") "c2" vec (chunk "unrelated content")
        do! store.Upsert (Team "2") "c3" vec (chunk "u1 in another team")

        let! preview = store.Erase(Team "1", UserId "u1", ErasurePolicy.Tombstone, true)

        match preview with
        | Result.Ok s -> Expect.equal s.RecordsAffected 1 "one chunk names the subject in scope"
        | Result.Error e -> failtestf "Expected Ok; got %A" e

        let! result = store.Erase(Team "1", UserId "u1", ErasurePolicy.Tombstone, false)

        match result with
        | Result.Ok s -> Expect.equal s.RecordsAffected 1 "one chunk tombstoned"
        | Result.Error e -> failtestf "Expected Ok; got %A" e

        let! liveT1 = store.ListChunks (Team "1") false
        let liveIds = liveT1 |> List.map fst |> Set.ofList
        Expect.isFalse (liveIds.Contains "c1") "subject chunk filtered from retrieval"
        Expect.isTrue (liveIds.Contains "c2") "unrelated chunk retained"

        let! liveT2 = store.ListChunks (Team "2") false
        Expect.isTrue (liveT2 |> List.exists (fun (cid, _) -> cid = "c3")) "other team's chunk untouched (GP4)"
    }

let hardDelete (create: unit -> IVectorStore) =
    testCaseAsync "VectorStore HardDelete purges subject chunks"
    <| async {
        let store: IVectorStore = create ()

        let chunk (c: string) : TextChunk = { Content = c; Metadata = Map.empty }
        let vec = [| 0.0f; 1.0f |]

        do! store.Upsert (Team "1") "c1" vec (chunk "secret about u1")
        do! store.Upsert (Team "1") "c2" vec (chunk "keep me")

        let! result = store.Erase(Team "1", UserId "u1", ErasurePolicy.HardDelete, false)

        match result with
        | Result.Ok s -> Expect.equal s.RecordsAffected 1 "one chunk purged"
        | Result.Error e -> failtestf "Expected Ok; got %A" e

        let! all = store.ListChunks (Team "1") true
        let ids = all |> List.map fst |> Set.ofList
        Expect.isFalse (ids.Contains "c1") "subject chunk physically purged (incl. tombstones)"
        Expect.isTrue (ids.Contains "c2") "unrelated chunk survived"
    }

let cacheFlush (create: unit -> IVectorStore) =
    testCaseAsync "VectorStore adapter flushes the embedding cache"
    <| async {
        let store: IVectorStore = create ()

        do!
            store.Upsert (Team "1") "c1" [| 1.0f |] {
                Content = "u1 data"
                Metadata = Map.empty
            }

        let cleared = ref false

        let cache =
            { new ToolUp.Platform.Infra.IEmbeddingCache.IEmbeddingCache with
                member _.TryGet _ = async { return None }
                member _.Set _ _ = async { return () }
                member _.HitRate() = async { return 0.0 }
                member _.Clear() = async { cleared.Value <- true }
            }

        let h = ToolUp.Platform.Audit.VectorStoreErasureHandler.erasureHandler store cache
        let! result = h.Erase("team-1", UserId "u1", ErasurePolicy.HardDelete)

        match result with
        | Result.Ok s -> Expect.equal s.RecordsAffected 1 "subject chunk erased via adapter"
        | Result.Error e -> failtestf "Expected Ok; got %A" e

        Expect.isTrue cleared.Value "embedding cache flushed after chunk erasure"
    }

let blankSubject (create: unit -> IVectorStore) =
    testCaseAsync "VectorStore blank subject is a no-op"
    <| async {
        let store: IVectorStore = create ()

        do!
            store.Upsert (Team "1") "c1" [| 1.0f |] {
                Content = "u1 data"
                Metadata = Map.empty
            }

        let! result = store.Erase(Team "1", UserId "  ", ErasurePolicy.HardDelete, false)

        match result with
        | Result.Ok s -> Expect.equal s.RecordsAffected 0 "blank subject affects nothing"
        | Result.Error e -> failtestf "Expected Ok; got %A" e

        let! live = store.ListChunks (Team "1") false
        Expect.isTrue (live |> List.exists (fun (cid, _) -> cid = "c1")) "nothing erased for a blank subject"
    }