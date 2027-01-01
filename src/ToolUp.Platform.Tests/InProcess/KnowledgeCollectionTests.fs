module ToolUp.Platform.Tests.InProcess.KnowledgeCollectionTests

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading
open Expecto
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.Config
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.RAG.InMemoryVectorStore
open ToolUp.RAG.IngestionTypes
open ToolUp.RAG.RAGCompose
open ToolUp.RAG.RetrievalAdmission
open ToolUp.KnowledgeBase.Server.KnowledgeCitableReference
open ToolUp.KnowledgeBase.Server.KnowledgeCollections
open ToolUp.PublicRendering
open ToolUp.PublicRendering.SemanticSearch
open SharedTypes
open KnowledgeBase.ServerIndexStorage
open KnowledgeBase.ServerApiDeps
open KnowledgeBase.ServerApiDocuments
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

/// A generic product FAQ in Markdown: two top-level sections, one with a
/// nested one, and a fenced block whose `#` line is code, not a heading.
let private faqMarkdown =
    String.concat "\n" [
        "# Product FAQ"
        ""
        "## Returns"
        ""
        "Unopened items may be returned within thirty days of delivery for a full refund."
        ""
        "### Damaged items"
        ""
        "A damaged item is replaced free of charge when reported within seven days."
        ""
        "```"
        "# not a heading"
        "```"
        ""
        "## Shipping"
        ""
        "Standard shipping takes three to five working days."
        ""
    ]

/// The declared file as Markdown, a format the default extractors read into chunks.
let private withMarkdownFaqFile (body: string -> string -> unit) =
    use dir = TempDir.create "collections"
    let bytes = Encoding.UTF8.GetBytes faqMarkdown
    File.WriteAllBytes(Path.Combine(dir.Sub "knowledge", "faq.md"), bytes)
    body dir.Path (hashOf bytes)

/// Every job on the queue, in the order enqueued.
let private drainJobs (queue: IngestionQueue) =
    let source = queue :> IIngestionQueue

    [
        let mutable next = source.TryDequeue() |> Async.RunSynchronously

        while next.IsSome do
            yield next.Value.Job
            next <- source.TryDequeue() |> Async.RunSynchronously
    ]

/// The chunks a document's extraction enqueued, once it has: nothing drains
/// the queue here, so a document whose extraction found chunks waits at
/// `Embedding`, and one whose extraction found none is terminal.
let private awaitExtraction (storage: IBlobStorage) (docId: string) : KnowledgeDocument =
    let deadline = DateTime.UtcNow.AddSeconds 30.0

    let current () =
        deploymentDocuments storage |> List.find (fun d -> d.Id = docId)

    let extracted (doc: KnowledgeDocument) =
        match doc.Status with
        | Queued
        | ExtractingText -> false
        | _ -> true

    while not (extracted (current ())) && DateTime.UtcNow < deadline do
        Thread.Sleep 20

    current ()

/// Wait until the job of a document's first extraction is on the queue: the
/// extraction runs off the request path and writes the chunk manifest only
/// after it has enqueued.
let private awaitEnqueued (storage: IBlobStorage) (docId: string) : unit =
    let manifest () =
        loadChunkHashes storage KnowledgeCollection.deploymentScope.Container docId
        |> Async.RunSynchronously

    let deadline = DateTime.UtcNow.AddSeconds 30.0

    while List.isEmpty (manifest ()) && DateTime.UtcNow < deadline do
        Thread.Sleep 20

    Expect.isNonEmpty (manifest ()) "the upload's extraction finished"

let private expectChunksEnqueued (doc: KnowledgeDocument) =
    match doc.Status with
    | Embedding(_, total) when total > 0 -> ()
    | Complete n when n > 0 -> ()
    | other -> failtestf "expected the Markdown extracted to chunks, got %A" other

let private resolveDeps (storage: IBlobStorage) (queue: IngestionQueue) =
    let services = ServiceCollection()
    services.AddSingleton<IBlobStorage>(storage) |> ignore
    services.AddSingleton<INotificationChannel>(noNotifications) |> ignore
    services.AddSingleton<IngestionQueue>(queue) |> ignore
    let provider = services.BuildServiceProvider()

    KnowledgeApiDeps.resolveFrom
        provider
        ResolvedScope.anonymous
        (Some KnowledgeCollection.deploymentScope)
        KnowledgeCollection.IngestingPrincipal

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

let private aiFactory =
    { new ToolUp.AI.IAIProviderFactory with
        member _.Available = []
        member _.PlatformDescriptors = []
        member _.PlatformDescriptor = None

        member _.Resolve _ =
            async.Return(Error ToolUp.AI.NoProviderConfigured)

        member _.TryResolveByLabel(_, _) =
            async.Return(Error ToolUp.AI.NoProviderConfigured)

        member _.BuildPlatform(_, _, _) = None
    }

let private profile =
    { new ToolUp.Platform.Providers.IProviderProfile with
        member _.Get _ = async.Return None
        member _.Set(_, _) = async.Return(Ok())
        member _.Clear _ = async.Return()
        member _.ResolveEntry(_, _, _) = async.Return None
        member _.SetEntryHealth(_, _, _) = async.Return(Ok())
    }

/// Every text embeds to the same vector.
let private constantEmbedder =
    let unitVec = Array.init 8 (fun i -> if i = 0 then 1.0f else 0.0f)

    { new IEmbeddingProvider with
        member _.GenerateEmbedding _ = async.Return unitVec

        member _.GenerateEmbeddings texts =
            async.Return(texts |> Seq.map (fun _ -> unitVec) |> Seq.toArray)

        member _.ProviderId = "stub"
        member _.ModelId = "constant"
        member _.Dimensions = 8
    }

