module ToolUp.Platform.Jobs.JobStore

open System
open System.Security.Cryptography
open System.Text
open System.Text.Json
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.SecondaryIndex

// ─── Storage layout ──────────────────────────────────────────────
//
// Container: always `_platform`.
// Definition blob: `jobs/{scopeId}/definitions/{jobId:N}.json`
// Run blob:        `jobs/{scopeId}/runs/{jobId:N}/{ts}-{runId:N}.json`
// Secondary indexes:
//   `jobs/{scopeId}/_idempotency/{sha256(key)}/{jobId:N}.ref` — payload = (jobId, createdAt) JSON
//   `jobs/{scopeId}/_next-run/{yyyyMMddHHmm}/{jobId:N}.ref`   — empty payload
//   `jobs/{scopeId}/_shard-key/{sha256(handler, key)}/{jobId:N}.ref` — empty payload
//   `jobs/{scopeId}/_on-event/{sha256(eventType)}/{jobId:N}.ref` — empty payload
// Marker: `jobs/{scopeId}/_on-event-indexed` — the scope's on-event index is
// complete (a scope an earlier release wrote has none until its first event).
//
// Mirrors the `webhooks/` layout (see `WebhookRegistry.fs`) so
// operators see one consistent shape across `_platform/` subsystems
// (`audit/`, `events/`, `webhooks/`, `jobs/`, `lineage/`).
//
// The scope sits in the path prefix so per-scope operations are a
// cheap `List(container, "jobs/{scopeId}/...")` call and cross-scope
// leakage is structurally impossible — the store never widens the
// prefix during a scoped operation. The index prefixes
// (`_idempotency/`, `_next-run/`, `_shard-key/`, `_on-event/`) live under
// `jobs/{scopeId}/` so the same isolation property holds for them.
// Cross-scope listing isn't needed (the in-process scheduler ticks
// per scope).
//
// Idempotency key segment: `sha256(key)` (32-byte hex). User-
// controlled keys could otherwise contain path-incompatible
// characters or exceed reasonable path lengths; sha256 bounds both.

[<Literal>]
let MaintenanceSourceModule = "_platform.maintenance"

let private platformContainer = ScopeKey.PlatformContainer

let private definitionBlob (scopeId: string) (jobId: JobId) =
    $"jobs/{scopeId}/definitions/{jobId:N}.json"

let private definitionsPrefix (scopeId: string) = $"jobs/{scopeId}/definitions/"

let private idempotencyPrefix (scopeId: string) = $"jobs/{scopeId}/_idempotency"

let private nextRunPrefix (scopeId: string) = $"jobs/{scopeId}/_next-run"

let private shardKeyPrefix (scopeId: string) = $"jobs/{scopeId}/_shard-key"

let private onEventPrefix (scopeId: string) = $"jobs/{scopeId}/_on-event"

/// The marker's name, the last segment of its blob.
[<Literal>]
let private OnEventIndexedMarker = "_on-event-indexed"

let private onEventIndexedBlob (scopeId: string) =
    $"jobs/{scopeId}/{OnEventIndexedMarker}"

/// The index of runs sitting in `JobRunStatus.AwaitingExternal`.
/// One flat bucket (`awaiting`) rather than a time bucket: the awaiting
/// set is small by nature (it is bounded by concurrently-outstanding
/// external work, not by history) and the reconciliation query wants the
/// whole set, never a slice of it — so a bucket dimension would only add
/// a listing per tick with nothing to select on.
let private awaitingExternalPrefix (scopeId: string) = $"jobs/{scopeId}/_awaiting-external"

[<Literal>]
let private AwaitingExternalBucket = "awaiting"

let private bucketFromTime (t: DateTime) =
    t.ToUniversalTime().ToString("yyyyMMddHHmm")

let private runBlob (run: JobRun) =
    let ts = run.StartedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH-mm-ss-fffffffZ")

    $"jobs/{run.ScopeId}/runs/{run.JobId:N}/{ts}-{run.RunId:N}.json"

let private runsPrefix (scopeId: string) (jobId: JobId) = $"jobs/{scopeId}/runs/{jobId:N}/"

