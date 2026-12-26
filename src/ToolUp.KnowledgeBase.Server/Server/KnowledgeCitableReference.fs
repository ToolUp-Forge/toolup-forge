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
// and a citation always names bytes a reader can find again and verify, so
// the certificate that seals it names something. A declared file's bytes are
// pinned by the composition: its passage is cited at the version of the
// document it was read from, current only while the composition still
// declares that document's bytes. An uploaded document's bytes are pinned by
// no composition, so its citation carries the content hash its upload
// recorded, and is current only while a live upload of the scope the
// narrative runs in holds those bytes.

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

/// A `knowledge:` reference to a passage of an uploaded document, pinned by
/// the bytes it was read from: the passage, and `ContentHash`, the 64
/// lower-case hex digits of the SHA-256 the upload recorded
/// (`KnowledgeDocument.ContentHash`).
type PinnedKnowledgeReference = {
    Reference: KnowledgeReference
    ContentHash: string
}

[<RequireQualifiedAccess>]
module PinnedKnowledgeReference =

    let private grammar =
        Regex(@"\A([a-z0-9][a-z0-9-]{0,31})/([^/@#\s]+)@([1-9][0-9]{0,8})~([0-9a-f]{64})#(0|[1-9][0-9]{0,8})\z")

    /// The reference id (the part after `knowledge:`):
    /// `<collection id>/<document id>@<version>~<content hash>#<locator>`.
    let render (pinned: PinnedKnowledgeReference) : string =
        let reference = pinned.Reference

        sprintf
            "%s/%s@%d~%s#%d"
            reference.CollectionId
            reference.DocumentId
            reference.Version
            pinned.ContentHash
            reference.Locator

    /// The reference a narrative cites: `knowledge:` and its id.
    let cite (pinned: PinnedKnowledgeReference) : string =
        NarrativeCitation.KnowledgeKind + ":" + render pinned

    /// The reference id `id` renders, or `None` when it is not in the grammar.
    let tryParse (id: string) : PinnedKnowledgeReference option =
        if isNull id then
            None
        else
            let m = grammar.Match id

            if not m.Success then
                None
            else
                match Int32.TryParse m.Groups[3].Value, Int32.TryParse m.Groups[5].Value with
                | (true, version), (true, locator) ->
                    Some {
                        Reference = {
                            CollectionId = m.Groups[1].Value
                            DocumentId = m.Groups[2].Value
                            Version = version
                            Locator = locator
                        }
                        ContentHash = m.Groups[4].Value
                    }
                | _ -> None

    /// A version of an uploaded document and its bytes, as a superseded
    /// reference names its successor:
    /// `knowledge:<collection id>/<document id>@<version>~<content hash>`;
    /// `None` for a document whose upload recorded no hash.
    let version (collectionId: string) (document: KnowledgeDocument) : string option =
        document.ContentHash
        |> Option.map (fun hash -> sprintf "%s~%s" (KnowledgeReference.version collectionId document) hash)