/// Each word hashes to one of 64 dimensions and the vector is L2-normalised,
/// so cosine similarity tracks word overlap.
let private lexicalEmbedder =
    let dims = 64

    let embed (text: string) =
        let v = Array.zeroCreate<float32> dims

        for word in text.ToLowerInvariant().Split([| ' ' |], StringSplitOptions.RemoveEmptyEntries) do
            let h = word |> Seq.fold (fun acc c -> (acc * 31 + int c) % 1_000_003) 7
            v[h % dims] <- v[h % dims] + 1.0f

        let norm = v |> Array.sumBy (fun x -> x * x) |> sqrt

        if norm = 0.0f then
            v
        else
            v |> Array.map (fun x -> x / norm)

    { new IEmbeddingProvider with
        member _.GenerateEmbedding text = async.Return(embed text)

        member _.GenerateEmbeddings texts =
            async.Return(texts |> Seq.map embed |> Seq.toArray)

        member _.ProviderId = "stub"
        member _.ModelId = "lexical"
        member _.Dimensions = dims
    }

let private publicFaqCollection (faqHash: string) : KnowledgeCollection = {
    Id = "public-faq"
    DisplayName = "Product FAQ"
    Description = "Public answers."
    Sources = [
        KnowledgeCollectionSource.Files [
            {
                Source = "knowledge/faq.md"
                ContentHash = faqHash
            }
        ]
    ]
    Audience = KnowledgeCollectionAudience.Public
}

/// The container's `IRetrievalPipeline` for the default pipeline `rag` builds,
/// with the restricted policies and the public FAQ declared, holding five FAQ
/// chunks and `restricted` policy chunks that each outrank every FAQ chunk.
let private defaultPipelineWith (rag: RagOptions) (restricted: int) =
    let storage = InMemoryBlobStorage() :> IBlobStorage

    let app =
        ServerApp.empty
        |> ServerApp.withStorage storage
        |> withRAG rag
        |> ServerApp.resolve

    let services =
        ToolUp.Platform.Tests.Support.TestSubstrate.applyServiceConfig app (ServiceCollection() :> IServiceCollection)

    services.AddSingleton<IBlobStorage>(storage) |> ignore

    register
        {
            Collections = [ policies ""; publicFaqCollection "" ]
            Files = []
        }
        services
    |> ignore

    let sp = services.BuildServiceProvider()
    let pipeline = sp.GetRequiredService<IRetrievalPipeline>()

    let tagged (collectionId: string) =
        Map.ofList [
            KnowledgeTags.metadataKey (KnowledgeCollection.tagOf collectionId), KnowledgeTags.MetadataValue
        ]

    async {
        for word in [ "amber"; "birch"; "cedar"; "delta"; "ember" ] do
            do!
                pipeline.Index
                    ("faq-" + word)
                    {
                        Content = sprintf "desk limit answers %s shipping notes" word
                        Metadata = tagged "public-faq"
                    }
                    Deployment

        for i in 1..restricted do
            do!
                pipeline.Index
                    (sprintf "policy-%02d" i)
                    {
                        Content = "desk limit desk limit"
                        Metadata = tagged "policies"
                    }
                    Deployment
    }
    |> Async.RunSynchronously

    sp, pipeline

let private deploymentRequest =
    RetrievalRequest.create "desk limit" [ Deployment ] 5 Interleaved

/// A deployment across its restarts: the application's base directory, and the
/// blob storage and chunk index every start reads and writes.
type private Deployment = {
    BaseDirectory: string
    Storage: IBlobStorage
    Chunks: InMemoryVectorStore
}

let private withDeployment (body: Deployment -> unit) =
    use dir = TempDir.create "collections"
    dir.Sub "knowledge" |> ignore
    let storage = InMemoryBlobStorage() :> IBlobStorage
    use chunks = new InMemoryVectorStore(storage, flushIntervalMs = 60000)

    body {
        BaseDirectory = dir.Path
        Storage = storage
        Chunks = chunks
    }

/// Write `text` beside the application as `knowledge/<name>`, and declare it.
let private ship (deployment: Deployment) (name: string) (text: string) : KnowledgeCollectionFile =
    let bytes = Encoding.UTF8.GetBytes text
    let source = "knowledge/" + name
    File.WriteAllBytes(Path.Combine(deployment.BaseDirectory, source), bytes)

    {
        Source = source
        ContentHash = hashOf bytes
    }

let private collectionOf
    (id: string)
    (audience: KnowledgeCollectionAudience)
    (files: KnowledgeCollectionFile list)
    : KnowledgeCollection =
    {
        Id = id
        DisplayName = id
        Description = "The " + id + " files."
        Sources = [ KnowledgeCollectionSource.Files files ]
        Audience = audience
    }

/// One start of the composed application declaring `collections`.
type private Started = {
    Provider: ServiceProvider
    Set: KnowledgeCollectionSet
    Pipeline: IRetrievalPipeline
    /// The ingestion jobs the start enqueued, already indexed.
    Jobs: DocumentIngestionJob list
}

let private index (pipeline: IRetrievalPipeline) (jobs: DocumentIngestionJob list) =
    for job in jobs do
        for chunkId, chunk in job.Chunks do
            pipeline.Index chunkId chunk job.Scope |> Async.RunSynchronously

let private restart (deployment: Deployment) (collections: KnowledgeCollection list) : Started =
    let rag =
        RagOptions.create aiFactory profile lexicalEmbedder
        |> RagOptions.withVectorStore deployment.Chunks
        |> RagOptions.withoutSparseIndex

    let app =
        ServerApp.empty
        |> ServerApp.withStorage deployment.Storage
        |> withRAG rag
        |> ServerApp.resolve

    let services =
        ToolUp.Platform.Tests.Support.TestSubstrate.applyServiceConfig app (ServiceCollection() :> IServiceCollection)

    let queue = IngestionQueue()
    services.AddSingleton<IBlobStorage>(deployment.Storage) |> ignore
    services.AddSingleton<INotificationChannel>(noNotifications) |> ignore
    services.AddSingleton<IngestionQueue>(queue) |> ignore

    let set = {
        Collections = collections
        Files = KnowledgeCollection.verify deployment.BaseDirectory collections
    }

    register set services |> ignore
    let provider = services.BuildServiceProvider()

    for hosted in provider.GetServices<IHostedService>() do
        match hosted with
        | :? KnowledgeCollectionIngestion -> hosted.StartAsync(CancellationToken.None).GetAwaiter().GetResult()
        | _ -> ()

    for doc in deploymentDocuments deployment.Storage do
        awaitEnqueued deployment.Storage doc.Id

    let pipeline = provider.GetRequiredService<IRetrievalPipeline>()
    let jobs = drainJobs queue
    index pipeline jobs

    {
        Provider = provider
        Set = set
        Pipeline = pipeline
        Jobs = jobs
    }

