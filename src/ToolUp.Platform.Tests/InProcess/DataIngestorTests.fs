module ToolUp.Platform.Tests.InProcess.DataIngestorTests

open System.Text
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Secrets
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs

// ─── DataIngestor — the payload carries its schema (Phase 832) ────
//
// Drives the shipped `DataIngestor` over in-memory stores and the
// in-memory connector, then reads the STORE back: the schema object,
// the payload's `schema-ref` / `payload-format` / `schema-drift` keys,
// and the dedup claim (one schema blob per distinct schema), asserted
// against the blob listing rather than assumed.

let private scopeId = "scope-832"
let private sourceId = "sales"
let private table = "orders"

let private nullLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

let private noSecrets =
    { new ISecretStore with
        member _.GetSecret(_, _) = async { return None }
        member _.SetSecret(_, _, _) = async { return Ok() }
        member _.DeleteSecret(_, _) = async { return Ok() }
        member _.ListKeys _ = async { return [] }
    }

/// A connector whose `GetSchema` fails, delegating everything else.
let private failingSchema (inner: IDataSource) (throws: bool) =
    { new IDataSource with
        member _.Kind = inner.Kind
        member _.Capabilities = inner.Capabilities
        member _.Connect ctx = inner.Connect ctx
        member _.ListTables ctx = inner.ListTables ctx

        member _.GetSchema(_, _) = async {
            if throws then
                return failwith "schema endpoint exploded"
            else
                return Error(SourceUnreachable "no schema endpoint")
        }

        member _.Query(ctx, sql) = inner.Query(ctx, sql)
    }

/// A connector that delegates everything and declares NOTHING — the
/// shape of every `IDataSource` written before Phase 834.
let private undeclared (inner: IDataSource) =
    { new IDataSource with
        member _.Kind = inner.Kind
        member _.Capabilities = inner.Capabilities
        member _.Connect ctx = inner.Connect ctx
        member _.ListTables ctx = inner.ListTables ctx
        member _.GetSchema(ctx, t) = inner.GetSchema(ctx, t)
        member _.Query(ctx, sql) = inner.Query(ctx, sql)
    }

/// A delegating connector that declares `format`, recording whether its
/// `Query` was ever called.
let private declaring (format: PayloadFormat) (queried: bool ref) (inner: IDataSource) =
    { new IDataSource with
        member _.Kind = inner.Kind
        member _.Capabilities = inner.Capabilities
        member _.Connect ctx = inner.Connect ctx
        member _.ListTables ctx = inner.ListTables ctx
        member _.GetSchema(ctx, t) = inner.GetSchema(ctx, t)

        member _.Query(ctx, sql) =
            queried.Value <- true
            inner.Query(ctx, sql)
      interface IDeclaresPayloadFormat with
          member _.PayloadFormat = format
    }

/// A delegating connector recording every string its `GetSchema` and
/// `Query` were handed (Phase 1041: the statement must arrive untouched).
let private recording (handed: ResizeArray<string>) (inner: IDataSource) =
    { new IDataSource with
        member _.Kind = inner.Kind
        member _.Capabilities = inner.Capabilities
        member _.Connect ctx = inner.Connect ctx
        member _.ListTables ctx = inner.ListTables ctx

        member _.GetSchema(ctx, t) =
            handed.Add $"GetSchema:{t}"
            inner.GetSchema(ctx, t)

        member _.Query(ctx, sql) =
            handed.Add $"Query:{sql}"
            inner.Query(ctx, sql)
    }

/// A delegating connector whose `GetSchema` answers each of `schemas` in
/// turn, one per call, so runs in flight together read different schemas.
let private schemaPerCall (schemas: TableSchema array) (inner: IDataSource) =
    let calls = ref -1

    { new IDataSource with
        member _.Kind = inner.Kind
        member _.Capabilities = inner.Capabilities
        member _.Connect ctx = inner.Connect ctx
        member _.ListTables ctx = inner.ListTables ctx

        member _.GetSchema(_, _) = async {
            let call = System.Threading.Interlocked.Increment calls
            return Ok schemas[call % schemas.Length]
        }

        member _.Query(ctx, sql) = inner.Query(ctx, sql)
    }

type private Rig = {
    Ingestor: IDataIngestor
    Store: IDataObjectStore
    Blobs: IBlobStorage
    Source: InMemoryDataSource.InMemoryDataSource
    Events: IEventStore
}

let private rigWith (wrap: IDataSource -> IDataSource) =
    let blobs = InMemoryBlobStorage() :> IBlobStorage
    let store = DataObjectStore.DataObjectStore(blobs) :> IDataObjectStore
    let configs = DataSourceConfigStore.create blobs
    let source = InMemoryDataSource.create ()
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    configs.Save(
        scopeId,
        {
            Id = sourceId
            Name = "Sales"
            Kind = "InMemory"
            ConnectionScope = Map.empty
            CredentialKey = "unused"
            Tables = None
            Tags = Map.empty
        }
    )
    |> Async.RunSynchronously

    let ingestor =
        DataIngestor.create configs noSecrets store events [ wrap (source :> IDataSource) ] blobs nullLogger

    {
        Ingestor = ingestor
        Store = store
        Blobs = blobs
        Source = source
        Events = events
    }