[<RequireQualifiedAccess>]
module internal KnowledgeCitationKernel =

    type ClosedCollectionDecl = {
        Id: string
        HasFiles: bool
        HasUploads: bool
        DeclaredHashes: string list
    }

    type ClosedKnowledgeDoc = {
        Id: string
        FileName: string
        Version: int
        ChunkCount: int
        ContentHash: string option
        IsLive: bool
        IsUploadedFile: bool
        HasCollectionTag: bool
    }

    let collectionPolicyOf (collectionId: string) : string = "knowledge-collection:" + collectionId

    let renderDocVersion (collectionId: string) (doc: ClosedKnowledgeDoc) : string =
        sprintf "%s:%s/%s@%d" NarrativeCitation.KnowledgeKind collectionId doc.Id doc.Version

    let renderPinnedDocVersion (collectionId: string) (doc: ClosedKnowledgeDoc) : string option =
        doc.ContentHash
        |> Option.map (fun h -> sprintf "%s~%s" (renderDocVersion collectionId doc) h)

    let findCollection (collections: ClosedCollectionDecl list) (collectionId: string) : ClosedCollectionDecl option =
        collections |> List.tryFind (fun c -> c.Id = collectionId)

    let isCitableUpload (col: ClosedCollectionDecl) (doc: ClosedKnowledgeDoc) : bool =
        col.HasUploads && doc.IsLive && doc.ContentHash.IsSome && doc.IsUploadedFile

    let findUploadDoc
        (col: ClosedCollectionDecl)
        (uploads: ClosedKnowledgeDoc list)
        (docId: string)
        : ClosedKnowledgeDoc option =
        uploads |> List.tryFind (fun d -> d.Id = docId && isCitableUpload col d)

    let isDeclaredCurrent (col: ClosedCollectionDecl) (doc: ClosedKnowledgeDoc) : bool =
        doc.IsLive
        && doc.HasCollectionTag
        && (match doc.ContentHash with
            | None -> false
            | Some h -> List.contains h col.DeclaredHashes)

    let findDeclaredDoc (docs: ClosedKnowledgeDoc list) (docId: string) : ClosedKnowledgeDoc option =
        docs |> List.tryFind (fun d -> d.Id = docId && d.IsLive && d.HasCollectionTag)

    let resolveDeclaredFile
        (admitsReader: string -> bool)
        (collections: ClosedCollectionDecl list)
        (documents: ClosedKnowledgeDoc list)
        (parsed: KnowledgeReference option)
        : CitableReferenceResolution =
        match parsed with
        | None -> CitableReferenceUnresolved
        | Some r ->
            if r.Version < 1 || r.Locator < 0 then
                CitableReferenceUnresolved
            else
                match findCollection collections r.CollectionId with
                | None -> CitableReferenceUnresolved
                | Some col ->
                    if not col.HasFiles then
                        CitableReferenceUnresolved
                    elif not (admitsReader col.Id) then
                        CitableReferenceWithheld(collectionPolicyOf col.Id)
                    else
                        match findDeclaredDoc documents r.DocumentId with
                        | None -> CitableReferenceUnresolved
                        | Some doc ->
                            let isCur = isDeclaredCurrent col doc

                            if r.Version > doc.Version then
                                CitableReferenceUnresolved
                            elif isCur && r.Version = doc.Version then
                                if r.Locator < doc.ChunkCount then
                                    CitableReferenceCurrent([ doc.FileName ], None)
                                else
                                    CitableReferenceUnresolved
                            else
                                let successor =
                                    if isCur then
                                        Some doc
                                    else
                                        match
                                            documents
                                            |> List.filter (fun d ->
                                                d.FileName = doc.FileName && isDeclaredCurrent col d)
                                        with
                                        | [ only ] -> Some only
                                        | _ -> None

                                CitableReferenceSuperseded(successor |> Option.map (renderDocVersion col.Id))

    let resolvePinnedUpload
        (admitsReader: string -> bool)
        (collections: ClosedCollectionDecl list)
        (uploads: ClosedKnowledgeDoc list)
        (parsed: PinnedKnowledgeReference option)
        : CitableReferenceResolution =
        match parsed with
        | None -> CitableReferenceUnresolved
        | Some pinned ->
            let r = pinned.Reference

            if r.Version < 1 || r.Locator < 0 || String.IsNullOrEmpty pinned.ContentHash then
                CitableReferenceUnresolved
            else
                match findCollection collections r.CollectionId with
                | None -> CitableReferenceUnresolved
                | Some col ->
                    if not col.HasUploads then
                        CitableReferenceUnresolved
                    elif not (admitsReader col.Id) then
                        CitableReferenceWithheld(collectionPolicyOf col.Id)
                    else
                        match findUploadDoc col uploads r.DocumentId with
                        | None -> CitableReferenceUnresolved
                        | Some doc ->
                            if r.Version < doc.Version then
                                CitableReferenceSuperseded(renderPinnedDocVersion col.Id doc)
                            elif
                                r.Version = doc.Version
                                && doc.ContentHash = Some pinned.ContentHash
                                && r.Locator < doc.ChunkCount
                            then
                                CitableReferenceCurrent([ doc.FileName ], None)
                            else
                                CitableReferenceUnresolved