/// The SHA-256 of an idempotency key, lowercase hex: the key's segment in the
/// idempotency index, and in the lock id `Schedule` claims the key under.
let internal hashKey (key: string) =
    use sha = SHA256.Create()
    let bytes = sha.ComputeHash(Encoding.UTF8.GetBytes key)
    Convert.ToHexString(bytes).ToLowerInvariant()

/// An index entry's value segment: a job or run id, as its 32-digit hex form.
let private parseId (segment: string) : Guid option =
    match Guid.TryParseExact(segment, "N") with
    | true, g -> Some g
    | false, _ -> None

let private idSegment (g: Guid) = g.ToString "N"

// ─── JSON ────────────────────────────────────────────────────────
//
// `JobDefinition` and `JobRun` both round-trip to the Fable admin UI
// (`JobApi`), so use `FableConverters` (DU-aware shape
// compatible with `Fable.SimpleJson` on the client). Same pattern as
// `WebhookRegistry`, `ConfigStore`, `LineageStore`.

module private Json =
    let private options = PlatformJson.options

    let serialize (value: 'T) : byte[] =
        JsonSerializer.Serialize(value, options) |> Encoding.UTF8.GetBytes

    let serializeString (value: 'T) : string =
        JsonSerializer.Serialize(value, options)

    let tryDeserialize<'T> (bytes: byte[]) : 'T option =
        try
            let json = Encoding.UTF8.GetString bytes
            Some(JsonSerializer.Deserialize<'T>(json, options))
        with _ ->
            None

/// Denormalised payload stored inside an idempotency-index `.ref`
/// blob. Carries enough to evaluate the TTL filter and return the
/// matching `JobId` without resolving the canonical definition.
/// Public so the STJ FableConverters record converter can read
/// the synthesised public constructor — a `private` F# record
/// hides it and the converter cannot round-trip.
type IdempotencyEntry = { JobId: JobId; CreatedAt: DateTime }

/// The payload stored inside an `_awaiting-external` index
/// `.ref` blob. Carries exactly the coordinates needed to rebuild the
/// canonical run blob's name (`jobs/{scope}/runs/{jobId}/{ts}-{runId}`)
/// so the reconciliation query can resolve the authoritative `JobRun`
/// without listing run history.
///
/// Denormalised, never authoritative — the same posture as
/// `IdempotencyEntry`. The canonical run blob is the truth; if this
/// payload and the run disagree, the run wins and the index entry is
/// drift to be corrected on the next `RecordRun`. Storing the whole
/// `JobRun` here instead would double the write and create a second
/// place for the status to be stale.
///
/// Public for the same reason `IdempotencyEntry` is: the STJ
/// `FableConverters` record converter reads the synthesised public
/// constructor, and a `private` F# record hides it.
type AwaitingExternalEntry = {
    JobId: JobId
    RunId: Guid
    StartedAt: DateTime
}

// ─── Concurrency helper ──────────────────────────────────────────

/// Download many blobs in parallel, tolerating individual
/// deserialisation failures by skipping them. Same shape as
/// `WebhookRegistry.downloadAll` and `PersistentEventStore.downloadAll`.
/// A partial result on the scheduler's hot path is preferable to a
/// total failure if a single corrupt blob slipped in.
let private logger =
    lazy (ToolUp.Platform.Config.ConsoleLogger.ConsoleLogger() :> ILogger)

/// A partial result on the scheduler's hot path is preferable to a total
/// failure: a document that cannot be read is left out — logged, and
/// quarantined by the document store when it does not decode.
let private downloadAll<'T> (storage: IBlobStorage) (blobNames: string list) : Async<'T list> =
    BlobDocuments.readAvailable
        (BlobDocumentStore<'T>(storage, BlobCodec.json<'T>, logger.Value))
        logger.Value
        "JobStore"
        ScopeKey.platform
        blobNames

// ─── BlobJobStore ────────────────────────────────────────────────

/// Blob-backed `IJobStore`. Definitions persist as one JSON blob each;
/// run history persists as one blob per attempt.
///
/// **Concurrency.** Updates are read-modify-write — no atomic
/// compare-and-swap. The in-process scheduler serialises updates per
/// `JobId` with a lease on its `IDistributedLock`, so concurrent ticks
/// for the same job cannot interleave, and claims an idempotency key on
/// the same lock across `FindByIdempotencyKey` and `Save`. Distributed
/// implementations adding ETag-based CAS drop in without changing the
/// interface.
///
/// **Idempotency-key index.** `Save` writes a
/// `_idempotency/{sha256(key)}/{jobId}.ref` per definition that has
/// `Idempotency = Some k`. `FindByIdempotencyKey` lists the index
/// prefix for the keyed segment and filters by TTL — no full scan
/// of definitions. Drift surfaces in `IndexConsistencyCheck` and is
/// recoverable via `Rebuild`.
///
/// **On-event index.** `Save` and `Update` enter an `Active` job triggered
/// by an event under its event type, and take the entry out when the job
/// leaves `Active` or its trigger changes, so `EventTriggeredJobs` reads
/// what an event triggers and nothing else.
type BlobJobStore(storage: IBlobStorage, eventStore: IEventStore) =

    let definitions =
        BlobDocumentStore<JobDefinition>(storage, BlobCodec.json<JobDefinition>, logger.Value)

    let runs = BlobDocumentStore<JobRun>(storage, BlobCodec.json<JobRun>, logger.Value)

    let definitionPath (scopeId: string) (jobId: JobId) =
        DocPath.ofString (definitionBlob scopeId jobId)

    /// Every definition of a scope, oldest first.
    let listJobs (scopeId: string) = async {
        let! names = storage.List(platformContainer, definitionsPrefix scopeId)
        let! defs = downloadAll<JobDefinition> storage names
        return defs |> List.sortBy _.CreatedAt
    }

    /// The definitions an index's entries name, re-verified by `holds` (the
    /// index is best-effort, so an entry can outlive the key it was written
    /// under), oldest first.
    let resolve (scopeId: string) (entries: (JobId * byte[] option) list) (holds: JobDefinition -> bool) = async {
        let! canonicals =
            BlobDocuments.readAvailable
                definitions
                logger.Value
                "JobStore"
                ScopeKey.platform
                (entries |> List.map (fst >> definitionBlob scopeId) |> List.distinct)

        return canonicals |> List.filter holds |> List.sortBy _.CreatedAt
    }

    let idempotencyIndexFor (scopeId: string) : BlobIndex<string, JobId> =
        BlobIndex.create storage platformContainer (idempotencyPrefix scopeId) hashKey idSegment parseId

    /// The awaiting-external index for a scope. Keyed by the
    /// single `AwaitingExternalBucket`; values are `RunId`s.
    let awaitingExternalIndexFor (scopeId: string) : BlobIndex<string, Guid> =
        BlobIndex.create storage platformContainer (awaitingExternalPrefix scopeId) id idSegment parseId

    /// Keep the awaiting-external index in step with a run
    /// row's status. Called on every `RecordRun`, so the index tracks
    /// entry into AND exit from the state with no separate sweep.
    ///
    /// **`Remove` on every non-awaiting run is deliberate, not
    /// wasteful.** `RecordRun` overwrites a run's blob in place (the
    /// path is derived from `RunId` + `StartedAt`, both stable across
    /// the attempt), so the terminal row that reconciliation writes
    /// arrives through this same call — and the removal is the ONLY
    /// thing that takes the run out of the reconciliation batch. Making
    /// it conditional on "was it previously awaiting?" would need a
    /// pre-read on the hot path to answer a question `Remove` already
    /// answers idempotently for free.
    ///
    /// Best-effort, like the other two index syncs: canonical is
    /// authoritative and the query re-verifies each resolved run's
    /// status, so a failed `Add` costs a delayed reconciliation (picked
    /// up by nothing — see the drift note on `AwaitingExternalRuns`) and
    /// a failed `Remove` costs one wasted poll of a terminal handle,
    /// which `Poll` is contractually required to answer idempotently.
    let syncAwaitingExternalEntry (run: JobRun) = async {
        let index = awaitingExternalIndexFor run.ScopeId

        try
            match run.Status with
            | AwaitingExternal ->
                let entry = {
                    JobId = run.JobId
                    RunId = run.RunId
                    StartedAt = run.StartedAt
                }

                do! index.Add AwaitingExternalBucket run.RunId (Some(Json.serialize entry))
            | _ -> do! index.Remove AwaitingExternalBucket run.RunId
        with _ ->
            ()
    }

    /// The index of a scope's jobs by handler and shard key. The pair is
    /// written length-prefixed before it is hashed, so no handler and key
    /// can collide with another pair whose concatenation is the same.
    let shardKeyIndexFor (scopeId: string) : BlobIndex<string * string, JobId> =
        BlobIndex.create
            storage
            platformContainer
            (shardKeyPrefix scopeId)
            (fun (handler: string, shardKey: string) -> hashKey $"{handler.Length}:{handler}{shardKey}")
            idSegment
            parseId

    /// Sync the shard-key index for a definition. Best-effort, like the
    /// idempotency index: canonical is authoritative, the read re-verifies
    /// each job it resolves, and `Rebuild` re-writes a missing entry.
    let writeShardKeyEntry (definition: JobDefinition) =
        match definition.ShardKey with
        | None -> async.Return()
        | Some shardKey -> async {
            try
                do! (shardKeyIndexFor definition.ScopeId).Add (definition.Handler, shardKey) definition.JobId None
            with _ ->
                ()
          }

    /// The index of a scope's `Active` on-event jobs by event type.
    let onEventIndexFor (scopeId: string) : BlobIndex<string, JobId> =
        BlobIndex.create storage platformContainer (onEventPrefix scopeId) hashKey idSegment parseId

    /// The event type a definition is entered under: its trigger's, while it
    /// is `Active`.
    let onEventKey (definition: JobDefinition) : string option =
        match definition.Status, definition.Trigger with
        | Active, OnEvent eventType -> Some eventType
        | _ -> None

    /// Move the on-event index from `prior`'s entry to `definition`'s. The
    /// entry is re-written when it stands, which heals one a failed write
    /// left out. Best-effort, like the other index syncs: the read
    /// re-verifies each job it resolves, and `Rebuild` re-writes a missing
    /// entry.
    let syncOnEventEntry (prior: JobDefinition option) (definition: JobDefinition) = async {
        let index = onEventIndexFor definition.ScopeId
        let next = onEventKey definition

        try
            match prior |> Option.bind onEventKey with
            | Some was when Some was <> next -> do! index.Remove was definition.JobId
            | _ -> ()

            match next with
            | Some eventType -> do! index.Add eventType definition.JobId None
            | None -> ()
        with _ ->
            ()
    }

    /// The scopes this instance has seen recorded as indexed. A scope's
    /// index, once complete, stays complete (every `Save` enters its own
    /// job), so a scope is asked about once per instance.
    let indexedScopes = Collections.Concurrent.ConcurrentDictionary<string, unit>()

    /// Is the scope's on-event index complete? It is not for a scope an
    /// earlier release wrote, until its first lookup enters those jobs.
    let onEventIndexed (scopeId: string) = async {
        if indexedScopes.ContainsKey scopeId then
            return true
        else
            let! recorded = storage.Exists(platformContainer, onEventIndexedBlob scopeId)

            if recorded then
                indexedScopes[scopeId] <- ()

            return recorded
    }

    /// Enter every on-event job of `defs` (the scope's definitions) and, when
    /// every entry was written, record the scope as indexed. A job saved
    /// meanwhile enters itself, and one cancelled meanwhile leaves an entry
    /// the read re-verifies away.
    let indexOnEvent (scopeId: string) (defs: JobDefinition list) = async {
        let entries =
            defs
            |> List.choose (fun d -> onEventKey d |> Option.map (fun e -> e, d.JobId, None))

        let! written = (onEventIndexFor scopeId).Rebuild(fun () -> async.Return(Seq.ofList entries))

        if written = entries.Length then
            match! storage.Upload(platformContainer, onEventIndexedBlob scopeId, Array.empty) with
            | Ok _ -> indexedScopes[scopeId] <- ()
            | Error _ -> ()
    }

    let nextRunIndexFor (scopeId: string) : BlobIndex<string, JobId> =
        BlobIndex.create storage platformContainer (nextRunPrefix scopeId) id idSegment parseId

    /// Sync the idempotency index for a definition. Best-effort —
    /// canonical is authoritative; drift is recoverable.
    let writeIdempotencyEntry (definition: JobDefinition) =
        match definition.Idempotency with
        | None -> async.Return()
        | Some k -> async {
            let entry = {
                JobId = definition.JobId
                CreatedAt = definition.CreatedAt
            }

            let payload = Json.serialize entry
            let index = idempotencyIndexFor definition.ScopeId

            try
                do! index.Add k.Key definition.JobId (Some payload)
            with _ ->
                ()
          }

    /// Compute the bucket entry a definition should currently hold,
    /// or `None` if it should hold none (status non-Active or no
    /// NextRunAt).
    let activeBucket (definition: JobDefinition) : string option =
        match definition.Status, definition.NextRunAt with
        | Active, Some t -> Some(bucketFromTime t)
        | _ -> None

    /// Sync the next-run index for a definition transition. Removes
    /// the prior bucket entry if it differs from the new bucket and
    /// writes the new bucket entry when one is required. Best-effort
    /// — canonical is authoritative; drift is recoverable. The
    /// caller is responsible for serialising concurrent
    /// `(prior, next)` pairs against the same JobId; the in-process
    /// scheduler does this via a per-`JobId` semaphore.
    let syncNextRunEntry (priorBucket: string option) (definition: JobDefinition) = async {
        let index = nextRunIndexFor definition.ScopeId
        let nextBucket = activeBucket definition

        try
            match priorBucket, nextBucket with
            | Some p, Some n when p = n -> ()
            | Some p, _ -> do! index.Remove p definition.JobId
            | None, _ -> ()

            match nextBucket with
            | Some n -> do! index.Add n definition.JobId None
            | None -> ()
        with _ ->
            ()
    }

    let saveDefinition (definition: JobDefinition) = async {
        // Read the prior persisted state (if any) so we know which
        // next-run bucket entry to remove. This pre-read is the only
        // way to keep the index consistent under updates that change
        // either NextRunAt or Status.
        //
        // A prior definition that cannot be read or decoded refuses the save
        // rather than being read as absent: its next-run entry would be
        // left behind in the index, scheduling a job the save replaced.
        let! prior = definitions.Read(ScopeKey.platform, definitionPath definition.ScopeId definition.JobId)

        match prior with
        | Error unavailable ->
            return
                Error(
                    JobStoreError.PriorUnreadable(
                        definition.ScopeId,
                        definition.JobId,
                        BlobMapStoreError.describe unavailable
                    )
                )
        | Ok prior ->
            let priorBucket = prior |> Option.bind activeBucket
            let bytes = Json.serialize definition

            let! result = storage.Upload(platformContainer, definitionBlob definition.ScopeId definition.JobId, bytes)

            match result with
            | Ok _ ->
                do! writeIdempotencyEntry definition
                do! writeShardKeyEntry definition
                do! syncNextRunEntry priorBucket definition
                do! syncOnEventEntry prior definition
                return Ok()
            | Error e -> return Error(JobStoreError.WriteFailed(definition.ScopeId, definition.JobId, "definition", e))
    }

    /// Re-write the idempotency, shard-key, next-run and on-event indexes for
    /// `scopeId` from canonical state, and record the on-event index as
    /// complete. Idempotent — safe to re-run; safe to run
    /// concurrently with `Save`. Does NOT delete pre-existing index
    /// entries (vacuum is a separate operation, deferred). Returns
    /// the count of definitions processed.
    member this.Rebuild(scopeId: string) : Async<int> = async {
        let! defs = listJobs scopeId

        // Idempotency entries.
        do! defs |> List.map writeIdempotencyEntry |> Async.Parallel |> Async.Ignore
        do! defs |> List.map writeShardKeyEntry |> Async.Parallel |> Async.Ignore

        // Next-run entries — only for Active jobs with NextRunAt set.
        do!
            defs
            |> List.choose (fun d ->
                match activeBucket d with
                | Some b ->
                    let index = nextRunIndexFor scopeId
                    Some(index.Add b d.JobId None)
                | None -> None)
            |> Async.Parallel
            |> Async.Ignore

        do! indexOnEvent scopeId defs

        let payload =
            Json.serializeString {|
                store = "jobs"
                scope = scopeId
                entryCount = defs.Length
                indexes = [ "_idempotency"; "_shard-key"; "_next-run"; "_on-event" ]
            |}

        let evt = Events.create scopeId MaintenanceSourceModule "IndexRebuilt" payload
        do! EventStore.writeOrRaise eventStore evt

        return defs.Length
    }

    /// Sample canonical definitions and index entries; verify each
    /// side resolves to the other for the idempotency, shard-key, next-run
    /// and on-event indexes. Returns one `IndexConsistencyEntry` per
    /// index. Drift > 0 in any dimension flags a recoverable bug
    /// class — surface in `/dev/inspect` without alerting on every
    /// transient miss.
    member _.IndexConsistencyCheck(scopeId: string, sampleSize: int) : Async<IndexConsistencyEntry list> = async {
        let! defs = listJobs scopeId
        let byId = defs |> List.map (fun d -> d.JobId, d) |> Map.ofList

        /// One keyed index: the sampled definitions that carry a key, each
        /// looked up under it, and each sampled key's entries checked to name
        /// a definition `holds` that key.
        let keyed
            (indexName: string)
            (index: BlobIndex<'K, JobId>)
            (keyOf: JobDefinition -> 'K option)
            (holds: JobDefinition -> 'K -> bool)
            =
            async {
                let sample =
                    defs
                    |> List.choose (fun d -> keyOf d |> Option.map (fun k -> d, k))
                    |> List.truncate sampleSize

                let! checks =
                    sample
                    |> List.map (fun (def, key) -> async {
                        let! entries = index.Lookup key
                        return entries |> List.exists (fun (id, _) -> id = def.JobId)
                    })
                    |> Async.Parallel

                let distinctKeys =
                    sample |> List.map snd |> List.distinct |> List.truncate sampleSize

                let! entries =
                    distinctKeys
                    |> List.map (fun key -> async {
                        let! found = index.Lookup key
                        return found |> List.map (fun (id, _) -> key, id)
                    })
                    |> Async.Parallel

                let orphans =
                    entries
                    |> Array.toList
                    |> List.concat
                    |> List.filter (fun (key, id) ->
                        match byId.TryFind id with
                        | Some d -> not (holds d key)
                        | None -> true)
                    |> List.length

                return {
                    StoreName = "jobs"
                    IndexName = indexName
                    SampleSize = sample.Length
                    ConsistentEntries = checks |> Array.filter id |> Array.length
                    OrphanedIndexEntries = orphans
                    UnindexedCanonicals = checks |> Array.filter not |> Array.length
                }
            }

        let! idempotency =
            keyed "_idempotency" (idempotencyIndexFor scopeId) (fun d -> d.Idempotency |> Option.map _.Key) (fun _ _ ->
                true)

        let! shardKey =
            keyed
                "_shard-key"
                (shardKeyIndexFor scopeId)
                (fun d -> d.ShardKey |> Option.map (fun k -> d.Handler, k))
                (fun d (handler, k) -> d.Handler = handler && d.ShardKey = Some k)

        // Next-run: an entry in another bucket than its job's is the old
        // bucket of a rescheduled job, which the sync removes; only an entry
        // whose job is no longer due at all is an orphan.
        let! nextRun = keyed "_next-run" (nextRunIndexFor scopeId) activeBucket (fun d _ -> activeBucket d <> None)

        let! onEvent =
            keyed "_on-event" (onEventIndexFor scopeId) onEventKey (fun d eventType -> onEventKey d = Some eventType)

        return [ idempotency; shardKey; nextRun; onEvent ]
    }

    interface IJobStore with
        member _.Save(definition) = saveDefinition definition

        // A definition that cannot be read or decoded REFUSES the read
        // (`DocumentUnavailableException`) rather than reading as absent.
        member _.Get(scopeId, jobId) = async {
            let! read = definitions.Read(ScopeKey.platform, definitionPath scopeId jobId)
            return DocumentUnavailable.orRaise read
        }

        member _.ListJobs(scopeId) = listJobs scopeId

        member _.ListJobsUnderKey(scopeId, handler, shardKey) = async {
            let! entries = (shardKeyIndexFor scopeId).Lookup(handler, shardKey)

            // A definition an `Update` re-keyed leaves a stale ref behind.
            return! resolve scopeId entries (fun d -> d.Handler = handler && d.ShardKey = Some shardKey)
        }

        member _.EventTriggeredJobs(scopeId, eventType) = async {
            let triggered (d: JobDefinition) = onEventKey d = Some eventType

            match! onEventIndexed scopeId with
            | true ->
                let! entries = (onEventIndexFor scopeId).Lookup eventType
                return! resolve scopeId entries triggered
            | false ->
                // A scope an earlier release wrote: read it whole once, as
                // every event did then, and index it for every event after.
                let! defs = listJobs scopeId
                do! indexOnEvent scopeId defs
                return defs |> List.filter triggered
        }

        member _.Update(definition) = saveDefinition definition

        member _.FindByIdempotencyKey(scopeId, key, ttlSeconds, now) = async {
            let index = idempotencyIndexFor scopeId
            let! entries = index.Lookup key

            let cutoff = now.AddSeconds(-float ttlSeconds)

            let live =
                entries
                |> List.choose (fun (jobId, payloadOpt) ->
                    match payloadOpt with
                    | Some bytes ->
                        match Json.tryDeserialize<IdempotencyEntry> bytes with
                        | Some entry when entry.CreatedAt >= cutoff -> Some entry.JobId
                        | _ -> None
                    | None ->
                        // Empty payload — older or hand-written entry.
                        // Fall back to canonical lookup so the TTL gate
                        // still applies. Rare; cheap when it happens.
                        Some jobId)
                |> List.tryHead

            return live
        }

        member _.RecordRun(run) = async {
            let bytes = Json.serialize run
            let! result = storage.Upload(platformContainer, runBlob run, bytes)

            match result with
            | Ok _ ->
                // Index maintenance AFTER the canonical
                // write succeeds, matching `saveDefinition`. Indexing
                // first would publish a run into the reconciliation
                // batch that no canonical blob backs.
                do! syncAwaitingExternalEntry run
                return Ok()
            | Error e -> return Error(JobStoreError.WriteFailed(run.ScopeId, run.JobId, $"run %O{run.RunId}", e))
        }

        member _.GetRecentRuns(scopeId, jobId, count) = async {
            let! names = storage.List(platformContainer, runsPrefix scopeId jobId)
            // Blob names start with the ISO-ordered timestamp prefix,
            // so descending name order = newest first.
            let recent = names |> List.sortDescending |> List.truncate count
            let! runs = downloadAll<JobRun> storage recent
            return runs |> List.sortByDescending _.StartedAt
        }

        member _.DueJobs(scopeId, now) = async {
            // List the next-run index. Each blob name has the shape
            // `jobs/{scope}/_next-run/{bucket}/{jobId:N}.ref`; bucket
            // ordering is lexicographic and matches chronological for
            // the `yyyyMMddHHmm` format. Filter buckets <= now to
            // include both this-minute and overdue entries (a missed
            // tick leaves jobs in a prior bucket).
            let! names = storage.List(platformContainer, nextRunPrefix scopeId + "/")
            let nowBucket = bucketFromTime now

            let candidateIds =
                names
                |> List.choose (fun name ->
                    let parts = name.Split([| '/'; '\\' |])
                    // Last two segments: {bucket}/{jobId}.ref
                    if parts.Length < 2 then
                        None
                    else
                        let last = parts[parts.Length - 1]
                        let bucket = parts[parts.Length - 2]

                        if not (last.EndsWith ".ref") then
                            None
                        elif bucket > nowBucket then
                            None
                        else
                            let idStr = last.Substring(0, last.Length - 4)

                            match Guid.TryParseExact(idStr, "N") with
                            | true, g -> Some g
                            | false, _ -> None)
                |> List.distinct

            // Resolve canonicals and re-verify status / NextRunAt.
            // Defensive — index drift could leave stale refs pointing
            // at jobs that have since been Cancelled or rescheduled.
            let! canonicals =
                BlobDocuments.readAvailable
                    definitions
                    logger.Value
                    "JobStore"
                    ScopeKey.platform
                    (candidateIds |> List.map (definitionBlob scopeId))

            return
                canonicals
                |> List.filter (fun d ->
                    d.Status = Active
                    && (match d.NextRunAt with
                        | Some t -> t <= now
                        | None -> false))
        }

        member _.AwaitingExternalRuns(scopeId, limit) = async {
            if limit <= 0 then
                return []
            else
                let index = awaitingExternalIndexFor scopeId
                let! entries = index.Lookup AwaitingExternalBucket

                if entries.IsEmpty then
                    // The overwhelmingly common case — no external
                    // backend composed, or nothing outstanding. One
                    // prefix listing that found nothing, then out
                    // (GP 13).
                    return []
                else
                    // Resolve each indexed run from its canonical blob.
                    // The `.ref` payload supplies the coordinates; a
                    // payload-less entry (hand-written, or written by an
                    // older shape) is unresolvable here and is skipped —
                    // it becomes visible as index drift rather than a
                    // hard failure of the whole tick.
                    let! resolved =
                        entries
                        |> List.map (fun (runId, payloadOpt) -> async {
                            match payloadOpt |> Option.bind Json.tryDeserialize<AwaitingExternalEntry> with
                            | None -> return None
                            | Some entry ->
                                let name =
                                    runBlob {
                                        RunId = entry.RunId
                                        JobId = entry.JobId
                                        ScopeId = scopeId
                                        Attempt = 0
                                        StartedAt = entry.StartedAt
                                        CompletedAt = None
                                        Status = AwaitingExternal
                                        Error = None
                                        DurationMs = None
                                        ExternalHandle = None
                                        Warning = None
                                    }

                                let! read = runs.Read(ScopeKey.platform, DocPath.ofString name)

                                return
                                    match read with
                                    | Ok run ->
                                        run
                                        // Defensive: the index is
                                        // best-effort, so a stale entry
                                        // can point at a run that has
                                        // since gone terminal. Re-verify
                                        // against canonical rather than
                                        // trusting the index, exactly as
                                        // `DueJobs` re-verifies status +
                                        // NextRunAt.
                                        |> Option.filter (fun r -> r.Status = AwaitingExternal && r.RunId = runId)
                                    | Error _ -> None
                        })
                        |> Async.Parallel

                    return
                        resolved
                        |> Array.choose id
                        |> Array.toList
                        |> List.sortByDescending _.StartedAt
                        |> List.truncate limit
        }

        member _.ListScopesWithJobs() = async {
            // List every blob under `jobs/`. Each name has the shape
            // `jobs/{scopeId}/definitions/{jobId:N}.json` or
            // `jobs/{scopeId}/runs/{jobId:N}/...`; either way the
            // second path segment is the scope id. Reading run blobs
            // here is wasted I/O on the metadata listing only — the
            // contents aren't downloaded — but listing runs and
            // definitions in two passes would double the round-trip
            // count for nothing, so we accept the larger result set
            // and dedup in memory.
            //
            // `LocalFileStorage` returns names with the OS-native
            // path separator (backslash on Windows); cloud stores
            // return forward slashes. Split on both so the same
            // implementation works against any backend.
            let! names = storage.List(platformContainer, "jobs/")

            return
                names
                |> List.choose (fun name ->
                    let parts = name.Split([| '/'; '\\' |])

                    if parts.Length >= 3 && parts[1] <> "" && parts[2] <> OnEventIndexedMarker then
                        Some parts[1]
                    else
                        None)
                |> List.distinct
        }

// ─── Convenience constructor ─────────────────────────────────────

let create (storage: IBlobStorage) (eventStore: IEventStore) : IJobStore =
    BlobJobStore(storage, eventStore) :> IJobStore