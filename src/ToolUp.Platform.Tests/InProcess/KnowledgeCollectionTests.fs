module ToolUp.Platform.Tests.InProcess.KnowledgeCollectionTests

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading
open Expecto
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.RAG.IngestionTypes
open ToolUp.RAG.RetrievalAdmission
open ToolUp.KnowledgeBase.Server.KnowledgeCollections
open SharedTypes
open KnowledgeBase.ServerIndexStorage
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Testing

// ─── Declared knowledge collections ──────────────────────────────────
//
// A collection's declared files are verified when the application is
// composed and ingested once at start under the collection's tag; the
// retrieval admission then answers a caller only from the collections its
// audience admits, and a deployment declaring none retrieves as before.

let private hashOf (bytes: byte[]) =
    "sha256:" + Convert.ToHexString(SHA256.HashData bytes).ToLowerInvariant()

let private policyText =
    "# Trading policy\n\nPositions above the desk limit need a second signature.\n"

/// A directory standing for the application's base directory, holding one policy file.
let private withPolicyFile (body: string -> string -> unit) =
    use dir = TempDir.create "collections"
    let bytes = Encoding.UTF8.GetBytes policyText
    File.WriteAllBytes(Path.Combine(dir.Sub "knowledge", "trading.md"), bytes)
    body dir.Path (hashOf bytes)

/// The policy as plain text, a format the default extractors read into chunks.
let private withExtractablePolicyFile (body: string -> string -> unit) =
    use dir = TempDir.create "collections"
    let bytes = Encoding.UTF8.GetBytes policyText
    File.WriteAllBytes(Path.Combine(dir.Sub "knowledge", "trading.txt"), bytes)
    body dir.Path (hashOf bytes)

let private policies (hash: string) : KnowledgeCollection = {
    Id = "policies"
    DisplayName = "Trading policies"
    Description = "The firm's trading policies, as approved."
    Sources = [
        KnowledgeCollectionSource.Files [
            {
                Source = "knowledge/trading.md"
                ContentHash = hash
            }
        ]
    ]
    Audience = KnowledgeCollectionAudience.Scope [ "analyst" ]
}

let private teamDocuments: KnowledgeCollection = {
    Id = "team-documents"
    DisplayName = "Team documents"
    Description = "What the team has uploaded."
    Sources = [ KnowledgeCollectionSource.Uploads "team-documents" ]
    Audience = KnowledgeCollectionAudience.Authenticated
}

let private noNotifications =
    { new INotificationChannel with
        member _.Publish(_, _) = async.Return()

        member _.Subscribe(_, _) =
            async.Return Unchecked.defaultof<NotificationSubscriptionId>

        member _.Unsubscribe _ = async.Return()
    }

/// One start: a container over `storage` with the collections registered,
/// whose hosted services are started as the host starts them.
let private start (storage: IBlobStorage) (set: KnowledgeCollectionSet) =
    let services = ServiceCollection()
    services.AddSingleton<IBlobStorage>(storage) |> ignore
    services.AddSingleton<INotificationChannel>(noNotifications) |> ignore
    services.AddSingleton<IngestionQueue>(IngestionQueue()) |> ignore
    register set services |> ignore
    use provider = services.BuildServiceProvider()

    for hosted in provider.GetServices<IHostedService>() do
        hosted.StartAsync(CancellationToken.None).GetAwaiter().GetResult()

let private deploymentDocuments (storage: IBlobStorage) =
    match
        loadIndex storage KnowledgeCollection.deploymentScope.Container
        |> Async.RunSynchronously
    with
    | Ok documents -> documents
    | Error error -> failwithf "the deployment index did not read: %s" (IndexReadError.describe error)

let private caller (roles: string list) : AccessContext = {
    AccessContext.ofSubject ModulePermissions.none (AuthenticatedUser "reader-1") with
        TokenRoles = roles
}

