module ToolUp.KnowledgeBase.Server.KnowledgeCitableReference

open System
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Compose
open SharedTypes
open KnowledgeBase.ServerIndexStorage
open KnowledgeCollections

// ─── Knowledge cited for context ─────────────────────────────────────
//
// A grounded narrative may say why a figure moved when the reason is written
// down, citing the passage it read: a `knowledge:` reference, resolved by the
// grounding gate through the citable reference kind below exactly as any
// declared reference is. A passage names a document and never a figure, so
// the gate refuses a number whose only citation is one.
//
// A narrative reads only the collections it declares (`withKnowledgeReads`),
// and only their declared files: a citation names bytes the composition pins
// by their content hash, so the certificate that seals it names something a
// reader can find again. A passage is cited at the version of the document it
// was read from, and a citation is current only while the composition still
// declares that document's bytes.

/// A `knowledge:` reference, parsed: a passage of one version of a document in
/// a declared collection. `Locator` is the passage's position in that version,
/// the ordinal of the chunk it was retrieved as.
type KnowledgeReference = {
    CollectionId: string
    DocumentId: string
    Version: int
    Locator: int
}

[<RequireQualifiedAccess>]
module KnowledgeReference =

    let private grammar =
        Regex(@"\A([a-z0-9][a-z0-9-]{0,31})/([^/@#\s]+)@([1-9][0-9]{0,8})#(0|[1-9][0-9]{0,8})\z")

    /// The reference id (the part after `knowledge:`):
    /// `<collection id>/<document id>@<version>#<locator>`.
    let render (reference: KnowledgeReference) : string =
        sprintf "%s/%s@%d#%d" reference.CollectionId reference.DocumentId reference.Version reference.Locator

    /// The reference a narrative cites: `knowledge:` and its id.
    let cite (reference: KnowledgeReference) : string =
        NarrativeCitation.KnowledgeKind + ":" + render reference

    /// The reference id `id` renders, or `None` when it is not in the grammar.
    let tryParse (id: string) : KnowledgeReference option =
        if isNull id then
            None
        else
            let m = grammar.Match id

            if not m.Success then
                None
            else
                match Int32.TryParse m.Groups[3].Value, Int32.TryParse m.Groups[4].Value with
                | (true, version), (true, locator) ->
                    Some {
                        CollectionId = m.Groups[1].Value
                        DocumentId = m.Groups[2].Value
                        Version = version
                        Locator = locator
                    }
                | _ -> None

    /// A version of a document, as a superseded reference names its successor:
    /// `knowledge:<collection id>/<document id>@<version>`.
    let version (collectionId: string) (document: KnowledgeDocument) : string =
        sprintf "%s:%s/%s@%d" NarrativeCitation.KnowledgeKind collectionId document.Id document.Version