[<RequireQualifiedAccess>]
module KnowledgeCitation =

    /// The policy a withheld passage names: its collection's audience.
    let policyOf (collectionId: string) : string = "knowledge-collection:" + collectionId

    /// The reader a citation is judged for: the principal the narrative runs and
    /// publishes as, identified and holding no role.
    let readerOf (principal: string) : AccessContext =
        AccessContext.carrying "knowledge citation" (AuthenticatedUser principal)

    let private live (document: KnowledgeDocument) =
        match document.Status with
        | Failed _
        | UploadRejected _ -> false
        | _ -> true

    /// Whether `document`, read from the container of the scope a narrative
    /// runs in, is one of `collection`'s uploads a narrative may cite: the
    /// collection has an uploads source, and the document is live, an
    /// uploaded file (not a note or a stored narrative) and pinned by the
    /// content hash its upload recorded.
    let uploaded (collection: KnowledgeCollection) (document: KnowledgeDocument) : bool =
        KnowledgeCollection.hasUploads collection
        && live document
        && Option.isSome document.ContentHash
        && match document.Source with
           | UploadedFile -> true
           | FromNarrative _
           | Note _ -> false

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

    /// The declared collection a narrative may cite: any one `set` declares.
    /// Its declared files are cited as a `KnowledgeReference`, its uploads as
    /// a `PinnedKnowledgeReference`.
    let citable (set: KnowledgeCollectionSet) (collectionId: string) : KnowledgeCollection option =
        set.Collections |> List.tryFind (fun c -> c.Id = collectionId)

    let private stripSha256Prefix (contentHash: string) : string =
        if
            not (isNull contentHash)
            && contentHash.StartsWith("sha256:", StringComparison.Ordinal)
        then
            contentHash.Substring("sha256:".Length)
        else
            contentHash

    let private projectCollections (set: KnowledgeCollectionSet) : KnowledgeCitationKernel.ClosedCollectionDecl list =
        set.Collections
        |> List.map (fun c ->
            let declared =
                set.Files
                |> List.filter (fun f -> f.CollectionId = c.Id)
                |> List.map (fun f -> stripSha256Prefix f.File.ContentHash)

            {
                Id = c.Id
                HasFiles = KnowledgeCollection.hasFiles c
                HasUploads = KnowledgeCollection.hasUploads c
                DeclaredHashes = declared
            })

    let private projectDocument
        (collectionIdOpt: string option)
        (d: KnowledgeDocument)
        : KnowledgeCitationKernel.ClosedKnowledgeDoc =
        let isUploadedFile =
            match d.Source with
            | UploadedFile -> true
            | FromNarrative _
            | Note _ -> false

        let hasTag =
            match collectionIdOpt with
            | None -> false
            | Some colId -> List.contains (KnowledgeCollection.tagOf colId) d.Tags

        {
            Id = d.Id
            FileName = d.FileName
            Version = d.Version
            ChunkCount = d.ChunkCount
            ContentHash = d.ContentHash
            IsLive = live d
            IsUploadedFile = isUploadedFile
            HasCollectionTag = hasTag
        }

    let private admitsInSet (set: KnowledgeCollectionSet) (reader: AccessContext) (collectionId: string) : bool =
        match citable set collectionId with
        | None -> false
        | Some collection -> KnowledgeCollection.admits reader collection.Audience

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
        let parsed = KnowledgeReference.tryParse id
        let colOpt = parsed |> Option.map _.CollectionId
        let cols = projectCollections set
        let docs = documents |> List.map (projectDocument colOpt)
        KnowledgeCitationKernel.resolveDeclaredFile (admitsInSet set reader) cols docs parsed

    /// What the pinned reference id `id` resolves to for `reader`, against
    /// `uploads`, the documents of the scope the narrative runs in:
    ///
    ///   * **unresolved** when it is not in the pinned grammar, names no
    ///     declared collection with an uploads source, names no live upload
    ///     of that collection pinned by a hash (a removed document included),
    ///     names a version the document has not reached, other bytes at the
    ///     document's own version, or a passage that version does not hold;
    ///   * **withheld** when the collection's audience does not admit
    ///     `reader`, naming the collection, never the passage;
    ///   * **superseded** when a later version of the document replaced the
    ///     bytes, naming that version and its bytes;
    ///   * **current** otherwise, rendered as its document's file name.
    let resolveUpload
        (set: KnowledgeCollectionSet)
        (uploads: KnowledgeDocument list)
        (reader: AccessContext)
        (id: string)
        : CitableReferenceResolution =
        let parsed = PinnedKnowledgeReference.tryParse id
        let cols = projectCollections set
        let docs = uploads |> List.map (projectDocument None)
        KnowledgeCitationKernel.resolvePinnedUpload (admitsInSet set reader) cols docs parsed

    let private indexIn (storage: IBlobStorage) (container: string) : Async<KnowledgeDocument list> = async {
        match! loadIndex storage container with
        | Ok documents -> return documents
        | Error error ->
            return
                raise (
                    InvalidOperationException(
                        sprintf
                            "the knowledge index of '%s' could not be read: %s"
                            container
                            (IndexReadError.describe error)
                    )
                )
    }

    /// The deployment-wide container's documents. A container that cannot be
    /// read raises: a citation is never judged against an index nobody read.
    let documentsIn (storage: IBlobStorage) : Async<KnowledgeDocument list> =
        indexIn storage VectorScope.DeploymentContainer

    /// The documents uploaded to the scope `scopeId` names: its team's
    /// container and its user's, the two renderings of the one shard the id
    /// keys, and nothing else. A container that cannot be read raises.
    let uploadsIn (storage: IBlobStorage) (scopeId: string) : Async<KnowledgeDocument list> = async {
        let! read =
            [ VectorScope.Team scopeId; VectorScope.User scopeId ]
            |> List.choose VectorScope.container
            |> List.distinct
            |> List.map (indexIn storage)
            |> Async.Sequential

        return List.concat read
    }

