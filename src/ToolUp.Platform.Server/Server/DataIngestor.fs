module ToolUp.Platform.Infra.DataIngestor

open System
open System.Text
open System.Text.Json
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Secrets

// ─── Constants ────────────────────────────────────────────────────

[<Literal>]
let DataIngestionSourceModule = "_platform.dataingestion"

[<Literal>]
let private RunCompletedEventType = "IngestionRunCompleted"

[<Literal>]
let private RunFailedEventType = "IngestionRunFailed"

let private maxRunsPerSource = 50

// ─── Storage layout ──────────────────────────────────────────────
//
// Container: `_platform`.
// Run blob: `data-sources/{scopeId}/runs/{sourceId}/{ts}-{runId:N}.json`.
// Co-located with the config-store layout from `DataSourceConfigStore.fs`
// (`data-sources/{scopeId}/configs/{sourceId}.json`) so operators see
// one consistent shape under `_platform/data-sources/`.

let private platformContainer = ScopeKey.PlatformContainer

let private runBlob (run: IngestionRun) =
    let ts = run.StartedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH-mm-ss-fffffffZ")
    $"data-sources/{run.ScopeId}/runs/{run.DataSourceId}/{ts}-{run.RunId:N}.json"

let private runsPrefix (scopeId: string) (sourceId: DataSourceId) =
    $"data-sources/{scopeId}/runs/{sourceId}/"

// ─── JSON helpers ─────────────────────────────────────────────────

