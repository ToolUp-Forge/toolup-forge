module ToolUp.Platform.Infra.DataObjectStore

open System
open System.Text
open System.Security.Cryptography
open System.Text.Json
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.BlobStorage

// ─── Storage layout ──────────────────────────────────────────────
//
// Container: scope-derived (`team-{teamId}` / `user-{userId}` /
// `session-{sessionId}`). Cross-scope leakage is structural — every
// read and write derives the container from `scopeId`, never from
// blob name parsing.
//
// Layout:
//   {container}/objects/{objectId}/v{N}.json      version metadata
//   {container}/objects/_content/{hash}.data      deduplicated content
//
// Why one blob per version:
// - Append-only is achieved by never reading-then-writing a single
//   blob; every save produces a fresh `v{N}.json` (and at most one
//   fresh `_content/{hash}.data`). No atomic-append primitive
//   required across blob backends.
//
// Why `_content/` lives inside `objects/`:
// - Eviction (Purge) lists a single prefix and deletes everything;
//   no second pass needed.
// - The reserved objectId `_content` is filtered out of `ListVersions`
//   and the future `IDataCatalog.ListObjects` (Phase 7a) — admins
//   never see it.
//
// Concurrency:
// - Concurrent saves to the same `(scopeId, objectId)` race on
//   "max version + 1". The loser's metadata is overwritten but the
//   loser's content is dedup'd into `_content/`, so no data is lost.
//   Single-writer-per-object is the common case; cross-shard
//   ordering is not promised (Phase 9c Rule 5).

let private objectsRoot = "objects/"

let private contentPrefix = "objects/_content/"

let private reservedContentObjectId = "_content"

/// Phase 806 — the bytes a conditional delete claims the next version
/// slot with. Deliberately NOT metadata JSON: every parsed read drops a
/// blob these bytes sit in, so the claim is visible to the by-name slot
/// scan (where it decides the race) and to nothing else.
let private deleteClaimBytes = Encoding.UTF8.GetBytes "toolup:delete-claim"

/// Cap on concurrent metadata-blob downloads. `ListVersions` and
/// `ListObjects` fan out one read per (version | object); without a
/// cap, a frequently-versioned object or a populous scope can spawn
/// thousands of concurrent tasks and saturate the .NET thread pool,
/// stalling unrelated requests during the burst. 16 keeps blob-store
/// throughput high without monopolising the pool — tune downward if
/// the storage backend has tighter per-connection limits.
let private metadataReadParallelism = 16

let private objectPrefix (objectId: string) = $"objects/{objectId}/"

let private versionBlobName (objectId: string) (version: int) = $"objects/{objectId}/v{version}.json"

let private contentBlobName (hash: string) = $"objects/_content/{hash}.data"

// ─── Hashing ────────────────────────────────────────────────────
//
// SHA-256-hex helper — duplicated from `CachingEmbeddingProvider.fs`
// and `RetrievalTracers.fs`. A future cleanup pass should extract
// this to `Server/HashHelpers.fs`; see Phase 7 commit history for the
// rationale (the helper is .NET-only — `System.Security.Cryptography` is
// not Fable-compatible — so it belongs in a Server-side shared module
// rather than `Shared/`).

let private sha256Hex (content: byte[]) : string =
    use sha = SHA256.Create()
    let bytes = sha.ComputeHash(content)
    let sb = StringBuilder(bytes.Length * 2)

    for b in bytes do
        sb.AppendFormat("{0:x2}", b) |> ignore

    sb.ToString()

// ─── JSON serialisation ──────────────────────────────────────────
//
// Match `ConfigStore.fs` / `TeamManagement.fs` — STJ +
// `FableConverters`. The DataObject record carries a
// `Map<string, string>` and a `VersioningPolicy` DU; FableConverters
// round-trips both losslessly.

module private Json =
    let private options = PlatformJson.options

    let serialize (value: DataObject) : byte[] =
        JsonSerializer.Serialize(value, options) |> Encoding.UTF8.GetBytes

    let tryDeserialize (bytes: byte[]) : DataObject option =
        try
            let json = Encoding.UTF8.GetString(bytes)
            Some(JsonSerializer.Deserialize<DataObject>(json, options))
        with _ ->
            None

// ─── Path parsing ────────────────────────────────────────────────
//
// `IBlobStorage.List` returns names relative to the container root,
// but `LocalFileStorage` uses the OS path separator (backslash on
// Windows). Normalise on input so parsing is portable across backends.

let private normalize (blobName: string) = blobName.Replace('\\', '/')

/// Parse `objects/{objectId}/v{N}.json` → `Some N`. Returns `None`
/// when the name doesn't match (e.g. a `_content/{hash}.data` entry
/// caught by a broader prefix list).
let private parseVersion (objectId: string) (blobName: string) : int option =
    let normalised = normalize blobName
    let prefix = objectPrefix objectId

    if normalised.StartsWith(prefix) && normalised.EndsWith(".json") then
        let middle = normalised.Substring(prefix.Length)

        if middle.StartsWith("v") then
            let numPart = middle.Substring(1, middle.Length - 1 - ".json".Length)

            match Int32.TryParse(numPart) with
            | true, n when n > 0 -> Some n
            | _ -> None
        else
            None
    else
        None

/// Extract the objectId from a normalised `objects/{id}/...` path.
/// Returns `None` for the `_content` pseudo-object so callers can
/// filter it out.
let private parseObjectId (blobName: string) : string option =
    let normalised = normalize blobName

    if normalised.StartsWith(objectsRoot) then
        let tail = normalised.Substring(objectsRoot.Length)
        let slash = tail.IndexOf('/')

        if slash < 0 then
            None
        else
            let objectId = tail.Substring(0, slash)

            if objectId = reservedContentObjectId then
                None
            else
                Some objectId
    else
        None

// ─── Read helpers ────────────────────────────────────────────────