/// The publication readers each declared collection's passages may be cited
/// to, by collection id: one registration, which each `withCitedTo` call adds
/// a collection to.
type internal CollectionCitedTo = {
    CitedTo: Map<string, PublicationReaderGrant list>
}

/// Who sees a cited passage of a collection when the reader is one the host
/// admits only as a publication's reader. Such a reader is not a user of the
/// application: it is confined to the publications it reads, so its
/// collections' own audiences admit it to nothing but a `Public` one. A
/// passage of an `Authenticated` collection reaches it on a publication page
/// only where the collection names, for the publishing scope the page reads,
/// a reader role the reader holds. Naming a reader admits it to no retrieval:
/// it says only who may see a passage cited.
[<RequireQualifiedAccess>]
module internal KnowledgeCitedTo =

    let private isName (name: string) =
        not (String.IsNullOrEmpty name)
        && not (
            name
            |> Seq.exists (fun c -> Char.IsWhiteSpace c || Char.IsControl c || c = ',' || c = ':')
        )

    /// The collection a reference id names, pinned or not.
    let collectionOf (referenceId: string) : string option =
        match PinnedKnowledgeReference.tryParse referenceId with
        | Some pinned -> Some pinned.Reference.CollectionId
        | None -> KnowledgeReference.tryParse referenceId |> Option.map _.CollectionId

    /// Whether a passage of `collection` may be shown to `reader`, admitted
    /// only by a publication, on a page reading `publishingScope`. A role is
    /// held as the page's own gate reads it: asserted by the identity provider,
    /// or granted in the platform for that scope.
    let admits
        (citedTo: CollectionCitedTo)
        (reader: AccessContext)
        (publishingScope: string)
        (collection: KnowledgeCollection)
        : bool =
        match collection.Audience with
        | KnowledgeCollectionAudience.Public -> true
        | KnowledgeCollectionAudience.Authenticated ->
            citedTo.CitedTo.TryFind collection.Id
            |> Option.defaultValue []
            |> List.exists (fun named ->
                named.PublishingScope = publishingScope
                && KnowledgeCollection.admits
                    reader
                    (KnowledgeCollectionAudience.Publication([ named.Role ], named.PublishingScope)))
        | KnowledgeCollectionAudience.Scope _
        | KnowledgeCollectionAudience.Client _
        | KnowledgeCollectionAudience.Publication _ -> false

    /// What no host could honour in `citedTo`, one refusal per fault: a
    /// collection the composition does not declare, one whose audience is not
    /// `Authenticated`, one holding the users' uploads, a reader named twice,
    /// and a scope or role that is not a name.
    let problems (citedTo: CollectionCitedTo) (collections: KnowledgeCollection list) : string list = [
        for KeyValue(collectionId, named) in citedTo.CitedTo do
            match collections |> List.tryFind (fun c -> c.Id = collectionId) with
            | None ->
                sprintf
                    "publication readers are named for knowledge collection '%s', which the composition does not declare"
                    collectionId
            | Some collection ->
                if collection.Audience <> KnowledgeCollectionAudience.Authenticated then
                    sprintf
                        "knowledge collection '%s' names publication readers beside the audience %A: only an authenticated collection may"
                        collectionId
                        collection.Audience

                if KnowledgeCollection.hasUploads collection then
                    sprintf
                        "knowledge collection '%s' names publication readers and holds the users' uploads: no upload may be cited to them"
                        collectionId

            for grant, count in named |> List.countBy id do
                if count > 1 then
                    sprintf
                        "knowledge collection '%s' names the reader '%s' of '%s' twice"
                        collectionId
                        grant.Role
                        grant.PublishingScope

            for grant in List.distinct named do
                if not (isName grant.PublishingScope && isName grant.Role) then
                    sprintf
                        "knowledge collection '%s' names the reader '%s' of '%s', which is not a name"
                        collectionId
                        grant.Role
                        grant.PublishingScope
    ]

