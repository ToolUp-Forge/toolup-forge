module ToolUp.KnowledgeBase.Server.AICompose

open System
open System.Collections.Generic
open System.Text
open System.Text.Json
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.AI.AICompose
open ToolUp.RAG.IngestionTypes
open SharedTypes
open KnowledgeBase.ServerIndexStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Compose

// Built-in AI tools that surface the KnowledgeBase to the assistant
// directly — separate from the `list_narratives` / `get_narrative`
// tools which query `INarrativeStore`. Documents committed via
// narrative-commit, uploads, and notes all flow into the KB; this
// gives the assistant a way to enumerate them by name and fetch the
// raw content without going through vector retrieval.
//
// RAG retrieval (the default `RAGPromptBuilder.withRetrieval` path)
// still injects relevant chunks into the system prompt every turn —
// but it ranks by cosine similarity over the full deployment-scoped
// corpus and can miss documents the user is asking about by name in
// a noisy corpus. These tools complement RAG: the assistant can call
// `list_kb_documents` to discover what's there, then `get_kb_document`
// to fetch a specific document's full content when it knows the
// document is what the user wants.
//
// Both tools are scoped to the request's `StorageScope`. A user in
// one team / session only sees their own scope's KB content (GP 4).

// ─── JSON helpers ────────────────────────────────────────────────

let private fableJsonOptions =
    ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options

let private fableSerialize (value: obj) : string =
    JsonSerializer.Serialize(value, fableJsonOptions)

// ─── Scope / storage resolution ──────────────────────────────────

let private resolveScope (ctx: HttpContext) : StorageScope =
    match AccessContext.scopeOf ctx.Items with
    | Some s -> s
    | _ ->
        let userId =
            match AccessContext.callerIdOf ctx.Items with
            | Some id -> id
            | _ -> "anonymous"

        {
            ScopeId = userId
            Container = ScopeKey.container (ScopeKey.User(UserId userId))
            Persist = true
        }