let private anonymous: AccessContext =
    AccessContext.ofSubject ModulePermissions.none (AnonymousSession "session-1")

let private chunk (id: string) (scope: VectorScope) (metadata: (string * string) list) : VectorMatch = {
    ChunkId = id
    Content = id
    Score = 0.5
    Scope = scope
    Metadata = Map.ofList metadata
}

let private policyChunk =
    chunk "policy:chunk:0" Deployment [ KnowledgeTags.metadataKey (KnowledgeCollection.tagOf "policies"), "true" ]

let private untaggedDeploymentChunk = chunk "loose:chunk:0" Deployment []
let private ownChunk = chunk "own:chunk:0" (User "reader-1") []
let private platformChunk = chunk "platform:chunk:0" Platform []

let private factMatch =
    chunk "fact:0" Deployment [ ChunkMetadata.OriginKey, ChunkOrigin.toMetadataValue Fact ]

let private allMatches = [ policyChunk; untaggedDeploymentChunk; ownChunk; platformChunk; factMatch ]

/// A pipeline that returns `matches` for every query, as a scored pipeline.
let private fixedPipeline (matches: VectorMatch list) =
    { new IRetrievalPipeline with
        member _.Retrieve _ _ = async.Return matches
        member _.Index _ _ _ = async.Return()
        member _.DeleteByScope _ = async.Return()
      interface IScoredRetrievalPipeline with
          member _.RetrieveScored _ _ =
              async.Return(ScoredPool.ofMatches RetrievalScoreSpace.Cosine matches)
    }

let private request =
    RetrievalRequest.create "desk limit" [ Platform; Deployment; User "reader-1" ] 5 Interleaved

let private ids (matches: VectorMatch list) = matches |> List.map _.ChunkId

let private refusalOf (action: unit -> unit) : string =
    try
        action ()
        failwith "the collections were not refused"
    with :? KnowledgeCollectionRefusedException as refused ->
        refused.Message

