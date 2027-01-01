module ToolUp.KnowledgeBase.Server.KnowledgeCollections

open System
open System.IO
open System.Text.RegularExpressions
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.RAG.RetrievalAdmission
open SharedTypes
open KnowledgeBase.ServerIndexStorage
open KnowledgeBase.ServerApiDeps

// ─── Declared knowledge collections ──────────────────────────────────
//
// A collection is a declared tag scope over the existing knowledge base:
// no storage format moves. Its declared files are verified against their
// content hashes when the application is composed, and ingested once at
// start into the deployment-wide knowledge container under the
// collection's tag, through the ordinary upload path. Its upload source is
// the documents the deployment's users add to their own scopes. Retrieval
// is then narrowed to the collections the caller's audience admits: a
// declared file's chunks reach a caller its collection admits, the users'
// own documents reach a caller the upload collection admits, and nothing
// else in the deployment-wide container reaches anyone, the bytes an earlier
// start ingested for a file since replaced or dropped included. A deployment
// that declares no collection retrieves exactly as before.

/// One file a collection declares, as the composition names it.
type KnowledgeCollectionFile = {
    /// The file, relative to the application's base directory.
    Source: string
    /// `sha256:` and the lower-case hex SHA-256 of the file's raw bytes.
    ContentHash: string
}

/// Where a collection's documents come from.
[<RequireQualifiedAccess>]
type KnowledgeCollectionSource =
    /// Files the application ships beside itself, pinned by content hash.
    | Files of files: KnowledgeCollectionFile list
    /// The documents the deployment's users add to their own knowledge base
    /// under its ingestion and upload policy, by the container's name.
    | Uploads of container: string

/// Who may retrieve from a collection, in a published page's audience
/// vocabulary.
[<RequireQualifiedAccess>]
type KnowledgeCollectionAudience =
    /// Any caller, an anonymous one included.
    | Public
    /// Any identified caller.
    | Authenticated
    /// An identified caller holding at least one of the roles.
    | Scope of roles: string list
    /// The identified caller whose own scope is the relationship.
    | Client of relationship: string
    /// An identified caller holding one of the reader roles for the
    /// publishing scope.
    | Publication of readers: string list * publishingScope: string

/// A collection the composition declares.
type KnowledgeCollection = {
    /// The collection's identity: 1 to 32 lower-case ASCII letters, digits and
    /// `-`, beginning with a letter or a digit.
    Id: string
    /// What a reader is shown.
    DisplayName: string
    /// What the model is told the collection is for.
    Description: string
    Sources: KnowledgeCollectionSource list
    Audience: KnowledgeCollectionAudience
}

/// A declared file whose bytes hashed to its declaration when the
/// application was composed.
type VerifiedCollectionFile = {
    CollectionId: string
    File: KnowledgeCollectionFile
    /// Where the bytes were read.
    Path: string
}

/// What one start did for one declared file.
type CollectionIngestOutcome =
    /// Uploaded and tagged for the collection now.
    | Ingested of collectionId: string * source: string * documentId: string
    /// Already in the knowledge base by its content hash; tagged for the
    /// collection now.
    | Tagged of collectionId: string * source: string * documentId: string
    /// Already in the knowledge base under the collection; nothing done.
    | AlreadyIngested of collectionId: string * source: string * documentId: string

/// The application does not start: a declaration no host could honour, or a
/// declared file absent or not the bytes its hash names.
type KnowledgeCollectionRefusedException(refusals: string list) =
    inherit Exception("Knowledge collections refused: " + String.concat "; " refusals)
    member _.Refusals = refusals

/// The deployment's declared collections and their verified files: one
/// registration, which a later `withCollections` replaces.
type KnowledgeCollectionSet = {
    Collections: KnowledgeCollection list
    Files: VerifiedCollectionFile list
}