/// A service from the request's container. The tools run per request with
/// only the request, so this is where they read what the deployment composed.
let private requestService<'T> (ctx: HttpContext) : 'T option =
    match ctx.RequestServices.GetService(typeof<'T>) with
    | :? 'T as service -> Some service
    | _ -> None

let private resolveStorage (ctx: HttpContext) : IBlobStorage option = requestService<IBlobStorage> ctx

/// Whether the caller may read its own scope's documents: always when the
/// deployment declares no knowledge collection, otherwise when an upload
/// collection's audience admits it. A request carrying no access context is
/// judged as an unresolved one.
let private ownDocumentsReadable (ctx: HttpContext) : bool =
    match requestService<KnowledgeCollections.KnowledgeCollectionSet> ctx with
    | Some set ->
        AccessContext.ofItems ctx.Items
        |> Option.defaultWith (fun () -> AccessContext.unresolved "KnowledgeBase.AICompose")
        |> KnowledgeCollections.KnowledgeCollection.admitsUploads set.Collections
    | _ -> true

// ─── list_kb_documents ───────────────────────────────────────────

let private listDefinition: AIToolDefinition = {
    Name = "list_kb_documents"
    Description =
        "List documents currently in the user's knowledge base — uploaded files, narrative commits from analysis pages, and free-form notes. Returns one summary per document with id, filename, file type, source kind (UploadedFile / FromNarrative / Note), upload timestamp, chunk count, and size in bytes. Use this BEFORE answering questions like 'what documents do I have?' or 'compare X and Y' — the knowledge base is the source of truth for what the user committed; vector retrieval may miss documents in a noisy corpus. Pass the resulting ids into `get_kb_document` to fetch full content. Results are scoped to the current user/team — the assistant cannot see other users' KB content."
    Parameters = []
    SourceModule = "ToolUp.KnowledgeBase"
    EmitsActions = None
    Location = ServerResident
    Surface = Both
    IsLiveInterface = false
    ResultBudget = DefaultResultBudget
    Effects = ToolEffectDeclaration.readContent
}

let private executeList (ctx: HttpContext) (_argsJson: string) : Async<string> = async {
    match resolveStorage ctx with
    | None ->
        return
            fableSerialize {|
                documents = ([]: KnowledgeDocument list)
                error = "No IBlobStorage registered — KnowledgeBase tools are unavailable in this deployment."
            |}
    | Some storage ->
        let scope = resolveScope ctx

        let! docs =
            if ownDocumentsReadable ctx then
                loadListing indexLogger storage scope.Container
            else
                async.Return []

        let summaries =
            docs
            |> List.map (fun d -> {|
                id = d.Id
                fileName = d.FileName
                fileType = d.FileType
                uploadedAt = d.UploadedAt
                chunkCount = d.ChunkCount
                sizeBytes = d.SizeBytes
                source = d.Source
                status = d.Status
            |})

        return fableSerialize {| documents = summaries |}
}

// ─── get_kb_document ─────────────────────────────────────────────

let private getDefinition: AIToolDefinition = {
    Name = "get_kb_document"
    Description =
        "Fetch the full raw content of a single knowledge-base document by id (discovered via `list_kb_documents`). Returns the document's filename, source kind, file type, chunk count, and `content` (the raw text — markdown for narratives and notes, extracted text for uploaded files). Use this when the user asks about a specific document by name, or when comparing two named documents that vector retrieval may not have surfaced both of. Returns an error object if the id is unknown or not visible to the current scope."
    Parameters = [
        {
            Name = "id"
            Type = "string"
            Description =
                "Document id (string) returned by `list_kb_documents`. Typically a GUID for narrative / upload sources."
            Required = true
            Default = None
        }
    ]
    SourceModule = "ToolUp.KnowledgeBase"
    EmitsActions = None
    Location = ServerResident
    Surface = Both
    IsLiveInterface = false
    ResultBudget = DefaultResultBudget
    Effects = ToolEffectDeclaration.readContent
}

let private executeGet (ctx: HttpContext) (argsJson: string) : Async<string> = async {
    let id =
        try
            let doc = JsonDocument.Parse(argsJson)

            match doc.RootElement.TryGetProperty("id") with
            | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
            | _ -> ""
        with _ ->
            ""

    if String.IsNullOrWhiteSpace id then
        return
            fableSerialize {|
                error = "Required argument 'id' is missing. Call list_kb_documents first to get valid ids."
            |}
    else
        match resolveStorage ctx with
        | None ->
            return
                fableSerialize {|
                    error = "No IBlobStorage registered."
                    id = id
                |}
        | Some storage ->
            let scope = resolveScope ctx

            let! docs =
                if ownDocumentsReadable ctx then
                    loadListing indexLogger storage scope.Container
                else
                    async.Return []

            match docs |> List.tryFind (fun d -> d.Id = id) with
            | None ->
                return
                    fableSerialize {|
                        error =
                            "No document with that id is visible to this scope. It may belong to a different user or team, or have been deleted."
                        id = id
                    |}
            | Some doc ->
                // Mirrors KB's internal storage convention from
                // `Documents.fs` and `Narrative.fs` under
                // `src/ToolUp.KnowledgeBase.Server/Server/Api/`.
                let rawBlobName = sprintf "knowledge/%s/%s" doc.Id doc.FileName
                let! result = storage.Download(scope.Container, rawBlobName)

                match result with
                | Ok bytes ->
                    let content = Encoding.UTF8.GetString bytes

                    return
                        fableSerialize {|
                            id = doc.Id
                            fileName = doc.FileName
                            fileType = doc.FileType
                            source = doc.Source
                            chunkCount = doc.ChunkCount
                            content = content
                        |}
                | Error msg ->
                    return
                        fableSerialize {|
                            error = sprintf "Could not read document content: %s" msg
                            id = id
                        |}
}

// ─── Registration ────────────────────────────────────────────────

let private builtInTools: (AIToolDefinition * (HttpContext -> string -> Async<string>)) list = [
    (listDefinition, executeList)
    (getDefinition, executeGet)
]

/// Warn when the Knowledge Base is composed on a declared multi-instance
/// deployment (`ReplicaCount > 1`) over blob storage that does NOT support
/// conditional writes — and only then.
///
/// Every `index.json` write goes through `IndexStorage.updateIndexEntries`,
/// the guarded read-modify-write over `BlobMapStore`. On a backend with conditional writes that
/// helper replays a lost precondition, so replicas writing the index
/// concurrently lose nothing and there is nothing to warn about. On a
/// backend without them it falls back to unconditional writes: the
/// per-process lock still serialises one replica's writers, but two
/// replicas can clobber each other's index entries. That is the case this
/// warns about, naming the backend.
///
/// The capability is the helper's own probe (`BlobMapStore`
/// `SupportsConditionalWrites`), not a type test, because a decorator can
/// implement the conditional seam over a store that does not honour it.
/// The storage is the last `IBlobStorage` instance registered in the
/// service collection at preflight — after every companion's
/// `ServiceConfig` has run. `Warning`, not `Error`: many deployments
/// funnel knowledge-base writes through a single replica.
type internal KnowledgeBaseIndexInstanceValidator(serverConfig: ServerConfig, services: IServiceCollection) =

    let composedStorage () : IBlobStorage option =
        services
        |> Seq.filter (fun d ->
            not (isNull d.ServiceType)
            && d.ServiceType = typeof<IBlobStorage>
            && not d.IsKeyedService)
        |> Seq.tryLast
        |> Option.bind (fun d ->
            match d.ImplementationInstance with
            | :? IBlobStorage as storage -> Some storage
            | _ -> None)

    // The KB platform container: probing it writes nothing on a
    // conditional backend (an `IfMatch` against an absent blob is refused).
    static let probeContainer = ScopeKey.PlatformContainer

    interface ConfigValidation.IConfigValidator with
        member _.Name = "knowledge-base:index-instance"
        member _.Timeout = ConfigValidation.IConfigValidator.defaultTimeout

        member _.Validate() = async {
            if serverConfig.MultiInstance.ReplicaCount <= 1 then
                return ConfigValidation.ValidationResult.Ok
            else
                match composedStorage () with
                | None ->
                    return
                        ConfigValidation.ValidationResult.Warning(
                            sprintf
                                "Knowledge Base is composed with ServerConfig.MultiInstance.ReplicaCount = %d, and the composed blob storage is not registered as an instance, so whether it supports conditional writes cannot be checked. Knowledge-base index writes go through the guarded read-modify-write helper (BlobMapStore); on a backend without conditional writes two replicas can lose each other's index entries. Use a backend implementing IConditionalBlobStorage for multi-instance deployments."
                                serverConfig.MultiInstance.ReplicaCount
                        )
                | Some storage ->
                    let backend = storage.GetType().Name

                    let! conditional = async {
                        try
                            let! supported = indexWritesAreConditional storage probeContainer
                            return Ok supported
                        with ex ->
                            return Error ex.Message
                    }

                    match conditional with
                    | Ok true -> return ConfigValidation.ValidationResult.Ok
                    | Ok false ->
                        return
                            ConfigValidation.ValidationResult.Warning(
                                sprintf
                                    "Knowledge Base is composed with ServerConfig.MultiInstance.ReplicaCount = %d over blob storage %s, which does not support conditional writes. Knowledge-base index writes go through the guarded read-modify-write helper (BlobMapStore), which on this backend falls back to unconditional writes, so two replicas writing the index concurrently can lose an entry or a status update (the document's blob and chunks persist; its index.json entry is clobbered). Use a backend implementing IConditionalBlobStorage, or funnel knowledge-base writes through a single replica."
                                    serverConfig.MultiInstance.ReplicaCount
                                    backend
                            )
                    | Error reason ->
                        return
                            ConfigValidation.ValidationResult.Warning(
                                sprintf
                                    "Knowledge Base is composed with ServerConfig.MultiInstance.ReplicaCount = %d over blob storage %s, and the conditional-write probe failed (%s), so index writes may fall back to unconditional writes that two replicas can clobber. Use a backend implementing IConditionalBlobStorage for multi-instance deployments."
                                    serverConfig.MultiInstance.ReplicaCount
                                    backend
                                    reason
                            )
        }

/// **Adds** the knowledge base's built-in AI tools (`list_kb_documents`,
/// `get_kb_document`) to the deployment's AI tools — which the AI tier
/// registers when it is composed — and its registrations as a contribution
/// under its own id. Among them is its ingestion-status observer, so a root
/// passes none to `RagOptions.withIngestionObserver`. Call it on the
/// composition root, on either side of `AICompose.withAI` /
/// `RAGCompose.withRAG`:
///
///     ServerApp.empty
///     |> ServerApp.withConfig config
///     |> ServerApp.addModules modules
///     |> ToolUp.KnowledgeBase.Server.AICompose.register
///     |> RAGCompose.withRAG ragOptions
///     |> ServerApp.run
let register (app: ServerApp) : ServerApp =
    let baseWithTools = {
        app with
            AITools = app.AITools @ builtInTools
    }

    // Warn at startup on a declared multi-instance deployment whose blob
    // storage cannot do conditional writes. Registered from `ServiceConfig`
    // (not through `withConfigValidator`) because it reads the composed
    // `IBlobStorage` out of the service collection, which only exists there.
    let registerIndexInstanceValidator (s: IServiceCollection) : IServiceCollection =
        s.AddSingleton<ConfigValidation.IConfigValidator>(
            KnowledgeBaseIndexInstanceValidator(baseWithTools.Config, s) :> ConfigValidation.IConfigValidator
        )

    // Register the KB offboard-purge hook when the deployment
    // opted into the tenant-lifecycle substrate. Contributed as a
    // `Contribution.service` (the seam `ServerApp.withCspContributor`
    // also feeds), gated on the same
    // `TenantLifecycle = FeatureMode.Enabled` switch the core
    // `ComposeTenantLifecycle` gates on. The hook self-`Skipped`s when no
    // `IBlobStorage` is composed, so the gate is the only condition.
    let registerLifecycleHook (s: IServiceCollection) : IServiceCollection =
        match baseWithTools.Config.TenantLifecycle with
        | FeatureMode.Enabled ->
            s.AddSingleton<ITenantLifecycle>(fun (sp: IServiceProvider) -> KnowledgeBaseLifecycle.create sp)
        | FeatureMode.Disabled -> s

    // The request-free narrative-commit door. Registered
    // unconditionally with the knowledge base, on the same argument the
    // fact companion registers its disclosure gate by: a deployment
    // cannot compose the knowledge base and then find the programmatic
    // door missing. It is a lazy factory over the container and holds no
    // state, so a deployment where nothing ever commits programmatically
    // pays one unused singleton and no call (GP 13). Its ABSENCE is what
    // makes every programmatic producer dormant on a deployment with no
    // knowledge base — which is the other half of that double gate, and
    // it is enforced by there being no other registration site.
    let registerNarrativeIngestor (s: IServiceCollection) : IServiceCollection =
        s.AddSingleton<INarrativeIngestor>(fun (sp: IServiceProvider) ->
            KnowledgeBase.ServerApiNarrativeIngestor.create sp)

    // The observer that settles a document's status as RAG ingests it. The
    // knowledge base builds it, because it alone knows its attempt store and
    // catalog, and RAG calls every observer the container holds. The identity
    // beside it is how RAG knows one a root also passed by hand. A deployment
    // that composes no RAG never resolves either.
    let registerIngestionObserver (s: IServiceCollection) : IServiceCollection =
        s
            .AddSingleton<IIngestionStatusObserver>(fun (sp: IServiceProvider) ->
                KnowledgeBase.ServerIngestionObserver.ofServices sp)
            .AddSingleton<IEqualityComparer<IIngestionStatusObserver>>(
                KnowledgeBase.ServerIngestionObserver.observerIdentity
            )

    let register (s: IServiceCollection) =
        s
        |> registerLifecycleHook
        |> registerNarrativeIngestor
        |> registerIngestionObserver
        |> registerIndexInstanceValidator

    // The knowledge base's registrations are a contribution under its own
    // id.
    baseWithTools
    |> ServerApp.addContribution (Contribution.service (ComponentId.forCompanionSlot "ToolUp.KnowledgeBase") register)
    |> ServerApp.withAuditEvents (
        AuditEventFamily.registration KnowledgeBase.ServerKnowledgeAuditEvents.KnowledgeAuditEvent.family
    )

/// **Sets** the knowledge collections the deployment's knowledge base answers
/// from; a later call replaces them. Each declared file is read beside the
/// application now, and a malformed declaration, or a file that is absent or
/// does not hash to its declaration, raises
/// `KnowledgeCollectionRefusedException` naming the collection, the path and
/// both hashes, so the application does not start. At start each file is
/// ingested once into the deployment-wide knowledge container under the
/// collection's tag, and the composed retrieval answers a caller only from
/// the collections its audience admits (`KnowledgeCollection.admission`). A
/// grounded narrative's gate resolves a `knowledge:` citation of a declared
/// file through the citable reference kind registered beside them
/// (`KnowledgeCitableReferenceKind`). An empty list composes nothing, and
/// retrieval is as it was:
///
///     ServerApp.empty
///     |> ToolUp.KnowledgeBase.Server.AICompose.register
///     |> ToolUp.KnowledgeBase.Server.AICompose.withCollections collections
///     |> RAGCompose.withRAG ragOptions
let withCollections (collections: KnowledgeCollections.KnowledgeCollection list) (app: ServerApp) : ServerApp =
    let files =
        KnowledgeCollections.KnowledgeCollection.verify AppContext.BaseDirectory collections

    let register (s: IServiceCollection) =
        let s =
            KnowledgeCollections.register
                {
                    Collections = collections
                    Files = files
                }
                s

        if List.isEmpty collections then
            s
        else
            KnowledgeCitableReference.registerKind s

    app |> ServerApp.addServiceConfig register

/// **Sets** the knowledge collections the grounded narrative registered as
/// `narrativeKey` reads; a later call for the same narrative replaces them, and
/// an empty list reads none. Its run is given one tool, `read_knowledge`, that
/// retrieves passages from the declared files of those collections and, for an
/// uploads collection, from the documents uploaded to the scope the run carries,
/// each with the `knowledge:` reference the narrative cites it by (an upload's
/// pinned by the content hash its upload recorded); a narrative that reads none
/// is given no such tool and runs exactly as before. The start is refused when a
/// narrative reads a collection the composition does not declare, or one whose
/// audience does not admit the surface the narrative is published at
/// (`KnowledgeReads.problems`):
///
///     ServerApp.empty
///     |> ToolUp.KnowledgeBase.Server.AICompose.withCollections collections
///     |> GroundedNarratives.compose options [ dailyReport ]
///     |> ToolUp.KnowledgeBase.Server.AICompose.withKnowledgeReads dailyReport.Key [ "policies" ]
let withKnowledgeReads (narrativeKey: string) (collectionIds: string list) (app: ServerApp) : ServerApp =
    app
    |> ServerApp.addServiceConfig (KnowledgeCitableReference.registerReads narrativeKey collectionIds)

/// **Sets** the publication readers a passage of the declared collection
/// `collectionId` may be cited to; a later call for the same collection replaces
/// them, and an empty list names none. Each entry names a reader role and the
/// publishing scope it is read for: a reader the host admits only as a
/// publication's reader is shown a cited passage of the collection on a page of
/// that scope when it holds the role, from its identity provider or by a grant
/// for that scope, and has it withheld otherwise. A user of the application is
/// judged by the collection's audience, as at every other door. Naming a reader
/// admits it to no retrieval, listing, opening or search of the collection. The
/// start is refused when the collection is not declared, is not
/// `Authenticated`, holds the users' uploads, or names a reader twice or by
/// something that is not a name (`KnowledgeCitedTo`):
///
///     ServerApp.empty
///     |> ToolUp.KnowledgeBase.Server.AICompose.withCollections collections
///     |> ToolUp.KnowledgeBase.Server.AICompose.withCitedTo "policies" [
///         { PublishingScope = boardScopeId; Role = "board-readers" }
///     ]
let withCitedTo (collectionId: string) (readers: PublicationReaderGrant list) (app: ServerApp) : ServerApp =
    app
    |> ServerApp.addServiceConfig (KnowledgeCitableReference.registerCitedTo collectionId readers)