let private rig () = rigWith id

let private schemaOf (columns: (string * string * bool) list) : TableSchema = {
    TableName = table
    Columns =
        columns
        |> List.map (fun (n, t, nullable) -> {
            Name = n
            DataType = t
            Nullable = nullable
            AbsentSentinels = None
        })
}

let private baseSchema =
    schemaOf [ "id", "INT64", false; "amount", "NUMERIC", true; "region", "STRING", true ]

let private seed (r: Rig) (csv: string) (schema: TableSchema) =
    r.Source.Seed(sourceId, table, Encoding.UTF8.GetBytes csv, schema)

/// Run one ingestion and return the payload version it wrote.
let private ingest (r: Rig) : DataObject =
    match r.Ingestor.RunIngestion(scopeId, sourceId, table) |> Async.RunSynchronously with
    | Ok run ->
        Expect.equal run.Status IngestionStatus.Succeeded $"the run succeeds (error: {run.Error})"

        let objectId =
            run.ResultObjectId |> Option.defaultWith (fun () -> failtest "no result object")

        match r.Store.Get(scopeId, objectId) |> Async.RunSynchronously with
        | Ok(payload, _) -> payload
        | Error e -> failtest $"payload unreadable: {e}"
    | Error e -> failtest $"ingestion refused: {e}"

/// Every content blob in the scope that parses as a schema — the store-
/// level count the dedup claim is asserted against.
let private schemaBlobCount (r: Rig) =
    let names = r.Blobs.List(scopeId, "objects/_content/") |> Async.RunSynchronously

    names
    |> List.filter (fun name ->
        match r.Blobs.Download(scopeId, name) |> Async.RunSynchronously with
        | Ok bytes -> (IngestedPayload.tryParseSchema bytes).IsSome
        | Error _ -> false)
    |> List.length

let private readSchema (r: Rig) (payload: DataObject) =
    IngestedPayload.readSchema r.Store payload |> Async.RunSynchronously

/// Phase 1041 — a statement whose naming-by-table would be past a path
/// component: 300-odd characters of ordinary SQL.
let private longStatement =
    "SELECT o.order_id, o.customer_id, o.amount, o.region, c.segment, c.created_at FROM sales.orders o "
    + "JOIN sales.customers c ON c.customer_id = o.customer_id "
    + "WHERE o.created_at >= DATEADD(day, -30, CURRENT_TIMESTAMP) AND o.status IN ('settled', 'refunded') "
    + "AND c.segment <> 'internal' ORDER BY o.created_at DESC, o.order_id ASC"

let private callerLabel () =
    match IngestionLabel.tryCreate "orders-last-30-days" with
    | Ok label -> label
    | Error e -> failtest $"the test label was refused: {e}"

/// An ingestor over the in-memory connector recording its query rows in
/// `audit`, its source configured with `connectionScope`. Answers the rig and
/// the statements the connector was handed.
let private auditedRig (connectionScope: Map<string, string>) (audit: IAuditLog) =
    let blobs = InMemoryBlobStorage() :> IBlobStorage
    let store = DataObjectStore.DataObjectStore(blobs) :> IDataObjectStore
    let configs = DataSourceConfigStore.create blobs
    let source = InMemoryDataSource.create ()
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let handed = ResizeArray<string>()

    configs.Save(
        scopeId,
        {
            Id = sourceId
            Name = "Sales"
            Kind = "InMemory"
            ConnectionScope = connectionScope
            CredentialKey = "unused"
            Tables = None
            Tags = Map.empty
        }
    )
    |> Async.RunSynchronously

    let ingestor =
        DataIngestor.createAudited
            configs
            noSecrets
            store
            events
            [ recording handed (source :> IDataSource) ]
            blobs
            nullLogger
            []
            audit

    {
        Ingestor = ingestor
        Store = store
        Blobs = blobs
        Source = source
        Events = events
    },
    handed

/// Every `DataSourceQueried` row a log holds, with its actor and scope.
let private queriedRows (audit: ToolUp.Platform.Testing.TestAuditLog) =
    audit.Records
    |> List.choose (fun r ->
        DataSourceQueryAudit.tryRead r.Event
        |> Option.map (fun p -> p, r.Actor, r.Scope))

