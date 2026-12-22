// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.ScopedSnapshotStoreContract

open System
open System.Collections.Concurrent
open System.Collections.Generic
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Infra.ISparseIndex
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Testing

// What the one snapshot base means for a store built on it: the constructor
// does no I/O, a corrupt snapshot under `Refuse` refuses with the one exception
// and reports to the same observers, under `StartEmpty` it starts empty and says
// so, and a snapshot written before the base still loads. The in-process stores
// bind it in the Platform pack, and a companion store in its own family's.

/// An `IBlobStorage` over an in-memory one that counts every operation and
/// can make a blob unreadable: while a name is poisoned, `Download` fails
/// while `Exists` still reports the blob.
type ProbeStorage() =
    let inner = InMemoryBlobStorage() :> IBlobStorage
    let calls = ConcurrentQueue<string * string>()
    let poisoned = ConcurrentDictionary<string, byte>()

    member _.Calls = List.ofSeq calls

    member _.CallsOf(op: string) =
        calls |> Seq.filter (fun (o, _) -> o = op) |> Seq.length

    member _.Poison(blobName: string) = poisoned[blobName] <- 0uy
    member _.Heal(blobName: string) = poisoned.TryRemove blobName |> ignore

    member _.Put(blobName: string, bytes: byte[]) =
        inner.Upload("_rag", blobName, bytes) |> Async.RunSynchronously |> ignore

    member _.Get(blobName: string) =
        match inner.Download("_rag", blobName) |> Async.RunSynchronously with
        | Ok bytes -> Some(Text.Encoding.UTF8.GetString bytes)
        | Error _ -> None

    interface IBlobStorage with
        member _.CanComposeFrom = false
        member _.ComposeFrom(c, t, s) = inner.ComposeFrom(c, t, s)

        member _.Upload(container, blobName, content) =
            calls.Enqueue("Upload", blobName)
            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) =
            calls.Enqueue("Download", blobName)

            if poisoned.ContainsKey blobName then
                async { return Error "simulated read fault" }
            else
                inner.Download(container, blobName)

        member _.Delete(container, blobName) =
            calls.Enqueue("Delete", blobName)
            inner.Delete(container, blobName)

        member _.List(container, prefix) =
            calls.Enqueue("List", prefix)
            inner.List(container, prefix)

        member _.Exists(container, blobName) =
            calls.Enqueue("Exists", blobName)
            inner.Exists(container, blobName)

        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)

type RecordingChannel() =
    let published = ConcurrentQueue<string * Notification>()
    member _.Published = List.ofSeq published

    interface INotificationChannel with
        member _.Publish(scopeId, notification) = async { published.Enqueue(scopeId, notification) }
        member _.Subscribe(_, _) = async { return Guid.NewGuid() }
        member _.Unsubscribe(_) = async { return () }

/// The observers a corrupt load reports to, and what each saw.
type Observers() =
    member val Telemetry = ToolUp.RAG.RagTelemetry.RollingRagTelemetry()
    member val Audit = TestAuditLog()
    member val Channel = RecordingChannel()

    member this.Handling(policy: CorruptPolicy) : CorruptionHandling = {
        Policy = policy
        Telemetry = Some(this.Telemetry :> ToolUp.Platform.Infra.IRagTelemetry.IRagTelemetry)
        AuditLog = this.Audit :> IAuditLog
        Notifications = Some(this.Channel :> INotificationChannel)
    }

    member this.LoadErrors =
        let telemetry = this.Telemetry :> ToolUp.Platform.Infra.IRagTelemetry.IRagTelemetry
        (telemetry.Snapshot() |> Async.RunSynchronously).IndexLoadErrors

    member this.LoadFailedRows =
        this.Audit.Events
        |> List.choose (fun audit ->
            match audit with
            | KnowledgeIndexLoadFailed payload -> Some payload
            | _ -> None)

    member this.SystemErrors =
        this.Channel.Published
        |> List.filter (fun (_, n) ->
            match n with
            | Notification.SystemMessage(SystemMessageLevel.Error, _) -> true
            | _ -> false)

let freshTeam () = Team(Guid.NewGuid().ToString "N")

let garbage = Text.Encoding.UTF8.GetBytes "{ this is not a snapshot"