[<RequireQualifiedAccess>]
module KnowledgeCitation =

    /// The policy a withheld passage names: its collection's audience.
    let policyOf (collectionId: string) : string = "knowledge-collection:" + collectionId

    /// The reader a citation is judged for: the principal the narrative runs and
    /// publishes as, identified and holding no role.
    let readerOf (principal: string) : AccessContext =
        AccessContext.carrying "knowledge citation" (AuthenticatedUser principal)

    let private hasFiles (collection: KnowledgeCollection) =
        collection.Sources
        |> List.exists (function
            | KnowledgeCollectionSource.Files _ -> true
            | KnowledgeCollectionSource.Uploads _ -> false)

    let private live (document: KnowledgeDocument) =
        match document.Status with
        | Failed _
        | UploadRejected _ -> false
        | _ -> true

    /// The documents of `collection` the composition declares now: live, tagged
    /// for it, and holding bytes one of its declared files hashes to.
    let current (set: KnowledgeCollectionSet) (collection: KnowledgeCollection) (document: KnowledgeDocument) : bool =
        let declared =
            set.Files
            |> List.filter (fun f -> f.CollectionId = collection.Id)
            |> List.map (fun f -> f.File.ContentHash.Substring("sha256:".Length))

        live document
        && List.contains (KnowledgeCollection.tagOf collection.Id) document.Tags
        && document.ContentHash |> Option.exists (fun hash -> List.contains hash declared)

    /// The declared collection a narrative may cite: one `set` declares, with a
    /// files source.
    let citable (set: KnowledgeCollectionSet) (collectionId: string) : KnowledgeCollection option =
        set.Collections |> List.tryFind (fun c -> c.Id = collectionId && hasFiles c)

    /// What the reference id `id` resolves to for `reader`, against the
    /// deployment-wide container's `documents`:
    ///
    ///   * **unresolved** when it is not in the grammar, names no declared
    ///     collection with files, names no document of that collection, names a
    ///     version the document has not reached, or a passage that version does
    ///     not hold;
    ///   * **withheld** when the collection's audience does not admit `reader`,
    ///     naming the collection, never the passage;
    ///   * **superseded** when the document has moved to a later version, or the
    ///     composition no longer declares its bytes, naming the version that
    ///     replaced it when there is exactly one (the collection's current
    ///     document of the same file name);
    ///   * **current** otherwise, rendered as its document's file name: the form
    ///     a narrative states a passage as. A passage has no value.
    let resolve
        (set: KnowledgeCollectionSet)
        (documents: KnowledgeDocument list)
        (reader: AccessContext)
        (id: string)
        : CitableReferenceResolution =
        match KnowledgeReference.tryParse id with
        | None -> CitableReferenceUnresolved
        | Some reference ->
            match citable set reference.CollectionId with
            | None -> CitableReferenceUnresolved
            | Some collection when not (KnowledgeCollection.admits reader collection.Audience) ->
                CitableReferenceWithheld(policyOf collection.Id)
            | Some collection ->
                let tag = KnowledgeCollection.tagOf collection.Id

                match
                    documents
                    |> List.tryFind (fun d -> d.Id = reference.DocumentId && live d && List.contains tag d.Tags)
                with
                | None -> CitableReferenceUnresolved
                | Some document ->
                    let isCurrent = current set collection document

                    if reference.Version > document.Version then
                        CitableReferenceUnresolved
                    elif isCurrent && reference.Version = document.Version then
                        if reference.Locator < document.ChunkCount then
                            CitableReferenceCurrent([ document.FileName ], None)
                        else
                            CitableReferenceUnresolved
                    else
                        let successor =
                            if isCurrent then
                                Some document
                            else
                                match
                                    documents
                                    |> List.filter (fun d -> d.FileName = document.FileName && current set collection d)
                                with
                                | [ only ] -> Some only
                                | _ -> None

                        CitableReferenceSuperseded(successor |> Option.map (KnowledgeReference.version collection.Id))

    /// The deployment-wide container's documents. A container that cannot be
    /// read raises: a citation is never judged against an index nobody read.
    let documentsIn (storage: IBlobStorage) : Async<KnowledgeDocument list> = async {
        match! loadIndex storage VectorScope.DeploymentContainer with
        | Ok documents -> return documents
        | Error error ->
            return
                raise (
                    InvalidOperationException(
                        "the deployment's knowledge index could not be read: "
                        + IndexReadError.describe error
                    )
                )
    }

/// The `knowledge` citable reference kind: a passage of a declared
/// collection's file, resolved by `KnowledgeCitation.resolve` for the
/// principal the narrative runs as, against the deployment-wide container.
/// With no storage composed every reference is unresolved.
type KnowledgeCitableReferenceKind(set: KnowledgeCollectionSet, storage: IBlobStorage option) =
    interface ICitableReferenceKind with
        member _.Kind = NarrativeCitation.KnowledgeKind

        member _.Resolve(_scopeId, principal, referenceId) = async {
            match storage with
            | None -> return CitableReferenceUnresolved
            | Some storage ->
                let! documents = KnowledgeCitation.documentsIn storage
                return KnowledgeCitation.resolve set documents (KnowledgeCitation.readerOf principal) referenceId
        }

/// The collections each grounded narrative reads, by the narrative's run key:
/// one registration, which each `withKnowledgeReads` call adds a narrative to.
type NarrativeKnowledgeReads = { Reads: Map<string, string list> }