let tests =
    testList "DataIngestor — payload carries its schema (Phase 832)" [

        test "a run stores a schema object and a payload referencing it" {
            let r = rig ()
            seed r "id,amount,region\n1,2.5,EU\n" baseSchema
            let payload = ingest r

            Expect.equal
                (IngestedPayload.payloadFormat payload)
                (Some IngestedPayload.CurrentPayloadFormat)
                "payload-format is present"

            let schemaRef =
                IngestedPayload.schemaRef payload
                |> Option.defaultWith (fun () -> failtest "no schema-ref")

            let schemaVersions =
                r.Store.ListVersions(scopeId, IngestedPayload.schemaObjectId sourceId table)
                |> Async.RunSynchronously

            Expect.equal (schemaVersions |> List.map _.ContentHash) [ schemaRef ] "the ref names the schema object"
            Expect.equal (readSchema r payload) (Some baseSchema) "types and nullability read back without re-inference"
            Expect.equal (IngestedPayload.schemaDrift payload) None "no earlier schema: drift is unknown, not false"
        }

        test "two runs over an unchanged schema store ONE schema object and ONE schema blob" {
            let r = rig ()
            seed r "id,amount,region\n1,2.5,EU\n" baseSchema
            let first = ingest r
            // The DATA changes; the schema does not.
            seed r "id,amount,region\n1,2.5,EU\n2,9.0,US\n" baseSchema
            let second = ingest r

            let versions =
                r.Store.ListVersions(scopeId, IngestedPayload.schemaObjectId sourceId table)
                |> Async.RunSynchronously

            Expect.equal versions.Length 1 "one schema version"
            Expect.equal (schemaBlobCount r) 1 "one schema blob in the store"
            Expect.equal (IngestedPayload.schemaRef second) (IngestedPayload.schemaRef first) "same ref"
            Expect.equal (IngestedPayload.schemaDrift second) (Some false) "a data change is not schema drift"
        }

        test "a retyped column is drift" {
            let r = rig ()
            seed r "id,amount,region\n1,2.5,EU\n" baseSchema
            let first = ingest r

            let retyped =
                schemaOf [ "id", "INT64", false; "amount", "STRING", true; "region", "STRING", true ]

            seed r "id,amount,region\n1,2.5,EU\n" retyped
            let second = ingest r

            Expect.equal (IngestedPayload.schemaDrift second) (Some true) "drift reported"
            Expect.notEqual (IngestedPayload.schemaRef second) (IngestedPayload.schemaRef first) "ref changed"
            Expect.equal (readSchema r second) (Some retyped) "the new schema reads back"
            Expect.equal (readSchema r first) (Some baseSchema) "the earlier payload still reads its own schema"
            Expect.equal (schemaBlobCount r) 2 "one blob per distinct schema"
        }

        test "a nullability change is drift" {
            let r = rig ()
            seed r "id\n1\n" (schemaOf [ "id", "INT64", false ])
            ingest r |> ignore
            seed r "id\n1\n" (schemaOf [ "id", "INT64", true ])
            let second = ingest r
            Expect.equal (IngestedPayload.schemaDrift second) (Some true) "drift reported"
        }

        test "a GetSchema Error still ingests, with no schema-ref" {
            let r = rigWith (fun s -> failingSchema s false)
            seed r "id\n1\n" baseSchema
            let payload = ingest r
            Expect.equal (IngestedPayload.schemaRef payload) None "no schema-ref"
            Expect.equal (readSchema r payload) None "reads None"
            Expect.isSome (IngestedPayload.payloadFormat payload) "payload-format still written"
            Expect.equal (schemaBlobCount r) 0 "no schema object"
        }

        test "a GetSchema that throws still ingests, with no schema-ref" {
            let r = rigWith (fun s -> failingSchema s true)
            seed r "id\n1\n" baseSchema
            let payload = ingest r
            Expect.equal (IngestedPayload.schemaRef payload) None "no schema-ref"
        }

        test "a connector answering 'schema not available' (Columns = []) writes no schema-ref" {
            let r = rig ()
            r.Source.Seed(sourceId, table, Encoding.UTF8.GetBytes "id\n1\n")
            let payload = ingest r
            Expect.equal (IngestedPayload.schemaRef payload) None "no schema-ref"
            Expect.equal (schemaBlobCount r) 0 "no schema object"
        }

        test "a pre-phase payload (no keys) reads None" {
            let r = rig ()

            let legacy =
                r.Store.Save(
                    scopeId,
                    "_dataingestion__legacy__t",
                    Encoding.UTF8.GetBytes "id\n1\n",
                    "data-ingestion",
                    "_system",
                    Map.ofList [ "source-id", "legacy"; "table", "t"; "connector-kind", "InMemory" ],
                    Versioned
                )
                |> Async.RunSynchronously
                |> Result.defaultWith (fun e -> failtest $"save failed: {e}")

            Expect.equal (readSchema r legacy) None "schema"
            Expect.equal (IngestedPayload.payloadFormat legacy) None "payload-format"
            Expect.equal (IngestedPayload.schemaDrift legacy) None "drift"
        }

        test "canonical serialisation round-trips and is stable" {
            let bytes = IngestedPayload.serializeSchema baseSchema
            Expect.equal (IngestedPayload.tryParseSchema bytes) (Some baseSchema) "round-trip"
            Expect.equal bytes (IngestedPayload.serializeSchema baseSchema) "identical schemas, identical bytes"

            Expect.equal
                (IngestedPayload.tryParseSchema (Encoding.UTF8.GetBytes "not json"))
                None
                "malformed reads None"
        }

        testList "the declared payload format (Phase 834)" [

            test "a connector that declares nothing reads Csv and ingests exactly as before" {
                // A plain delegating implementation — NOT an
                // `IDeclaresPayloadFormat` — is what every pre-834
                // implementation, a consumer's own included, looks like.
                let r = rigWith undeclared
                let csv = "id,amount,region\n1,2.5,EU\n"
                seed r csv baseSchema

                Expect.isFalse
                    (box (undeclared (r.Source :> IDataSource)) :? IDeclaresPayloadFormat)
                    "the probe connector really declares nothing"

                Expect.equal
                    (PayloadFormat.declaredBy (undeclared (r.Source :> IDataSource)))
                    PayloadFormat.Csv
                    "the default is Csv"

                let payload = ingest r

                let bytes =
                    r.Store.GetContent(scopeId, payload.ContentHash) |> Async.RunSynchronously

                Expect.equal bytes (Ok(Encoding.UTF8.GetBytes csv)) "bytes stored unchanged"
                Expect.equal (IngestedPayload.contentFormat payload) (Some PayloadFormat.Csv) "recorded as csv"
                Expect.isSome (IngestedPayload.schemaRef payload) "832's schema write is unaffected"
            }

            test "the in-memory source declares Csv and it reaches the payload metadata" {
                let r = rig ()
                seed r "id\n1\n" baseSchema

                Expect.equal
                    (PayloadFormat.declaredBy (r.Source :> IDataSource))
                    PayloadFormat.Csv
                    "InMemoryDataSource declares Csv"

                let payload = ingest r

                Expect.equal
                    (Map.tryFind IngestedPayload.ContentFormatKey payload.Metadata)
                    (Some "csv")
                    "metadata token"

                Expect.equal (IngestedPayload.contentFormat payload) (Some PayloadFormat.Csv) "reader accessor"
            }

            test "a connector declaring Json has Json recorded — what it declared, not what was assumed" {
                let r = rigWith (declaring PayloadFormat.Json (ref false))
                seed r "{\"rows\":[]}" baseSchema
                let payload = ingest r

                Expect.equal
                    (Map.tryFind IngestedPayload.ContentFormatKey payload.Metadata)
                    (Some "json")
                    "metadata token"

                Expect.equal (IngestedPayload.contentFormat payload) (Some PayloadFormat.Json) "reader accessor"
            }

            test "a format the ingestor does not handle is refused at ingestion, named, with nothing persisted" {
                let queried = ref false
                let r = rigWith (declaring (PayloadFormat.Other "avro") queried)
                seed r "id\n1\n" baseSchema

                match r.Ingestor.RunIngestion(scopeId, sourceId, table) |> Async.RunSynchronously with
                | Ok run -> failtest $"expected a refusal, got a run with status {run.Status}"
                | Error(SchemaMismatch message) ->
                    Expect.stringContains message "'InMemory'" "names the connector"
                    Expect.stringContains message "'avro'" "names the declared format"
                | Error other -> failtest $"expected the named format refusal, got {other}"

                Expect.isFalse queried.Value "refused before the source was queried"

                let objects = r.Blobs.List(scopeId, "objects/") |> Async.RunSynchronously
                Expect.isEmpty objects "no payload, schema or content object was persisted"

                let runs = r.Ingestor.GetRecentRuns(scopeId, sourceId, 5) |> Async.RunSynchronously

                Expect.equal
                    (runs |> List.map _.Status)
                    [ IngestionStatus.Failed ]
                    "the failed attempt is still on record"
            }

            test "tokens round-trip, and a payload written before Phase 834 has no content format" {
                for format in [ PayloadFormat.Csv; PayloadFormat.Json; PayloadFormat.Other "avro" ] do
                    Expect.equal (PayloadFormat.ofToken (PayloadFormat.token format)) format $"{format}"

                let r = rig ()

                let legacy =
                    r.Store.Save(
                        scopeId,
                        "_dataingestion__legacy__t",
                        Encoding.UTF8.GetBytes "id\n1\n",
                        "data-ingestion",
                        "_system",
                        Map.ofList [ "source-id", "legacy"; "table", "t"; "connector-kind", "InMemory" ],
                        Versioned
                    )
                    |> Async.RunSynchronously
                    |> Result.defaultWith (fun e -> failtest $"save failed: {e}")

                Expect.equal (IngestedPayload.contentFormat legacy) None "no declaration recorded"
            }
        ]

        testList "the caller label (Phase 1041)" [

            test "the statement really is past a path component" {
                Expect.isGreaterThan longStatement.Length 255 "longer than a path component on its own"
            }

            test "a >255-character statement ingests under a label with its run record, events and schema object" {
                let handed = ResizeArray<string>()
                let r = rigWith (recording handed)
                r.Source.Seed(sourceId, longStatement, Encoding.UTF8.GetBytes "id,amount\n1,2.5\n", baseSchema)

                let run =
                    match
                        r.Ingestor.RunIngestion(scopeId, sourceId, longStatement, callerLabel ())
                        |> Async.RunSynchronously
                    with
                    | Ok run -> run
                    | Error e -> failtest $"ingestion refused: {e}"

                Expect.equal run.Status IngestionStatus.Succeeded $"the run succeeds (error: {run.Error})"
                Expect.equal run.Table "orders-last-30-days" "the run record is filed under the label"

                Expect.equal
                    run.ResultObjectId
                    (Some "_dataingestion__sales__orders-last-30-days")
                    "the payload object is named by the label"

                Expect.equal
                    (List.ofSeq handed)
                    [ $"GetSchema:{longStatement}"; $"Query:{longStatement}" ]
                    "GetSchema and Query received the statement untouched"

                let payload =
                    match r.Store.Get(scopeId, run.ResultObjectId.Value) |> Async.RunSynchronously with
                    | Ok(payload, _) -> payload
                    | Error e -> failtest $"payload unreadable: {e}"

                Expect.equal
                    (Map.tryFind "table" payload.Metadata)
                    (Some "orders-last-30-days")
                    "metadata names the label"

                let schemaVersions =
                    r.Store.ListVersions(scopeId, IngestedPayload.schemaObjectId sourceId "orders-last-30-days")
                    |> Async.RunSynchronously

                Expect.equal
                    (schemaVersions |> List.map _.ContentHash)
                    [ (IngestedPayload.schemaRef payload).Value ]
                    "the schema object is named by the label and referenced by the payload"

                let runs = r.Ingestor.GetRecentRuns(scopeId, sourceId, 5) |> Async.RunSynchronously
                Expect.equal (runs |> List.map _.RunId) [ run.RunId ] "the run record is persisted"

                let completed =
                    r.Events.ReadByType(scopeId, "IngestionRunCompleted") |> Async.RunSynchronously

                Expect.equal completed.Length 1 "one completion event"
                Expect.equal completed.Head.SourceModule DataIngestor.DataIngestionSourceModule "from the ingestor"
                Expect.stringContains completed.Head.Payload (string run.RunId) "the event carries the run"
            }

            test "a second labelled run detects schema drift" {
                let r = rig ()
                r.Source.Seed(sourceId, longStatement, Encoding.UTF8.GetBytes "id\n1\n", baseSchema)

                let run () =
                    match
                        r.Ingestor.RunIngestion(scopeId, sourceId, longStatement, callerLabel ())
                        |> Async.RunSynchronously
                    with
                    | Ok run when run.Status = IngestionStatus.Succeeded ->
                        match r.Store.Get(scopeId, run.ResultObjectId.Value) |> Async.RunSynchronously with
                        | Ok(payload, _) -> payload
                        | Error e -> failtest $"payload unreadable: {e}"
                    | other -> failtest $"expected a successful run, got {other}"

                Expect.equal (IngestedPayload.schemaDrift (run ())) None "first run: nothing to compare"
                Expect.equal (IngestedPayload.schemaDrift (run ())) (Some false) "unchanged schema: no drift"

                let retyped =
                    schemaOf [ "id", "INT64", false; "amount", "STRING", true; "region", "STRING", true ]

                r.Source.Seed(sourceId, longStatement, Encoding.UTF8.GetBytes "id\n1\n", retyped)
                Expect.equal (IngestedPayload.schemaDrift (run ())) (Some true) "a retyped column is drift"
            }

            test "no label gives today's naming, byte-identical" {
                let r = rig ()
                seed r "id,amount,region\n1,2.5,EU\n" baseSchema

                let run =
                    match r.Ingestor.RunIngestion(scopeId, sourceId, table) |> Async.RunSynchronously with
                    | Ok run -> run
                    | Error e -> failtest $"ingestion refused: {e}"

                Expect.equal run.Table "orders" "the run record is filed under the table"
                Expect.equal run.ResultObjectId (Some "_dataingestion__sales__orders") "the pre-1041 payload id"

                let schemaVersions =
                    r.Store.ListVersions(scopeId, "_dataingestion_schema__sales__orders")
                    |> Async.RunSynchronously

                Expect.equal schemaVersions.Length 1 "the pre-1041 schema object id"

                let payload =
                    match r.Store.Get(scopeId, run.ResultObjectId.Value) |> Async.RunSynchronously with
                    | Ok(payload, _) -> payload
                    | Error e -> failtest $"payload unreadable: {e}"

                Expect.equal (Map.tryFind "table" payload.Metadata) (Some "orders") "metadata names the table"

                let viaSeam =
                    match
                        (r.Ingestor :?> ICallerLabelledIngestor).RunLabelledIngestion(scopeId, sourceId, table, None)
                        |> Async.RunSynchronously
                    with
                    | Ok run -> run
                    | Error e -> failtest $"ingestion refused: {e}"

                Expect.equal
                    (viaSeam.Table, viaSeam.ResultObjectId)
                    (run.Table, run.ResultObjectId)
                    "an absent label is the three-argument form"
            }

            test "an unlabelled statement past the path limit is refused up front, naming the label option" {
                let handed = ResizeArray<string>()
                let r = rigWith (recording handed)
                r.Source.Seed(sourceId, longStatement, Encoding.UTF8.GetBytes "id\n1\n", baseSchema)

                match
                    r.Ingestor.RunIngestion(scopeId, sourceId, longStatement)
                    |> Async.RunSynchronously
                with
                | Error(SchemaMismatch message) ->
                    Expect.stringContains message "caller label" "names the label option"
                    Expect.stringContains message "IngestionLabel" "names the type to pass"
                    Expect.stringContains message "255" "names the limit"
                | other -> failtest $"expected the up-front refusal, got {other}"

                Expect.isEmpty handed "neither GetSchema nor Query was called"

                let objects = r.Blobs.List(scopeId, "objects/") |> Async.RunSynchronously
                Expect.isEmpty objects "nothing was persisted"

                let runs = r.Ingestor.GetRecentRuns(scopeId, sourceId, 5) |> Async.RunSynchronously
                Expect.equal (runs |> List.map _.Status) [ IngestionStatus.Failed ] "the refusal is on record"

                let failed =
                    r.Events.ReadByType(scopeId, "IngestionRunFailed") |> Async.RunSynchronously

                Expect.equal failed.Length 1 "a failure event"
            }

            test "a label that is not a safe path component is refused with a typed reason" {
                Expect.equal (IngestionLabel.tryCreate "") (Error EmptyLabel) "empty"
                Expect.equal (IngestionLabel.tryCreate "   ") (Error EmptyLabel) "whitespace"
                Expect.equal (IngestionLabel.tryCreate "a/b") (Error(LabelHasInvalidCharacter('/', 1))) "a slash"
                Expect.equal (IngestionLabel.tryCreate "a b") (Error(LabelHasInvalidCharacter(' ', 1))) "a space"
                Expect.equal (IngestionLabel.tryCreate "..") (Error(LabelIsDotSegment "..")) "a dot segment"

                Expect.equal
                    (IngestionLabel.tryCreate (String.replicate 129 "x"))
                    (Error(LabelTooLong(128, 129)))
                    "too long"

                Expect.equal
                    (IngestionLabel.tryCreate "Orders_v2.daily-1" |> Result.map IngestionLabel.value)
                    (Ok "Orders_v2.daily-1")
                    "letters, digits, '-', '_' and '.' are accepted"

                Expect.stringContains
                    (IngestionLabel.describeError (LabelHasInvalidCharacter('/', 1)))
                    "'/'"
                    "the description names the character"
            }

            test "a scheduled pull carries the label, and an unlabelled payload is unchanged" {
                Expect.equal
                    (DataIngestionJobHandler.payloadFor sourceId table)
                    """{"sourceId":"sales","table":"orders"}"""
                    "the pre-1041 payload, byte for byte"

                let r = rig ()
                r.Source.Seed(sourceId, longStatement, Encoding.UTF8.GetBytes "id\n1\n", baseSchema)
                let handler = DataIngestionJobHandler.create r.Ingestor nullLogger

                let ctx (payload: string) : JobContext = {
                    JobId = System.Guid.NewGuid()
                    ScopeId = scopeId
                    AccessContext = AccessContexts.forSubject (AuthenticatedUser "system")
                    Attempt = 1
                    Trigger = Manual
                    Scope = ResolvedScope.anonymous
                    TriggerSource = ScheduledManually(UserId "system")
                    ScheduledAt = System.DateTime.UtcNow
                    RunningAt = System.DateTime.UtcNow
                    Payload = payload
                    DeadLetterDestination = None
                }

                let labelled =
                    DataIngestionJobHandler.payloadForLabelled sourceId longStatement (callerLabel ())

                Expect.equal
                    (handler.Execute(ctx labelled) |> Async.RunSynchronously)
                    Success
                    "the labelled pull succeeds"

                let runs = r.Ingestor.GetRecentRuns(scopeId, sourceId, 5) |> Async.RunSynchronously
                Expect.equal (runs |> List.map _.Table) [ "orders-last-30-days" ] "filed under the label"

                let invalid = """{"sourceId":"sales","table":"orders","label":"a/b"}"""

                match handler.Execute(ctx invalid) |> Async.RunSynchronously with
                | PermanentFailure message -> Expect.stringContains message "'/'" "names the reason"
                | other -> failtest $"an invalid label must be a PermanentFailure; got {other}"

                match
                    handler.Execute(ctx (DataIngestionJobHandler.payloadFor sourceId longStatement))
                    |> Async.RunSynchronously
                with
                | PermanentFailure message -> Expect.stringContains message "caller label" "names the option"
                | other -> failtest $"an over-long unlabelled pull must be a PermanentFailure; got {other}"
            }
        ]
        // --- the data-source query audit event --------------------------
        testList "the data-source query audit event" [
            test "an ingestion records one row: the source, the statement's hash, the answer's size and hash" {
                let audit = ToolUp.Platform.Testing.TestAuditLog()
                let r, _ = auditedRig Map.empty audit
                let csv = "id,amount,region\n1,10.5,EU\n"
                seed r csv baseSchema
                ingest r |> ignore
                let answer = Encoding.UTF8.GetBytes csv

                match queriedRows audit with
                | [ row, actor, scope ] ->
                    Expect.equal actor (AuditSubject.system "DataIngestor") "attributed to the ingestor"
                    Expect.equal scope (AuditScope.shard scopeId) "under the ingestion's scope"
                    Expect.equal row.SourceId sourceId "names the source"
                    Expect.equal row.ConnectorKind "InMemory" "names the connector"
                    Expect.equal row.Form DataSourceStatementForm.Text "the text form"
                    Expect.equal row.StatementHash (Sha256.hexOfUtf8 table) "the hash of the statement"
                    Expect.isEmpty row.Parameters "no parameter"
                    Expect.isNone row.StatementText "no text by default"
                    Expect.isNone row.RowCount "the ingestor does not parse the payload"
                    Expect.equal row.ByteCount (Some(int64 answer.Length)) "the answer's size"
                    Expect.equal row.ContentHash (Some(Sha256.hex answer)) "the answer's hash"
                    Expect.equal row.Outcome DataSourceQueryOutcome.Succeeded "succeeded"
                | other -> failtestf "expected one row; got %A" other
            }

            test "a failed query is recorded by its error's class" {
                let audit = ToolUp.Platform.Testing.TestAuditLog()
                let r, _ = auditedRig Map.empty audit

                match
                    r.Ingestor.RunIngestion(scopeId, sourceId, "no_such_table")
                    |> Async.RunSynchronously
                with
                | Ok run -> Expect.equal run.Status IngestionStatus.Failed "the run fails"
                | Error e -> failtestf "expected a failed run; got %A" e

                match queriedRows audit with
                | [ row, _, _ ] ->
                    match row.Outcome with
                    | DataSourceQueryOutcome.Failed failure ->
                        Expect.isFalse (failure.Contains "no_such_table") "the class, never the message"
                    | other -> failtestf "expected Failed; got %A" other
                | other -> failtestf "expected one row; got %A" other
            }

            test "recording statement text under a raw-allowed source is refused before anything is sent" {
                let audit = ToolUp.Platform.Testing.TestAuditLog()
                let r, handed = auditedRig (Map [ StatementTextAudit.Key, "true" ]) audit
                seed r "id,amount,region\n1,10.5,EU\n" baseSchema

                match r.Ingestor.RunIngestion(scopeId, sourceId, table) |> Async.RunSynchronously with
                | Error(IngestionError.SchemaMismatch reason) ->
                    Expect.stringContains reason StatementTextAudit.Key "names the opt-in"
                | other -> failtestf "expected the refusal; got %A" other

                Expect.isEmpty handed "nothing reached the connector"

                match queriedRows audit with
                | [ row, _, _ ] ->
                    Expect.equal
                        row.Outcome
                        (DataSourceQueryOutcome.Refused DataSourceQueryAudit.StatementTextAuditRefused)
                        "refused"
                | other -> failtestf "expected one row; got %A" other
            }

            test "a bound-only source that opts in records the statement's text" {
                let audit = ToolUp.Platform.Testing.TestAuditLog()

                let r, _ =
                    auditedRig (Map [ StatementPolicy.Key, "bound-only"; StatementTextAudit.Key, "true" ]) audit

                seed r "id,amount,region\n1,10.5,EU\n" baseSchema
                ingest r |> ignore

                match queriedRows audit with
                | [ row, _, _ ] -> Expect.equal row.StatementText (Some table) "the text"
                | other -> failtestf "expected one row; got %A" other
            }

            test "a log that refuses the row fails the run before the answer is persisted" {
                let refusing =
                    { new IAuditLog with
                        member _.Record(_, _, _) = async {
                            return Error(AuditWriteError.StoreUnavailable "store down (test double)")
                        }

                        member _.GetAuditTrail(_, _, _) = async { return [] }
                    }

                let r, _ = auditedRig Map.empty refusing
                seed r "id,amount,region\n1,10.5,EU\n" baseSchema

                match r.Ingestor.RunIngestion(scopeId, sourceId, table) |> Async.RunSynchronously with
                | Ok run ->
                    Expect.equal run.Status IngestionStatus.Failed "the run fails"
                    Expect.isNone run.ResultObjectId "nothing persisted"
                | Error e -> failtestf "expected a failed run; got %A" e
            }

            test "no value rendered into a statement reaches the payload" {
                let audit = ToolUp.Platform.Testing.TestAuditLog()
                let r, _ = auditedRig Map.empty audit
                let statement = "SELECT * FROM orders WHERE customer = 'cust-oracle-8812'"

                r.Ingestor.RunIngestion(scopeId, sourceId, statement)
                |> Async.RunSynchronously
                |> ignore

                for record in audit.Records do
                    match record.Event with
                    | Opaque o -> Expect.isFalse (o.Payload.Contains "cust-oracle-8812") $"the payload: {o.Payload}"
                    | other -> Expect.isFalse ((sprintf "%A" other).Contains "cust-oracle-8812") "a platform row"

                Expect.equal (queriedRows audit).Length 1 "one row"
            }

            test "a run names the version it wrote, and that version holds the run's own bytes" {
                let r = rig ()
                seed r "id,amount,region\n1,10.5,EU\n" baseSchema

                let runOf () =
                    match r.Ingestor.RunIngestion(scopeId, sourceId, table) |> Async.RunSynchronously with
                    | Ok run -> run
                    | Error e -> failtest $"ingestion refused: {e}"

                let first = runOf ()
                seed r "id,amount,region\n1,10.5,EU\n2,3.0,US\n" baseSchema
                let second = runOf ()

                Expect.equal first.ResultVersion (Some 1) "the first run wrote version 1"
                Expect.equal second.ResultVersion (Some 2) "the second run wrote version 2"

                for run in [ first; second ] do
                    match
                        r.Store.GetVersion(scopeId, run.ResultObjectId.Value, run.ResultVersion.Value)
                        |> Async.RunSynchronously
                    with
                    | Ok(payload, _) ->
                        Expect.equal payload.Version run.ResultVersion.Value "the version read is the version named"
                    | Error e -> failtest $"the named version is unreadable: {e}"
            }

            test "two concurrent runs each name their own version" {
                let r = rig ()
                seed r "id,amount,region\n1,10.5,EU\n" baseSchema

                let runs =
                    [ 1..2 ]
                    |> List.map (fun _ -> r.Ingestor.RunIngestion(scopeId, sourceId, table))
                    |> Async.Parallel
                    |> Async.RunSynchronously
                    |> Array.map (function
                        | Ok run -> run
                        | Error e -> failtest $"ingestion refused: {e}")

                let named =
                    runs
                    |> Array.map (fun run ->
                        run.ResultVersion
                        |> Option.defaultWith (fun () -> failtest "a run named no version"))

                Expect.equal (Array.distinct named).Length 2 $"each run names its own version: {named}"

                let stored =
                    r.Store.ListVersions(scopeId, runs[0].ResultObjectId.Value)
                    |> Async.RunSynchronously
                    |> List.map _.Version
                    |> List.sort

                Expect.equal
                    stored
                    (named |> Array.sort |> List.ofArray)
                    "the named versions are exactly the versions stored"
            }

            test "two concurrent runs reading different schemas each keep a schema version" {
                let retyped =
                    schemaOf [ "id", "INT64", false; "amount", "STRING", true; "region", "STRING", true ]

                let r = rigWith (schemaPerCall [| baseSchema; retyped |])
                seed r "id,amount,region\n1,10.5,EU\n" baseSchema

                let runs =
                    [ 1..2 ]
                    |> List.map (fun _ -> r.Ingestor.RunIngestion(scopeId, sourceId, table))
                    |> Async.Parallel
                    |> Async.RunSynchronously
                    |> Array.map (function
                        | Ok run -> run
                        | Error e -> failtest $"ingestion refused: {e}")

                // Each run's own payload version, not the head: the head is
                // whichever run wrote last.
                let refs =
                    runs
                    |> Array.map (fun run ->
                        let payload =
                            match
                                r.Store.GetVersion(scopeId, run.ResultObjectId.Value, run.ResultVersion.Value)
                                |> Async.RunSynchronously
                            with
                            | Ok(payload, _) -> payload
                            | Error e -> failtest $"the named version is unreadable: {e}"

                        IngestedPayload.schemaRef payload
                        |> Option.defaultWith (fun () -> failtest "a run wrote no schema-ref"))
                    |> Array.sort
                    |> List.ofArray

                Expect.equal (List.distinct refs).Length 2 "the two runs read different schemas"

                let versions =
                    r.Store.ListVersions(scopeId, IngestedPayload.schemaObjectId sourceId table)
                    |> Async.RunSynchronously

                Expect.equal
                    (versions |> List.map _.Version |> List.distinct |> List.length)
                    versions.Length
                    $"no version was written twice: {versions |> List.map _.Version}"

                Expect.equal
                    (versions |> List.map _.ContentHash |> List.sort)
                    refs
                    "each schema a payload references is a version of the schema object"
            }

            test "a failed run names no version" {
                let r = rig ()

                match
                    r.Ingestor.RunIngestion(scopeId, sourceId, "no-such-table")
                    |> Async.RunSynchronously
                with
                | Ok run ->
                    Expect.equal run.Status IngestionStatus.Failed "the run fails"
                    Expect.isNone run.ResultVersion "nothing was written"
                | Error _ -> ()
            }

            test "a run recorded before the field existed still reads, naming no version" {
                let r = rig ()
                seed r "id,amount,region\n1,10.5,EU\n" baseSchema

                r.Ingestor.RunIngestion(scopeId, sourceId, table)
                |> Async.RunSynchronously
                |> ignore

                let container = ScopeKey.PlatformContainer
                let prefix = $"data-sources/{scopeId}/runs/{sourceId}/"

                let name =
                    r.Blobs.List(container, prefix) |> Async.RunSynchronously |> List.exactlyOne

                let legacy =
                    match r.Blobs.Download(container, name) |> Async.RunSynchronously with
                    | Ok bytes ->
                        let node =
                            System.Text.Json.Nodes.JsonNode.Parse(Encoding.UTF8.GetString bytes).AsObject()

                        Expect.isTrue (node.Remove "ResultVersion") "the current record carries the field"
                        Encoding.UTF8.GetBytes(node.ToJsonString())
                    | Error e -> failtest $"run blob unreadable: {e}"

                r.Blobs.Upload(container, name, legacy) |> Async.RunSynchronously |> ignore

                match (r.Ingestor.GetRecentRuns(scopeId, sourceId, 10)) |> Async.RunSynchronously with
                | [ run ] ->
                    Expect.isSome run.ResultObjectId "the old record still names its object"
                    Expect.isNone run.ResultVersion "and no version"
                | other -> failtestf "expected the one legacy run; got %A" other
            }
        ]
    ]