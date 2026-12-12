// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The two doors a narrative's citations pass after it is written — the
/// knowledge-base commit and the retrieval of the chunks it was indexed as —
/// driven the way a deployment drives them, so the citation tests of each
/// reference kind ask both doors the same question.
module ToolUp.Platform.Tests.InProcess.CitationDoorFixtures

open System
open System.Threading
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Narrative
open ToolUp.Platform.Infra.IVectorStore
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.RAG.IngestionTypes
open SharedTypes
open KnowledgeBase.ServerApiDeps
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing
open ToolUp.Facts

/// An issuer that issues nothing: the doors past publication judge
/// citations and certify none.
let noIssuer =
    { new IGroundingCertificateIssuer with
        member _.Issue(_, _, _, _) =
            async.Return(Error CertificateError.SigningUnavailable)
    }

/// A fact disclosure gate answering `verdicts`, an id it does not name
/// withheld as an unknown fact (the contract the real gate honours).
let presetFacts (verdicts: Map<string, FactDisclosureVerdict>) : IFactDisclosureGate =
    { new IFactDisclosureGate with
        member _.Check(_, _, _, factIds) =
            factIds
            |> List.distinct
            |> List.map (fun id -> id, verdicts.TryFind id |> Option.defaultValue (FactNotDisclosable "unknown-fact"))
            |> Map.ofList
            |> async.Return
    }

/// The fact tier's citation gate — its narrative grounding gate — over an
/// empty fact store, judging Facts by `facts` and resolving `kinds`.
let factTierGate (facts: IFactDisclosureGate) (kinds: ICitableReferenceKind list) : ICitationDisclosureGate =
    let store =
        BlobFactStore.create (InMemoryBlobStorage()) (InMemoryEventStore.InMemoryEventStore())

    FactNarrativeGroundingGate.create store facts None kinds noIssuer :?> ICitationDisclosureGate

let private silentNotifications =
    { new INotificationChannel with
        member _.Publish(_, _) = async.Return()

        member _.Subscribe(_, _) =
            async.Return Unchecked.defaultof<NotificationSubscriptionId>

        member _.Unsubscribe _ = async.Return()
    }

/// Knowledge-base deps for `principal` committing into `scope`'s container,
/// judging citations through `gate` (none: the ungated path).
let kbDeps (gate: ICitationDisclosureGate option) (scope: ResolvedScope) (principal: string) : KnowledgeApiDeps = {
    Storage = InMemoryBlobStorage()
    Queue = Some(IngestionQueue())
    OcrProvider = ToolUp.RAG.NoOpDocUnderstanding.createOcrProvider ()
    TableExtractor = ToolUp.RAG.NoOpDocUnderstanding.createTableExtractor ()
    Notifications = silentNotifications
    Logger = Logger.silent
    Scope = {
        ScopeId = scope.ScopeId
        Container = "kb-" + scope.ScopeId
        Persist = true
    }
    UserId = UserId principal
    VectorScope = Deployment
    VectorStore = None
    IndexLifecycle = None
    EventStore = None
    EmbeddingProvider = None
    NarrativeStore = None
    AccessContext = AccessContexts.forSubject (AuthenticatedUser principal)
    OriginalResolver = KnowledgeBase.ServerOriginalSourceResolver.createDefault ()
    AuditLog = NoOpAuditLog()
    RecordEnqueue = ignore
    PublishInventory = fun () -> async.Return()
    EnsureContextWriteAllowed = fun () -> async { return Ok() }
    ScopeResolvedFromRequest = true
    Policies = KnowledgePolicies.defaults
    DataObjectStore = None
    ContentScanner = None
    DisclosureGate = gate |> Option.map (fun g -> g, scope)
    UrlFetcher = None
}

/// A one-section narrative of `elements`, with the provenance a commit needs.
let narrative (elements: NarrativeElement list) : IngestNarrativeRequest = {
    Document = {
        Title = "Citations"
        Subtitle = None
        Sections = [
            {
                Id = "s1"
                Heading = "Results"
                Subheading = None
                Elements = elements
            }
        ]
        Provenance =
            Some {
                ModuleId = "citations"
                PageRoute = None
                GeneratedAt = DateTimeOffset.UtcNow
                SettingsKey = "k"
                SettingsDisplay = []
            }
        Lang = None
        CanonicalUrl = None
    }
    Overwrite = false
}