/// Map an `IBlobStorage` `string` error into a typed `DataObjectError`.
let private liftStorage (result: Result<'a, string>) : Result<'a, DataObjectError> =
    match result with
    | Ok v -> Ok v
    | Error msg -> Error(StorageFailure msg)

/// List all `v{N}.json` metadata blob names for an object, paired
/// with the parsed version number, sorted ascending. Empty list when
/// the object does not exist.
let private listVersionBlobs
    (blobStorage: IBlobStorage)
    (container: string)
    (objectId: string)
    : Async<(int * string) list> =
    async {
        let! names = blobStorage.List(container, objectPrefix objectId)

        return
            names
            |> List.choose (fun name ->
                match parseVersion objectId name with
                | Some n -> Some(n, name)
                | None -> None)
            |> List.sortBy fst
    }

/// Download and deserialize a `DataObject` from a metadata blob.
/// Returns `None` on storage error or parse failure — callers map to
/// the appropriate `DataObjectError` themselves.
let private downloadMetadata
    (blobStorage: IBlobStorage)
    (container: string)
    (blobName: string)
    : Async<DataObject option> =
    async {
        let! result = blobStorage.Download(container, blobName)

        match result with
        | Ok bytes -> return Json.tryDeserialize bytes
        | Error _ -> return None
    }

// ─── Orphaned content (Phase 7c) ─────────────────────────────────
//
// A content blob is *orphaned* when no surviving `v{N}.json` metadata
// blob in the same container names its hash. Two ways that happens:
//
//   1. A `Delete` / `Evict` / `Erase` removed the last metadata blob
//      referencing it — the in-band case `collectOrphanedContent`
//      reclaims inline, on the same call, for anything older than its
//      own short grace window (Phase 634).
//   2. **A `Save` wrote its content blob and then died before writing
//      its metadata blob.** `Save` is content-first by design (the
//      metadata blob names a hash that must already exist), so a crash,
//      a pod kill, or a storage error between the two writes leaves a
//      content blob nothing will ever reference again. Nothing reclaims
//      it: only `Delete` ran orphan GC, and this object was never
//      created, so nothing is ever deleted. That residue is what the
//      Phase 7c scheduled sweep exists for.
//
// The listing is factored out here so the sweep and the in-band GC read
// orphanhood from ONE definition. A second, parallel definition is
// exactly how a sweep and a store drift into disagreeing about what is
// reclaimable — and this pool is content-addressable, so disagreement is
// not a cosmetic bug: reclaiming a live hash silently breaks every
// version that points at it.

/// Phase 7c — an unreferenced content blob in a scope's dedup pool,
/// with the store-reported facts the sweep needs to decide whether it is
/// past its grace window and to record what it reclaimed.
type OrphanedContentBlob = {
    /// Lowercase SHA-256 hex the blob is keyed by (parsed from its
    /// `_content/{hash}.data` name).
    ContentHash: string
    /// Container-relative blob name, `/`-normalised.
    BlobName: string
    /// Size in bytes, as `IBlobStorage.GetMetadata` reported it.
    SizeBytes: int64
    /// Last write time in UTC. The grace window is measured against
    /// this, so an in-flight `Save` whose metadata write is merely slow
    /// is never mistaken for a crash residue.
    LastModified: DateTime
}

/// Container-relative names of every `_content/{hash}.data` blob no
/// surviving metadata blob in `container` references. Shared by the
/// in-band GC (`collectOrphanedContent`) and the Phase 7c sweep.
let private orphanedContentNames (blobStorage: IBlobStorage) (container: string) : Async<string list> = async {
    let! allNames = blobStorage.List(container, objectsRoot)
    let normalised = allNames |> List.map normalize

    // Set of hashes still in use, derived from every surviving
    // metadata blob. A blob whose name doesn't parse as
    // v{N}.json under some objectId is skipped.
    let metadataNames =
        normalised
        |> List.filter (fun n -> not (n.StartsWith(contentPrefix)) && n.EndsWith(".json"))

    let! metadatas =
        metadataNames
        |> List.map (downloadMetadata blobStorage container)
        |> fun xs -> Async.Parallel(xs, metadataReadParallelism)

    let referenced =
        metadatas |> Array.choose id |> Array.map _.ContentHash |> Set.ofArray

    return
        normalised
        |> List.filter (fun n ->
            if n.StartsWith(contentPrefix) && n.EndsWith(".data") then
                let hash =
                    n.Substring(contentPrefix.Length, n.Length - contentPrefix.Length - ".data".Length)

                not (referenced.Contains hash)
            else
                false)
}

/// Phase 634 — the grace window the IN-BAND GC applies to candidates
/// the calling operation did NOT itself release (the pass that runs on
/// the tail of `Delete` / `Evict` / `Erase`). Such a blob, younger than
/// this, is left for a later pass rather than reclaimed inline, because
/// at that age it is indistinguishable from a concurrent `Save` that has
/// written its content and not yet its metadata.
///
/// **This is the same value as `DataObjectOrphanSweepPolicy.Minimum-
/// GracePeriod`** — the floor the scheduled sweep clamps *up* to,
/// refusing a caller who asks for zero. It is duplicated rather than
/// referenced only because that module compiles ~327 files later and
/// cannot be named from here; the duplication is pinned by a test that
/// asserts the in-band boundary lands exactly on the sweep's published
/// minimum, so a change to one that is not made to the other goes red.
///
/// **Deliberately not a config knob.** The sweep's tunable
/// `GracePeriod` (default 24h) is the wrong value for this pass and its
/// policy record is unreachable from here in any case: honouring 24h
/// in-band would mean a `Delete` reclaimed nothing for a day, so a
/// deployment that never composed the sweep — the default — would leak
/// every deleted object's content indefinitely, trading a rare
/// data-loss race for a certain storage leak. The floor is the whole
/// requirement here: it need only exceed the content-write→metadata-
/// write gap of a live `Save`, which is milliseconds.
let private inBandOrphanGracePeriod = TimeSpan.FromMinutes 5.0

/// Phase 7c — orphaned content blobs in `container`, each stamped with
/// its size and last-write time. `container` is the scope's own
/// container and nothing else is enumerated, so the reach of one call is
/// exactly one scope (GP 4) — `IBlobStorage` has no cross-container
/// enumeration and this deliberately does not invent one.
///
/// A blob that vanishes between the list and the stat (a concurrent
/// `Delete`'s in-band GC got there first) is dropped rather than
/// reported: it is already reclaimed, which is the outcome the caller
/// wanted.
let listOrphanedContent (blobStorage: IBlobStorage) (container: string) : Async<OrphanedContentBlob list> = async {
    let! names = orphanedContentNames blobStorage container

    let! stamped =
        names
        |> List.map (fun name -> async {
            let! meta = blobStorage.GetMetadata(container, name)

            let hash =
                name.Substring(contentPrefix.Length, name.Length - contentPrefix.Length - ".data".Length)

            match meta with
            | Ok m ->
                return
                    Some {
                        ContentHash = hash
                        BlobName = name
                        SizeBytes = m.Size
                        LastModified = m.LastModified
                    }
            | Error _ -> return None
        })
        |> fun xs -> Async.Parallel(xs, metadataReadParallelism)

    return stamped |> Array.choose id |> Array.toList
}

// ─── Store ───────────────────────────────────────────────────────
//
// Stateless implementation: every method derives its result from
// parameters + `IBlobStorage`. No in-memory cache, no shared mutable
// state. Phase 9c Rule 4 — an Orleans grain or Akka actor running
// this could deactivate / restart between any two operations and
// behave identically.

/// Resolve the storage container for a `scopeId`. Anonymous,
/// authenticated-ephemeral, individual, and team scopes all already
/// embed their kind in the scopeId itself (`team-{teamId}` etc.) so
/// the container name is the scopeId. The `IBlobStorage` contract
/// (line 24-34 docstring) requires container names match a known
/// prefix — non-conforming scopeIds will be flagged by the
/// implementation's audit path.
///
/// Public since Phase 7c so the orphan sweep resolves a scope's
/// container through the same mapping the store writes through, rather
/// than re-deriving it — a sweep pointed at a different container than
/// the store writes to would either reclaim nothing or reclaim
/// another scope's blobs, and both failures are silent.
///
/// Phase 1060 — what this store calls `scopeId` is a RENDERED container
/// (`ScopeKey.container`, carried as `StorageScope.Container`), never a
/// bare id: a caller holding a key renders it once and passes the result.
/// The identity is kept, rather than retyped to take a `ScopeKey`, because
/// `IDataObjectStore`'s members take the same string and retyping them is
/// a break of that interface.
let containerFor (scopeId: string) = scopeId

type DataObjectStore(blobStorage: IBlobStorage, ?logger: ILogger) =

    let log = logger

    let logWarn (msg: string) =
        match log with
        | Some l -> l.Warn msg
        | None -> ()

    /// Read v1's metadata (when present) to enforce sticky policy.
    /// Returns `None` if v1 doesn't exist (i.e., this is the first
    /// save) or the metadata blob is unreadable.
    let readV1Policy (container: string) (objectId: string) : Async<VersioningPolicy option> = async {
        let! v1 = downloadMetadata blobStorage container (versionBlobName objectId 1)

        return v1 |> Option.map _.Policy
    }

    /// Idempotent content upload. Skips the upload when the
    /// content blob already exists (dedup hit) so identical content
    /// across versions writes only the metadata.
    let uploadContentIfMissing
        (container: string)
        (hash: string)
        (content: byte[])
        : Async<Result<unit, DataObjectError>> =
        async {
            let blobName = contentBlobName hash
            let! exists = blobStorage.Exists(container, blobName)

            if exists then
                return Ok()
            else
                let! result = blobStorage.Upload(container, blobName, content)

                return result |> liftStorage |> Result.map (fun _ -> ())
        }

    /// Garbage-collect orphaned content blobs after a delete. Delegates
    /// the "which blobs are orphaned" question to `listOrphanedContent`
    /// (Phase 7c) so this in-band pass and the scheduled sweep share one
    /// definition of orphanhood, then deletes what it names — subject to
    /// the Phase 634 rule below.
    ///
    /// `releasedHashes` are the content hashes named by the metadata the
    /// CALLING operation just removed or rewrote. Anything else that
    /// looks orphaned is something this operation knows nothing about.
    ///
    /// **A candidate is reclaimed when it was released by this
    /// operation, OR it is older than `inBandOrphanGracePeriod`.**
    /// Phase 634; before it, every candidate was reclaimed
    /// unconditionally, on the argument that an orphan seen on the tail
    /// of the caller's own `Delete` is a consequence of the operation in
    /// progress rather than a suspected crash residue. That argument is
    /// sound — for the blobs this caller released. It says nothing about
    /// the blob a CONCURRENT `Save` in the same scope wrote a
    /// millisecond ago and has not yet named from its metadata. To an
    /// unconditional pass that blob is indistinguishable from a crash
    /// residue, and reclaiming it destroys LIVE content: the writer's
    /// `Save` returns `Ok`, and every subsequent read of the object
    /// fails with `StorageFailure`, permanently, with nothing having
    /// errored at write time. Strictly worse than the crash-orphan leak
    /// Phase 7c closed, which costs storage rather than data.
    ///
    /// **Why the released set and not the window alone.** Removing bytes
    /// the caller just dereferenced is a contract, not an optimisation:
    /// an erasure sweep's guarantee is that the subject's bytes are gone
    /// at rest, not merely unreferenced — Phase 105 pins exactly that on
    /// both `Delete` and `Erase`. Deferring those to a scheduled sweep a
    /// deployment may never have composed would trade a data-loss race
    /// for a GDPR regression. The window is therefore applied only to
    /// candidates this operation did NOT release — which is precisely
    /// the set that can contain a live in-flight `Save`.
    ///
    /// **Residual, out of scope and unfixable by any window:** a
    /// concurrent `Save` whose content is BYTE-IDENTICAL to something
    /// being deleted dedups onto the existing blob (`uploadContentIf-
    /// Missing` skips the upload), so its hash is in `releasedHashes`
    /// and its blob is old. Neither arm of this rule protects it, and
    /// neither does the scheduled sweep's window. Closing that needs
    /// reference counting or a write lease over the dedup pool, not an
    /// age heuristic.
    ///
    /// The stat this needs (`LastModified`) is why it now goes through
    /// `listOrphanedContent` rather than `orphanedContentNames`. One
    /// consequence, deliberate and in the safe direction: a candidate
    /// whose `GetMetadata` fails is dropped rather than deleted, exactly
    /// as it is for the scheduled sweep.
    let collectOrphanedContent (container: string) (releasedHashes: Set<string>) : Async<int> = async {
        let! candidates = listOrphanedContent blobStorage container
        let cutoff = DateTime.UtcNow - inBandOrphanGracePeriod

        let toDelete =
            candidates
            |> List.filter (fun o -> releasedHashes.Contains o.ContentHash || o.LastModified <= cutoff)
            |> List.map _.BlobName

        // Capped at the same `metadataReadParallelism` every other
        // fan-out in this file uses, and for the same reason: an `Erase`
        // over a populous scope is the case that reaches this path, and
        // an uncapped fan-out there saturates the thread pool and stalls
        // unrelated requests. This delete leg was the one exception.
        //
        // Phase 966 — reclamation, not an operation's own delete: every
        // candidate is by construction a blob no metadata names, so one a
        // refused delete leaves is found again by the next in-band pass and
        // by the scheduled orphan sweep.
        let! _ = // best-effort-write: orphan reclamation — an orphan left behind is re-collected by the next pass and the scheduled sweep
            toDelete
            |> List.map (fun name -> blobStorage.Delete(container, name))
            |> fun xs -> Async.Parallel(xs, metadataReadParallelism)

        return toDelete.Length
    }

    /// The content hash each of a set of version-metadata blobs names,
    /// keyed by blob name (a blob whose metadata is unreadable is absent).
    /// Read BEFORE those blobs are deleted — it is what tells the Phase 634
    /// in-band GC which of its candidates the operation itself released.
    let contentHashesByBlob (container: string) (blobNames: string list) : Async<Map<string, string>> = async {
        let! metas =
            blobNames
            |> List.map (fun name -> async {
                let! meta = downloadMetadata blobStorage container name
                return name, meta |> Option.map _.ContentHash
            })
            |> fun xs -> Async.Parallel(xs, metadataReadParallelism)

        return
            metas
            |> Array.choose (fun (name, hash) -> hash |> Option.map (fun h -> name, h))
            |> Map.ofArray
    }

    /// Phase 966 — remove an object's version blobs and say so when one
    /// could not be. `IBlobStorage.Delete` is idempotent on a missing
    /// blob, so an `Error` from it is a refusal, never a not-found: it is
    /// returned, naming every version blob still in the container, rather
    /// than read as success. The shape is Phase 965's, over the store's
    /// own delete operations (`Delete`, `Evict`, `DeleteIfVersion`):
    ///
    /// - every delete result is collected;
    /// - the blobs that went stay gone, and the content only THEY named is
    ///   reclaimed (the Phase 634 read runs before the removal, and only
    ///   over the ones that went): a version whose delete was refused still
    ///   names its content, and a re-run could not find the bytes of a
    ///   version whose metadata is already gone;
    /// - v1 goes LAST, and only once every other version has gone. `Delete`
    ///   finds an object by its v1 (the sticky-policy gate, and "no v1 means
    ///   already deleted"), so a partial removal that took v1 first would
    ///   read as complete to the very re-run meant to finish it. With v1
    ///   held back, the object stays addressable until nothing else is left.
    ///
    /// A partial removal moves the head back to the highest surviving
    /// version, so a `DeleteIfVersion` re-run states the head the store now
    /// reports.
    let removeVersionBlobs (container: string) (versions: (int * string) list) : Async<Result<unit, string>> = async {
        let! hashes = contentHashesByBlob container (versions |> List.map snd)

        let deleteAll (toRemove: (int * string) list) =
            toRemove
            |> List.map (fun (_, name) -> async {
                let! result = blobStorage.Delete(container, name)
                return name, result
            })
            |> Async.Parallel

        let first, rest = versions |> List.partition (fun (n, _) -> n = 1)

        let! restResults = deleteAll rest
        let restRefused = restResults |> Array.filter (snd >> Result.isError)

        // v1 is attempted only when everything else went.
        let! firstResults =
            if restRefused.Length = 0 then
                deleteAll first
            else
                async { return [||] }

        let results = Array.append restResults firstResults

        let removed =
            results
            |> Array.choose (fun (name, result) ->
                match result with
                | Ok _ -> Some name
                | Error _ -> None)

        let released = removed |> Array.choose hashes.TryFind |> Set.ofArray
        let! _orphaned = collectOrphanedContent container released

        let refused = [
            for name, result in results do
                match result with
                | Error e -> yield sprintf "%s (%s)" name e
                | Ok _ -> ()
            // v1 held back behind a refused sibling: still in the container too.
            if restRefused.Length > 0 then
                for _, name in first do
                    yield sprintf "%s (kept so a re-run can find the object)" name
        ]

        if refused.IsEmpty then
            return Ok()
        else
            return
                Error(
                    sprintf
                        "%d of %d version blob(s) were NOT removed and are still in the container: %s"
                        refused.Length
                        versions.Length
                        (String.concat "; " refused)
                )
    }

    // Phase 448.D follow-on — bounded ranged reads over the content-
    // addressed dedup pool, delegating to the backing storage's native
    // range support (Phase 455 `DownloadRange`). Over the encryption
    // decorator the delegate refuses (whole-blob AES-GCM ciphertext has
    // no readable mid-blob range) and the error propagates — capability
    // consumers treat it as the signal to fall back to `GetContent`.
    interface IContentRangeReader with
        member _.GetContentSize(scopeId, contentHash) = async {
            let container = containerFor scopeId
            let! result = blobStorage.GetMetadata(container, contentBlobName contentHash)
            return result |> liftStorage |> Result.map _.Size
        }

        member _.ReadContentRange(scopeId, contentHash, offset, length) = async {
            let container = containerFor scopeId

            let! result = blobStorage.DownloadRange(container, contentBlobName contentHash, offset, length)

            return liftStorage result
        }

    interface IDataObjectStore with
        member _.Save(scopeId, objectId, content, dataType, createdBy, metadata, policy) = async {
            if objectId = reservedContentObjectId then
                return Error(StorageFailure $"ObjectId '{reservedContentObjectId}' is reserved")
            else
                let container = containerFor scopeId

                // Sticky-policy enforcement: read v1 if present, fail
                // on mismatch.
                let! existingPolicy = readV1Policy container objectId

                match existingPolicy with
                | Some recorded when recorded <> policy -> return Error(PolicyMismatch(recorded, policy))
                | _ ->
                    let hash = sha256Hex content
                    let! contentResult = uploadContentIfMissing container hash content

                    match contentResult with
                    | Error err -> return Error err
                    | Ok() ->
                        // Determine next version. Unversioned
                        // always overwrites v1; Versioned /
                        // StrictlyVersioned increment.
                        let! nextVersion = async {
                            match policy with
                            | Unversioned -> return 1
                            | Versioned
                            | StrictlyVersioned ->
                                let! versions = listVersionBlobs blobStorage container objectId

                                return
                                    match versions with
                                    | [] -> 1
                                    | _ -> (versions |> List.map fst |> List.max) + 1
                        }

                        let dataObject = {
                            ObjectId = objectId
                            Version = nextVersion
                            CreatedAt = DateTime.UtcNow
                            CreatedBy = createdBy
                            ScopeId = scopeId
                            DataType = dataType
                            ContentHash = hash
                            Policy = policy
                            Metadata = metadata
                        }

                        let bytes = Json.serialize dataObject

                        let! upload = blobStorage.Upload(container, versionBlobName objectId nextVersion, bytes)

                        return upload |> liftStorage |> Result.map (fun _ -> dataObject)
        }

        member _.Get(scopeId, objectId) = async {
            let container = containerFor scopeId
            let! versions = listVersionBlobs blobStorage container objectId

            match versions with
            | [] -> return Error NotFound
            | _ ->
                let latestVersion, latestBlob = versions |> List.last
                let! metadata = downloadMetadata blobStorage container latestBlob

                match metadata with
                | None ->
                    logWarn $"Failed to read latest metadata for {scopeId}/{objectId}@v{latestVersion}"
                    return Error NotFound
                | Some obj ->
                    let! contentResult = blobStorage.Download(container, contentBlobName obj.ContentHash)

                    match contentResult with
                    | Ok content -> return Ok(obj, content)
                    | Error msg -> return Error(StorageFailure msg)
        }

        member _.GetVersion(scopeId, objectId, version) = async {
            if version <= 0 then
                return Error(VersionNotFound version)
            else
                let container = containerFor scopeId
                let blobName = versionBlobName objectId version
                let! metadata = downloadMetadata blobStorage container blobName

                match metadata with
                | None ->
                    // Distinguish "object exists, version doesn't"
                    // from "object never existed". Both surface as
                    // a missing v{N}.json — disambiguate with a
                    // v1 probe.
                    let! v1Exists = blobStorage.Exists(container, versionBlobName objectId 1)

                    if v1Exists then
                        return Error(VersionNotFound version)
                    else
                        return Error NotFound
                | Some obj ->
                    let! contentResult = blobStorage.Download(container, contentBlobName obj.ContentHash)

                    match contentResult with
                    | Ok content -> return Ok(obj, content)
                    | Error msg -> return Error(StorageFailure msg)
        }

        member _.GetContent(scopeId, contentHash) = async {
            // Content-addressable read: the bytes live at a per-scope,
            // hash-keyed blob, so a caller holding the `ContentHash`
            // (every `ListObjects` entry does) needs neither the version
            // list nor the metadata blob that `Get` / `GetVersion` fetch.
            let container = containerFor scopeId
            let! result = blobStorage.Download(container, contentBlobName contentHash)
            return liftStorage result
        }

        member _.ListVersions(scopeId, objectId) = async {
            let container = containerFor scopeId
            let! versions = listVersionBlobs blobStorage container objectId

            let! metadatas =
                versions
                |> List.map (fun (_, name) -> downloadMetadata blobStorage container name)
                |> fun xs -> Async.Parallel(xs, metadataReadParallelism)

            return metadatas |> Array.choose id |> Array.sortBy _.Version |> Array.toList
        }

        member _.ListObjects(scopeId) = async {
            let container = containerFor scopeId
            let! allNames = blobStorage.List(container, objectsRoot)

            // Group v*.json blobs by objectId. The `_content` pseudo-
            // object is filtered out by `parseObjectId`.
            let metadataByObject =
                allNames
                |> List.map normalize
                |> List.choose (fun name ->
                    if not (name.EndsWith(".json")) then
                        None
                    else
                        match parseObjectId name with
                        | None -> None
                        | Some objectId ->
                            match parseVersion objectId name with
                            | Some version -> Some(objectId, version, name)
                            | None -> None)
                |> List.groupBy (fun (objectId, _, _) -> objectId)

            // For each object, pick the highest-version metadata
            // blob. Download all of them in parallel.
            let latestBlobs =
                metadataByObject
                |> List.map (fun (_, entries) -> entries |> List.maxBy (fun (_, v, _) -> v) |> (fun (_, _, n) -> n))

            let! metadatas =
                latestBlobs
                |> List.map (downloadMetadata blobStorage container)
                |> fun xs -> Async.Parallel(xs, metadataReadParallelism)

            return metadatas |> Array.choose id |> Array.toList
        }

        member this.Recover(scopeId, objectId, version, createdBy) = async {
            let store = this :> IDataObjectStore
            let! sourceResult = store.GetVersion(scopeId, objectId, version)

            match sourceResult with
            | Error err -> return Error err
            | Ok(sourceObj, _content) ->
                let container = containerFor scopeId
                let! versions = listVersionBlobs blobStorage container objectId

                let nextVersion =
                    match versions with
                    | [] -> 1
                    | _ -> (versions |> List.map fst |> List.max) + 1

                let recoveredMetadata =
                    sourceObj.Metadata |> Map.add "_recovered_from" $"v{version}"

                let newObject = {
                    sourceObj with
                        Version = nextVersion
                        CreatedAt = DateTime.UtcNow
                        CreatedBy = createdBy
                        Metadata = recoveredMetadata
                }

                let bytes = Json.serialize newObject
                let! upload = blobStorage.Upload(container, versionBlobName objectId nextVersion, bytes)

                return upload |> liftStorage |> Result.map (fun _ -> newObject)
        }

        member _.Delete(scopeId, objectId) = async {
            let container = containerFor scopeId
            let! v1 = downloadMetadata blobStorage container (versionBlobName objectId 1)

            match v1 with
            | None ->
                // Idempotent: no v1 means the object has already
                // been deleted (or never existed).
                return Ok()
            | Some v1Obj when v1Obj.Policy = StrictlyVersioned -> return Error DeleteForbidden
            | Some _ ->
                let! versions = listVersionBlobs blobStorage container objectId

                // Phase 634 / 966 — `removeVersionBlobs` reads what these
                // versions reference BEFORE removing them, so the in-band GC
                // can tell the content this delete released (reclaim now,
                // Phase 105's bytes-gone-at-rest contract) from an unrelated
                // orphan that might be a concurrent `Save` mid-flight, and
                // reports a version blob the store refused to remove.
                let! removal = removeVersionBlobs container versions
                return removal |> Result.mapError StorageFailure
        }

        member _.Evict(scopeId, objectId) = async {
            // Same blob-removal path as `Delete`, but with no
            // `StrictlyVersioned` guard — eviction is an explicit
            // lifecycle choice by a caller that owns the object's
            // retention (see the interface doc-comment). Idempotent:
            // no version blobs means nothing to evict.
            let container = containerFor scopeId
            let! versions = listVersionBlobs blobStorage container objectId

            match versions with
            | [] -> return Ok()
            | _ ->
                // Phase 634 / 966 — same removal as `Delete`.
                let! removal = removeVersionBlobs container versions
                return removal |> Result.mapError StorageFailure
        }

        member _.Purge(scopeId) = async {
            let container = containerFor scopeId
            let! names = blobStorage.List(container, objectsRoot)

            let! results =
                names
                |> List.map (fun name -> blobStorage.Delete(container, name))
                |> Async.Parallel

            let firstError =
                results
                |> Array.tryPick (fun r ->
                    match r with
                    | Error msg -> Some msg
                    | Ok _ -> None)

            match firstError with
            | None -> return Ok()
            | Some msg -> return Error(StorageFailure msg)
        }

        member _.Erase(scopeId, subjectUserId, policy, dryRun) = async {
            if Erasure.isBlankSubject subjectUserId.Value then
                return
                    Result.Ok {
                        HandlerName = "data-objects"
                        RecordsAffected = 0
                        Note = Some "blank subject — no-op (would otherwise match every object)"
                    }
            else
                let container = containerFor scopeId
                let! allNames = blobStorage.List(container, objectsRoot)

                let objectIds =
                    allNames |> List.map normalize |> List.choose parseObjectId |> List.distinct

                // Load every version's metadata per object.
                let! perObject =
                    objectIds
                    |> List.map (fun oid -> async {
                        let! vbs = listVersionBlobs blobStorage container oid

                        let! metas =
                            vbs
                            |> List.map (fun (_, name) -> async {
                                let! m = downloadMetadata blobStorage container name
                                return name, m
                            })
                            |> Async.Parallel

                        return oid, List.ofArray metas
                    })
                    |> Async.Parallel

                let namesSubject (m: DataObject) =
                    m.CreatedBy = subjectUserId.Value
                    || (m.Metadata |> Map.exists (fun _ v -> v.Contains subjectUserId.Value))

                let matched =
                    perObject
                    |> Array.filter (fun (_, metas) ->
                        metas
                        |> List.exists (fun (_, mo) ->
                            match mo with
                            | Some m -> namesSubject m
                            | None -> false))
                    |> Array.toList

                if dryRun || List.isEmpty matched then
                    let verb =
                        match policy with
                        | ErasurePolicy.HardDelete -> "removed"
                        | ErasurePolicy.Tombstone -> "tombstoned"
                        | ErasurePolicy.RetainPerCompliance -> "redacted"

                    return
                        Result.Ok {
                            HandlerName = "data-objects"
                            RecordsAffected = matched.Length
                            Note = Some(sprintf "%d object(s) would be %s in scope %s" matched.Length verb scopeId)
                        }
                else
                    // Phase 634 — the hashes this erasure releases. Read
                    // from the metadata already in hand, so no extra
                    // round trip: these are reclaimed inline however
                    // fresh, which is Phase 105's "the subject's bytes
                    // are gone at rest, not merely dereferenced".
                    let releasedHashes =
                        matched
                        |> List.collect (fun (_, metas) ->
                            metas |> List.choose (fun (_, mo) -> mo |> Option.map _.ContentHash))
                        |> Set.ofList

                    match policy with
                    | ErasurePolicy.HardDelete ->
                        // Phase 965 — every version blob's delete result is
                        // collected, per object. `IBlobStorage.Delete` is
                        // idempotent on a missing blob, so an `Error` is a
                        // refusal, never a not-found: it fails the erasure,
                        // naming the blobs still in the container. The
                        // deletes that landed stay gone, so a re-run
                        // finishes the job.
                        let! outcomes =
                            matched
                            |> List.map (fun (oid, metas) -> async {
                                let! deletes =
                                    metas
                                    |> List.map (fun (name, mo) -> async {
                                        let! result = blobStorage.Delete(container, name)
                                        return name, mo, result
                                    })
                                    |> Async.Parallel

                                return oid, deletes
                            })
                            |> Async.Parallel

                        let isOk (_, _, result: Result<unit, string>) =
                            match result with
                            | Ok _ -> true
                            | Error _ -> false

                        let refused =
                            outcomes
                            |> Array.collect snd
                            |> Array.choose (fun (name, _, result) ->
                                match result with
                                | Ok _ -> None
                                | Error e -> Some(sprintf "%s (%s)" name e))
                            |> List.ofArray

                        let removedObjects =
                            outcomes
                            |> Array.filter (fun (_, deletes) -> Array.forall isOk deletes)
                            |> Array.length

                        // The content a blob names is reclaimed only once
                        // the metadata that names it is gone: a hash a
                        // refused delete still references is no orphan, and
                        // the pass would keep it. Only the hashes of the
                        // version blobs that actually went are released, so
                        // the bytes of a deleted version are not left at
                        // rest because a sibling's delete was refused (a
                        // re-run could not find them again — their metadata
                        // is gone).
                        let deletedHashes =
                            outcomes
                            |> Array.collect snd
                            |> Array.filter isOk
                            |> Array.choose (fun (_, mo, _) -> mo |> Option.map _.ContentHash)
                            |> Set.ofArray

                        let! _ = collectOrphanedContent container deletedHashes

                        let summary = {
                            HandlerName = "data-objects"
                            RecordsAffected = removedObjects
                            Note = Some(sprintf "%d object(s) removed in scope %s" removedObjects scopeId)
                        }

                        if refused.IsEmpty then
                            return Result.Ok summary
                        else
                            return
                                Result.Error(
                                    HandlerPartialFailure(
                                        "data-objects",
                                        summary,
                                        sprintf
                                            "%d of %d object(s) were NOT fully deleted; these version blob(s) are still in the container: %s"
                                            (matched.Length - removedObjects)
                                            matched.Length
                                            (String.concat "; " refused)
                                    )
                                )
                    | ErasurePolicy.Tombstone
                    | ErasurePolicy.RetainPerCompliance ->
                        let redactContent = policy = ErasurePolicy.Tombstone
                        let tombstoneBytes = Encoding.UTF8.GetBytes Erasure.TombstoneMarker
                        let tombstoneHash = sha256Hex tombstoneBytes

                        // Phase 960 — the tombstone content must exist before
                        // any metadata names it: redacted metadata pointing at
                        // a blob that was never written leaves the object
                        // unreadable. A refused write stops the erasure here,
                        // with nothing rewritten.
                        let! tombstoneWrite =
                            if redactContent then
                                uploadContentIfMissing container tombstoneHash tombstoneBytes
                            else
                                async.Return(Ok())

                        let redact (m: DataObject) = {
                            m with
                                CreatedBy =
                                    (if m.CreatedBy = subjectUserId.Value then
                                         Erasure.TombstoneMarker
                                     else
                                         m.CreatedBy)
                                Metadata =
                                    m.Metadata
                                    |> Map.map (fun _ v ->
                                        if v.Contains subjectUserId.Value then
                                            Erasure.TombstoneMarker
                                        else
                                            v)
                                ContentHash = (if redactContent then tombstoneHash else m.ContentHash)
                        }

                        let verb = if redactContent then "tombstoned" else "redacted"

                        match tombstoneWrite with
                        | Error err ->
                            return
                                Result.Error(
                                    HandlerPartialFailure(
                                        "data-objects",
                                        {
                                            HandlerName = "data-objects"
                                            RecordsAffected = 0
                                            Note = Some(sprintf "0 object(s) %s in scope %s" verb scopeId)
                                        },
                                        sprintf
                                            "the tombstone content blob %s was NOT written (%A); no metadata was redacted and all %d matched object(s) still name the subject"
                                            (contentBlobName tombstoneHash)
                                            err
                                            matched.Length
                                    )
                                )
                        | Ok() ->
                            // Phase 960 — every metadata redaction's result is
                            // collected, per object. A refused one fails the
                            // erasure, naming the blobs that still carry the
                            // subject; the ones that landed stay redacted, so
                            // a re-run finishes the job.
                            let! outcomes =
                                matched
                                |> List.map (fun (oid, metas) -> async {
                                    let! writes =
                                        metas
                                        |> List.choose (fun (name, mo) -> mo |> Option.map (fun m -> name, redact m))
                                        |> List.map (fun (name, m) -> async {
                                            let! result = blobStorage.Upload(container, name, Json.serialize m)
                                            return name, result
                                        })
                                        |> Async.Parallel

                                    return oid, writes
                                })
                                |> Async.Parallel

                            let refused =
                                outcomes
                                |> Array.collect snd
                                |> Array.choose (fun (name, result) ->
                                    match result with
                                    | Ok _ -> None
                                    | Error e -> Some(sprintf "%s (%s)" name e))
                                |> List.ofArray

                            let redactedObjects =
                                outcomes
                                |> Array.filter (fun (_, writes) ->
                                    writes
                                    |> Array.forall (fun (_, result) ->
                                        match result with
                                        | Ok _ -> true
                                        | Error _ -> false))
                                |> Array.length

                            if redactContent then
                                // The redacted metadata now names the
                                // tombstone hash, so the originals are
                                // released — minus the tombstone itself,
                                // which is live and freshly written. A hash
                                // still named by metadata whose redaction was
                                // refused is not an orphan, so the pass keeps
                                // it; only bytes nothing names are reclaimed.
                                let! _ = collectOrphanedContent container (releasedHashes.Remove tombstoneHash)
                                ()

                            let summary = {
                                HandlerName = "data-objects"
                                RecordsAffected = redactedObjects
                                Note = Some(sprintf "%d object(s) %s in scope %s" redactedObjects verb scopeId)
                            }

                            if refused.IsEmpty then
                                return Result.Ok summary
                            else
                                return
                                    Result.Error(
                                        HandlerPartialFailure(
                                            "data-objects",
                                            summary,
                                            sprintf
                                                "%d of %d object(s) were NOT fully redacted; these metadata blob(s) still name the subject: %s"
                                                (matched.Length - redactedObjects)
                                                matched.Length
                                                (String.concat "; " refused)
                                        )
                                    )
        }
    // ─── Phase 753 — compare-and-set save ────────────────────────────
    //
    // The metadata blob `v{N+1}.json` is a save's commit point (content
    // is uploaded first and dedup'd; the metadata names it), so claiming
    // that blob `IfAbsent` through the Phase 600 seam IS the
    // compare-and-set: of two racers that both read head = N, exactly
    // one creates `v{N+1}.json` and the other is told the slot is taken.
    // No lock, no lease, no sweeper — the blob store's own atomicity.
    //
    // Residual window when `blobStorage` takes no conditional writes
    // (`ConditionalBlobStorage.tryOf` answers `None`: a custom backend
    // without the seam, or a decorator over one): the head compare still runs, but the metadata upload is
    // unconditional, so two racers that both read head = N inside the
    // window between that read and the upload both write `v{N+1}.json`
    // and the later one overwrites the earlier — the unconditional
    // `Save`'s documented behaviour. The window is one round trip
    // (`List` → `Upload`); every shipped backend closes it.
    interface IConditionalDataObjectStore with
        member _.SaveIfVersion(scopeId, objectId, content, dataType, createdBy, metadata, policy, expectedVersion) = async {
            if objectId = reservedContentObjectId then
                return Error(SaveFailed(StorageFailure $"ObjectId '{reservedContentObjectId}' is reserved"))
            elif policy = Unversioned then
                return
                    Error(
                        SaveFailed(
                            StorageFailure
                                "SaveIfVersion requires a Versioned or StrictlyVersioned policy — an Unversioned object has no head to compare"
                        )
                    )
            elif expectedVersion < 0 then
                return Error(SaveFailed(StorageFailure $"SaveIfVersion: expectedVersion {expectedVersion} is negative"))
            else
                let container = containerFor scopeId
                let! existingPolicy = readV1Policy container objectId

                match existingPolicy with
                | Some recorded when recorded <> policy -> return Error(SaveFailed(PolicyMismatch(recorded, policy)))
                | _ ->
                    let! versions = listVersionBlobs blobStorage container objectId

                    let head =
                        match versions with
                        | [] -> 0
                        | _ -> versions |> List.map fst |> List.max

                    if head <> expectedVersion then
                        return Error(ConditionalSaveError.VersionConflict(expectedVersion, head))
                    else
                        let hash = sha256Hex content
                        let! contentResult = uploadContentIfMissing container hash content

                        match contentResult with
                        | Error err -> return Error(SaveFailed err)
                        | Ok() ->
                            let nextVersion = expectedVersion + 1

                            let dataObject = {
                                ObjectId = objectId
                                Version = nextVersion
                                CreatedAt = DateTime.UtcNow
                                CreatedBy = createdBy
                                ScopeId = scopeId
                                DataType = dataType
                                ContentHash = hash
                                Policy = policy
                                Metadata = metadata
                            }

                            let bytes = Json.serialize dataObject
                            let blobName = versionBlobName objectId nextVersion

                            match ConditionalBlobStorage.tryOf blobStorage with
                            | Some cas ->
                                let! upload = cas.UploadWithETag(container, blobName, bytes, IfAbsent)

                                match upload with
                                | Ok _ when expectedVersion > 0 ->
                                    // Phase 806 — the slot was free, but was
                                    // it free because nobody had written it
                                    // or because a `DeleteIfVersion` claimed
                                    // it, removed the object and released it
                                    // between our head read and this write?
                                    // Holding the claim, no delete can pass
                                    // its own claim step, so the version we
                                    // expected either still exists — the
                                    // write stands — or is already gone, in
                                    // which case we are writing v{N+1} of an
                                    // object with no v1..vN and must undo
                                    // the claim and report the head as it is.
                                    let! expectedExists =
                                        blobStorage.Exists(container, versionBlobName objectId expectedVersion)

                                    if expectedExists then
                                        return Ok dataObject
                                    else
                                        // Phase 967 — the undo IS the operation's
                                        // own effect here: a refused one leaves
                                        // the write in place, and the caller
                                        // must not be told it was a clean
                                        // conflict.
                                        let! undo = blobStorage.Delete(container, blobName)

                                        match undo with
                                        | Ok _ -> return Error(ConditionalSaveError.VersionConflict(expectedVersion, 0))
                                        | Error e ->
                                            return
                                                Error(
                                                    SaveFailed(
                                                        StorageFailure(
                                                            sprintf
                                                                "SaveIfVersion: version %d no longer exists, and the version blob this save wrote, %s, could not be removed (%s) — it is still in the container"
                                                                expectedVersion
                                                                blobName
                                                                e
                                                        )
                                                    )
                                                )
                                | Ok _ -> return Ok dataObject
                                | Error(ETagMismatch _) ->
                                    // A racer claimed the slot between our
                                    // head read and this write: the head
                                    // is (or is becoming) `nextVersion`.
                                    return Error(ConditionalSaveError.VersionConflict(expectedVersion, nextVersion))
                                | Error(ConditionalWriteFailure msg) -> return Error(SaveFailed(StorageFailure msg))
                            | None ->
                                let! upload = blobStorage.Upload(container, blobName, bytes)

                                return
                                    upload
                                    |> liftStorage
                                    |> Result.map (fun _ -> dataObject)
                                    |> Result.mapError SaveFailed
        }

        // Phase 806 — compare-and-set delete. The deciding write is the
        // NEXT version slot: `v{expected+1}.json` is claimed `IfAbsent`
        // through the Phase 600 seam BEFORE anything is removed, with
        // bytes that no reader parses as metadata. A `SaveIfVersion` at
        // the same expectation races for the very same blob, so exactly
        // one of the two wins — the save's claim refuses the delete
        // (`VersionConflict(expected, expected + 1)`), the delete's claim
        // refuses the save. Every parsed read (`Get`, `ListVersions`, the
        // `ConditionalDataObjectStore` fallbacks) drops the unparseable
        // claim, so no phantom version is observable through them; only
        // the by-name slot scan sees it, which is the point. The listed
        // versions are removed and their content released as `Delete`
        // does, and the claim is released LAST — releasing it first would
        // let a create land a fresh `v1.json` that the pending removal of
        // the listed names then deleted. The release re-opens the slot for
        // a saver that read the head BEFORE this delete started and writes
        // AFTER it finished; that saver's `SaveIfVersion` closes it from
        // its side, by checking the version it expected still exists once
        // it holds the claim (see there).
        //
        // Residual window when `blobStorage` takes no conditional writes:
        // the head compare still runs, but no
        // slot can be claimed, so the removal is the unconditional
        // `Delete`'s — one round trip between the head read and the
        // removal, exactly as `SaveIfVersion` documents for its own
        // fallback. Every shipped backend closes it.
        //
        // A process that dies between the claim and its release leaves
        // the claim standing: by-name scans then see head = expected + 1
        // while parsed reads see the object gone, so a `SaveIfVersion`
        // stating 0 is refused until `Evict` (which removes every version
        // blob by name) clears it. Recorded rather than closed — a
        // sweeper for it would be a second GC over a state only a crash
        // reaches.
        member _.DeleteIfVersion(scopeId, objectId, expectedVersion) = async {
            if objectId = reservedContentObjectId then
                return Error(DeleteFailed(StorageFailure $"ObjectId '{reservedContentObjectId}' is reserved"))
            elif expectedVersion < 0 then
                return
                    Error(
                        DeleteFailed(StorageFailure $"DeleteIfVersion: expectedVersion {expectedVersion} is negative")
                    )
            else
                let container = containerFor scopeId
                let! versions = listVersionBlobs blobStorage container objectId

                let head =
                    match versions with
                    | [] -> 0
                    | _ -> versions |> List.map fst |> List.max

                if head <> expectedVersion then
                    return Error(ConditionalDeleteError.VersionConflict(expectedVersion, head))
                elif head = 0 then
                    // Idempotent: nothing there to remove, exactly as
                    // `Delete` answers.
                    return Ok()
                else
                    let! policy = readV1Policy container objectId

                    match policy with
                    | Some StrictlyVersioned -> return Error(DeleteFailed DeleteForbidden)
                    | _ ->
                        // Phase 634 / 966 — `removeVersionBlobs` reads what
                        // these versions reference BEFORE removing them, so
                        // the in-band GC reclaims exactly the content this
                        // delete released, and returns an `Error` naming
                        // any version blob the store refused to remove.
                        let removeListed () = removeVersionBlobs container versions

                        match ConditionalBlobStorage.tryOf blobStorage with
                        | Some cas ->
                            let claimName = versionBlobName objectId (expectedVersion + 1)
                            let! claim = cas.UploadWithETag(container, claimName, deleteClaimBytes, IfAbsent)

                            match claim with
                            | Error(ETagMismatch _) ->
                                // A save claimed the slot between the head
                                // read and this write: the head is (or is
                                // becoming) `expected + 1`, and nothing was
                                // removed.
                                return
                                    Error(ConditionalDeleteError.VersionConflict(expectedVersion, expectedVersion + 1))
                            | Error(ConditionalWriteFailure msg) -> return Error(DeleteFailed(StorageFailure msg))
                            | Ok _ ->
                                let! removal = removeListed () |> Async.Catch
                                // Release the claim on every path — see the
                                // header for why it goes last.
                                let! release = blobStorage.Delete(container, claimName)

                                // Phase 967 — a refused release leaves a
                                // standing claim that refuses a later
                                // `SaveIfVersion 0`. On the success path the
                                // object is gone and the claim is the debris:
                                // the delete says so. On a path that already
                                // failed, its own error stays the answer and
                                // the stuck claim is logged.
                                let stuckClaim =
                                    match release with
                                    | Ok _ -> None
                                    | Error e -> Some(sprintf "claim blob %s could not be released (%s)" claimName e)

                                match removal with
                                | Choice1Of2(Ok()) ->
                                    match stuckClaim with
                                    | None -> return Ok()
                                    | Some stuck ->
                                        return
                                            Error(
                                                DeleteFailed(
                                                    StorageFailure(
                                                        sprintf
                                                            "DeleteIfVersion: the object was removed, but its %s — it is still in the container and holds the slot until it is removed"
                                                            stuck
                                                    )
                                                )
                                            )
                                | Choice1Of2(Error msg) ->
                                    stuckClaim |> Option.iter (sprintf "DeleteIfVersion: %s" >> logWarn)
                                    return Error(DeleteFailed(StorageFailure msg))
                                | Choice2Of2 ex ->
                                    stuckClaim |> Option.iter (sprintf "DeleteIfVersion: %s" >> logWarn)
                                    return Error(DeleteFailed(StorageFailure ex.Message))
                        | None ->
                            let! removal = removeListed () |> Async.Catch

                            match removal with
                            | Choice1Of2(Ok()) -> return Ok()
                            | Choice1Of2(Error msg) -> return Error(DeleteFailed(StorageFailure msg))
                            | Choice2Of2 ex -> return Error(DeleteFailed(StorageFailure ex.Message))
        }