/// What `reader` retrieves from the deployment-wide container, in any order:
/// each chunk's text, under the heading naming its file.
let private answers (started: Started) (reader: AccessContext) : string list =
    started.Pipeline.Retrieve deploymentRequest reader
    |> Async.RunSynchronously
    |> List.map (fun m -> m.Content.Trim().Split('\n') |> Array.last)
    |> List.sort

let private analysts = KnowledgeCollectionAudience.Scope [ "analyst" ]
let private auditors = KnowledgeCollectionAudience.Scope [ "auditor" ]
let private analyst = caller [ "analyst" ]
let private auditor = caller [ "auditor" ]

let private fiveMillion = "The desk limit is five million."
let private nineMillion = "The desk limit is nine million."
let private twoSignatures = "A breach of the desk limit needs two signatures."

/// The analysts' uploads, which a caller holding no role is outside of.
let private analystUploads = {
    teamDocuments with
        Id = "analyst-documents"
        Audience = analysts
}

/// What the knowledge base wrote where a reader or an operator sees it.
type private Observed = {
    Denials: ResizeArray<string>
    Notices: ResizeArray<string>
}

/// The document manager's dependencies for one request by `reader`, over
/// `storage` and the composed `collections`.
let private managerDeps
    (storage: IBlobStorage)
    (collections: KnowledgeCollection list)
    (scope: StorageScope)
    (reader: AccessContext)
    =
    let observed = {
        Denials = ResizeArray()
        Notices = ResizeArray()
    }

    let services = ServiceCollection()
    services.AddSingleton<IBlobStorage>(storage) |> ignore
    services.AddSingleton<IngestionQueue>(IngestionQueue()) |> ignore
    services.AddSingleton<AccessContext>(reader) |> ignore

    services.AddSingleton<INotificationChannel>(
        { new INotificationChannel with
            member _.Publish(_, notification) = async {
                match notification with
                | CustomNotification(key, _) -> lock observed.Notices (fun () -> observed.Notices.Add key)
                | _ -> ()
            }

            member _.Subscribe(_, _) =
                async.Return Unchecked.defaultof<NotificationSubscriptionId>

            member _.Unsubscribe _ = async.Return()
        }
    )
    |> ignore

    services.AddSingleton<IAuditLog>(
        { new IAuditLog with
            member _.Record(_, _, event) = async {
                match event with
                | KnowledgeBase.ServerKnowledgeAuditEvents.KnowledgeAudit(KnowledgeBase.ServerKnowledgeAuditEvents.KnowledgeOriginalRetrievalDenied denial) ->
                    observed.Denials.Add denial.Reason
                | _ -> ()

                return Ok()
            }

            member _.GetAuditTrail(_, _, _) = async.Return []
        }
    )
    |> ignore

    register
        {
            Collections = collections
            Files = []
        }
        services
    |> ignore

    let deps =
        KnowledgeApiDeps.resolveFrom
            (services.BuildServiceProvider())
            ResolvedScope.anonymous
            (Some scope)
            reader.UserId

    deps, observed

let private scopeOf (key: ScopeKey) (id: string) : StorageScope = {
    ScopeId = id
    Container = ScopeKey.container key
    Persist = true
}

let private readerScope = scopeOf (ScopeKey.User(UserId "reader-1")) "reader-1"
let private teamScope = scopeOf (ScopeKey.Team(TeamId "desk")) "desk"

/// A preview seam that counts the links it mints.
let private mintingSeam (minted: int ref) =
    { new KnowledgeBase.ServerOriginalPreviewSeam.IOriginalPreviewSeam with
        member _.Preview(_, _, _, _) = async {
            minted.Value <- minted.Value + 1
            return Error NoOriginalAvailable
        }
    }