[<RequireQualifiedAccess>]
module KnowledgeCollection =

    /// The storage scope a collection's declared files are ingested into: the
    /// deployment-wide container, which no caller's own scope resolves to.
    let deploymentScope: StorageScope = {
        ScopeId = VectorScope.DeploymentContainer
        Container = VectorScope.DeploymentContainer
        Persist = true
    }

    /// The principal a start ingests declared files as.
    [<Literal>]
    let IngestingPrincipal = "_deployment"

    /// The document tag a collection's declared files carry: `collection-` and
    /// its id, which is its own normal form (`KnowledgeTags.normalise`).
    let tagOf (collectionId: string) : string = "collection-" + collectionId

    /// Whether `collection` declares files.
    let hasFiles (collection: KnowledgeCollection) : bool =
        collection.Sources
        |> List.exists (function
            | KnowledgeCollectionSource.Files _ -> true
            | KnowledgeCollectionSource.Uploads _ -> false)

    /// Whether `collection` holds the documents the deployment's users upload.
    let hasUploads (collection: KnowledgeCollection) : bool =
        collection.Sources
        |> List.exists (function
            | KnowledgeCollectionSource.Uploads _ -> true
            | KnowledgeCollectionSource.Files _ -> false)

    let private idPattern = Regex(@"\A[a-z0-9][a-z0-9-]{0,31}\z")
    let private hashPattern = Regex(@"\Asha256:[0-9a-f]{64}\z")

    let private holdsRole (ctx: AccessContext) (role: string) =
        (ctx.ModulePermissions
         |> ModulePermissions.tryFind role
         |> Option.exists (List.isEmpty >> not))
        || List.contains role ctx.TokenRoles

    let private holdsReaderRole (ctx: AccessContext) (publishingScope: string) (role: string) =
        List.contains role ctx.TokenRoles
        || ctx.PublicationGrants
           |> List.exists (fun g -> g.PublishingScope = publishingScope && g.Role = role)

    let private principalScopeIds (ctx: AccessContext) : Set<string> =
        [ ctx.UserId ]
        @ (ctx.TeamId |> Option.toList)
        @ (AccessContext.configScope ctx |> Option.map _.ScopeId |> Option.toList)
        |> Set.ofList

    /// Whether `audience` admits the caller `ctx`, as a published page's
    /// audience admits its reader: a publication reader is confined to the
    /// publications it reads, and a platform administrator is admitted to a
    /// role-scoped or client collection.
    let admits (ctx: AccessContext) (audience: KnowledgeCollectionAudience) : bool =
        match audience with
        | KnowledgeCollectionAudience.Public -> true
        | KnowledgeCollectionAudience.Publication(readers, publishingScope) ->
            AccessContext.isAuthenticated ctx
            && not (String.IsNullOrWhiteSpace publishingScope)
            && readers |> List.exists (holdsReaderRole ctx publishingScope)
        | _ when AccessContext.isPublicationReader ctx -> false
        | KnowledgeCollectionAudience.Authenticated -> AccessContext.isAuthenticated ctx
        | KnowledgeCollectionAudience.Scope roles ->
            AccessContext.isAuthenticated ctx
            && (AccessContext.canModifyPlatformConfig ctx
                || roles |> List.exists (holdsRole ctx))
        | KnowledgeCollectionAudience.Client relationship ->
            AccessContext.isAuthenticated ctx
            && (AccessContext.canModifyPlatformConfig ctx
                || Set.contains relationship (principalScopeIds ctx))

    /// What no host could honour in `collections`, one refusal per fault.
    let problems (collections: KnowledgeCollection list) : string list = [
        for id, count in collections |> List.countBy _.Id do
            if count > 1 then
                sprintf "knowledge collection '%s' is declared more than once" id

        for c in collections do
            if not (idPattern.IsMatch c.Id) then
                sprintf
                    "knowledge collection '%s': the id is not 1 to 32 lower-case letters, digits and '-' beginning with a letter or a digit"
                    c.Id

            if String.IsNullOrWhiteSpace c.DisplayName then
                sprintf "knowledge collection '%s': the display name is blank" c.Id

            if String.IsNullOrWhiteSpace c.Description then
                sprintf "knowledge collection '%s': the description is blank" c.Id

            if List.isEmpty c.Sources then
                sprintf "knowledge collection '%s' declares no source" c.Id

            for source in c.Sources do
                match source with
                | KnowledgeCollectionSource.Files [] ->
                    sprintf "knowledge collection '%s': a files source names no file" c.Id
                | KnowledgeCollectionSource.Files files ->
                    for file in files do
                        if not (hashPattern.IsMatch file.ContentHash) then
                            sprintf
                                "knowledge collection '%s': %s declares the hash %s, which is not sha256: and 64 lower-case hex digits"
                                c.Id
                                file.Source
                                file.ContentHash

                    for path, count in files |> List.countBy _.Source do
                        if count > 1 then
                            sprintf "knowledge collection '%s' names %s twice" c.Id path
                | KnowledgeCollectionSource.Uploads container ->
                    if String.IsNullOrWhiteSpace container then
                        sprintf "knowledge collection '%s': the upload container is unnamed" c.Id

            match c.Audience with
            | KnowledgeCollectionAudience.Scope [] ->
                sprintf "knowledge collection '%s': a scope audience names no role" c.Id
            | KnowledgeCollectionAudience.Publication([], _) ->
                sprintf "knowledge collection '%s': a publication audience names no reader" c.Id
            | _ -> ()

        let uploads =
            collections
            |> List.collect (fun c ->
                c.Sources
                |> List.choose (function
                    | KnowledgeCollectionSource.Uploads _ -> Some c.Id
                    | KnowledgeCollectionSource.Files _ -> None))

        if uploads.Length > 1 then
            sprintf
                "the upload path is declared %d times (%s): a host writes each caller's uploads to one place"
                uploads.Length
                (String.concat ", " uploads)
    ]

    let private hashOf (bytes: byte[]) =
        "sha256:"
        + Convert.ToHexString(Security.Cryptography.SHA256.HashData bytes).ToLowerInvariant()

    let private hashMismatch (collectionId: string) (file: KnowledgeCollectionFile) (actual: string) =
        sprintf
            "knowledge collection '%s': %s hashes to %s, and the collection declares %s"
            collectionId
            file.Source
            actual
            file.ContentHash

    /// Verify `collections` against the files under `baseDirectory`, raising
    /// `KnowledgeCollectionRefusedException` with every refusal when a
    /// declaration is malformed or a declared file is absent or does not hash
    /// to its declaration. Each refusal names the collection, the path and,
    /// for a mismatch, both hashes.
    let verify (baseDirectory: string) (collections: KnowledgeCollection list) : VerifiedCollectionFile list =
        match problems collections with
        | _ :: _ as refusals -> raise (KnowledgeCollectionRefusedException refusals)
        | [] ->
            let outcomes = [
                for c in collections do
                    for source in c.Sources do
                        match source with
                        | KnowledgeCollectionSource.Uploads _ -> ()
                        | KnowledgeCollectionSource.Files files ->
                            for file in files do
                                let path = Path.Combine(baseDirectory, file.Source)

                                if not (File.Exists path) then
                                    Error(
                                        sprintf
                                            "knowledge collection '%s': %s is not beside the application"
                                            c.Id
                                            file.Source
                                    )
                                else
                                    let actual = hashOf (File.ReadAllBytes path)

                                    if actual <> file.ContentHash then
                                        Error(hashMismatch c.Id file actual)
                                    else
                                        Ok {
                                            CollectionId = c.Id
                                            File = file
                                            Path = path
                                        }
            ]

            match
                outcomes
                |> List.choose (function
                    | Error refusal -> Some refusal
                    | Ok _ -> None)
            with
            | [] ->
                outcomes
                |> List.choose (function
                    | Ok verified -> Some verified
                    | Error _ -> None)
            | refusals -> raise (KnowledgeCollectionRefusedException refusals)

    /// Whether `doc` holds content: neither its ingestion nor its upload was
    /// refused.
    let internal live (doc: KnowledgeDocument) : bool =
        match doc.Status with
        | Failed _
        | UploadRejected _ -> false
        | _ -> true

    let private tag (deps: KnowledgeApiDeps) (doc: KnowledgeDocument) (tagNames: string list) = async {
        match!
            KnowledgeBase.ServerApiDocuments.setDocumentTags deps {
                DocId = doc.Id
                Tags = doc.Tags @ tagNames
            }
        with
        | Ok _ -> ()
        | Error reason ->
            raise (
                KnowledgeCollectionRefusedException [
                    sprintf
                        "knowledge collection document %s could not be tagged %s: %s"
                        doc.FileName
                        (String.concat ", " tagNames)
                        reason
                ]
            )
    }

    /// Ingest each verified file into the scope `deps` names, under its
    /// collection's tag. Idempotent on the content hash: a file whose bytes
    /// are already a document there is tagged if it must be and ingested no
    /// second time, so a restart ingests nothing twice. Bytes several
    /// collections declare are one document, given every tag at once: a tag
    /// at a time would be an ingestion job each over the same chunks, and the
    /// last to land would decide which tags they carry. Identity is the
    /// content hash alone, so the path is deduplicated and never versioned by
    /// its file name. The bytes are re-read and re-hashed, and a file that no
    /// longer matches its declaration, or that the deployment's upload policy
    /// refuses, raises `KnowledgeCollectionRefusedException`.
    let ingest (deps: KnowledgeApiDeps) (files: VerifiedCollectionFile list) : Async<CollectionIngestOutcome list> = async {
        let deps =
            {
                deps with
                    Policies = {
                        deps.Policies with
                            Dedup = true
                            Versioning = false
                    }
            }
            |> KnowledgeApiDeps.inheritCatalogStore deps

        let declaredTags =
            files
            |> List.groupBy _.File.ContentHash
            |> List.map (fun (hash, declaring) -> hash, declaring |> List.map (fun f -> tagOf f.CollectionId))
            |> Map.ofList

        let outcomes = ResizeArray()
        // Each document and tag given here ahead of the file that declares it.
        let given = Collections.Generic.HashSet<string * string>()

        for verified in files do
            let tagName = tagOf verified.CollectionId
            let source = verified.File.Source
            let bytes = File.ReadAllBytes verified.Path
            let actual = hashOf bytes

            if actual <> verified.File.ContentHash then
                raise (KnowledgeCollectionRefusedException [ hashMismatch verified.CollectionId verified.File actual ])

            let hex = actual.Substring("sha256:".Length)

            let! index = (KnowledgeApiDeps.catalogStore deps).ListDocuments deps.Scope.Container

            let existing =
                match index with
                | Ok documents -> documents |> List.tryFind (fun d -> d.ContentHash = Some hex && live d)
                | Error error ->
                    raise (
                        KnowledgeCollectionRefusedException [
                            sprintf
                                "knowledge collection '%s': the knowledge index could not be read: %s"
                                verified.CollectionId
                                (KnowledgeBase.ServerKnowledgeCatalogStore.CatalogReadError.describe error)
                        ]
                    )

            let tagNames = declaredTags[verified.File.ContentHash]

            let giveAhead (docId: string) (tags: string list) =
                for other in tags |> List.except [ tagName ] do
                    given.Add(docId, other) |> ignore

            match existing with
            | Some doc when given.Remove(doc.Id, tagName) -> outcomes.Add(Tagged(verified.CollectionId, source, doc.Id))
            | Some doc when List.contains tagName doc.Tags ->
                outcomes.Add(AlreadyIngested(verified.CollectionId, source, doc.Id))
            | Some doc ->
                do! tag deps doc tagNames
                giveAhead doc.Id (List.except doc.Tags tagNames)
                outcomes.Add(Tagged(verified.CollectionId, source, doc.Id))
            | None ->
                let! doc =
                    KnowledgeBase.ServerApiDocuments.uploadTaggedDocumentCore
                        tagNames
                        false
                        deps
                        bytes
                        (Path.GetFileName source)

                match doc.Status with
                | UploadRejected reason ->
                    raise (
                        KnowledgeCollectionRefusedException [
                            sprintf
                                "knowledge collection '%s': %s was refused by the upload policy: %s"
                                verified.CollectionId
                                source
                                reason
                        ]
                    )
                | _ ->
                    // Tagged at upload, so its one extraction stamps the
                    // tags. Only a document the upload deduplicated onto (one
                    // another start uploaded meanwhile) can come back without
                    // one.
                    if tagNames |> List.exists (fun t -> not (List.contains t doc.Tags)) then
                        do! tag deps doc tagNames

                    giveAhead doc.Id tagNames
                    outcomes.Add(Ingested(verified.CollectionId, source, doc.Id))

        return List.ofSeq outcomes
    }

    /// Whether `m` carries the tag of the files collection `collectionId`.
    let internal carriesTagOf (collectionId: string) (m: VectorMatch) : bool =
        m.Metadata.TryFind(KnowledgeTags.metadataKey (tagOf collectionId)) = Some KnowledgeTags.MetadataValue

    /// `admission`, with `holds` deciding whether the files collection of that
    /// id holds a deployment-scope match.
    let internal admissionBy
        (holds: string -> VectorMatch -> bool)
        (collections: KnowledgeCollection list)
        : IRetrievalAdmission =
        { new IRetrievalAdmission with
            member _.Admit context matches =
                async.Return(
                    if List.isEmpty collections then
                        matches
                    else
                        let admitted = collections |> List.filter (fun c -> admits context c.Audience)

                        let files = admitted |> List.filter hasFiles
                        let uploads = admitted |> List.exists hasUploads

                        matches
                        |> List.filter (fun m ->
                            let isFact =
                                m.Metadata.TryFind ChunkMetadata.OriginKey
                                |> Option.exists (fun v -> ChunkOrigin.fromMetadataValue v = Fact)

                            isFact
                            || match m.Scope with
                               | Platform -> true
                               | Deployment -> files |> List.exists (fun c -> holds c.Id m)
                               | Team _
                               | User _ -> uploads)
                )
        }

    /// The retrieval admission over `collections`. With none declared every
    /// match is admitted. Otherwise a fact is admitted (its disclosure policy
    /// governs it), a platform-scope match is admitted (the platform knowledge
    /// base is the operator's, outside the composition), a deployment-scope
    /// match is admitted when it carries the tag of a files collection the
    /// caller's audience admits, and a team or user match (the users' own
    /// documents) when an upload collection admits the caller. It has only the
    /// tag to read, which a file the collection used to declare carries too;
    /// the admission `AICompose.withCollections` registers admits only the
    /// documents of the files declared now.
    let admission (collections: KnowledgeCollection list) : IRetrievalAdmission = admissionBy carriesTagOf collections

    /// Whether the caller may read the users' own documents through the
    /// knowledge base's assistant tools: always when no collection is
    /// declared, otherwise when an upload collection admits it.
    let admitsUploads (collections: KnowledgeCollection list) (context: AccessContext) : bool =
        List.isEmpty collections
        || collections |> List.exists (fun c -> admits context c.Audience && hasUploads c)

    /// Whether the caller may read the users' own documents through the
    /// document manager: when an upload collection admits it, and always when
    /// none is declared. A composition that declares only files says nothing of
    /// who reads what its users upload, so their manager keeps working.
    let internal admitsDocumentManager (collections: KnowledgeCollection list) (context: AccessContext) : bool =
        not (List.exists hasUploads collections) || admitsUploads collections context