[<RequireQualifiedAccess>]
module KnowledgeReads =

    /// Whether a collection's `audience` admits a narrative published at
    /// `surface`: a `Public` collection admits every surface, an
    /// `Authenticated` one each surface that keeps the narrative among the
    /// deployment's identified users, and a collection confined to roles, a
    /// relationship or a publication's readers admits none, since a narrative
    /// reaches every reader of the scope it is published in.
    let admitsSurface (audience: KnowledgeCollectionAudience) (surface: FactEgressSurface) : bool =
        match audience with
        | KnowledgeCollectionAudience.Public -> true
        | KnowledgeCollectionAudience.Authenticated ->
            match surface with
            | FactExport
            | FactWebhook
            | FactPeerEgress
            | FactEmail -> false
            | FactRetrieval
            | FactToolResult
            | FactNarrativePublication
            | FactBrowse
            | FactTeamPublication -> true
        | KnowledgeCollectionAudience.Scope _
        | KnowledgeCollectionAudience.Client _
        | KnowledgeCollectionAudience.Publication _ -> false

    /// What no host could honour in `reads`, one refusal per fault: a narrative
    /// the application does not register, a collection named twice, one the
    /// composition does not declare or that declares no files, and one whose
    /// audience does not admit the surface the narrative is published at.
    let problems
        (reads: NarrativeKnowledgeReads)
        (collections: KnowledgeCollection list)
        (narratives: GroundedNarrativeDefinition list)
        : string list =
        [
            for KeyValue(key, ids) in reads.Reads do
                match narratives |> List.tryFind (fun n -> n.Key = key) with
                | None -> sprintf "knowledge reads name narrative '%s', which the application does not register" key
                | Some narrative ->
                    for id in ids |> List.countBy id |> List.filter (snd >> (<) 1) |> List.map fst do
                        sprintf "narrative '%s' names knowledge collection '%s' twice" key id

                    for id in List.distinct ids do
                        match collections |> List.tryFind (fun c -> c.Id = id) with
                        | None ->
                            sprintf
                                "narrative '%s' reads knowledge collection '%s', which the composition does not declare"
                                key
                                id
                        | Some collection when
                            collection.Sources
                            |> List.forall (function
                                | KnowledgeCollectionSource.Uploads _ -> true
                                | KnowledgeCollectionSource.Files _ -> false)
                            ->
                            sprintf
                                "narrative '%s' reads knowledge collection '%s', which declares no files: a narrative cites only files a collection pins"
                                key
                                id
                        | Some collection when not (admitsSurface collection.Audience narrative.Surface) ->
                            sprintf
                                "narrative '%s' is published at %A, which the audience of knowledge collection '%s' does not admit"
                                key
                                narrative.Surface
                                id
                        | Some _ -> ()
        ]

// ── The retrieval tool ───────────────────────────────────────────────

/// What a narrative's knowledge tool retrieves with, resolved when the
/// application is composed.
type KnowledgeReadsDeps = {
    Set: KnowledgeCollectionSet
    Storage: IBlobStorage option
    Pipeline: IRetrievalPipeline option
}