let refusal (outcome: Choice<'a, exn>) =
    match outcome with
    | Choice2Of2(:? RagScopeSnapshotUnreadableException as ex) -> Some ex
    | _ -> None

type StoreUnderTest = {
    Name: string
    FileName: string
    Build: IBlobStorage -> CorruptionHandling -> IDisposable
    Mutate: IDisposable -> VectorScope -> Async<unit>
    Search: IDisposable -> VectorScope -> Async<int>
}

let vector: float32 array = [| 1.0f; 0.0f; 0.0f |]

let chunk: TextChunk = {
    Content = "hello corrupt world"
    Metadata = Map.empty
}

/// The corruption and constructor cases for one store.
let cases (store: StoreUnderTest) : Test list = [
    testCase $"{store.Name}: the constructor does no I/O" (fun () ->
        let storage = ProbeStorage()
        let observers = Observers()
        use _ = store.Build storage (observers.Handling CorruptPolicy.StartEmpty)
        Expect.isEmpty storage.Calls "constructing the store must not touch its storage")

    testAsync $"{store.Name}: a corrupt snapshot under Refuse refuses with the one exception and reports" {
        let storage = ProbeStorage()
        let scope = freshTeam ()
        storage.Put($"_rag/{VectorScope.key scope}/{store.FileName}", garbage)
        let observers = Observers()
        use built = store.Build storage (observers.Handling CorruptPolicy.Refuse)

        let! mutated = store.Mutate built scope |> Async.Catch

        match refusal mutated with
        | Some ex ->
            Expect.equal ex.Fault SnapshotFault.Corrupt "the refusal is the corrupt fault"
            Expect.equal ex.ScopeKey (VectorScope.key scope) "it names the scope"
        | None -> failtestf "a corrupt snapshot under Refuse must refuse a mutation, not %A" mutated

        let! searched = store.Search built scope |> Async.Catch
        Expect.isSome (refusal searched) "and a search"

        Expect.equal observers.LoadErrors 1 "the telemetry counter moved once"

        match observers.LoadFailedRows with
        | [ row ] ->
            Expect.equal row.ScopeKey (VectorScope.key scope) "the audit row names the scope"
            Expect.equal row.BlobLocation $"_rag/{VectorScope.key scope}/{store.FileName}" "and the blob"
            Expect.equal row.Bytes garbage.Length "and its size"
        | rows -> failtestf "expected one KnowledgeIndexLoadFailed row, got %A" rows

        Expect.equal observers.SystemErrors.Length 1 "one Error system message"
        let canonical = $"_rag/{VectorScope.key scope}/{store.FileName}"

        let uploads =
            storage.Calls |> List.filter (fun (op, _) -> op = "Upload") |> List.map snd

        Expect.isFalse (List.contains canonical uploads) "nothing was written over the corrupt blob"

        Expect.isTrue
            (uploads |> List.exists (fun name -> name.StartsWith(canonical + ".corrupt-")))
            "the document store copied the corrupt bytes aside"

        Expect.equal
            (storage.Get canonical)
            (Some(Text.Encoding.UTF8.GetString garbage))
            "the canonical blob still holds the corrupt bytes for an operator to repair"
    }

    testAsync $"{store.Name}: a corrupt snapshot under StartEmpty starts empty and records that it did" {
        let storage = ProbeStorage()
        let scope = freshTeam ()
        storage.Put($"_rag/{VectorScope.key scope}/{store.FileName}", garbage)
        let observers = Observers()
        use built = store.Build storage (observers.Handling CorruptPolicy.StartEmpty)
        let! hits = store.Search built scope
        Expect.equal hits 0 "the scope starts empty"
        Expect.equal observers.LoadErrors 1 "the telemetry counter moved"
        Expect.equal observers.LoadFailedRows.Length 1 "the audit row was written"
        Expect.equal observers.SystemErrors.Length 1 "the system message was published"
    }
]

/// A snapshot in the shape `name` wrote before the base still loads.
let loadsLegacySnapshot
    (name: string)
    (fileName: string)
    (json: string)
    (search: IBlobStorage -> VectorScope -> Async<string list>)
    =
    testAsync $"{name} loads its pre-move snapshot" {
        let storage = InMemoryBlobStorage() :> IBlobStorage
        let scope = freshTeam ()

        let bytes =
            Text.Encoding.UTF8.GetBytes(json.Replace("{scope}", VectorScope.key scope))

        let! _ = storage.Upload("_rag", $"_rag/{VectorScope.key scope}/{fileName}", bytes)
        let! ids = search storage scope
        Expect.equal ids [ "c1" ] "the persisted chunk is found"
    }