/// The documents each files collection holds: the ones this process's start
/// found or ingested for the files the composition declares.
///
/// A document ingested for an earlier declaration keeps its record, its bytes
/// and its tagged chunks, so a citation of it still resolves as superseded.
/// What a collection serves is read from this start's own declaration and
/// never written to the shared store, so an ingestion job finishing late
/// cannot bring replaced bytes back, and two releases over one store, as
/// during a rolling deployment, each serve what they declare.
type internal HeldDocuments() =
    [<VolatileField>]
    let mutable held: Set<string * string> option = None

    /// Replace what is held with the documents `outcomes` name.
    member _.Hold(outcomes: CollectionIngestOutcome list) : unit =
        held <-
            outcomes
            |> List.map (function
                | Ingested(collectionId, _, documentId)
                | Tagged(collectionId, _, documentId)
                | AlreadyIngested(collectionId, _, documentId) -> collectionId, documentId)
            |> Set.ofList
            |> Some

    /// Whether `collectionId` holds the document `m` is a chunk of. Until a
    /// start has begun no document is known, and the chunk's tag decides.
    member _.Holds (collectionId: string) (m: VectorMatch) : bool =
        match held with
        | None -> KnowledgeCollection.carriesTagOf collectionId m
        | Some documents ->
            ChunkId.tryParse m.ChunkId
            |> Option.exists (fun chunk -> documents.Contains(collectionId, chunk.DocumentId))