[<RequireQualifiedAccess>]
module KnowledgeReadsTool =

    /// The most passages one call returns.
    [<Literal>]
    let MaxPassages = 8

    let private json (value: obj) : string =
        JsonSerializer.Serialize(value, ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options)

    let private argument (argsJson: string) (name: string) : string option =
        try
            use doc =
                JsonDocument.Parse(
                    if String.IsNullOrWhiteSpace argsJson then
                        "{}"
                    else
                        argsJson
                )

            match doc.RootElement.TryGetProperty name with
            | true, v when
                v.ValueKind = JsonValueKind.String
                && not (String.IsNullOrWhiteSpace(v.GetString()))
                ->
                Some(v.GetString().Trim())
            | _ -> None
        with _ ->
            None

    /// The tool over `collections`, the collections a narrative reads that the
    /// deployment declares with files.
    let definition (collections: KnowledgeCollection list) : AIToolDefinition = {
        Name = ToolUp.AI.GroundedNarrativeRun.KnowledgeToolName
        Description =
            "Search the documents this report may cite for context, and return passages, each with the reference to cite it by and the citation to state. A passage explains why a figure moved; it is never a figure. The collections: "
            + (collections
               |> List.map (fun c -> sprintf "%s (%s): %s" c.Id c.DisplayName c.Description)
               |> String.concat "; ")
        Parameters = [
            {
                Name = "query"
                Type = "string"
                Description = "What to look for, in words."
                Required = true
                Default = None
            }
            {
                Name = "collection"
                Type = "string"
                Description = "One collection's id, to search it alone. Omit it to search them all."
                Required = false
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

    /// Retrieve passages for `argsJson`'s query from `collections`, for the
    /// principal the run carries. Only a passage of a document the composition
    /// declares now is returned, each with its `knowledge:` reference and its
    /// citation (the document's file name).
    let execute
        (deps: KnowledgeReadsDeps)
        (collections: KnowledgeCollection list)
        (ctx: HttpContext)
        (argsJson: string)
        : Async<string> =
        async {
            match argument argsJson "query", deps.Pipeline, deps.Storage with
            | None, _, _ ->
                return
                    json {|
                        error = "Required argument 'query' is missing."
                    |}
            | _, None, _
            | _, _, None ->
                return
                    json {|
                        error = "No retrieval is composed, so no knowledge can be read."
                    |}
            | Some query, Some pipeline, Some storage ->
                let reader =
                    AccessContext.callerIdOf ctx.Items
                    |> Option.defaultValue "anonymous"
                    |> KnowledgeCitation.readerOf

                let wanted = argument argsJson "collection"

                let searched =
                    collections
                    |> List.filter (fun c ->
                        wanted |> Option.forall ((=) c.Id)
                        && KnowledgeCollection.admits reader c.Audience)

                let! documents = KnowledgeCitation.documentsIn storage

                let! found =
                    searched
                    |> List.map (fun collection -> async {
                        let request = {
                            RetrievalRequest.create query [ Deployment ] MaxPassages Interleaved with
                                Filters =
                                    Some(
                                        Map.ofList [
                                            KnowledgeTags.metadataKey (KnowledgeCollection.tagOf collection.Id),
                                            KnowledgeTags.MetadataValue
                                        ]
                                    )
                        }

                        let! matches = pipeline.Retrieve request reader

                        return [
                            for m in matches do
                                match ChunkId.tryParse m.ChunkId with
                                | None -> ()
                                | Some chunk ->
                                    match
                                        documents
                                        |> List.tryFind (fun d ->
                                            d.Id = chunk.DocumentId && KnowledgeCitation.current deps.Set collection d)
                                    with
                                    | None -> ()
                                    | Some document ->
                                        let reference = {
                                            CollectionId = collection.Id
                                            DocumentId = document.Id
                                            Version = document.Version
                                            Locator = chunk.Ordinal
                                        }

                                        m.Score,
                                        {|
                                            reference = KnowledgeReference.cite reference
                                            citation = document.FileName
                                            collection = collection.DisplayName
                                            passage = m.Content
                                        |}
                        ]
                    })
                    |> Async.Sequential

                let passages =
                    found
                    |> List.concat
                    |> List.sortByDescending fst
                    |> List.truncate MaxPassages
                    |> List.map snd

                return json {| passages = passages |}
        }

/// The knowledge tool a narrative that reads knowledge is given, and nothing
/// for one that reads none.
type KnowledgeReadsToolSource(reads: NarrativeKnowledgeReads, deps: KnowledgeReadsDeps) =
    interface ToolUp.AI.GroundedNarrativeRun.IGroundedNarrativeToolSource with
        member _.ToolsFor definition =
            match reads.Reads.TryFind definition.Key with
            | None -> []
            | Some ids ->
                match ids |> List.choose (KnowledgeCitation.citable deps.Set) with
                | [] -> []
                | collections -> [
                    KnowledgeReadsTool.definition collections, KnowledgeReadsTool.execute deps collections
                  ]

/// Refuses the start when a narrative's knowledge reads are ones no host could
/// honour (`KnowledgeReads.problems`).
type internal KnowledgeReadsCheck
    (reads: NarrativeKnowledgeReads, set: KnowledgeCollectionSet, narratives: GroundedNarrativeDefinition list) =
    interface IHostedService with
        member _.StartAsync _ =
            match KnowledgeReads.problems reads set.Collections narratives with
            | [] -> Task.CompletedTask
            | refusals -> raise (KnowledgeCollectionRefusedException refusals)

        member _.StopAsync _ = Task.CompletedTask

/// `Some` service when the container held one.
let private held<'T> (service: obj) : 'T option =
    match service with
    | :? 'T as found -> Some found
    | _ -> None

/// The registration `withCollections` adds once a collection is declared: the
/// `knowledge` citable reference kind, over the set it then reads.
let internal registerKind (s: IServiceCollection) : IServiceCollection =
    if s |> Seq.exists (fun d -> d.ServiceType = typeof<KnowledgeCitableReferenceKind>) then
        s
    else
        s
            .AddSingleton<KnowledgeCitableReferenceKind>(fun (sp: IServiceProvider) ->
                KnowledgeCitableReferenceKind(
                    sp.GetRequiredService<KnowledgeCollectionSet>(),
                    held<IBlobStorage> (sp.GetService typeof<IBlobStorage>)
                ))
            .AddSingleton<ICitableReferenceKind>(fun (sp: IServiceProvider) ->
                sp.GetRequiredService<KnowledgeCitableReferenceKind>() :> ICitableReferenceKind)

/// The registrations `withKnowledgeReads` adds: the reads (one narrative's
/// added to the reads already registered, replacing that narrative's), and,
/// once, the tool source and the start check.
let internal registerReads (key: string) (collectionIds: string list) (s: IServiceCollection) : IServiceCollection =
    let set (reads: Map<string, string list>) =
        if List.isEmpty collectionIds then
            reads.Remove key
        else
            reads.Add(key, collectionIds)

    match
        s
        |> Seq.tryFindIndex (fun d -> d.ServiceType = typeof<NarrativeKnowledgeReads> && not d.IsKeyedService)
    with
    | Some index ->
        let current =
            match s[index].ImplementationInstance with
            | :? NarrativeKnowledgeReads as reads -> reads.Reads
            | _ -> Map.empty

        s[index] <- ServiceDescriptor.Singleton<NarrativeKnowledgeReads>({ Reads = set current })
        s
    | None when List.isEmpty collectionIds -> s
    | None ->
        let emptySet = { Collections = []; Files = [] }

        s
            .AddSingleton<NarrativeKnowledgeReads>({ Reads = set Map.empty })
            .AddSingleton<ToolUp.AI.GroundedNarrativeRun.IGroundedNarrativeToolSource>(fun (sp: IServiceProvider) ->
                KnowledgeReadsToolSource(
                    sp.GetRequiredService<NarrativeKnowledgeReads>(),
                    {
                        Set =
                            held<KnowledgeCollectionSet> (sp.GetService typeof<KnowledgeCollectionSet>)
                            |> Option.defaultValue emptySet
                        Storage = held<IBlobStorage> (sp.GetService typeof<IBlobStorage>)
                        Pipeline = held<IRetrievalPipeline> (sp.GetService typeof<IRetrievalPipeline>)
                    }
                )
                :> ToolUp.AI.GroundedNarrativeRun.IGroundedNarrativeToolSource)
            .AddSingleton<IHostedService>(fun (sp: IServiceProvider) ->
                new KnowledgeReadsCheck(
                    sp.GetRequiredService<NarrativeKnowledgeReads>(),
                    held<KnowledgeCollectionSet> (sp.GetService typeof<KnowledgeCollectionSet>)
                    |> Option.defaultValue emptySet,
                    held<GroundedNarrativeRegistry> (sp.GetService typeof<GroundedNarrativeRegistry>)
                    |> Option.map _.Definitions
                    |> Option.defaultValue []
                )
                :> IHostedService)