let private run (work: Async<'T>) : 'T = Async.RunSynchronously work

/// A document `reader` uploaded, with its extraction finished.
let private uploaded (deps: KnowledgeApiDeps) : KnowledgeDocument =
    let doc =
        uploadDocument deps (Encoding.UTF8.GetBytes fiveMillion) "limits.txt" |> run

    let deadline = DateTime.UtcNow.AddSeconds 30.0

    while List.isEmpty (loadChunkHashes deps.Storage deps.Scope.Container doc.Id |> run)
          && DateTime.UtcNow < deadline do
        Thread.Sleep 20

    doc

/// `deps` lists, opens and serves the original of `doc`.
let private expectReads (deps: KnowledgeApiDeps) (doc: KnowledgeDocument) (who: string) =
    Expect.equal (getDocuments deps |> run |> List.map _.Id) [ doc.Id ] (who + " lists the document")
    Expect.equal (getScopeUsage deps |> run).DocumentCount 1 (who + " is told the scope's usage")
    Expect.equal (getDocumentVersions deps doc.Id |> run |> List.length) 1 (who + " reads its versions")
    Expect.isNonEmpty (getSuggestedQuestions deps None |> run) (who + " is offered questions about it")

    match getStatus deps doc.Id |> run with
    | Failed reason -> failtestf "%s read the status as failed: %s" who reason
    | _ -> ()

    match getOriginalDocument deps doc.Id |> run with
    | Ok original -> Expect.equal original.FileName "limits.txt" (who + " opens the original")
    | Error error -> failtestf "%s was refused the original: %A" who error

    match getOriginalDelivery None deps doc.Id |> run with
    | Ok _ -> ()
    | Error error -> failtestf "%s was refused delivery: %A" who error

    let minted = ref 0
    getOriginalDelivery (Some(mintingSeam minted)) deps doc.Id |> run |> ignore
    Expect.equal minted.Value 1 (who + " reaches the preview seam")

/// `deps` is answered for the stored document `docId` as for an id that does not exist.
let private expectFindsNothing (deps: KnowledgeApiDeps) (observed: Observed) (docId: string) =
    Expect.isEmpty (getDocuments deps |> run) "the list is empty"
    Expect.equal (getScopeUsage deps |> run).DocumentCount 0 "the usage counts nothing"
    Expect.isEmpty (getSuggestedQuestions deps None |> run) "no question names a document"

    let minted = ref 0
    let seam = Some(mintingSeam minted)
    observed.Denials.Clear()

    for id in [ docId; "no-such-document" ] do
        Expect.isEmpty (getDocumentVersions deps id |> run) "no version is listed"
        Expect.equal (getStatus deps id |> run) (Failed "Document not found") "the status finds no document"
        Expect.equal (getOriginalDocument deps id |> run) (Error NotInScope) "the original is not in scope"

        Expect.equal
            (getRedactedOriginalDocument None deps id |> run)
            (Error NotInScope)
            "nor through the redacting handler"

        Expect.equal (getOriginalDelivery None deps id |> run) (Error NotInScope) "nor delivered inline"
        Expect.equal (getOriginalDelivery seam deps id |> run) (Error NotInScope) "nor by a link"

    Expect.equal minted.Value 0 "no link was minted"
    Expect.equal (List.ofSeq observed.Denials) (List.replicate 8 "NotInScope") "and each refusal is audited"

let tests =
    testList "Declared knowledge collections" [
        test "the document manager answers a caller outside the upload collection as for no document" {
            for scope in [ readerScope; teamScope ] do
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let inside, _ = managerDeps storage [ analystUploads ] scope analyst
                let doc = uploaded inside
                expectReads inside doc "a caller the collection admits"

                let outside, observed = managerDeps storage [ analystUploads ] scope (caller [])
                expectFindsNothing outside observed doc.Id

                let rebound =
                    outside
                    |> KnowledgeApiDeps.withCatalogStore (KnowledgeApiDeps.catalogStore outside)

                expectFindsNothing rebound observed doc.Id
        }

        test "the document manager is unchanged where no upload collection is declared" {
            for collections in [ []; [ collectionOf "glossary" analysts [] ] ] do
                let storage = InMemoryBlobStorage() :> IBlobStorage

                for reader in [ caller []; analyst ] do
                    let deps, _ = managerDeps storage collections readerScope reader

                    let doc =
                        match getDocuments deps |> run with
                        | [] -> uploaded deps
                        | documents -> List.exactlyOne documents

                    expectReads deps doc "any caller"
        }

        test "the platform and deployment scopes are not the upload collection's to judge" {
            let storage = InMemoryBlobStorage() :> IBlobStorage

            let deps, _ =
                managerDeps storage [ analystUploads ] KnowledgeCollection.deploymentScope (caller [])

            expectReads deps (uploaded deps) "a caller in the deployment scope"

            let own, _ = managerDeps storage [ analystUploads ] readerScope (caller [])

            let platform =
                {
                    own with
                        Scope = KnowledgeCollection.deploymentScope
                        VectorScope = Platform
                }
                |> KnowledgeApiDeps.inheritCatalogStore own

            Expect.hasLength (getDocuments platform |> run) 1 "the platform library is listed"
        }

        test "a caller outside the upload collection uploads, and is not told what the scope holds" {
            let storage = InMemoryBlobStorage() :> IBlobStorage

            let outside, sentOutside =
                managerDeps storage [ analystUploads ] teamScope (caller [])

            let doc = uploaded outside

            match doc.Status with
            | UploadRejected reason -> failtestf "the upload was refused: %s" reason
            | _ -> ()

            let inside, sentInside = managerDeps storage [ analystUploads ] teamScope analyst
            Expect.equal (getDocuments inside |> run |> List.map _.Id) [ doc.Id ] "an analyst reads what was uploaded"

            outside.PublishInventory() |> run
            inside.PublishInventory() |> run

            Expect.isFalse
                (sentOutside.Notices.Contains InventoryUpdatedNotificationKey)
                "the uploader is sent no inventory"

            Expect.isTrue (sentInside.Notices.Contains InventoryUpdatedNotificationKey) "an analyst is"
        }

        test "a replaced file answers with its new bytes alone from the next start" {
            withDeployment (fun deployment ->
                let declaring text = [
                    collectionOf "policies" KnowledgeCollectionAudience.Authenticated [
                        ship deployment "trading.txt" text
                    ]
                ]

                let before = restart deployment (declaring fiveMillion)
                use _ = before.Provider
                Expect.equal (answers before analyst) [ fiveMillion ] "the first start answers with the file it ships"
                let replaced = deploymentDocuments deployment.Storage |> List.exactlyOne

                let after = restart deployment (declaring nineMillion)
                use _ = after.Provider
                Expect.equal (answers after analyst) [ nineMillion ] "the next start answers with the new bytes alone"

                let current =
                    deploymentDocuments deployment.Storage
                    |> List.filter (fun d -> d.Id <> replaced.Id)
                    |> List.exactlyOne

                let ctx = DefaultHttpContext()
                AccessContext.stamp ctx.Items (KnowledgeCitation.readerOf "narrator")

                let passages =
                    KnowledgeReadsTool.execute
                        {
                            Set = after.Set
                            Storage = Some deployment.Storage
                            Pipeline = Some after.Pipeline
                        }
                        after.Set.Collections
                        ctx
                        """{"query":"desk limit"}"""
                    |> Async.RunSynchronously

                Expect.stringContains passages nineMillion "the assistant's knowledge tool reads the new bytes"
                Expect.stringContains passages current.Id "and cites the new document"
                Expect.isFalse (passages.Contains fiveMillion) "and never the replaced ones"

                index after.Pipeline before.Jobs

                Expect.equal
                    (answers after analyst)
                    [ nineMillion ]
                    "an ingestion job of the replaced bytes that lands late brings nothing back"

                Expect.equal
                    (answers before analyst)
                    [ fiveMillion ]
                    "an instance still running the earlier declaration answers with what it declares")
        }

        test "a dropped file answers nothing from the next start" {
            withDeployment (fun deployment ->
                let limits = ship deployment "limits.txt" fiveMillion
                let breaches = ship deployment "breaches.txt" twoSignatures

                let both =
                    restart deployment [ collectionOf "policies" analysts [ limits; breaches ] ]

                use _ = both.Provider
                Expect.equal (answers both analyst) [ twoSignatures; fiveMillion ] "both files answer while declared"

                let one = restart deployment [ collectionOf "policies" analysts [ breaches ] ]
                use _ = one.Provider
                Expect.equal (answers one analyst) [ twoSignatures ] "the file still declared is the only answer"

                let none = restart deployment [ { teamDocuments with Id = "policies" } ]
                use _ = none.Provider
                Expect.isEmpty (answers none analyst) "a start that declares no file answers from none")
        }

        test "the same bytes in two collections survive one of them dropping the file" {
            withDeployment (fun deployment ->
                let limits = ship deployment "limits.txt" fiveMillion
                let breaches = ship deployment "breaches.txt" twoSignatures

                let shared =
                    restart deployment [
                        collectionOf "policies" analysts [ limits; breaches ]
                        collectionOf "audit" auditors [ limits ]
                    ]

                use _ = shared.Provider
                Expect.equal (answers shared analyst) [ twoSignatures; fiveMillion ] "the first collection holds them"
                Expect.equal (answers shared auditor) [ fiveMillion ] "and so does the second"

                let dropped =
                    restart deployment [
                        collectionOf "policies" analysts [ breaches ]
                        collectionOf "audit" auditors [ limits ]
                    ]

                use _ = dropped.Provider

                Expect.equal
                    (answers dropped analyst)
                    [ twoSignatures ]
                    "the collection that dropped them is without them"

                Expect.equal (answers dropped auditor) [ fiveMillion ] "the other still answers with them")
        }

        test "bytes several collections declare are one job carrying every collection's tag" {
            withDeployment (fun deployment ->
                let limits = ship deployment "limits.txt" fiveMillion
                let copy = ship deployment "limits-copy.txt" fiveMillion
                let queue = IngestionQueue()

                let ingest (collections: KnowledgeCollection list) =
                    let outcomes =
                        KnowledgeCollection.verify deployment.BaseDirectory collections
                        |> KnowledgeCollection.ingest (resolveDeps deployment.Storage queue)
                        |> Async.RunSynchronously

                    let doc = deploymentDocuments deployment.Storage |> List.exactlyOne
                    awaitEnqueued deployment.Storage doc.Id
                    doc.Id, outcomes, drainJobs queue

                let expectOneJobTagged (collectionIds: string list) (jobs: DocumentIngestionJob list) =
                    for _, chunk in (List.exactlyOne jobs).Chunks do
                        for id in collectionIds do
                            Expect.isTrue
                                (chunk.Metadata.ContainsKey(KnowledgeTags.metadataKey (KnowledgeCollection.tagOf id)))
                                (sprintf "every chunk carries the tag of %s" id)

                let policies = collectionOf "policies" analysts [ limits; copy ]
                let audit = collectionOf "audit" auditors [ limits ]
                let risk = collectionOf "risk" auditors [ limits ]
                let board = collectionOf "board" auditors [ limits ]

                let docId, first, firstJobs = ingest [ policies; audit ]
                expectOneJobTagged [ "policies"; "audit" ] firstJobs

                Expect.equal
                    first
                    [
                        Ingested("policies", "knowledge/limits.txt", docId)
                        AlreadyIngested("policies", "knowledge/limits-copy.txt", docId)
                        Tagged("audit", "knowledge/limits.txt", docId)
                    ]
                    "the second collection's file is the first's document, tagged for it"

                let _, second, secondJobs = ingest [ risk; policies; board ]
                expectOneJobTagged [ "policies"; "risk"; "board" ] secondJobs

                Expect.equal
                    second
                    [
                        Tagged("risk", "knowledge/limits.txt", docId)
                        AlreadyIngested("policies", "knowledge/limits.txt", docId)
                        AlreadyIngested("policies", "knowledge/limits-copy.txt", docId)
                        Tagged("board", "knowledge/limits.txt", docId)
                    ]
                    "two collections that join it later are tagged in one re-index")
        }

        test "a file moved to another collection answers under the new one alone" {
            withDeployment (fun deployment ->
                let limits = ship deployment "limits.txt" fiveMillion
                let breaches = ship deployment "breaches.txt" twoSignatures

                let before =
                    restart deployment [
                        collectionOf "policies" analysts [ limits; breaches ]
                        collectionOf "audit" auditors [ breaches ]
                    ]

                use _ = before.Provider
                Expect.equal (answers before auditor) [ twoSignatures ] "the file is not the auditors' yet"

                let moved =
                    restart deployment [
                        collectionOf "policies" analysts [ breaches ]
                        collectionOf "audit" auditors [ limits; breaches ]
                    ]

                use _ = moved.Provider
                Expect.equal (answers moved analyst) [ twoSignatures ] "the collection it left is without it"
                Expect.equal (answers moved auditor) [ twoSignatures; fiveMillion ] "the one it joined answers with it")
        }

        test "declaring replaced bytes again serves the document already ingested" {
            withDeployment (fun deployment ->
                let declaring text = [ collectionOf "policies" analysts [ ship deployment "trading.txt" text ] ]

                for text in [ fiveMillion; nineMillion ] do
                    (restart deployment (declaring text)).Provider.Dispose()

                let ingested = deploymentDocuments deployment.Storage |> List.map _.Id

                let restored = restart deployment (declaring fiveMillion)
                use _ = restored.Provider
                Expect.equal (answers restored analyst) [ fiveMillion ] "the restored bytes are the only answer"
                Expect.isEmpty restored.Jobs "and nothing is ingested again"

                Expect.equal
                    (deploymentDocuments deployment.Storage |> List.map _.Id)
                    ingested
                    "both documents keep their records")
        }

        test "a start that is refused serves no declared file" {
            let held = HeldDocuments()
            Expect.isTrue (held.Holds "policies" policyChunk) "before a start, the tag decides alone"

            let verified = {
                CollectionId = "policies"
                File = {
                    Source = "knowledge/trading.md"
                    ContentHash = "sha256:" + String('a', 64)
                }
                Path = "knowledge/trading.md"
            }

            let ingestion =
                KnowledgeCollectionIngestion(
                    {
                        Collections = [ policies verified.File.ContentHash ]
                        Files = [ verified ]
                    },
                    lazy (raise (KnowledgeCollectionRefusedException [ "no index" ])),
                    held
                )
                :> IHostedService

            refusalOf (fun () -> ingestion.StartAsync(CancellationToken.None).GetAwaiter().GetResult())
            |> ignore

            Expect.isFalse (held.Holds "policies" policyChunk) "the tag no longer admits the chunk"
        }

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

                match
                    KnowledgeCollection.ingest (resolveDeps storage (IngestionQueue())) files
                    |> Async.RunSynchronously
                with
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

                let docId =
                    match
                        KnowledgeCollection.ingest (resolveDeps storage queue) files
                        |> Async.RunSynchronously
                    with
                    | [ Ingested("policies", "knowledge/trading.txt", docId) ] -> docId
                    | other -> failtestf "expected the file ingested, got %A" other

                awaitEnqueued storage docId
                let jobs = drainJobs queue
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

        test "a declared Markdown file is extracted into chunks that carry the collection tag" {
            withMarkdownFaqFile (fun dir hash ->
                let collections = [
                    {
                        policies hash with
                            Sources = [
                                KnowledgeCollectionSource.Files [
                                    {
                                        Source = "knowledge/faq.md"
                                        ContentHash = hash
                                    }
                                ]
                            ]
                    }
                ]

                let files = KnowledgeCollection.verify dir collections
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let queue = IngestionQueue()

                let docId =
                    match
                        KnowledgeCollection.ingest (resolveDeps storage queue) files
                        |> Async.RunSynchronously
                    with
                    | [ Ingested("policies", "knowledge/faq.md", docId) ] -> docId
                    | other -> failtestf "expected the file ingested, got %A" other

                let doc = awaitExtraction storage docId

                expectChunksEnqueued doc

                let jobs = drainJobs queue
                Expect.hasLength jobs 1 "one ingestion job for the one declared file"
                let tagKey = KnowledgeTags.metadataKey (KnowledgeCollection.tagOf "policies")

                for chunkId, chunk in (List.exactlyOne jobs).Chunks do
                    Expect.isTrue
                        (chunk.Metadata.ContainsKey tagKey)
                        (sprintf "chunk %s carries the collection tag" chunkId)

                Expect.contains doc.Tags "collection-policies" "the document carries its collection's tag")
        }

        test
            "an uploaded Markdown document keeps its heading hierarchy and reaches retrieval through the upload collection" {
            let storage = InMemoryBlobStorage() :> IBlobStorage
            let queue = IngestionQueue()

            let doc =
                KnowledgeBase.ServerApiDocuments.uploadDocumentCore
                    false
                    (resolveDeps storage queue)
                    (Encoding.UTF8.GetBytes faqMarkdown)
                    "faq.md"
                |> Async.RunSynchronously

            let finished = awaitExtraction storage doc.Id

            expectChunksEnqueued finished

            let chunks = drainJobs queue |> List.collect _.Chunks |> List.map snd
            let texts = chunks |> List.map _.Content

            let sectionOf (needle: string) =
                chunks |> List.find (fun c -> c.Content.Contains needle)

            Expect.stringContains
                (sectionOf "replaced free of charge").Content
                "Returns > Damaged items"
                "a nested section is headed by its path"

            Expect.stringContains
                (sectionOf "three to five working days").Content
                "Shipping"
                "a sibling section is headed by its own heading"

            Expect.isTrue
                (texts |> List.exists (fun t -> t.Contains "# not a heading"))
                "a line inside a fenced block is text, not a heading"

            let uploaded =
                chunks
                |> List.mapi (fun i c ->
                    chunk (sprintf "upload:chunk:%d" i) (User "reader-1") (c.Metadata |> Map.toList))

            let admittedFor collections =
                (KnowledgeCollection.admission collections).Admit (caller [ "analyst" ]) uploaded
                |> Async.RunSynchronously
                |> List.length

            Expect.equal
                (admittedFor [ teamDocuments ])
                uploaded.Length
                "an upload collection admits the caller's own Markdown"

            Expect.equal (admittedFor [ policies "" ]) 0 "a files-only declaration does not"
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

        test "a substituted pipeline goes through collection admission for every container reader" {
            let embedder = constantEmbedder

            let policyHash = hashOf (Encoding.UTF8.GetBytes policyText)
            let faqHash = hashOf (Encoding.UTF8.GetBytes faqMarkdown)

            let publicFaq = publicFaqCollection faqHash

            let restrictedPolicies = policies policyHash

            let collectionSet: KnowledgeCollectionSet = {
                Collections = [ restrictedPolicies; publicFaq ]
                Files = [
                    {
                        CollectionId = "policies"
                        File = {
                            Source = "knowledge/trading.md"
                            ContentHash = policyHash
                        }
                        Path = "knowledge/trading.md"
                    }
                    {
                        CollectionId = "public-faq"
                        File = {
                            Source = "knowledge/faq.md"
                            ContentHash = faqHash
                        }
                        Path = "knowledge/faq.md"
                    }
                ]
            }

            // The substituted pipeline returns both a restricted policy match
            // and a public FAQ match regardless of metadata filters, so any
            // reader that bypasses `IRetrievalAdmission` surfaces the policy.
            let substitutedMatches = [
                {
                    chunk "doc-policy:chunk:0" Deployment [
                        KnowledgeTags.metadataKey (KnowledgeCollection.tagOf "policies"), "true"
                    ] with
                        Content = "CONFIDENTIAL_POLICY_LIMIT"
                        Score = 0.9
                }
                {
                    chunk "doc-faq:chunk:0" Deployment [
                        KnowledgeTags.metadataKey (KnowledgeCollection.tagOf "public-faq"), "true"
                    ] with
                        Content = "PUBLIC_FAQ_SHIPPING"
                        Score = 0.8
                }
            ]

            let storage = InMemoryBlobStorage() :> IBlobStorage

            let makeDoc id fileName contentHash collectionId : KnowledgeDocument = {
                Id = id
                FileName = fileName
                FileType = "md"
                SizeBytes = 100L
                UploadedBy = "system"
                UploadedAt = DateTimeOffset.UtcNow
                Status = Complete 1
                ChunkCount = 1
                Source = UploadedFile
                ContentHash = Some contentHash
                Version = 1
                Tags = [ KnowledgeCollection.tagOf collectionId ]
            }

            saveIndex storage VectorScope.DeploymentContainer [
                makeDoc "doc-policy" "trading.md" (policyHash.Substring("sha256:".Length)) "policies"
                makeDoc "doc-faq" "faq.md" (faqHash.Substring("sha256:".Length)) "public-faq"
            ]
            |> Async.RunSynchronously

            let rag =
                RagOptions.create aiFactory profile embedder
                |> RagOptions.withRetrievalPipeline (fixedPipeline substitutedMatches)

            let app =
                ServerApp.empty
                |> ServerApp.withStorage storage
                |> withRAG rag
                |> ToolUp.KnowledgeBase.Server.AICompose.withKnowledgeReads "daily" [ "public-faq"; "policies" ]
                |> ServerApp.resolve

            let services = ServiceCollection() :> IServiceCollection

            let services =
                ToolUp.Platform.Tests.Support.TestSubstrate.applyServiceConfig app services

            services.AddSingleton<IBlobStorage>(storage) |> ignore
            register collectionSet services |> ignore
            use sp = services.BuildServiceProvider()

            // 1. Direct container resolution of `IRetrievalPipeline`.
            let pipeline = sp.GetRequiredService<IRetrievalPipeline>()

            let forAnonymous =
                pipeline.Retrieve request anonymous |> Async.RunSynchronously |> ids

            Expect.equal
                forAnonymous
                [ "doc-faq:chunk:0" ]
                "an excluded caller gets no match from the restricted collection via DI IRetrievalPipeline"

            let forAnalyst =
                pipeline.Retrieve request (caller [ "analyst" ])
                |> Async.RunSynchronously
                |> ids

            Expect.contains forAnalyst "doc-policy:chunk:0" "an admitted analyst still reads the restricted collection"

            // 2. Public semantic search (`PublicRenderingCompose` resolves `IRetrievalPipeline` from DI).
            let runSearch (access: AccessContext) =
                let reqServices = ServiceCollection()
                reqServices.AddSingleton<AccessContext>(access) |> ignore
                use reqProvider = reqServices.BuildServiceProvider()

                let ctx = DefaultHttpContext()
                ctx.Request.Path <- PathString "/search"
                ctx.Request.QueryString <- QueryString "?q=limit"
                ctx.RequestServices <- reqProvider
                use body = new MemoryStream()
                ctx.Response.Body <- body

                let cfg = SemanticSearchConfig.create [ Deployment ]

                let layouts =
                    Map.ofList [
                        PublicLayouts.unnamed,
                        fun (page: PublicPage) ->
                            let text =
                                match page.Body with
                                | ContentBody.Narrative doc ->
                                    doc.Sections
                                    |> List.collect _.Elements
                                    |> List.map (sprintf "%A")
                                    |> String.concat " "
                                | _ -> ""

                            Giraffe.ViewEngine.HtmlElements.div [] [ Giraffe.ViewEngine.HtmlElements.rawText text ]
                    ]

                SemanticSearchHandler.handle cfg pipeline layouts (fun _ -> Threading.Tasks.Task.FromResult None) ctx
                |> Async.AwaitTask
                |> Async.RunSynchronously
                |> ignore

                body.Position <- 0L
                use reader = new StreamReader(body)
                reader.ReadToEnd()

            let anonymousHtml = runSearch anonymous

            Expect.isFalse
                (anonymousHtml.Contains "CONFIDENTIAL_POLICY_LIMIT")
                "public semantic search excludes the restricted collection for an excluded caller"

            Expect.stringContains
                anonymousHtml
                "PUBLIC_FAQ_SHIPPING"
                "public semantic search still returns the public collection"

            let analystHtml = runSearch (caller [ "analyst" ])

            Expect.stringContains
                analystHtml
                "CONFIDENTIAL_POLICY_LIMIT"
                "public semantic search returns the restricted collection for an admitted analyst"

            // 3. Grounded narrative knowledge reads (`KnowledgeCitableReference` resolves `IRetrievalPipeline` from DI).
            let toolSource =
                sp.GetRequiredService<ToolUp.AI.GroundedNarrativeRun.IGroundedNarrativeToolSource>()

            let narrative =
                GroundedNarrativeDefinition.create
                    "daily"
                    "Daily insights"
                    "trade"
                    "narrator"
                    "Daily insights"
                    "Summarise yesterday's orders."
                    [
                        {
                            Id = "summary"
                            Heading = "Summary"
                            Guidance = "Summarise."
                        }
                    ]

            let _, executeTool =
                toolSource.ToolsFor narrative
                |> List.find (fun (def, _) -> def.Name = ToolUp.AI.GroundedNarrativeRun.KnowledgeToolName)

            let toolCtx = DefaultHttpContext()

            let toolOutput =
                executeTool toolCtx """{"query":"limit"}""" |> Async.RunSynchronously

            Expect.isFalse
                (toolOutput.Contains "CONFIDENTIAL_POLICY_LIMIT")
                "grounded narrative knowledge reads exclude the restricted collection for an excluded caller"

            Expect.stringContains
                toolOutput
                "PUBLIC_FAQ_SHIPPING"
                "grounded narrative knowledge reads still return the admitted public collection"
        }

        test "a substituted pipeline stays owned by its caller and is disposed once at shutdown" {
            let embedder = constantEmbedder

            for withAdmission in [ true; false ] do
                let mutable disposeCount = 0

                let disposablePipeline =
                    { new IRetrievalPipeline with
                        member _.Retrieve _ _ = async.Return allMatches
                        member _.Index _ _ _ = async.Return()
                        member _.DeleteByScope _ = async.Return()
                      interface IScoredRetrievalPipeline with
                          member _.RetrieveScored _ _ =
                              async.Return(ScoredPool.ofMatches RetrievalScoreSpace.Cosine allMatches)
                      interface IDisposable with
                          member _.Dispose() =
                              Interlocked.Increment(&disposeCount) |> ignore
                    }

                let rag =
                    RagOptions.create aiFactory profile embedder
                    |> RagOptions.withRetrievalPipeline disposablePipeline

                let app =
                    ServerApp.empty
                    |> ServerApp.withStorage (InMemoryBlobStorage() :> IBlobStorage)
                    |> withRAG rag
                    |> ServerApp.resolve

                let services = ServiceCollection() :> IServiceCollection

                let services =
                    ToolUp.Platform.Tests.Support.TestSubstrate.applyServiceConfig app services

                if withAdmission then
                    register
                        {
                            Collections = [ policies "" ]
                            Files = []
                        }
                        services
                    |> ignore

                let sp = services.BuildServiceProvider()
                let resolved = sp.GetRequiredService<IRetrievalPipeline>()

                let pool =
                    ScoredPool.retrieve RetrievalScoreSpace.Fused resolved request (caller [])
                    |> Async.RunSynchronously

                Expect.equal
                    pool.Space
                    RetrievalScoreSpace.Cosine
                    (sprintf "IScoredRetrievalPipeline survives (withAdmission=%b)" withAdmission)

                sp.Dispose()

                Expect.equal
                    disposeCount
                    0
                    (sprintf
                        "container shutdown never disposes the caller-supplied pipeline (withAdmission=%b)"
                        withAdmission)

                (disposablePipeline :?> IDisposable).Dispose()

                Expect.equal
                    disposeCount
                    1
                    (sprintf "caller disposes the substituted pipeline exactly once (withAdmission=%b)" withAdmission)
        }

        test "the default pipeline answers an excluded caller from the collections it may read" {
            let rag =
                RagOptions.create aiFactory profile lexicalEmbedder
                |> RagOptions.withoutSparseIndex

            let sp, pipeline = defaultPipelineWith rag 10
            use _ = sp

            let forAnonymous =
                pipeline.Retrieve deploymentRequest anonymous |> Async.RunSynchronously |> ids

            Expect.equal
                (List.sort forAnonymous)
                [ "faq-amber"; "faq-birch"; "faq-cedar"; "faq-delta"; "faq-ember" ]
                "ten higher-ranked policy chunks take none of an excluded caller's five slots"

            let forAnalyst =
                pipeline.Retrieve deploymentRequest (caller [ "analyst" ])
                |> Async.RunSynchronously
                |> ids

            Expect.isTrue
                (forAnalyst |> List.forall _.StartsWith("policy-"))
                "an admitted analyst reads the higher-ranked policies"
        }

        test "restricted chunks leave the scores an excluded caller reads unchanged" {
            let rag = RagOptions.create aiFactory profile lexicalEmbedder
            let spAlone, alone = defaultPipelineWith rag 0
            use _ = spAlone
            let spBeside, beside = defaultPipelineWith rag 2
            use _ = spBeside

            let read (pipeline: IRetrievalPipeline) =
                ScoredPool.retrieve RetrievalScoreSpace.Fused pipeline deploymentRequest anonymous
                |> Async.RunSynchronously

            let withoutPolicies = read alone
            let besidePolicies = read beside

            Expect.equal besidePolicies.Space RetrievalScoreSpace.Fused "the default composition fuses"

            let scoreAlone =
                withoutPolicies.Matches |> List.map (fun m -> m.ChunkId, m.Score) |> Map.ofList

            for m in besidePolicies.Matches do
                Expect.equal (Some m.Score) (scoreAlone.TryFind m.ChunkId) $"{m.ChunkId} scores as it does alone"

            Expect.equal
                (besidePolicies.Matches |> List.map (fun m -> m.ChunkId, m.Score))
                (withoutPolicies.Matches |> List.map (fun m -> m.ChunkId, m.Score))
                "the same FAQ chunks, in the same order, with the same scores"

            let gated (pool: ScoredPool) =
                pool.Matches
                |> List.filter (fun m -> RetrievalScoreSpace.admits pool.Space (Some 0.5) m.Score)
                |> ids

            Expect.equal (gated besidePolicies) (gated withoutPolicies) "a MinScore gate keeps the same chunks"
        }
    ]