/// Ingests the declared files at start, into the scope `deps` names, and
/// records in `held` the documents they are. A refusal fails the start, and
/// no declared file is served until every one is ingested.
type internal KnowledgeCollectionIngestion
    (set: KnowledgeCollectionSet, deps: Lazy<KnowledgeApiDeps>, held: HeldDocuments) =
    interface IHostedService with
        member _.StartAsync cancellationToken =
            held.Hold []

            if set.Files.IsEmpty then
                Task.CompletedTask
            else
                Async.StartAsTask(
                    async {
                        let! outcomes = KnowledgeCollection.ingest deps.Value set.Files
                        held.Hold outcomes
                    },
                    cancellationToken = cancellationToken
                )
                :> Task

        member _.StopAsync _ = Task.CompletedTask

/// The registrations `AICompose.withCollections` adds: the set (replacing an
/// earlier one in place), the documents its collections hold, the retrieval
/// admission, the document manager's admission and the start-time ingestion,
/// each once.
let internal register (set: KnowledgeCollectionSet) (s: IServiceCollection) : IServiceCollection =
    match
        s
        |> Seq.tryFindIndex (fun d -> d.ServiceType = typeof<KnowledgeCollectionSet> && not d.IsKeyedService)
    with
    | Some index -> s[index] <- ServiceDescriptor.Singleton<KnowledgeCollectionSet>(set)
    | None when set.Collections.IsEmpty -> ()
    | None ->
        s.AddSingleton<KnowledgeCollectionSet>(set) |> ignore

        s.AddSingleton<HeldDocuments>() |> ignore

        s.AddSingleton<IRetrievalAdmission>(fun (sp: IServiceProvider) ->
            KnowledgeCollection.admissionBy
                (sp.GetRequiredService<HeldDocuments>().Holds)
                (sp.GetRequiredService<KnowledgeCollectionSet>().Collections))
        |> ignore

        s.AddSingleton<OwnDocumentAdmission>(fun (sp: IServiceProvider) -> {
            Admits =
                KnowledgeCollection.admitsDocumentManager (sp.GetRequiredService<KnowledgeCollectionSet>().Collections)
        })
        |> ignore

        s.AddSingleton<IHostedService>(fun (sp: IServiceProvider) ->
            let deps =
                lazy
                    {
                        KnowledgeApiDeps.resolveFrom
                            sp
                            ResolvedScope.anonymous
                            (Some KnowledgeCollection.deploymentScope)
                            KnowledgeCollection.IngestingPrincipal with
                            PublishInventory = fun () -> async.Return()
                    }

            new KnowledgeCollectionIngestion(
                sp.GetRequiredService<KnowledgeCollectionSet>(),
                deps,
                sp.GetRequiredService<HeldDocuments>()
            )
            :> IHostedService)
        |> ignore

    s