/// The caller of the request in flight that `accessor` reads, as the host
/// stamped it.
let internal requestAccess (accessor: IHttpContextAccessor) () : AccessContext option =
    Option.ofObj accessor.HttpContext
    |> Option.bind (fun ctx -> AccessContext.ofItems ctx.Items)

/// The `knowledge` citable reference kind, for the principal the narrative
/// runs as: a passage of a declared collection's file, resolved by
/// `KnowledgeCitation.resolve` against the deployment-wide container, and a
/// pinned passage of an upload, resolved by `KnowledgeCitation.resolveUpload`
/// against the uploads of the scope the narrative runs in. With no storage
/// composed every reference is unresolved. When the request in flight is that
/// principal's and the host admitted it only as a publication's reader, a
/// passage is withheld from it unless `KnowledgeCitedTo.admits` admits it;
/// built with no named readers, a passage of a `Public` collection alone
/// reaches such a reader.
type KnowledgeCitableReferenceKind
    internal
    (
        set: KnowledgeCollectionSet,
        storage: IBlobStorage option,
        citedTo: CollectionCitedTo,
        request: unit -> AccessContext option
    ) =

    new(set: KnowledgeCollectionSet, storage: IBlobStorage option) =
        KnowledgeCitableReferenceKind(set, storage, { CitedTo = Map.empty }, requestAccess (HttpContextAccessor()))

    /// The publication reader the request in flight carries, when it is
    /// `principal`.
    member private _.ConfinedReader(principal: string) : AccessContext option =
        request ()
        |> Option.filter (fun access -> access.UserId = principal && AccessContext.isPublicationReader access)

    interface ICitableReferenceKind with
        member _.Kind = NarrativeCitation.KnowledgeKind

        member this.Resolve(scopeId, principal, referenceId) = async {
            let reader = KnowledgeCitation.readerOf principal

            let confined =
                match this.ConfinedReader principal with
                | Some access ->
                    KnowledgeCitedTo.collectionOf referenceId
                    |> Option.bind (KnowledgeCitation.citable set)
                    |> Option.filter (KnowledgeCitedTo.admits citedTo access scopeId >> not)
                | None -> None

            match confined, storage with
            | Some collection, _ -> return CitableReferenceWithheld(KnowledgeCitation.policyOf collection.Id)
            | None, None -> return CitableReferenceUnresolved
            | None, Some storage when (PinnedKnowledgeReference.tryParse referenceId).IsSome ->
                let! uploads = KnowledgeCitation.uploadsIn storage scopeId
                return KnowledgeCitation.resolveUpload set uploads reader referenceId
            | None, Some storage ->
                let! documents = KnowledgeCitation.documentsIn storage
                return KnowledgeCitation.resolve set documents reader referenceId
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
    /// composition does not declare, and one whose audience does not admit the
    /// surface the narrative is published at. A files collection and an
    /// uploads collection are judged alike.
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

    /// The tool over `collections`, the declared collections a narrative reads.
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
    /// declares now, or of an upload of the scope the run carries pinned by the
    /// hash its upload recorded, is returned, each with its `knowledge:`
    /// reference and its citation (the document's file name).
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

                // The passages of `matches` in `documents` that `cites` gives a
                // reference to, each with the citation to state.
                let passagesOf
                    (collection: KnowledgeCollection)
                    (documents: KnowledgeDocument list)
                    (cites: KnowledgeReference -> KnowledgeDocument -> string option)
                    (matches: VectorMatch list)
                    =
                    [
                        for m in matches do
                            match ChunkId.tryParse m.ChunkId with
                            | None -> ()
                            | Some chunk ->
                                let cited =
                                    documents
                                    |> List.filter (fun d -> d.Id = chunk.DocumentId)
                                    |> List.tryPick (fun document ->
                                        cites
                                            {
                                                CollectionId = collection.Id
                                                DocumentId = document.Id
                                                Version = document.Version
                                                Locator = chunk.Ordinal
                                            }
                                            document
                                        |> Option.map (fun reference -> document, reference))

                                match cited with
                                | None -> ()
                                | Some(document, reference) ->
                                    m.Score,
                                    {|
                                        reference = reference
                                        citation = document.FileName
                                        collection = collection.DisplayName
                                        passage = m.Content
                                    |}
                    ]

                let fromFiles (documents: KnowledgeDocument list) (collection: KnowledgeCollection) = async {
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

                    let cites reference document =
                        if KnowledgeCitation.current deps.Set collection document then
                            Some(KnowledgeReference.cite reference)
                        else
                            None

                    return passagesOf collection documents cites matches
                }

                // A collection's uploads are read in the scope the run carries,
                // as a member of its team or as its user, and nowhere else.
                let fromUploads
                    (scope: StorageScope, access: AccessContext)
                    (uploads: KnowledgeDocument list)
                    (collection: KnowledgeCollection)
                    =
                    async {
                        let request =
                            RetrievalRequest.create query [ VectorScope.ofContainer scope ] MaxPassages Interleaved

                        let! matches = pipeline.Retrieve request access

                        let cites reference (document: KnowledgeDocument) =
                            match document.ContentHash with
                            | Some hash when KnowledgeCitation.uploaded collection document ->
                                Some(
                                    PinnedKnowledgeReference.cite {
                                        Reference = reference
                                        ContentHash = hash
                                    }
                                )
                            | _ -> None

                        return passagesOf collection uploads cites matches
                    }

                let filed = searched |> List.filter KnowledgeCollection.hasFiles
                let uploading = searched |> List.filter KnowledgeCollection.hasUploads

                let runScope =
                    AccessContext.ofItems ctx.Items
                    |> Option.bind _.StorageScope
                    |> Option.bind (fun scope ->
                        AccessContext.forConfigScope reader.UserId scope
                        |> Option.map (fun access -> scope, access))

                let! fromDeclared = async {
                    if List.isEmpty filed then
                        return []
                    else
                        let! documents = KnowledgeCitation.documentsIn storage
                        let! found = filed |> List.map (fromFiles documents) |> Async.Sequential
                        return List.ofArray found
                }

                let! fromUploaded = async {
                    match runScope with
                    | Some((scope, _) as run) when not (List.isEmpty uploading) ->
                        // The documents the reference kind resolves against, so
                        // every passage offered resolves.
                        let! uploads = KnowledgeCitation.uploadsIn storage scope.ScopeId
                        let! found = uploading |> List.map (fromUploads run uploads) |> Async.Sequential
                        return List.ofArray found
                    | _ -> return []
                }

                let passages =
                    fromDeclared @ fromUploaded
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
/// `knowledge` citable reference kind, over the set it then reads, the
/// publication readers `withCitedTo` names, and the request in flight.
let internal registerKind (s: IServiceCollection) : IServiceCollection =
    if s |> Seq.exists (fun d -> d.ServiceType = typeof<KnowledgeCitableReferenceKind>) then
        s
    else
        s
            .AddHttpContextAccessor()
            .AddSingleton<KnowledgeCitableReferenceKind>(fun (sp: IServiceProvider) ->
                KnowledgeCitableReferenceKind(
                    sp.GetRequiredService<KnowledgeCollectionSet>(),
                    held<IBlobStorage> (sp.GetService typeof<IBlobStorage>),
                    held<CollectionCitedTo> (sp.GetService typeof<CollectionCitedTo>)
                    |> Option.defaultValue { CitedTo = Map.empty },
                    requestAccess (sp.GetRequiredService<IHttpContextAccessor>())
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

/// Refuses the start when the publication readers named for a collection are
/// ones no host could honour (`KnowledgeCitedTo.problems`).
type internal KnowledgeCitedToCheck(citedTo: CollectionCitedTo, set: KnowledgeCollectionSet) =
    interface IHostedService with
        member _.StartAsync _ =
            match KnowledgeCitedTo.problems citedTo set.Collections with
            | [] -> Task.CompletedTask
            | refusals -> raise (KnowledgeCollectionRefusedException refusals)

        member _.StopAsync _ = Task.CompletedTask

/// The registrations `withCitedTo` adds: the readers named for one collection
/// (added to those already registered, replacing that collection's), and,
/// once, the start check.
let internal registerCitedTo
    (collectionId: string)
    (readers: PublicationReaderGrant list)
    (s: IServiceCollection)
    : IServiceCollection =
    let set (named: Map<string, PublicationReaderGrant list>) =
        if List.isEmpty readers then
            named.Remove collectionId
        else
            named.Add(collectionId, readers)

    match
        s
        |> Seq.tryFindIndex (fun d -> d.ServiceType = typeof<CollectionCitedTo> && not d.IsKeyedService)
    with
    | Some index ->
        let current =
            match s[index].ImplementationInstance with
            | :? CollectionCitedTo as named -> named.CitedTo
            | _ -> Map.empty

        s[index] <- ServiceDescriptor.Singleton<CollectionCitedTo>({ CitedTo = set current })
        s
    | None when List.isEmpty readers -> s
    | None ->
        s
            .AddSingleton<CollectionCitedTo>({ CitedTo = set Map.empty })
            .AddSingleton<IHostedService>(fun (sp: IServiceProvider) ->
                new KnowledgeCitedToCheck(
                    sp.GetRequiredService<CollectionCitedTo>(),
                    held<KnowledgeCollectionSet> (sp.GetService typeof<KnowledgeCollectionSet>)
                    |> Option.defaultValue { Collections = []; Files = [] }
                )
                :> IHostedService)