/// A narrative stating `value` as `reference`.
let stating (value: string) (reference: string) : IngestNarrativeRequest =
    narrative [
        Paragraph [ Text "The figure was "; Metric("figure", value, Some reference) ]
    ]

/// Commit `request` through `deps`: the `_factRefs` metadata of each chunk
/// it enqueued, or the refusal's reason.
let commit (deps: KnowledgeApiDeps) (request: IngestNarrativeRequest) : Async<Result<string option list, string>> = async {
    match! KnowledgeBase.ServerApiNarrative.ingestNarrative deps request with
    | Error(IngestFailed reason) -> return Error reason
    | Error other -> return Error(sprintf "%A" other)
    | Ok _ ->
        let queue = deps.Queue |> Option.get :> IIngestionQueue

        match! queue.Dequeue CancellationToken.None with
        | Some lease ->
            return
                Ok(
                    lease.Job.Chunks
                    |> List.map (fun (_, chunk) -> chunk.Metadata.TryFind ChunkMetadata.FactRefsKey)
                )
        | None -> return Ok []
}

let private unitVec: float32 array =
    Array.init 8 (fun i -> if i = 0 then 1.0f else 0.0f)

type private ConstantEmbedder() =
    interface IEmbeddingProvider with
        member _.GenerateEmbedding _ = async { return unitVec }

        member _.GenerateEmbeddings texts =
            batchedFallback (fun _ -> async { return unitVec }) texts

        member _.Dimensions = 8
        member _.ProviderId = "test"
        member _.ModelId = "constant-v1"

/// The chunks a retrieval returns for `principal`, by id, when the index
/// holds one chunk per entry of `chunks` (its id and its `_factRefs`
/// metadata), judged by `disclosure` and `citations` as composed.
let retrieve
    (disclosure: IFactDisclosureGate option)
    (citations: ICitationDisclosureGate option)
    (scope: ResolvedScope)
    (principal: string)
    (chunks: (string * string option) list)
    : Async<string list> =
    async {
        use dir = TempDir.create "citation-doors"
        let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage

        use store =
            new ToolUp.RAG.InMemoryVectorStore.InMemoryVectorStore(
                storage,
                logger = Logger.silent,
                flushIntervalMs = 60000
            )

        let vectors = store :> IVectorStore

        for chunkId, refs in chunks do
            do!
                vectors.Upsert (User principal) chunkId unitVec {
                    Content = "chunk " + chunkId
                    Metadata =
                        refs
                        |> Option.map (fun value -> Map.ofList [ ChunkMetadata.FactRefsKey, value ])
                        |> Option.defaultValue Map.empty
                }

        let pipeline =
            new ToolUp.RAG.RetrievalPipeline.RetrievalPipeline(
                vectors,
                ConstantEmbedder(),
                ?disclosureGate = disclosure,
                ?citationDisclosure = citations
            )
            :> IRetrievalPipeline

        let request = {
            RetrievalRequest.create "q" [ User principal ] 10 Interleaved with
                FactScope = scope
        }

        let! results = pipeline.Retrieve request (AccessContexts.forSubject (AuthenticatedUser principal))
        return results |> List.map _.ChunkId |> List.sort
    }

/// What the two doors made of one stated citation.
type DoorVerdicts = {
    /// The `_factRefs` metadata the commit stamped on the narrative's
    /// chunks, or the refusal's reason.
    Committed: Result<string, string>
    /// Whether a retrieval returned the chunk carrying the citation.
    Retrieved: bool
}

/// Ask both doors about `reference` stated as `value`: commit a narrative
/// citing it through `gate`, then retrieve a chunk carrying it — the
/// commit's own metadata, or (refused) the citation as a commit would have
/// stamped it — through the same gate.
let throughBothDoors
    (gate: ICitationDisclosureGate option)
    (scope: ResolvedScope)
    (principal: string)
    (value: string)
    (reference: string)
    : Async<DoorVerdicts> =
    async {
        let! committed = commit (kbDeps gate scope principal) (stating value reference)

        let committed =
            committed |> Result.map (List.choose id >> List.distinct >> String.concat "|")

        let metadata =
            match committed with
            | Ok metadata -> metadata
            | Error _ ->
                NarrativeFacts.CitationRef.tryParse reference
                |> Option.map (List.singleton >> NarrativeFacts.CitationRef.encodeMetadata)
                |> Option.defaultValue reference

        let! retrieved = retrieve None gate scope principal [ "narrative", Some metadata ]

        return {
            Committed = committed
            Retrieved = not retrieved.IsEmpty
        }
    }