let tests =
    testList "Declared knowledge collections" [
        test "a matching file ingests once across two starts" {
            withPolicyFile (fun dir hash ->
                let collections = [ policies hash; teamDocuments ]

                let set = {
                    Collections = collections
                    Files = KnowledgeCollection.verify dir collections
                }

                let storage = InMemoryBlobStorage() :> IBlobStorage
                start storage set
                let afterFirst = deploymentDocuments storage
                start storage set
                let afterSecond = deploymentDocuments storage

                Expect.hasLength afterFirst 1 "the first start ingests the one declared file"

                Expect.equal
                    (afterSecond |> List.map _.Id)
                    (afterFirst |> List.map _.Id)
                    "the second start ingests nothing"

                let doc = List.exactlyOne afterSecond
                Expect.contains doc.Tags "collection-policies" "the document carries its collection's tag"

                Expect.equal
                    (doc.ContentHash |> Option.map (fun h -> "sha256:" + h))
                    (Some hash)
                    "keyed by its content hash")
        }

        test "a second start reports the file already ingested" {
            withPolicyFile (fun dir hash ->
                let collections = [ policies hash ]
                let files = KnowledgeCollection.verify dir collections
                let storage = InMemoryBlobStorage() :> IBlobStorage

                start storage {
                    Collections = collections
                    Files = files
                }

                let services = ServiceCollection()
                services.AddSingleton<IBlobStorage>(storage) |> ignore
                services.AddSingleton<INotificationChannel>(noNotifications) |> ignore
                services.AddSingleton<IngestionQueue>(IngestionQueue()) |> ignore
                use provider = services.BuildServiceProvider()

                let deps =
                    KnowledgeBase.ServerApiDeps.KnowledgeApiDeps.resolveFrom
                        provider
                        ResolvedScope.anonymous
                        (Some KnowledgeCollection.deploymentScope)
                        KnowledgeCollection.IngestingPrincipal

                match KnowledgeCollection.ingest deps files |> Async.RunSynchronously with
                | [ AlreadyIngested("policies", "knowledge/trading.md", _) ] -> ()
                | other -> failtestf "expected the file already ingested, got %A" other)
        }

        // The upload's own extraction and any later re-tag are two ingestion
        // jobs over the same chunk ids, and whichever is indexed last wins.
        // Nothing drains the queue here, so every job either path enqueues
        // is read back, whatever order they were enqueued in.
        test "a first ingestion enqueues one job, and every chunk in it carries the collection tag" {
            withExtractablePolicyFile (fun dir hash ->
                let collections = [
                    {
                        policies hash with
                            Sources = [
                                KnowledgeCollectionSource.Files [
                                    {
                                        Source = "knowledge/trading.txt"
                                        ContentHash = hash
                                    }
                                ]
                            ]
                    }
                ]

                let files = KnowledgeCollection.verify dir collections
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let queue = IngestionQueue()
                let services = ServiceCollection()
                services.AddSingleton<IBlobStorage>(storage) |> ignore
                services.AddSingleton<INotificationChannel>(noNotifications) |> ignore
                services.AddSingleton<IngestionQueue>(queue) |> ignore
                use provider = services.BuildServiceProvider()

                let deps =
                    KnowledgeBase.ServerApiDeps.KnowledgeApiDeps.resolveFrom
                        provider
                        ResolvedScope.anonymous
                        (Some KnowledgeCollection.deploymentScope)
                        KnowledgeCollection.IngestingPrincipal

                let docId =
                    match KnowledgeCollection.ingest deps files |> Async.RunSynchronously with
                    | [ Ingested("policies", "knowledge/trading.txt", docId) ] -> docId
                    | other -> failtestf "expected the file ingested, got %A" other

                // The upload's extraction runs off the request path and writes
                // the chunk manifest only after it has enqueued, so the
                // manifest's arrival says its job is on the queue.
                let container = KnowledgeCollection.deploymentScope.Container
                let deadline = DateTime.UtcNow.AddSeconds 30.0

                while List.isEmpty (loadChunkHashes storage container docId |> Async.RunSynchronously)
                      && DateTime.UtcNow < deadline do
                    Thread.Sleep 20

                Expect.isNonEmpty
                    (loadChunkHashes storage container docId |> Async.RunSynchronously)
                    "the upload's extraction finished"

                let jobs = [
                    let source = queue :> IIngestionQueue
                    let mutable next = source.TryDequeue() |> Async.RunSynchronously

                    while next.IsSome do
                        yield next.Value.Job
                        next <- source.TryDequeue() |> Async.RunSynchronously
                ]

                let tagKey = KnowledgeTags.metadataKey (KnowledgeCollection.tagOf "policies")

                Expect.hasLength jobs 1 "one ingestion job for the one declared file"

                for job in jobs do
                    Expect.isNonEmpty job.Chunks "the job carries the file's chunks"

                    for chunkId, chunk in job.Chunks do
                        Expect.isTrue
                            (chunk.Metadata.ContainsKey tagKey)
                            (sprintf "chunk %s carries the collection tag" chunkId)

                let doc = deploymentDocuments storage |> List.exactlyOne
                Expect.contains doc.Tags "collection-policies" "the document carries its collection's tag")
        }

        test "a mismatched file refuses the start naming the collection, the path and both hashes" {
            withPolicyFile (fun dir hash ->
                let declared = "sha256:" + String('0', 64)

                let message =
                    refusalOf (fun () -> KnowledgeCollection.verify dir [ policies declared ] |> ignore)

                for part in [ "policies"; "knowledge/trading.md"; declared; hash ] do
                    Expect.stringContains message part (sprintf "the refusal names %s" part))
        }

        test "an absent file refuses the start naming the collection and the path" {
            withPolicyFile (fun dir hash ->
                let absent = {
                    policies hash with
                        Sources = [
                            KnowledgeCollectionSource.Files [
                                {
                                    Source = "knowledge/absent.md"
                                    ContentHash = hash
                                }
                            ]
                        ]
                }

                let message =
                    refusalOf (fun () -> KnowledgeCollection.verify dir [ absent ] |> ignore)

                Expect.stringContains message "policies" "the refusal names the collection"
                Expect.stringContains message "knowledge/absent.md" "the refusal names the path")
        }

        test "a declaration no host could honour is refused before any file is read" {
            let hash = "sha256:" + String('a', 64)

            let secondUploads = {
                teamDocuments with
                    Id = "board-papers"
                    Sources = [ KnowledgeCollectionSource.Uploads "board-papers" ]
            }

            for what, collections, expected in
                [
                    "an upper-case id", [ { policies hash with Id = "Policies" } ], "Policies"
                    "a second upload container", [ teamDocuments; secondUploads ], "declared 2 times"
                    "a hash in upper case",
                    [ policies (hash.ToUpperInvariant().Replace("SHA256", "sha256")) ],
                    "sha256:"
                    "a scope naming no role",
                    [
                        {
                            teamDocuments with
                                Audience = KnowledgeCollectionAudience.Scope []
                        }
                    ],
                    "names no role"
                ] do
                let message =
                    refusalOf (fun () -> KnowledgeCollection.verify "no-such-directory" collections |> ignore)

                Expect.stringContains message expected (sprintf "%s is refused" what)
        }

        test "a caller outside a collection's audience retrieves nothing from it" {
            let admission = KnowledgeCollection.admission [ policies ""; teamDocuments ]

            let admitted ctx =
                admission.Admit ctx allMatches |> Async.RunSynchronously |> ids

            Expect.equal
                (admitted (caller [ "analyst" ]))
                [ "policy:chunk:0"; "own:chunk:0"; "platform:chunk:0"; "fact:0" ]
                "an analyst reads the policies and the team's own documents"

            Expect.equal
                (admitted (caller []))
                [ "own:chunk:0"; "platform:chunk:0"; "fact:0" ]
                "a caller holding no role reads no policy"

            Expect.equal
                (admitted anonymous)
                [ "platform:chunk:0"; "fact:0" ]
                "an anonymous caller reads neither collection"
        }

        test "the composed pipeline returns only what the admission admits" {
            let pipeline =
                admitting (KnowledgeCollection.admission [ policies ""; teamDocuments ]) (fixedPipeline allMatches)

            let plain = pipeline.Retrieve request (caller []) |> Async.RunSynchronously |> ids

            let scored =
                ScoredPool.retrieve RetrievalScoreSpace.Fused pipeline request (caller [])
                |> Async.RunSynchronously

            Expect.isFalse (List.contains "policy:chunk:0" plain) "Retrieve drops the policy"
            Expect.equal (ids scored.Matches) plain "RetrieveScored drops what Retrieve drops"
            Expect.equal scored.Space RetrievalScoreSpace.Cosine "the inner pipeline's space survives"
        }

        test "no declaration leaves retrieval as it was" {
            let unchanged =
                (KnowledgeCollection.admission []).Admit anonymous allMatches
                |> Async.RunSynchronously

            Expect.equal unchanged allMatches "an empty set admits every match, in order"

            let inner = fixedPipeline allMatches
            let pool = ScoredPool.ofMatches RetrievalScoreSpace.Cosine allMatches

            let through =
                ScoredPool.retrieve
                    RetrievalScoreSpace.Cosine
                    (admitting (KnowledgeCollection.admission []) inner)
                    request
                    anonymous
                |> Async.RunSynchronously

            Expect.equal through pool "the pool reaches its reader exactly as the pipeline scored it"

            let services = ServiceCollection()
            register { Collections = []; Files = [] } services |> ignore
            Expect.equal services.Count 0 "declaring no collection registers nothing"

            Expect.isTrue
                (KnowledgeCollection.admitsUploads [] anonymous)
                "the assistant tools read the caller's own documents"
        }
    ]