module private Json =
    let private options = PlatformJson.options

    let serialize (value: 'T) : byte[] =
        JsonSerializer.Serialize(value, options) |> Encoding.UTF8.GetBytes

    let serializeStr (value: 'T) : string =
        JsonSerializer.Serialize(value, options)


let private logger = lazy (JsonConsoleLogger.JsonConsoleLogger() :> ILogger)

/// Run history is a view: a run that cannot be read is left out, logged
/// and (when undecodable) quarantined by the document store.
let private downloadAll<'T> (storage: IBlobStorage) (blobNames: string list) : Async<'T list> =
    BlobDocuments.readAvailable
        (BlobDocumentStore<'T>(storage, BlobCodec.json<'T>, logger.Value))
        logger.Value
        "DataIngestor"
        ScopeKey.platform
        blobNames

// ─── Object id derivation ─────────────────────────────────────────

/// `IDataObjectStore` object id derived from `(sourceId, table)`.
/// Double-underscore separator avoids slash collision with the
/// `IDataObjectStore` blob layout (`{container}/objects/{objectId}/...`).
/// Mirrors the `ResultObjectId.make` pattern.
let private resultObjectId (sourceId: DataSourceId) (table: string) = $"_dataingestion__{sourceId}__{table}"

/// How many times a payload write claims a version before it gives up. A
/// refused claim means another writer took the version this one read as
/// next, so the bound is on writers landing inside one another's round
/// trip, never on the number of runs.
let private maxVersionClaims = 8

/// Save `content` as the next version of `objectId` by claiming that
/// version, so two runs writing the same object each get a version of
/// their own. Two unconditional saves that read the same head would both
/// write it, and each run would then name a version the other also wrote.
/// The first claim states no head: a refusal names the head, which costs
/// less than reading every version to learn it. Through a store that does
/// not claim atomically the window stays as wide as
/// `ConditionalDataObjectStore.saveIfVersion` documents.
let private saveNextVersion
    (store: IDataObjectStore)
    (scopeId: string)
    (objectId: string)
    (content: byte[])
    (dataType: string)
    (metadata: Map<string, string>)
    : Async<Result<DataObject, DataObjectError>> =
    let rec claim expected attempt = async {
        match!
            ConditionalDataObjectStore.saveIfVersion
                store
                scopeId
                objectId
                content
                dataType
                "_system"
                metadata
                Versioned
                expected
        with
        | Ok saved -> return Ok saved
        | Error(ConditionalSaveError.SaveFailed e) -> return Error e
        | Error(ConditionalSaveError.VersionConflict(_, actual)) when attempt < maxVersionClaims ->
            return! claim actual (attempt + 1)
        | Error(ConditionalSaveError.VersionConflict(_, actual)) ->
            return
                Error(
                    DataObjectError.StorageFailure
                        $"the next version of '{objectId}' was taken by another writer {maxVersionClaims} times running (head {actual})"
                )
    }

    claim 0 1

/// The longest result object id this ingestor derives: one
/// path component on a file-backed or hierarchical blob store.
[<Literal>]
let MaxResultNameLength = 255

/// Refuse, before anything is queried, an ingestion whose
/// derived result name is past the path-component limit. Unlabelled, the
/// name is the table — for a statement-shaped table, the statement — so the
/// refusal names the caller-label option; without it the run would fail
/// only at the payload save, after the source had been queried.
let private resultNameRefusal (sourceId: DataSourceId) (table: string) (label: IngestionLabel option) =
    let objectId = resultObjectId sourceId table

    if objectId.Length <= MaxResultNameLength then
        None
    else
        match label with
        | None ->
            let preview = objectId.Substring(0, 60)

            Some(
                SchemaMismatch
                    $"ingesting '{sourceId}' would name its result '{preview}...' ({objectId.Length} characters), past the {MaxResultNameLength}-character path-component limit. A statement used as the table names its result by a caller label: pass an IngestionLabel to RunIngestion(scopeId, sourceId, table, label), or a 'label' in a scheduled pull's payload. Nothing was queried or persisted"
            )
        | Some label ->
            Some(
                SchemaMismatch
                    $"the caller label '{label.Value}' on source '{sourceId}' derives a result name of {objectId.Length} characters, past the {MaxResultNameLength}-character path-component limit; shorten the label or the source id. Nothing was queried or persisted"
            )

/// The payload formats this ingestor stores. It holds payload
/// bytes opaquely, so "handles" means "a format this SDK names and a
/// reader can be told about": `Csv` and `Json`. `Other` is refused —
/// unless the deployment composed an `IPayloadReader` for it,
/// in which case a module reading the payload has somewhere to ask.
let private handlesPayloadFormat (readers: IPayloadReader list) (format: PayloadFormat) =
    match format with
    | PayloadFormat.Csv
    | PayloadFormat.Json -> true
    | PayloadFormat.Other _ -> PayloadReader.handles readers format

/// The connector's native emission, when it offers one AND the
/// deployment composed a reader for that format. `None` means the
/// connector's `Query` (its declared format) is used exactly as before, so
/// a deployment composing no native reader is byte-for-byte unchanged.
let private nativeEmission (readers: IPayloadReader list) (connector: IDataSource) : IEmitsNativePayload option =
    connector.Capabilities.Native
    |> Option.filter (fun native -> PayloadReader.handles readers native.NativeFormat)

// ─── DataIngestor ─────────────────────────────────────────────────
//
// Native payload formats. `payloadReaders` are the
// deployment's composed `IPayloadReader`s. A connector declaring
// `Capabilities.Native` whose native format has a composed reader is
// queried through `QueryNative`, and its bytes are stored UNCHANGED with
// that format recorded as `content-format`; every other connector goes
// through `Query` exactly as before. The ingestor never parses either.
//
// Default `IDataIngestor` implementation. Resolves the config + the
// matching connector + the credential (via `ISecretStore` thunk
// pattern, only when the connector's declared `CredentialNeed` says it
// takes one), runs `Connect → GetSchema → Query`, persists the schema as its own
// content-addressed object, and writes the resulting bytes as a claimed
// next version (`saveNextVersion`, `Versioned` policy) so each refresh
// creates a version of its own while preserving history (the store's
// immutability guarantee).
//
// Persistence: one `IngestionRun` blob per attempt under
// `_platform/data-sources/{scopeId}/runs/{sourceId}/{ts}-{runId:N}.json`.
// ISO-ordered timestamp prefix means `GetRecentRuns(_, _, count)` is
// `List + sortDescending + truncate count + Download` — the same
// hot-path shape as `IJobStore.GetRecentRuns`.
//
// Lifecycle events: `IngestionRunCompleted` / `IngestionRunFailed`
// emitted to `IEventStore` under `SourceModule = DataIngestion-
// SourceModule` ("_platform.dataingestion") so audit + webhook
// subscribers pick them up automatically.
//
// Query audit: every statement the ingestor sends to a connector, and every
// one it refuses for the source's statement-text audit opt-in, is recorded as
// one `DataSourceQueried` row in `audit`, attributed to the ingestor (it runs
// as platform work and holds no principal). The answer's size and hash are
// recorded; its rows are not counted, because the ingestor never parses the
// payload. A row the log refuses fails the run before the payload is
// persisted. Built without a log, the ingestor composes `NoOpAuditLog` and
// pays nothing.

type DataIngestor
    (
        configStore: IDataSourceConfigStore,
        secretStore: ISecretStore,
        objectStore: IDataObjectStore,
        eventStore: IEventStore,
        connectors: IDataSource list,
        storage: IBlobStorage,
        logger: ILogger,
        payloadReaders: IPayloadReader list,
        audit: IAuditLog
    ) =

    let connectorByKind = connectors |> List.map (fun c -> c.Kind, c) |> Map.ofList

    // Best-effort by design: the run history is a query-side
    // copy — `emitEvent` below carries the same serialised run to
    // `IEventStore`, the durable record. A refused write is logged at Warn
    // exactly as a raised one is.
    let recordRun (run: IngestionRun) = async {
        try
            let bytes = Json.serialize run

            match! storage.Upload(platformContainer, runBlob run, bytes) with
            | Ok _ -> return ()
            | Error storageError ->
                logger.Warn $"[DataIngestor] failed to persist IngestionRun {run.RunId}: {storageError}"
        with ex ->
            logger.Warn $"[DataIngestor] failed to persist IngestionRun {run.RunId}: {ex.Message}"
    }

    let emitEvent (scopeId: string) (eventType: string) (run: IngestionRun) = async {
        try
            let evt =
                Events.create scopeId DataIngestionSourceModule eventType (Json.serializeStr run)

            do! EventStore.writeOrRaise eventStore evt
        with ex ->
            logger.Warn $"[DataIngestor] failed to write {eventType} event for run {run.RunId}: {ex.Message}"
    }

    // Step 3, read per the connector's declared
    // `CredentialNeed`. NONE never touches the secret store, so a store
    // outage cannot fail a source that reads no credential; OPTIONAL (and
    // an undeclared connector) reads it with `None` permitted, as before;
    // REQUIRED turns a missing or blank secret into `CredentialMissing`
    // naming the key, which the caller reports before `Connect` runs.
    let resolveCredential
        scopeId
        (config: DataSourceConfig)
        (connector: IDataSource)
        : Async<Result<string option, IngestionError>> =
        async {
            match CredentialNeed.declaredBy connector with
            | CredentialNeed.NoCredential -> return Ok None
            | CredentialNeed.Optional ->
                let! credential = secretStore.GetSecret(scopeId, config.CredentialKey)
                return Ok credential
            | CredentialNeed.Required ->
                match! secretStore.GetSecret(scopeId, config.CredentialKey) with
                | Some credential when not (String.IsNullOrWhiteSpace credential) -> return Ok(Some credential)
                | Some _
                | None -> return Error(CredentialMissing config.CredentialKey)
        }

    let runFailed scopeId sourceId table runId startedAt err jobId : IngestionRun = {
        RunId = runId
        DataSourceId = sourceId
        ScopeId = scopeId
        Table = table
        StartedAt = startedAt
        CompletedAt = Some(DateTime.UtcNow)
        Status = IngestionStatus.Failed
        RowsIngested = None
        ResultObjectId = None
        ResultVersion = None
        Error = Some err
        JobId = jobId
    }

    // Fetch the connector's schema. Never fails the run: an
    // `Error`, a throw, or a "schema not available" answer (`Columns = []`)
    // all read as "no schema", and the payload then saves exactly as it did
    // before the schema was recorded (no `schema-ref`).
    let fetchSchema (connector: IDataSource) (ctx: DataSourceCallContext) (table: string) = async {
        try
            match! connector.GetSchema(ctx, table) with
            | Ok schema when not (List.isEmpty schema.Columns) -> return Some schema
            | Ok _ -> return None
            | Error err ->
                logger.Info
                    $"[DataIngestor] GetSchema failed for '{ctx.Config.Id}'/{table}; ingesting without a schema-ref: {err}"

                return None
        with ex ->
            logger.Warn
                $"[DataIngestor] GetSchema threw for '{ctx.Config.Id}'/{table}; ingesting without a schema-ref: {ex.Message}"

            return None
    }

    // Persist the schema as its own content-addressed object,
    // BEFORE the payload that references it (so a dangling `schema-ref`
    // cannot occur; the worst case is an unreferenced schema version). The
    // schema object for `(sourceId, table)` gains a version only when the
    // schema changed, so an unchanged schema costs a read and no write.
    // Answers `(schemaRef, drift)`; `drift` is `None` when there is no
    // earlier recorded schema to compare with. `None` overall when the
    // schema could not be persisted — the payload then carries no ref.
    // The version is claimed, as the payload's is: two runs that read
    // different schemas each keep a version, where two unconditional saves
    // would write the same one and drop a schema from the history. Two runs
    // that both see the same new schema may each record a version of it.
    let persistSchema scopeId (sourceId: DataSourceId) (table: string) (schema: TableSchema) = async {
        let schemaId = IngestedPayload.schemaObjectId sourceId table
        let bytes = IngestedPayload.serializeSchema schema

        let! previous = objectStore.Get(scopeId, schemaId)

        let saved drift = async {
            match!
                saveNextVersion
                    objectStore
                    scopeId
                    schemaId
                    bytes
                    IngestedPayload.SchemaDataType
                    (Map.ofList [ "source-id", sourceId; "table", table ])
            with
            | Ok schemaObject -> return Some(schemaObject.ContentHash, drift)
            | Error e ->
                logger.Warn
                    $"[DataIngestor] failed to persist schema for '{sourceId}'/{table}; ingesting without a schema-ref: {e}"

                return None
        }

        match previous with
        | Ok(prior, priorBytes) when priorBytes = bytes -> return Some(prior.ContentHash, Some false)
        | Ok _ -> return! saved (Some true)
        | Error DataObjectError.NotFound -> return! saved None
        | Error e ->
            // The earlier schema is unreadable: still record this one, but
            // do not claim to know whether it drifted.
            logger.Warn $"[DataIngestor] could not read the recorded schema for '{sourceId}'/{table}: {e}"
            return! saved None
    }

    /// No payload reader composed, so every connector is queried through
    /// `IDataSource.Query`; no audit log composed, so no query row is recorded.
    new
        (
            configStore: IDataSourceConfigStore,
            secretStore: ISecretStore,
            objectStore: IDataObjectStore,
            eventStore: IEventStore,
            connectors: IDataSource list,
            storage: IBlobStorage,
            logger: ILogger
        ) =
        DataIngestor(configStore, secretStore, objectStore, eventStore, connectors, storage, logger, [], NoOpAuditLog())

    /// The deployment's payload readers, and no audit log composed, so no
    /// query row is recorded.
    new
        (
            configStore: IDataSourceConfigStore,
            secretStore: ISecretStore,
            objectStore: IDataObjectStore,
            eventStore: IEventStore,
            connectors: IDataSource list,
            storage: IBlobStorage,
            logger: ILogger,
            payloadReaders: IPayloadReader list
        ) =
        DataIngestor(
            configStore,
            secretStore,
            objectStore,
            eventStore,
            connectors,
            storage,
            logger,
            payloadReaders,
            NoOpAuditLog()
        )

    // `statement` is what the connector runs, and reaches
    // `GetSchema` / `Query` untouched; `table` is what the ingestion is
    // filed under: the caller label when one is given, else the statement,
    // which is exactly the pre-1041 naming.
    interface ICallerLabelledIngestor with
        member _.RunLabelledIngestion(scopeId, sourceId, statement, label) = async {
            let runId = Guid.NewGuid()
            let startedAt = DateTime.UtcNow

            let table =
                match label with
                | Some label -> label.Value
                | None -> statement

            let nameRefusal = resultNameRefusal sourceId table label

            // 1. Resolve config
            match! configStore.Get(scopeId, sourceId) with
            | None ->
                let err =
                    UnexpectedFailure $"Data source '{sourceId}' not configured in scope '{scopeId}'"

                let run = runFailed scopeId sourceId table runId startedAt err None
                do! recordRun run
                do! emitEvent scopeId RunFailedEventType run
                return Error err
            | Some config ->

                // 2. Resolve connector
                match Map.tryFind config.Kind connectorByKind with
                | None ->
                    let err = UnexpectedFailure $"No IDataSource registered for Kind '{config.Kind}'"
                    let run = runFailed scopeId sourceId table runId startedAt err None
                    do! recordRun run
                    do! emitEvent scopeId RunFailedEventType run
                    return Error err
                // 2a. The result name: one past the path
                // limit is refused here, before any probe or query.
                | Some _ when nameRefusal.IsSome ->
                    let err = nameRefusal.Value
                    let run = runFailed scopeId sourceId table runId startedAt err None
                    do! recordRun run
                    do! emitEvent scopeId RunFailedEventType run
                    return Error err
                // 2b. The connector's declared payload format. A
                // format this ingestor cannot handle is refused HERE, at the
                // connector boundary and naming the connector, before any
                // probe, query or persistence — not weeks later in whichever
                // module parses the payload.
                | Some connector when
                    (nativeEmission payloadReaders connector).IsNone
                    && not (handlesPayloadFormat payloadReaders (PayloadFormat.declaredBy connector))
                    ->
                    let err =
                        SchemaMismatch
                            $"Connector '{connector.Kind}' declares payload format '{PayloadFormat.token (PayloadFormat.declaredBy connector)}', which this ingestor does not handle; nothing was persisted"

                    let run = runFailed scopeId sourceId table runId startedAt err None
                    do! recordRun run
                    do! emitEvent scopeId RunFailedEventType run
                    return Error err
                | Some connector ->
                    // The native path when the connector offers
                    // one and a reader for it is composed; else `Query`.
                    let native = nativeEmission payloadReaders connector

                    let recordQuery recordText answer outcome =
                        DataSourceQueryAudit.record audit scopeId (AuditSubject.system "DataIngestor") (fun () ->
                            DataSourceQueryAudit.payload
                                config
                                connector.Kind
                                recordText
                                (DataSourceQueryAudit.ofText statement)
                                answer
                                None
                                outcome)

                    let payloadFormat =
                        match native with
                        | Some emitter -> emitter.NativeFormat
                        | None -> PayloadFormat.declaredBy connector

                    let query (ctx: DataSourceCallContext) (sql: string) =
                        match native with
                        | Some emitter -> emitter.QueryNative(ctx, sql)
                        | None -> connector.Query(ctx, sql)

                    // 2c. The source's statement-text audit opt-in: refused,
                    // recorded, before anything is sent, where it is set under
                    // a policy that admits raw text.
                    match StatementTextAudit.read config.ConnectionScope with
                    | Error reason ->
                        do!
                            recordQuery
                                false
                                None
                                (DataSourceQueryOutcome.Refused DataSourceQueryAudit.StatementTextAuditRefused)
                            |> AuditRow.bestEffort

                        let err =
                            SchemaMismatch $"Source '{sourceId}' is refused: {reason}. Nothing was queried or persisted"

                        let run = runFailed scopeId sourceId table runId startedAt err None
                        do! recordRun run
                        do! emitEvent scopeId RunFailedEventType run
                        return Error err
                    | Ok recordText ->

                        // 3. Resolve credential, as the connector declares it
                        // needs one: a NONE connector's store is
                        // never read, and `ctx.Credential` is `None`.
                        let! credential = resolveCredential scopeId config connector

                        let ctx: DataSourceCallContext = {
                            ScopeId = scopeId
                            Config = config
                            Credential = credential |> Result.defaultValue None
                        }

                        // 4. Probe the source. A REQUIRED credential that is
                        // missing fails here without `Connect` being called;
                        // either failure terminates before any persistence
                        // side-effect.
                        let probe =
                            match credential with
                            | Error err -> async { return Error err }
                            | Ok _ -> connector.Connect ctx

                        match! probe with
                        | Error err ->
                            let run = runFailed scopeId sourceId table runId startedAt err None
                            do! recordRun run
                            do! emitEvent scopeId RunFailedEventType run
                            return Ok run
                        | Ok() ->

                            // 5. Fetch the schema — between the probe
                            // and the query; persisted only once the query has
                            // produced a payload to attach it to.
                            let! observedSchema = fetchSchema connector ctx statement

                            // 6. Run the query. Connector dialect varies — for
                            // in-memory the SQL string is the table name; for
                            // BigQuery / Redshift it is real SQL.
                            match! query ctx statement with
                            | Error err ->
                                do!
                                    recordQuery
                                        recordText
                                        None
                                        (DataSourceQueryOutcome.Failed(DataSourceQueryAudit.failureOf err))
                                    |> AuditRow.bestEffort

                                let run = runFailed scopeId sourceId table runId startedAt err None
                                do! recordRun run
                                do! emitEvent scopeId RunFailedEventType run
                                return Ok run
                            | Ok bytes ->

                                match! recordQuery recordText (Some bytes) DataSourceQueryOutcome.Succeeded with
                                | Error refusal ->
                                    let err =
                                        UnexpectedFailure
                                            $"the query audit row for '{sourceId}' was refused, so its answer was not persisted: {AuditWriteError.describe refusal}"

                                    let run = runFailed scopeId sourceId table runId startedAt err None
                                    do! recordRun run
                                    do! emitEvent scopeId RunFailedEventType run
                                    return Ok run
                                | Ok() ->

                                    // 7. Persist the schema first, then the
                                    // payload through `IDataObjectStore` with `Versioned`
                                    // policy — each refresh creates a new version,
                                    // preserving history per the store's contract.
                                    let objectId = resultObjectId sourceId table

                                    let! schemaRecord =
                                        match observedSchema with
                                        | Some schema -> persistSchema scopeId sourceId table schema
                                        | None -> async { return None }

                                    let schemaKeys =
                                        match schemaRecord with
                                        | None -> []
                                        | Some(schemaRef, None) -> [ IngestedPayload.SchemaRefKey, schemaRef ]
                                        | Some(schemaRef, Some changed) ->
                                            if changed then
                                                logger.Info
                                                    $"[DataIngestor] schema drift on '{sourceId}'/{table}: schema-ref is now {schemaRef}"

                                            [
                                                IngestedPayload.SchemaRefKey, schemaRef
                                                IngestedPayload.SchemaDriftKey, (if changed then "true" else "false")
                                            ]

                                    let metadata =
                                        Map.ofList (
                                            [
                                                "source-id", sourceId
                                                "table", table
                                                "connector-kind", config.Kind
                                                IngestedPayload.PayloadFormatKey, IngestedPayload.CurrentPayloadFormat
                                                IngestedPayload.ContentFormatKey, PayloadFormat.token payloadFormat
                                            ]
                                            @ schemaKeys
                                        )

                                    let! saveResult =
                                        saveNextVersion objectStore scopeId objectId bytes "data-ingestion" metadata

                                    match saveResult with
                                    | Error e ->
                                        let err = IngestionError.StorageFailure(string e)
                                        let run = runFailed scopeId sourceId table runId startedAt err None
                                        do! recordRun run
                                        do! emitEvent scopeId RunFailedEventType run
                                        return Ok run
                                    | Ok dataObject ->
                                        let run = {
                                            RunId = runId
                                            DataSourceId = sourceId
                                            ScopeId = scopeId
                                            Table = table
                                            StartedAt = startedAt
                                            CompletedAt = Some(DateTime.UtcNow)
                                            Status = IngestionStatus.Succeeded
                                            RowsIngested = None
                                            ResultObjectId = Some dataObject.ObjectId
                                            ResultVersion = Some dataObject.Version
                                            Error = None
                                            JobId = None
                                        }

                                        do! recordRun run
                                        do! emitEvent scopeId RunCompletedEventType run
                                        return Ok run
        }

    interface IDataIngestor with
        member this.RunIngestion(scopeId, sourceId, table) =
            (this :> ICallerLabelledIngestor).RunLabelledIngestion(scopeId, sourceId, table, None)

        member _.GetRecentRuns(scopeId, sourceId, count) = async {
            let! names = storage.List(platformContainer, runsPrefix scopeId sourceId)
            let cap = min count maxRunsPerSource
            // Blob names start with the ISO-ordered timestamp prefix,
            // so descending name order = newest first.
            let recent = names |> List.sortDescending |> List.truncate cap
            let! runs = downloadAll<IngestionRun> storage recent
            return runs |> List.sortByDescending _.StartedAt
        }

let create
    (configStore: IDataSourceConfigStore)
    (secretStore: ISecretStore)
    (objectStore: IDataObjectStore)
    (eventStore: IEventStore)
    (connectors: IDataSource list)
    (storage: IBlobStorage)
    (logger: ILogger)
    : IDataIngestor =
    DataIngestor(configStore, secretStore, objectStore, eventStore, connectors, storage, logger) :> IDataIngestor

/// `create` with the deployment's composed payload readers. A
/// connector that emits a native format whose reader is composed here has
/// its native bytes stored unchanged; with `payloadReaders = []` this is
/// exactly `create`.
let createWithReaders
    (configStore: IDataSourceConfigStore)
    (secretStore: ISecretStore)
    (objectStore: IDataObjectStore)
    (eventStore: IEventStore)
    (connectors: IDataSource list)
    (storage: IBlobStorage)
    (logger: ILogger)
    (payloadReaders: IPayloadReader list)
    : IDataIngestor =
    DataIngestor(configStore, secretStore, objectStore, eventStore, connectors, storage, logger, payloadReaders)

/// `createWithReaders` recording one `DataSourceQueried` row in `audit` for
/// every statement the ingestor sends to a connector or refuses.
let createAudited
    (configStore: IDataSourceConfigStore)
    (secretStore: ISecretStore)
    (objectStore: IDataObjectStore)
    (eventStore: IEventStore)
    (connectors: IDataSource list)
    (storage: IBlobStorage)
    (logger: ILogger)
    (payloadReaders: IPayloadReader list)
    (audit: IAuditLog)
    : IDataIngestor =
    DataIngestor(configStore, secretStore, objectStore, eventStore, connectors, storage, logger, payloadReaders, audit)
    :> IDataIngestor