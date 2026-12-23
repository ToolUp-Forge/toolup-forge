// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The knowledge store's options, its tables and indexes, and the
/// reconciliation it runs once at construction.
///
/// Two tables. `toolup_kb_chunk` holds one row per chunk: its text, its
/// metadata, a stored `tsvector` generated from the text, and its embedding
/// as `halfvec(N)` (or `vector(N)`, selectable). The searchable rows are
/// indexed by partial HNSW, GIN and B-tree indexes that all carry the same
/// predicate, `is_searchable AND deleted_at IS NULL`, which every search
/// statement repeats so the planner can use them. `toolup_kb_chunk_citation`
/// holds one row per reference a chunk cites, in any of the seven citation
/// kinds, with the table-run watermark columns a reference to a view or a
/// delegated row carries.
///
/// The citation join reads the fact table's `disclosure` and `is_head` for
/// each cited fact. The covering index on `(scope, fact_id)` carrying both
/// lets that join answer from the index alone; the fact store builds the same
/// index, and this module builds it too when the store is composed over a
/// fact table the fact store migrated earlier.
module ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema

open System
open Npgsql
open ToolUp.Platform
open ToolUp.Platform.Config
open ToolUp.Platform.Narrative
open ToolUp.KnowledgeStores.Postgres.HalfvecBinaryCopy

/// What the store does to the schema at construction.
type KnowledgeSchemaMode =
    /// Create the extension, the tables and the indexes where absent
    /// (serialised across processes by an advisory lock), and the fact
    /// table's citation index where the fact table exists. Needs DDL rights.
    | AutoMigrate
    /// Verify the extension and both tables are present and the embedding
    /// and text-search columns match the options; refuse to start otherwise.
    /// For a role with no DDL grant, whose schema a migration tool provisions.
    | VerifyOnly

/// Reading `KnowledgeSchemaMode` from `TOOLUP_KNOWLEDGE_STORE_SCHEMA`.
[<RequireQualifiedAccess>]
module KnowledgeSchemaMode =

    /// The setting name (`TOOLUP_KNOWLEDGE_STORE_SCHEMA`).
    [<Literal>]
    let Setting = ConfigKeys.Names.knowledgeStoreSchema

    /// The token selecting `AutoMigrate`.
    [<Literal>]
    let AutoMigrateToken = "auto-migrate"

    /// The token selecting `VerifyOnly`.
    [<Literal>]
    let VerifyOnlyToken = "verify-only"

    /// The mode `value` selects for a store whose options name `composed`:
    /// unset or blank keeps `composed`. A token is read in any letter case;
    /// any other value is an `Error` naming the setting and its tokens.
    let select (value: string option) (composed: KnowledgeSchemaMode) : Result<KnowledgeSchemaMode, string> =
        match value |> Option.map _.Trim() |> Option.filter (fun v -> v <> "") with
        | None -> Ok composed
        | Some v when v.Equals(AutoMigrateToken, StringComparison.OrdinalIgnoreCase) -> Ok AutoMigrate
        | Some v when v.Equals(VerifyOnlyToken, StringComparison.OrdinalIgnoreCase) -> Ok VerifyOnly
        | Some v ->
            Error(
                sprintf
                    "%s=%s is not a schema mode: expected %s or %s (case-insensitive)."
                    Setting
                    v
                    AutoMigrateToken
                    VerifyOnlyToken
            )

    /// The mode the deployment's `TOOLUP_KNOWLEDGE_STORE_SCHEMA` selects, read
    /// through the configuration seam, for a store whose options name
    /// `composed`.
    let fromSetting (composed: KnowledgeSchemaMode) : Result<KnowledgeSchemaMode, string> =
        select (ConfigResolution.tryValue ConfigKeys.Names.knowledgeStoreSchema) composed

/// Reading `EmbeddingStorage` from `TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE`.
[<RequireQualifiedAccess>]
module KnowledgeStoreSettings =

    /// The setting name (`TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE`).
    [<Literal>]
    let EmbeddingStorageSetting = ConfigKeys.Names.knowledgeStoreEmbeddingStorage

    /// The token selecting `EmbeddingStorage.Halfvec`.
    [<Literal>]
    let HalfvecToken = "halfvec"

    /// The token selecting `EmbeddingStorage.Vector`.
    [<Literal>]
    let VectorToken = "vector"

    /// The embedding storage `value` selects for a store whose options name
    /// `composed`: unset or blank keeps `composed`. A token is read in any
    /// letter case; any other value is an `Error` naming the setting and its
    /// tokens.
    let selectEmbeddingStorage (value: string option) (composed: EmbeddingStorage) : Result<EmbeddingStorage, string> =
        match value |> Option.map _.Trim() |> Option.filter (fun v -> v <> "") with
        | None -> Ok composed
        | Some v when v.Equals(HalfvecToken, StringComparison.OrdinalIgnoreCase) -> Ok EmbeddingStorage.Halfvec
        | Some v when v.Equals(VectorToken, StringComparison.OrdinalIgnoreCase) -> Ok EmbeddingStorage.Vector
        | Some v ->
            Error(
                sprintf
                    "%s=%s is not an embedding storage mode: expected %s or %s (case-insensitive)."
                    EmbeddingStorageSetting
                    v
                    HalfvecToken
                    VectorToken
            )

    /// The embedding storage the deployment's
    /// `TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE` selects, read through the
    /// configuration seam, for a store whose options name `composed`.
    let embeddingStorageFromSetting (composed: EmbeddingStorage) : Result<EmbeddingStorage, string> =
        selectEmbeddingStorage (ConfigResolution.tryValue ConfigKeys.Names.knowledgeStoreEmbeddingStorage) composed

/// Companion configuration. Start from `KnowledgeStoreOptions.forDimensions`.
type KnowledgeStoreOptions = {
    /// The chunk table. Unqualified; validated as a plain SQL identifier,
    /// since identifiers cannot be parameterised.
    ChunkTable: string
    /// The citation-edge table.
    CitationTable: string
    /// The fact table the citation join reads (`toolup_facts` by default),
    /// or `None` for a store composed without the fact tier, whose citations
    /// are then judged by the disclosure gate alone.
    FactsTable: string option
    /// The embedding width every vector written and every query must have.
    Dimensions: int
    /// `Halfvec` (the default) halves the index and heap bytes of an
    /// embedding; `Vector` keeps full single precision.
    Storage: EmbeddingStorage
    /// The text-search configuration the stored `tsvector` and every keyword
    /// query use. Baked into the generated column, so a change needs a new
    /// table.
    TextSearchConfiguration: string
    /// HNSW graph degree.
    HnswM: int
    /// HNSW build-time candidate list.
    HnswEfConstruction: int
    /// `hnsw.ef_search`, set for each search's own transaction.
    SearchWidth: int
    /// How many candidates each leg of a search ranks before the page is cut
    /// (at least the page size).
    CandidatePool: int
    /// The reciprocal-rank-fusion constant of the hybrid search.
    RrfK: int
    /// Re-run a dense search exactly, with no index, when the approximate
    /// index returns a short page, so a selective filter never starves a
    /// page the slice could fill.
    ExactFallbackOnShortPage: bool
    /// The metadata key whose value is the chunk's collection. A filter that
    /// requires this key is answered through the `(scope, collection_id)`
    /// index rather than the metadata containment test alone. `None` stores
    /// no collection.
    CollectionKey: string option
    /// Schema reconciliation at construction.
    SchemaMode: KnowledgeSchemaMode
    /// Per-command timeout in seconds. `0` inherits the data source's.
    CommandTimeoutSeconds: int
}

/// Defaults and validation for `KnowledgeStoreOptions`.
[<RequireQualifiedAccess>]
module KnowledgeStoreOptions =

    /// The widest `halfvec` an HNSW index accepts.
    [<Literal>]
    let MaxHalfvecIndexDimensions = 4000

    /// The widest `vector` an HNSW index accepts.
    [<Literal>]
    let MaxVectorIndexDimensions = 2000

    /// `toolup_kb_chunk` and `toolup_kb_chunk_citation`, `halfvec` storage,
    /// the `english` configuration, `m = 16`, `ef_construction = 64`,
    /// `ef_search = 100`, a candidate pool of 64, `k = 60`, the exact
    /// fallback on, no collection key, citations joined to `toolup_facts`,
    /// `AutoMigrate`.
    let forDimensions (dimensions: int) : KnowledgeStoreOptions = {
        ChunkTable = "toolup_kb_chunk"
        CitationTable = "toolup_kb_chunk_citation"
        FactsTable = Some "toolup_facts"
        Dimensions = dimensions
        Storage = EmbeddingStorage.Halfvec
        TextSearchConfiguration = "english"
        HnswM = 16
        HnswEfConstruction = 64
        SearchWidth = 100
        CandidatePool = 64
        RrfK = 60
        ExactFallbackOnShortPage = true
        CollectionKey = None
        SchemaMode = AutoMigrate
        CommandTimeoutSeconds = 0
    }

    /// A plain unquoted SQL identifier: a leading letter or underscore, then
    /// ASCII letters, digits or underscores, at most 63 bytes. Every name the
    /// options carry is interpolated or cast, so this is the injection guard.
    let isSafeIdentifier (name: string) : bool =
        not (String.IsNullOrWhiteSpace name)
        && name.Length <= 63
        && name |> Seq.forall (fun c -> int c < 128)
        && (Char.IsLetter name[0] || name[0] = '_')
        && name |> Seq.forall (fun c -> Char.IsLetterOrDigit c || c = '_')

    /// Bounds-check before any I/O, naming the offending field.
    let validate (o: KnowledgeStoreOptions) : Result<unit, string> =
        let maxIndexed =
            match o.Storage with
            | EmbeddingStorage.Halfvec -> MaxHalfvecIndexDimensions
            | EmbeddingStorage.Vector -> MaxVectorIndexDimensions

        let identifiers = [
            "ChunkTable", Some o.ChunkTable
            "CitationTable", Some o.CitationTable
            "FactsTable", o.FactsTable
            "TextSearchConfiguration", Some o.TextSearchConfiguration
        ]

        match
            identifiers
            |> List.tryFind (fun (_, v) -> v |> Option.exists (isSafeIdentifier >> not))
        with
        | Some(field, Some value) ->
            Error(
                sprintf
                    "%s must be a plain SQL identifier (letter or underscore, then letters/digits/underscores, max 63 chars); got '%s'."
                    field
                    value
            )
        | _ when o.ChunkTable = o.CitationTable -> Error "ChunkTable and CitationTable must name different tables."
        | _ when o.Dimensions < 1 || o.Dimensions > maxIndexed ->
            Error(
                sprintf
                    "Dimensions must be in 1..%d for %A storage (the HNSW limit); got %d."
                    maxIndexed
                    o.Storage
                    o.Dimensions
            )
        | _ when o.HnswM < 2 || o.HnswM > 100 -> Error(sprintf "HnswM must be in 2..100; got %d." o.HnswM)
        | _ when o.HnswEfConstruction < 2 * o.HnswM || o.HnswEfConstruction > 1000 ->
            Error(
                sprintf
                    "HnswEfConstruction must be in %d..1000 (at least twice HnswM); got %d."
                    (2 * o.HnswM)
                    o.HnswEfConstruction
            )
        | _ when o.SearchWidth < 1 || o.SearchWidth > 1000 ->
            Error(sprintf "SearchWidth must be in 1..1000; got %d." o.SearchWidth)
        | _ when o.CandidatePool < 1 -> Error(sprintf "CandidatePool must be >= 1; got %d." o.CandidatePool)
        | _ when o.RrfK < 1 -> Error(sprintf "RrfK must be >= 1; got %d." o.RrfK)
        | _ when o.CommandTimeoutSeconds < 0 ->
            Error(sprintf "CommandTimeoutSeconds must be >= 0; got %d." o.CommandTimeoutSeconds)
        | _ when o.CollectionKey |> Option.exists String.IsNullOrWhiteSpace ->
            Error "CollectionKey, when set, must name a metadata key."
        | _ -> Ok()

/// Configuration for `PostgresIngestionQueueStore`. Start from
/// `PostgresIngestionQueueOptions.defaults`.
type PostgresIngestionQueueOptions = {
    /// Queue table name. Validated as a plain SQL identifier.
    TableName: string
    /// Maximum delivery attempts before a job transitions to dead-letter state.
    MaxDeliveryAttempts: int
    /// Backoff before the first redelivery after a release or lease expiry.
    /// `TimeSpan.Zero` schedules immediate redelivery.
    InitialRetryBackoff: TimeSpan
    /// Upper bound on exponential retry backoff.
    MaxRetryBackoff: TimeSpan
    /// Schema reconciliation at construction.
    SchemaMode: KnowledgeSchemaMode
    /// Per-command timeout in seconds. `0` inherits the data source's.
    CommandTimeoutSeconds: int
}

/// Defaults, validation and retry backoff for `PostgresIngestionQueueOptions`.
[<RequireQualifiedAccess>]
module PostgresIngestionQueueOptions =

    /// `toolup_kb_ingestion_queue`, 3 delivery attempts, 2 s initial backoff,
    /// 5 min max backoff, `AutoMigrate`.
    let defaults: PostgresIngestionQueueOptions = {
        TableName = "toolup_kb_ingestion_queue"
        MaxDeliveryAttempts = 3
        InitialRetryBackoff = TimeSpan.FromSeconds 2.0
        MaxRetryBackoff = TimeSpan.FromMinutes 5.0
        SchemaMode = AutoMigrate
        CommandTimeoutSeconds = 0
    }

    /// Bounds-check before any I/O, naming the offending field.
    let validate (o: PostgresIngestionQueueOptions) : Result<unit, string> =
        if not (KnowledgeStoreOptions.isSafeIdentifier o.TableName) then
            Error(
                sprintf
                    "TableName must be a plain SQL identifier (letter or underscore, then letters/digits/underscores, max 63 chars); got '%s'."
                    o.TableName
            )
        elif o.MaxDeliveryAttempts < 1 then
            Error(sprintf "MaxDeliveryAttempts must be >= 1; got %d." o.MaxDeliveryAttempts)
        elif o.InitialRetryBackoff < TimeSpan.Zero then
            Error(sprintf "InitialRetryBackoff must be >= 0; got %O." o.InitialRetryBackoff)
        elif o.MaxRetryBackoff < o.InitialRetryBackoff then
            Error(
                sprintf
                    "MaxRetryBackoff (%O) must be >= InitialRetryBackoff (%O)."
                    o.MaxRetryBackoff
                    o.InitialRetryBackoff
            )
        elif o.CommandTimeoutSeconds < 0 then
            Error(sprintf "CommandTimeoutSeconds must be >= 0; got %d." o.CommandTimeoutSeconds)
        else
            Ok()

    /// Exponential retry delay after 1-based failed delivery `attempt`:
    /// `min(InitialRetryBackoff * 2^(attempt - 1), MaxRetryBackoff)`.
    let backoffForAttempt (o: PostgresIngestionQueueOptions) (attempt: int) : TimeSpan =
        if o.InitialRetryBackoff <= TimeSpan.Zero then
            TimeSpan.Zero
        else
            let exponent = max 0 (attempt - 1)

            let scaledMs =
                o.InitialRetryBackoff.TotalMilliseconds * Math.Pow(2.0, float exponent)

            let cappedMs = min scaledMs o.MaxRetryBackoff.TotalMilliseconds
            TimeSpan.FromMilliseconds cappedMs

/// Configuration for `PostgresEmbeddingCache`. Start from
/// `PostgresEmbeddingCacheOptions.defaults`.
type PostgresEmbeddingCacheOptions = {
    /// Cache table name. Validated as a plain SQL identifier.
    TableName: string
    /// `Halfvec` (the default) halves storage bytes; `Vector` keeps full
    /// single precision.
    Storage: EmbeddingStorage
    /// Schema reconciliation at construction.
    SchemaMode: KnowledgeSchemaMode
    /// Per-command timeout in seconds. `0` inherits the data source's.
    CommandTimeoutSeconds: int
}

/// Defaults and validation for `PostgresEmbeddingCacheOptions`.
[<RequireQualifiedAccess>]
module PostgresEmbeddingCacheOptions =

    /// `toolup_embedding_cache`, `halfvec` storage, `AutoMigrate`.
    let defaults: PostgresEmbeddingCacheOptions = {
        TableName = "toolup_embedding_cache"
        Storage = EmbeddingStorage.Halfvec
        SchemaMode = AutoMigrate
        CommandTimeoutSeconds = 0
    }

    /// Bounds-check before any I/O, naming the offending field.
    let validate (o: PostgresEmbeddingCacheOptions) : Result<unit, string> =
        if not (KnowledgeStoreOptions.isSafeIdentifier o.TableName) then
            Error(
                sprintf
                    "TableName must be a plain SQL identifier (letter or underscore, then letters/digits/underscores, max 63 chars); got '%s'."
                    o.TableName
            )
        elif o.CommandTimeoutSeconds < 0 then
            Error(sprintf "CommandTimeoutSeconds must be >= 0; got %d." o.CommandTimeoutSeconds)
        else
            Ok()

/// Configuration for `PostgresKnowledgeCatalogStore`. Start from
/// `PostgresKnowledgeCatalogOptions.defaults`.
type PostgresKnowledgeCatalogOptions = {
    /// Document head table name. Validated as a plain SQL identifier.
    DocumentTable: string
    /// Immutable bitemporal version ledger table name. Validated as a plain SQL identifier.
    VersionTable: string
    /// Schema reconciliation at construction.
    SchemaMode: KnowledgeSchemaMode
    /// Per-command timeout in seconds. `0` inherits the data source's.
    CommandTimeoutSeconds: int
}

/// Defaults and validation for `PostgresKnowledgeCatalogOptions`.
[<RequireQualifiedAccess>]
module PostgresKnowledgeCatalogOptions =

    /// `toolup_kb_document` and `toolup_kb_document_version`, `AutoMigrate`.
    let defaults: PostgresKnowledgeCatalogOptions = {
        DocumentTable = "toolup_kb_document"
        VersionTable = "toolup_kb_document_version"
        SchemaMode = AutoMigrate
        CommandTimeoutSeconds = 0
    }

    /// Bounds-check before any I/O, naming the offending field.
    let validate (o: PostgresKnowledgeCatalogOptions) : Result<unit, string> =
        if not (KnowledgeStoreOptions.isSafeIdentifier o.DocumentTable) then
            Error(
                sprintf
                    "DocumentTable must be a plain SQL identifier (letter or underscore, then letters/digits/underscores, max 63 chars); got '%s'."
                    o.DocumentTable
            )
        elif not (KnowledgeStoreOptions.isSafeIdentifier o.VersionTable) then
            Error(
                sprintf
                    "VersionTable must be a plain SQL identifier (letter or underscore, then letters/digits/underscores, max 63 chars); got '%s'."
                    o.VersionTable
            )
        elif o.DocumentTable = o.VersionTable then
            Error "DocumentTable and VersionTable must name different tables."
        elif o.CommandTimeoutSeconds < 0 then
            Error(sprintf "CommandTimeoutSeconds must be >= 0; got %d." o.CommandTimeoutSeconds)
        else
            Ok()

/// Configuration for `PostgresNarrativeStore`. Start from
/// `PostgresNarrativeStoreOptions.defaults`.
type PostgresNarrativeStoreOptions = {
    /// Narratives table name. Validated as a plain SQL identifier.
    TableName: string
    /// Per-scope retention policy (age and count limits applied on publish).
    RetentionPolicy: NarrativeRetentionPolicy
    /// Schema reconciliation at construction.
    SchemaMode: KnowledgeSchemaMode
    /// Per-command timeout in seconds. `0` inherits the data source's.
    CommandTimeoutSeconds: int
}

/// Defaults and validation for `PostgresNarrativeStoreOptions`.
[<RequireQualifiedAccess>]
module PostgresNarrativeStoreOptions =

    /// `toolup_narratives`, `NarrativeRetentionPolicy.defaults`, `AutoMigrate`.
    let defaults: PostgresNarrativeStoreOptions = {
        TableName = "toolup_narratives"
        RetentionPolicy = NarrativeRetentionPolicy.defaults
        SchemaMode = AutoMigrate
        CommandTimeoutSeconds = 0
    }

    /// Bounds-check before any I/O, naming the offending field.
    let validate (o: PostgresNarrativeStoreOptions) : Result<unit, string> =
        if not (KnowledgeStoreOptions.isSafeIdentifier o.TableName) then
            Error(
                sprintf
                    "TableName must be a plain SQL identifier (letter or underscore, then letters/digits/underscores, max 63 chars); got '%s'."
                    o.TableName
            )
        elif o.CommandTimeoutSeconds < 0 then
            Error(sprintf "CommandTimeoutSeconds must be >= 0; got %d." o.CommandTimeoutSeconds)
        else
            Ok()

/// The pgvector releases the store's features need.
[<RequireQualifiedAccess>]
module ExtensionVersion =

    /// `halfvec` arrived in pgvector 0.7.0.
    let halfvecSince = Version(0, 7, 0)

    /// `hnsw.iterative_scan` arrived in pgvector 0.8.0.
    let iterativeScanSince = Version(0, 8, 0)

    /// The leading numeric part of an `extversion` (`0.8.7`, `0.8.0-dev`).
    let tryParse (extversion: string) : Version option =
        if String.IsNullOrWhiteSpace extversion then
            None
        else
            let numeric = extversion.Split('-', '+').[0]

            match Version.TryParse numeric with
            | true, v -> Some v
            | _ -> None

    /// Whether `extversion` is at least `since`. An unreadable version is not.
    let atLeast (since: Version) (extversion: string option) : bool =
        extversion |> Option.bind tryParse |> Option.exists (fun v -> v >= since)

/// The predicate every partial index and every search statement carries.
[<Literal>]
let SearchablePredicate = "is_searchable AND deleted_at IS NULL"

/// The DDL, as a function of the options.
[<RequireQualifiedAccess>]
module Ddl =

    /// Loads pgvector into the database.
    [<Literal>]
    let CreateExtension = "CREATE EXTENSION IF NOT EXISTS vector"

    /// Serialises concurrent migrations from several processes: `CREATE ...
    /// IF NOT EXISTS` is not race-free on its own.
    [<Literal>]
    let MigrationLock = "SELECT pg_advisory_xact_lock(hashtext(@lock_key))"

    /// The chunk table. The keyword vector is generated from the text, so a
    /// write never sends it and it never disagrees with the text it indexes.
    /// `doc_id` and `ordinal` are the parsed chunk id; `parent_ordinal` and
    /// `heading_path` are the structural context a hierarchical chunker
    /// records (null for a flat chunk); `collection_id` and `origin` are read
    /// out of the metadata at write time so a filter on them is an indexed
    /// column test.
    let chunkTable (o: KnowledgeStoreOptions) : string =
        $"""CREATE TABLE IF NOT EXISTS {o.ChunkTable} (
    scope text NOT NULL,
    chunk_id text NOT NULL,
    doc_id text NULL,
    ordinal integer NULL,
    parent_ordinal integer NULL,
    heading_path text[] NULL,
    collection_id text NULL,
    origin text NULL,
    content text NOT NULL,
    metadata jsonb NOT NULL DEFAULT '{{}}'::jsonb,
    tsv tsvector GENERATED ALWAYS AS (to_tsvector('{o.TextSearchConfiguration}'::regconfig, content)) STORED,
    embedding {EmbeddingStorage.columnType o.Storage o.Dimensions} NULL,
    is_searchable boolean NOT NULL DEFAULT true,
    deleted_at timestamptz NULL,
    PRIMARY KEY (scope, chunk_id)
)"""

    /// The HNSW index's name.
    let hnswIndex (o: KnowledgeStoreOptions) = o.ChunkTable + "_hnsw"

    /// Create the partial HNSW cosine index over searchable rows (issued after
    /// bulk `COPY` so graph construction runs once at full `maintenance_work_mem`).
    let createHnswIndex (o: KnowledgeStoreOptions) : string =
        $"CREATE INDEX IF NOT EXISTS {hnswIndex o} ON {o.ChunkTable} USING hnsw (embedding {EmbeddingStorage.cosineOps o.Storage}) WITH (m = {o.HnswM}, ef_construction = {o.HnswEfConstruction}) WHERE {SearchablePredicate}"

    /// Drop the HNSW index before bulk `COPY` so rows load without incremental
    /// graph maintenance.
    let dropHnswIndex (o: KnowledgeStoreOptions) : string = $"DROP INDEX IF EXISTS {hnswIndex o}"

    /// The collection index's name.
    let collectionIndex (o: KnowledgeStoreOptions) = o.ChunkTable + "_collection_idx"

    /// The chunk table's indexes. Each searchable-row index is partial on
    /// `SearchablePredicate`; the tombstone index serves `Vacuum`.
    let chunkIndexes (o: KnowledgeStoreOptions) : string list = [
        createHnswIndex o
        $"CREATE INDEX IF NOT EXISTS {o.ChunkTable}_tsv_gin ON {o.ChunkTable} USING gin (tsv) WHERE {SearchablePredicate}"
        $"CREATE INDEX IF NOT EXISTS {collectionIndex o} ON {o.ChunkTable} (scope, collection_id) WHERE {SearchablePredicate}"
        $"CREATE INDEX IF NOT EXISTS {o.ChunkTable}_metadata_gin ON {o.ChunkTable} USING gin (metadata jsonb_path_ops) WHERE {SearchablePredicate}"
        $"CREATE INDEX IF NOT EXISTS {o.ChunkTable}_tombstone_idx ON {o.ChunkTable} (scope, deleted_at) WHERE deleted_at IS NOT NULL"
    ]

    /// The citation-edge table. One row per (chunk, kind, reference); a
    /// chunk's rows go with it (`ON DELETE CASCADE`). `ref_id` is the
    /// reference without its kind prefix (a session's is
    /// `<session id>:<commitment>`). The four watermark columns are set
    /// together or not at all: a table run's id, its run, its Merkle root and
    /// the classifications its rows carry.
    let citationTable (o: KnowledgeStoreOptions) : string =
        $"""CREATE TABLE IF NOT EXISTS {o.CitationTable} (
    scope text NOT NULL,
    chunk_id text NOT NULL,
    ref_kind text NOT NULL CHECK (ref_kind IN ('fact', 'calc', 'fcst', 'mfact', 'view', 'knowledge', 'session')),
    ref_id text NOT NULL,
    table_id text NULL,
    run_id text NULL,
    root_hash text NULL,
    classification_set text[] NULL,
    PRIMARY KEY (scope, chunk_id, ref_kind, ref_id),
    CHECK ((table_id IS NULL) = (run_id IS NULL) AND (table_id IS NULL) = (root_hash IS NULL) AND (table_id IS NULL) = (classification_set IS NULL)),
    FOREIGN KEY (scope, chunk_id) REFERENCES {o.ChunkTable} (scope, chunk_id) ON DELETE CASCADE
)"""

    /// The fact table's citation index: the citation join's every read of a
    /// cited fact (its classification and whether it is the head of its
    /// lineage) is answered from the index, with no heap fetch. Built
    /// concurrently, so a populated fact table keeps taking writes while it
    /// builds. The fact store issues the same statement.
    let factsCitationIndex (factsTable: string) : string =
        $"CREATE INDEX CONCURRENTLY IF NOT EXISTS {factsTable}_cite_idx ON {factsTable} (scope, fact_id) INCLUDE (disclosure, is_head)"

    /// The fact table's citation index's name.
    let factsCitationIndexName (factsTable: string) = factsTable + "_cite_idx"

    /// The durable ingestion queue table (`FOR UPDATE SKIP LOCKED`).
    let ingestionQueueTable (o: PostgresIngestionQueueOptions) : string =
        $"""CREATE TABLE IF NOT EXISTS {o.TableName} (
    job_id uuid PRIMARY KEY,
    scope text NOT NULL,
    document_id text NOT NULL,
    payload jsonb NOT NULL,
    attempts integer NOT NULL DEFAULT 0,
    lease_id text NULL,
    lease_expires_at timestamptz NULL,
    available_at timestamptz NOT NULL DEFAULT now(),
    enqueued_at timestamptz NOT NULL DEFAULT now(),
    dead_letter_reason text NULL,
    dead_lettered_at timestamptz NULL
)"""

    /// The ingestion queue's indexes: a partial ready-queue index
    /// (`WHERE dead_letter_reason IS NULL`), a partial active-lease index for
    /// expiry reclamation, and a scope index for metrics and DSR erasure.
    let ingestionQueueIndexes (o: PostgresIngestionQueueOptions) : string list = [
        $"CREATE INDEX IF NOT EXISTS {o.TableName}_ready_idx ON {o.TableName} (available_at, enqueued_at, job_id) WHERE dead_letter_reason IS NULL"
        $"CREATE INDEX IF NOT EXISTS {o.TableName}_lease_idx ON {o.TableName} (lease_expires_at) WHERE lease_id IS NOT NULL AND dead_letter_reason IS NULL"
        $"CREATE INDEX IF NOT EXISTS {o.TableName}_scope_idx ON {o.TableName} (scope)"
    ]

    /// The unconstrained pgvector column type (`halfvec` or `vector`) used by
    /// the multi-model embedding cache table.
    let embeddingCacheColumnType (storage: EmbeddingStorage) : string =
        match storage with
        | EmbeddingStorage.Halfvec -> "halfvec"
        | EmbeddingStorage.Vector -> "vector"

    /// The cross-replica embedding cache table, keyed by
    /// `(provider_id, model_id, dimensions, text_sha256)`.
    let embeddingCacheTable (o: PostgresEmbeddingCacheOptions) : string =
        $"""CREATE TABLE IF NOT EXISTS {o.TableName} (
    provider_id text NOT NULL,
    model_id text NOT NULL,
    dimensions integer NOT NULL,
    text_sha256 text NOT NULL,
    embedding {embeddingCacheColumnType o.Storage} NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    last_hit_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (provider_id, model_id, dimensions, text_sha256)
)"""

    /// The embedding cache's retention-pruning index over `last_hit_at`.
    let embeddingCacheIndexes (o: PostgresEmbeddingCacheOptions) : string list = [
        $"CREATE INDEX IF NOT EXISTS {o.TableName}_last_hit_idx ON {o.TableName} (last_hit_at)"
    ]

    /// The Knowledge Base document lineage head table (replaces
    /// `knowledge/index.json` and `chunk-hashes.json`). Raw binary originals
    /// stay in `IBlobStorage`.
    let documentTable (o: PostgresKnowledgeCatalogOptions) : string =
        $"""CREATE TABLE IF NOT EXISTS {o.DocumentTable} (
    scope text NOT NULL,
    doc_id text NOT NULL,
    current_version integer NOT NULL,
    file_name text NOT NULL,
    file_type text NOT NULL,
    source_kind text NOT NULL,
    provenance_module text NULL,
    provenance_key text NULL,
    collection_id text NULL,
    tags text[] NOT NULL DEFAULT '{{}}',
    status text NOT NULL,
    status_detail text NULL,
    content_sha256 text NULL,
    size_bytes bigint NOT NULL,
    chunk_count integer NOT NULL,
    uploaded_by text NOT NULL,
    uploaded_at_ticks bigint NOT NULL,
    valid_from_ticks bigint NULL,
    valid_to_ticks bigint NULL,
    source_metadata jsonb NOT NULL DEFAULT '{{}}'::jsonb,
    chunk_hashes text[] NOT NULL DEFAULT '{{}}',
    deleted_at timestamptz NULL,
    PRIMARY KEY (scope, doc_id)
)"""

    /// The document table's indexes, including the partial unique index for
    /// programmatic provenance deduplication (`WHERE provenance_module IS NOT
    /// NULL AND deleted_at IS NULL`).
    let documentIndexes (o: PostgresKnowledgeCatalogOptions) : string list = [
        $"CREATE UNIQUE INDEX IF NOT EXISTS {o.DocumentTable}_provenance_uidx ON {o.DocumentTable} (scope, provenance_module, provenance_key) WHERE provenance_module IS NOT NULL AND deleted_at IS NULL"
        $"CREATE INDEX IF NOT EXISTS {o.DocumentTable}_content_sha256_idx ON {o.DocumentTable} (scope, content_sha256) WHERE content_sha256 IS NOT NULL AND deleted_at IS NULL"
        $"CREATE INDEX IF NOT EXISTS {o.DocumentTable}_file_name_idx ON {o.DocumentTable} (scope, file_name) WHERE deleted_at IS NULL"
        $"CREATE INDEX IF NOT EXISTS {o.DocumentTable}_tags_gin ON {o.DocumentTable} USING gin (tags) WHERE deleted_at IS NULL"
        $"CREATE INDEX IF NOT EXISTS {o.DocumentTable}_deleted_idx ON {o.DocumentTable} (scope, deleted_at) WHERE deleted_at IS NOT NULL"
    ]

    /// The immutable bitemporal version ledger table (replaces
    /// `knowledge/{docId}/versions.json`), carrying `as_of_ticks`,
    /// `valid_from_ticks`, `valid_to_ticks`, and `superseded_at_ticks`.
    let versionTable (o: PostgresKnowledgeCatalogOptions) : string =
        $"""CREATE TABLE IF NOT EXISTS {o.VersionTable} (
    scope text NOT NULL,
    doc_id text NOT NULL,
    version integer NOT NULL,
    file_name text NOT NULL,
    file_type text NOT NULL,
    size_bytes bigint NOT NULL,
    content_sha256 text NULL,
    raw_blob_path text NULL,
    chunk_count integer NOT NULL,
    created_by text NOT NULL,
    uploaded_at_ticks bigint NOT NULL,
    as_of_ticks bigint NOT NULL,
    valid_from_ticks bigint NULL,
    valid_to_ticks bigint NULL,
    superseded_at_ticks bigint NULL,
    PRIMARY KEY (scope, doc_id, version)
)"""

    /// The version ledger's `AsOf` history index.
    let versionIndexes (o: PostgresKnowledgeCatalogOptions) : string list = [
        $"CREATE INDEX IF NOT EXISTS {o.VersionTable}_asof_idx ON {o.VersionTable} (scope, doc_id, as_of_ticks DESC)"
    ]

    /// The indexed PostgreSQL narrative store table (`toolup_narratives`),
    /// turning `List`, `ListByTag`, `ReplaceLatest`, and stale-narrative
    /// discovery into indexed SQL queries.
    let narrativeTable (o: PostgresNarrativeStoreOptions) : string =
        $"""CREATE TABLE IF NOT EXISTS {o.TableName} (
    scope text NOT NULL,
    narrative_id uuid NOT NULL,
    module_id text NOT NULL,
    page_route text NULL,
    title text NOT NULL,
    subtitle text NULL,
    published_at_ticks bigint NOT NULL,
    tags text[] NOT NULL DEFAULT '{{}}',
    provenance_module text NULL,
    provenance_key text NULL,
    cited_fact_ids text[] NOT NULL DEFAULT '{{}}',
    document_json jsonb NOT NULL,
    PRIMARY KEY (scope, narrative_id)
)"""

    /// The narratives table's indexes: `(scope, published_at_ticks DESC)`
    /// B-tree, `(scope, provenance_module, provenance_key)` lookup,
    /// `ReplaceLatest` lookup, GIN `tags`, and GIN `cited_fact_ids`.
    let narrativeIndexes (o: PostgresNarrativeStoreOptions) : string list = [
        $"CREATE INDEX IF NOT EXISTS {o.TableName}_published_idx ON {o.TableName} (scope, published_at_ticks DESC, narrative_id DESC)"
        $"CREATE INDEX IF NOT EXISTS {o.TableName}_provenance_idx ON {o.TableName} (scope, provenance_module, provenance_key) WHERE provenance_module IS NOT NULL"
        $"CREATE INDEX IF NOT EXISTS {o.TableName}_replace_idx ON {o.TableName} (scope, module_id, page_route, subtitle)"
        $"CREATE INDEX IF NOT EXISTS {o.TableName}_tags_gin ON {o.TableName} USING gin (tags)"
        $"CREATE INDEX IF NOT EXISTS {o.TableName}_cited_facts_gin ON {o.TableName} USING gin (cited_fact_ids)"
    ]

/// The catalogue reads reconciliation runs.
[<RequireQualifiedAccess>]
module Probe =

    /// The installed pgvector version, or no row.
    [<Literal>]
    let ExtensionVersion =
        "SELECT extversion FROM pg_extension WHERE extname = 'vector'"

    /// Whether `@table` exists.
    [<Literal>]
    let TablePresent = "SELECT to_regclass(@table) IS NOT NULL"

    /// The declared type of column `@column` of `@table`, or no row.
    [<Literal>]
    let ColumnType =
        "SELECT format_type(a.atttypid, a.atttypmod) FROM pg_attribute a WHERE a.attrelid = to_regclass(@table) AND a.attname = @column AND a.attnum > 0 AND NOT a.attisdropped"

    /// The generation expression of column `@column` of `@table`, or no row.
    [<Literal>]
    let GeneratedExpression =
        "SELECT pg_get_expr(d.adbin, d.adrelid) FROM pg_attrdef d JOIN pg_attribute a ON a.attrelid = d.adrelid AND a.attnum = d.adnum WHERE d.adrelid = to_regclass(@table) AND a.attname = @column"

    /// Whether the fact table has the columns the citation join reads.
    [<Literal>]
    let FactColumns =
        "SELECT count(*) = 4 FROM pg_attribute WHERE attrelid = to_regclass(@table) AND attname IN ('scope', 'fact_id', 'disclosure', 'is_head') AND attnum > 0 AND NOT attisdropped"

    /// Whether index `@index` is present and valid. A failed `CONCURRENTLY`
    /// build leaves one that is present and invalid, which no read uses.
    [<Literal>]
    let IndexValid =
        "SELECT coalesce((SELECT i.indisvalid FROM pg_index i WHERE i.indexrelid = to_regclass(@index)), false)"

/// What reconciliation found, which the store's statements depend on.
type SchemaState = {
    /// The installed pgvector version.
    ExtensionVersion: string
    /// Whether `hnsw.iterative_scan` may be set (pgvector 0.8.0 on).
    IterativeScan: bool
    /// Whether the citation join reads the fact table: it exists and has the
    /// columns the join reads.
    FactsJoined: bool
    /// Whether the fact table's citation index is present and valid, so the
    /// join reads no heap page.
    FactsCovered: bool
}

/// The store's typed refusal: raised at construction when the schema cannot
/// be reconciled with the options, naming what is wrong and the remedy.
exception KnowledgeStoreException of message: string

let internal fail (message: string) = raise (KnowledgeStoreException message)

let private scalar (dataSource: NpgsqlDataSource) (sql: string) (bind: NpgsqlCommand -> unit) = async {
    use cmd = dataSource.CreateCommand sql
    bind cmd
    let! value = cmd.ExecuteScalarAsync() |> Async.AwaitTask

    return
        match value with
        | null -> None
        | v when v = box DBNull.Value -> None
        | v -> Some v
}

let private scalarSync (dataSource: NpgsqlDataSource) (sql: string) (bind: NpgsqlCommand -> unit) =
    use cmd = dataSource.CreateCommand sql
    bind cmd
    let value = cmd.ExecuteScalar()

    match value with
    | null -> None
    | v when v = box DBNull.Value -> None
    | v -> Some v

let private param (name: string) (value: obj) (cmd: NpgsqlCommand) =
    cmd.Parameters.AddWithValue(name, value) |> ignore

let private migrate (dataSource: NpgsqlDataSource) (o: KnowledgeStoreOptions) = async {
    use! conn = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
    use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

    let exec (sql: string) (bind: NpgsqlCommand -> unit) = async {
        use cmd = new NpgsqlCommand(sql, conn, tx)
        cmd.CommandTimeout <- 0
        bind cmd
        let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        return ()
    }

    let statement sql = async {
        try
            do! exec sql ignore
        with ex ->
            fail (
                sprintf
                    "[KnowledgeStore] Schema migration failed on `%s`: %s. Grant this role DDL rights (and the right to create the vector extension), or provision the schema out of band (the DDL is in the companion README) and compose with SchemaMode = VerifyOnly."
                    ((sql.Split '\n').[0])
                    ex.Message
            )
    }

    do! exec Ddl.MigrationLock (param "lock_key" ("toolup-kb:" + o.ChunkTable))
    do! statement Ddl.CreateExtension
    do! statement (Ddl.chunkTable o)

    for index in Ddl.chunkIndexes o do
        do! statement index

    do! statement (Ddl.citationTable o)
    do! tx.CommitAsync() |> Async.AwaitTask
}

/// Reconcile the schema with `o` and report what the store may rely on.
/// Raises `KnowledgeStoreException` when the extension is missing or too
/// old for the storage chosen, a table is missing under `VerifyOnly`, or an
/// existing table's embedding or keyword column disagrees with the options.
let reconcile (dataSource: NpgsqlDataSource) (o: KnowledgeStoreOptions) : Async<SchemaState> = async {
    try
        let! _ = scalar dataSource "SELECT 1" ignore
        ()
    with ex ->
        fail (
            sprintf
                "[KnowledgeStore] Cannot reach the configured PostgreSQL database: %s. Check the connection string, network reachability and credentials."
                ex.Message
        )

    match o.SchemaMode with
    | AutoMigrate -> do! migrate dataSource o
    | VerifyOnly ->
        for table in [ o.ChunkTable; o.CitationTable ] do
            let! present = scalar dataSource Probe.TablePresent (param "table" table)

            if present <> Some(box true) then
                fail (
                    sprintf
                        "[KnowledgeStore] Table '%s' does not exist and SchemaMode = VerifyOnly. Provision it with the DDL in the companion README, or compose with SchemaMode = AutoMigrate."
                        table
                )

    let! version = scalar dataSource Probe.ExtensionVersion ignore
    let version = version |> Option.map string

    match version with
    | None ->
        fail
            "[KnowledgeStore] The pgvector extension is not installed in this database. Install it (CREATE EXTENSION vector) or compose with SchemaMode = AutoMigrate and a role that may create it."
    | Some v when
        o.Storage = EmbeddingStorage.Halfvec
        && not (ExtensionVersion.atLeast ExtensionVersion.halfvecSince (Some v))
        ->
        fail (
            sprintf
                "[KnowledgeStore] pgvector %s has no halfvec type (it arrived in %O). Upgrade the extension, or compose with Storage = EmbeddingStorage.Vector."
                v
                ExtensionVersion.halfvecSince
        )
    | Some _ -> ()

    let typeOf (column: string) (sql: string) = async {
        let! value =
            scalar dataSource sql (fun cmd ->
                param "table" o.ChunkTable cmd
                param "column" column cmd)

        return value |> Option.map string
    }

    let expected = EmbeddingStorage.columnType o.Storage o.Dimensions
    let! embedding = typeOf "embedding" Probe.ColumnType

    if embedding <> Some expected then
        fail (
            sprintf
                "[KnowledgeStore] Table '%s' stores its embedding as %s; the options ask for %s. A table cannot change its embedding type or width in place: compose with options that match it, or name a new ChunkTable and re-index into it."
                o.ChunkTable
                (embedding |> Option.defaultValue "no column")
                expected
        )

    let! keyword = typeOf "tsv" Probe.GeneratedExpression
    let configured = $"'{o.TextSearchConfiguration}'::regconfig"

    if not (keyword |> Option.exists (fun e -> e.Contains configured)) then
        fail (
            sprintf
                "[KnowledgeStore] Table '%s' generates its keyword vector as %s; the options ask for the '%s' configuration. Compose with the configuration the table was created with, or name a new ChunkTable and re-index into it."
                o.ChunkTable
                (keyword |> Option.defaultValue "no generated column")
                o.TextSearchConfiguration
        )

    let! factsJoined, factsCovered =
        match o.FactsTable with
        | None -> async.Return(false, false)
        | Some facts -> async {
            let! columns = scalar dataSource Probe.FactColumns (param "table" facts)

            if columns <> Some(box true) then
                Diagnostics.Trace.TraceWarning(
                    sprintf
                        "[KnowledgeStore] Fact table '%s' is absent or lacks the disclosure and is_head columns: the citation join is off and every citation is judged by the disclosure gate alone. Compose the fact store over it first, or set FactsTable = None."
                        facts
                )

                return false, false
            else
                if o.SchemaMode = AutoMigrate then
                    use cmd = dataSource.CreateCommand(Ddl.factsCitationIndex facts)
                    cmd.CommandTimeout <- 0

                    try
                        let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                        ()
                    with ex ->
                        Diagnostics.Trace.TraceWarning(
                            sprintf
                                "[KnowledgeStore] Building the citation index on '%s' failed: %s. The join reads the heap for each cited fact until it is built (the DDL is in the companion README)."
                                facts
                                ex.Message
                        )

                let! valid = scalar dataSource Probe.IndexValid (param "index" (Ddl.factsCitationIndexName facts))
                let covered = valid = Some(box true)

                if not covered then
                    Diagnostics.Trace.TraceWarning(
                        sprintf
                            "[KnowledgeStore] Index '%s' is missing, or INVALID after a failed CONCURRENTLY build: the citation join reads a heap page for every cited fact. Build it with the DDL in the companion README (drop an invalid one first)."
                            (Ddl.factsCitationIndexName facts)
                    )

                return true, covered
          }

    return {
        ExtensionVersion = version |> Option.defaultValue ""
        IterativeScan = ExtensionVersion.atLeast ExtensionVersion.iterativeScanSince version
        FactsJoined = factsJoined
        FactsCovered = factsCovered
    }
}

/// Reconcile the ingestion queue table and its indexes with `o`.
let reconcileQueue (dataSource: NpgsqlDataSource) (o: PostgresIngestionQueueOptions) : Async<unit> = async {
    try
        let! _ = scalar dataSource "SELECT 1" ignore
        ()
    with ex ->
        fail (
            sprintf
                "[KnowledgeStore] Cannot reach the configured PostgreSQL database: %s. Check the connection string, network reachability and credentials."
                ex.Message
        )

    match o.SchemaMode with
    | AutoMigrate ->
        use! conn = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
        use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

        let exec (sql: string) (bind: NpgsqlCommand -> unit) = async {
            use cmd = new NpgsqlCommand(sql, conn, tx)
            cmd.CommandTimeout <- 0
            bind cmd
            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            return ()
        }

        let statement sql = async {
            try
                do! exec sql ignore
            with ex ->
                fail (
                    sprintf
                        "[KnowledgeStore] Queue schema migration failed on `%s`: %s. Grant this role DDL rights, or provision the schema out of band and compose with SchemaMode = VerifyOnly."
                        ((sql.Split '\n').[0])
                        ex.Message
                )
        }

        do! exec Ddl.MigrationLock (param "lock_key" ("toolup-kb-queue:" + o.TableName))
        do! statement (Ddl.ingestionQueueTable o)

        for index in Ddl.ingestionQueueIndexes o do
            do! statement index

        do! tx.CommitAsync() |> Async.AwaitTask
    | VerifyOnly ->
        let! present = scalar dataSource Probe.TablePresent (param "table" o.TableName)

        if present <> Some(box true) then
            fail (
                sprintf
                    "[KnowledgeStore] Table '%s' does not exist and SchemaMode = VerifyOnly. Provision it with the DDL, or compose with SchemaMode = AutoMigrate."
                    o.TableName
            )
}

/// Reconcile the embedding cache table, its index and the pgvector extension
/// with `o`. Returns the installed pgvector extension version.
let reconcileEmbeddingCache (dataSource: NpgsqlDataSource) (o: PostgresEmbeddingCacheOptions) : Async<string> = async {
    try
        let! _ = scalar dataSource "SELECT 1" ignore
        ()
    with ex ->
        fail (
            sprintf
                "[KnowledgeStore] Cannot reach the configured PostgreSQL database: %s. Check the connection string, network reachability and credentials."
                ex.Message
        )

    match o.SchemaMode with
    | AutoMigrate ->
        use! conn = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
        use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

        let exec (sql: string) (bind: NpgsqlCommand -> unit) = async {
            use cmd = new NpgsqlCommand(sql, conn, tx)
            cmd.CommandTimeout <- 0
            bind cmd
            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            return ()
        }

        let statement sql = async {
            try
                do! exec sql ignore
            with ex ->
                fail (
                    sprintf
                        "[KnowledgeStore] Embedding cache schema migration failed on `%s`: %s. Grant this role DDL rights (and the right to create the vector extension), or provision the schema out of band and compose with SchemaMode = VerifyOnly."
                        ((sql.Split '\n').[0])
                        ex.Message
                )
        }

        do! exec Ddl.MigrationLock (param "lock_key" ("toolup-embedding-cache:" + o.TableName))
        do! statement Ddl.CreateExtension
        do! statement (Ddl.embeddingCacheTable o)

        for index in Ddl.embeddingCacheIndexes o do
            do! statement index

        do! tx.CommitAsync() |> Async.AwaitTask
    | VerifyOnly ->
        let! present = scalar dataSource Probe.TablePresent (param "table" o.TableName)

        if present <> Some(box true) then
            fail (
                sprintf
                    "[KnowledgeStore] Table '%s' does not exist and SchemaMode = VerifyOnly. Provision it with the DDL, or compose with SchemaMode = AutoMigrate."
                    o.TableName
            )

    let! version = scalar dataSource Probe.ExtensionVersion ignore
    let version = version |> Option.map string

    match version with
    | None ->
        return
            fail
                "[KnowledgeStore] The pgvector extension is not installed in this database. Install it (CREATE EXTENSION vector) or compose with SchemaMode = AutoMigrate and a role that may create it."
    | Some v when
        o.Storage = EmbeddingStorage.Halfvec
        && not (ExtensionVersion.atLeast ExtensionVersion.halfvecSince (Some v))
        ->
        return
            fail (
                sprintf
                    "[KnowledgeStore] pgvector %s has no halfvec type (it arrived in %O). Upgrade the extension, or compose with Storage = EmbeddingStorage.Vector."
                    v
                    ExtensionVersion.halfvecSince
            )
    | Some v ->
        let! columnType =
            scalar dataSource Probe.ColumnType (fun cmd ->
                param "table" o.TableName cmd
                param "column" "embedding" cmd)

        let expected = Ddl.embeddingCacheColumnType o.Storage
        let actual = columnType |> Option.map string

        if actual <> Some expected then
            fail (
                sprintf
                    "[KnowledgeStore] Table '%s' stores its cached embedding as %s; the options ask for %s. Compose with options that match it, or name a new TableName."
                    o.TableName
                    (actual |> Option.defaultValue "no column")
                    expected
            )

        return v
}

let internal reconcileQueueSync (dataSource: NpgsqlDataSource) (o: PostgresIngestionQueueOptions) : unit =
    try
        scalarSync dataSource "SELECT 1" ignore |> ignore
    with ex ->
        fail (
            sprintf
                "[KnowledgeStore] Cannot reach the configured PostgreSQL database: %s. Check the connection string, network reachability and credentials."
                ex.Message
        )

    match o.SchemaMode with
    | AutoMigrate ->
        use conn = dataSource.OpenConnection()
        use tx = conn.BeginTransaction()

        let exec (sql: string) (bind: NpgsqlCommand -> unit) =
            use cmd = new NpgsqlCommand(sql, conn, tx)
            cmd.CommandTimeout <- 0
            bind cmd
            cmd.ExecuteNonQuery() |> ignore

        let statement sql =
            try
                exec sql ignore
            with ex ->
                fail (
                    sprintf
                        "[KnowledgeStore] Queue schema migration failed on `%s`: %s. Grant this role DDL rights, or provision the schema out of band and compose with SchemaMode = VerifyOnly."
                        ((sql.Split '\n').[0])
                        ex.Message
                )

        exec Ddl.MigrationLock (param "lock_key" ("toolup-kb-queue:" + o.TableName))
        statement (Ddl.ingestionQueueTable o)

        for index in Ddl.ingestionQueueIndexes o do
            statement index

        tx.Commit()
    | VerifyOnly ->
        let present = scalarSync dataSource Probe.TablePresent (param "table" o.TableName)

        if present <> Some(box true) then
            fail (
                sprintf
                    "[KnowledgeStore] Table '%s' does not exist and SchemaMode = VerifyOnly. Provision it with the DDL, or compose with SchemaMode = AutoMigrate."
                    o.TableName
            )

let internal reconcileEmbeddingCacheSync (dataSource: NpgsqlDataSource) (o: PostgresEmbeddingCacheOptions) : string =
    try
        scalarSync dataSource "SELECT 1" ignore |> ignore
    with ex ->
        fail (
            sprintf
                "[KnowledgeStore] Cannot reach the configured PostgreSQL database: %s. Check the connection string, network reachability and credentials."
                ex.Message
        )

    match o.SchemaMode with
    | AutoMigrate ->
        use conn = dataSource.OpenConnection()
        use tx = conn.BeginTransaction()

        let exec (sql: string) (bind: NpgsqlCommand -> unit) =
            use cmd = new NpgsqlCommand(sql, conn, tx)
            cmd.CommandTimeout <- 0
            bind cmd
            cmd.ExecuteNonQuery() |> ignore

        let statement sql =
            try
                exec sql ignore
            with ex ->
                fail (
                    sprintf
                        "[KnowledgeStore] Embedding cache schema migration failed on `%s`: %s. Grant this role DDL rights (and the right to create the vector extension), or provision the schema out of band and compose with SchemaMode = VerifyOnly."
                        ((sql.Split '\n').[0])
                        ex.Message
                )

        exec Ddl.MigrationLock (param "lock_key" ("toolup-embedding-cache:" + o.TableName))
        statement Ddl.CreateExtension
        statement (Ddl.embeddingCacheTable o)

        for index in Ddl.embeddingCacheIndexes o do
            statement index

        tx.Commit()
    | VerifyOnly ->
        let present = scalarSync dataSource Probe.TablePresent (param "table" o.TableName)

        if present <> Some(box true) then
            fail (
                sprintf
                    "[KnowledgeStore] Table '%s' does not exist and SchemaMode = VerifyOnly. Provision it with the DDL, or compose with SchemaMode = AutoMigrate."
                    o.TableName
            )

    let version =
        scalarSync dataSource Probe.ExtensionVersion ignore |> Option.map string

    match version with
    | None ->
        fail
            "[KnowledgeStore] The pgvector extension is not installed in this database. Install it (CREATE EXTENSION vector) or compose with SchemaMode = AutoMigrate and a role that may create it."
    | Some v when
        o.Storage = EmbeddingStorage.Halfvec
        && not (ExtensionVersion.atLeast ExtensionVersion.halfvecSince (Some v))
        ->
        fail (
            sprintf
                "[KnowledgeStore] pgvector %s has no halfvec type (it arrived in %O). Upgrade the extension, or compose with Storage = EmbeddingStorage.Vector."
                v
                ExtensionVersion.halfvecSince
        )
    | Some v ->
        let columnType =
            scalarSync dataSource Probe.ColumnType (fun cmd ->
                param "table" o.TableName cmd
                param "column" "embedding" cmd)

        let expected = Ddl.embeddingCacheColumnType o.Storage
        let actual = columnType |> Option.map string

        if actual <> Some expected then
            fail (
                sprintf
                    "[KnowledgeStore] Table '%s' stores its cached embedding as %s; the options ask for %s. Compose with options that match it, or name a new TableName."
                    o.TableName
                    (actual |> Option.defaultValue "no column")
                    expected
            )

        v

/// Reconcile the Knowledge Base document and version catalog tables and indexes
/// with `o`.
let reconcileCatalog (dataSource: NpgsqlDataSource) (o: PostgresKnowledgeCatalogOptions) : Async<unit> = async {
    try
        let! _ = scalar dataSource "SELECT 1" ignore
        ()
    with ex ->
        fail (
            sprintf
                "[KnowledgeStore] Cannot reach the configured PostgreSQL database: %s. Check the connection string, network reachability and credentials."
                ex.Message
        )

    match o.SchemaMode with
    | AutoMigrate ->
        use! conn = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
        use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

        let exec (sql: string) (bind: NpgsqlCommand -> unit) = async {
            use cmd = new NpgsqlCommand(sql, conn, tx)
            cmd.CommandTimeout <- 0
            bind cmd
            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            return ()
        }

        let statement sql = async {
            try
                do! exec sql ignore
            with ex ->
                fail (
                    sprintf
                        "[KnowledgeStore] Catalog schema migration failed on `%s`: %s. Grant this role DDL rights, or provision the schema out of band and compose with SchemaMode = VerifyOnly."
                        ((sql.Split '\n').[0])
                        ex.Message
                )
        }

        do! exec Ddl.MigrationLock (param "lock_key" ("toolup-kb-catalog:" + o.DocumentTable))
        do! statement (Ddl.documentTable o)

        for index in Ddl.documentIndexes o do
            do! statement index

        do! statement (Ddl.versionTable o)

        for index in Ddl.versionIndexes o do
            do! statement index

        do! tx.CommitAsync() |> Async.AwaitTask
    | VerifyOnly ->
        for table in [ o.DocumentTable; o.VersionTable ] do
            let! present = scalar dataSource Probe.TablePresent (param "table" table)

            if present <> Some(box true) then
                fail (
                    sprintf
                        "[KnowledgeStore] Table '%s' does not exist and SchemaMode = VerifyOnly. Provision it with the DDL, or compose with SchemaMode = AutoMigrate."
                        table
                )
}

/// Reconcile the narratives table and its indexes with `o`.
let reconcileNarratives (dataSource: NpgsqlDataSource) (o: PostgresNarrativeStoreOptions) : Async<unit> = async {
    try
        let! _ = scalar dataSource "SELECT 1" ignore
        ()
    with ex ->
        fail (
            sprintf
                "[KnowledgeStore] Cannot reach the configured PostgreSQL database: %s. Check the connection string, network reachability and credentials."
                ex.Message
        )

    match o.SchemaMode with
    | AutoMigrate ->
        use! conn = dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
        use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

        let exec (sql: string) (bind: NpgsqlCommand -> unit) = async {
            use cmd = new NpgsqlCommand(sql, conn, tx)
            cmd.CommandTimeout <- 0
            bind cmd
            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            return ()
        }

        let statement sql = async {
            try
                do! exec sql ignore
            with ex ->
                fail (
                    sprintf
                        "[KnowledgeStore] Narrative store schema migration failed on `%s`: %s. Grant this role DDL rights, or provision the schema out of band and compose with SchemaMode = VerifyOnly."
                        ((sql.Split '\n').[0])
                        ex.Message
                )
        }

        do! exec Ddl.MigrationLock (param "lock_key" ("toolup-narratives:" + o.TableName))
        do! statement (Ddl.narrativeTable o)

        for index in Ddl.narrativeIndexes o do
            do! statement index

        do! tx.CommitAsync() |> Async.AwaitTask
    | VerifyOnly ->
        let! present = scalar dataSource Probe.TablePresent (param "table" o.TableName)

        if present <> Some(box true) then
            fail (
                sprintf
                    "[KnowledgeStore] Table '%s' does not exist and SchemaMode = VerifyOnly. Provision it with the DDL, or compose with SchemaMode = AutoMigrate."
                    o.TableName
            )
}

let internal reconcileCatalogSync (dataSource: NpgsqlDataSource) (o: PostgresKnowledgeCatalogOptions) : unit =
    try
        scalarSync dataSource "SELECT 1" ignore |> ignore
    with ex ->
        fail (
            sprintf
                "[KnowledgeStore] Cannot reach the configured PostgreSQL database: %s. Check the connection string, network reachability and credentials."
                ex.Message
        )

    match o.SchemaMode with
    | AutoMigrate ->
        use conn = dataSource.OpenConnection()
        use tx = conn.BeginTransaction()

        let exec (sql: string) (bind: NpgsqlCommand -> unit) =
            use cmd = new NpgsqlCommand(sql, conn, tx)
            cmd.CommandTimeout <- 0
            bind cmd
            cmd.ExecuteNonQuery() |> ignore

        let statement sql =
            try
                exec sql ignore
            with ex ->
                fail (
                    sprintf
                        "[KnowledgeStore] Catalog schema migration failed on `%s`: %s. Grant this role DDL rights, or provision the schema out of band and compose with SchemaMode = VerifyOnly."
                        ((sql.Split '\n').[0])
                        ex.Message
                )

        exec Ddl.MigrationLock (param "lock_key" ("toolup-kb-catalog:" + o.DocumentTable))
        statement (Ddl.documentTable o)

        for index in Ddl.documentIndexes o do
            statement index

        statement (Ddl.versionTable o)

        for index in Ddl.versionIndexes o do
            statement index

        tx.Commit()
    | VerifyOnly ->
        for table in [ o.DocumentTable; o.VersionTable ] do
            let present = scalarSync dataSource Probe.TablePresent (param "table" table)

            if present <> Some(box true) then
                fail (
                    sprintf
                        "[KnowledgeStore] Table '%s' does not exist and SchemaMode = VerifyOnly. Provision it with the DDL, or compose with SchemaMode = AutoMigrate."
                        table
                )

let internal reconcileNarrativesSync (dataSource: NpgsqlDataSource) (o: PostgresNarrativeStoreOptions) : unit =
    try
        scalarSync dataSource "SELECT 1" ignore |> ignore
    with ex ->
        fail (
            sprintf
                "[KnowledgeStore] Cannot reach the configured PostgreSQL database: %s. Check the connection string, network reachability and credentials."
                ex.Message
        )

    match o.SchemaMode with
    | AutoMigrate ->
        use conn = dataSource.OpenConnection()
        use tx = conn.BeginTransaction()

        let exec (sql: string) (bind: NpgsqlCommand -> unit) =
            use cmd = new NpgsqlCommand(sql, conn, tx)
            cmd.CommandTimeout <- 0
            bind cmd
            cmd.ExecuteNonQuery() |> ignore

        let statement sql =
            try
                exec sql ignore
            with ex ->
                fail (
                    sprintf
                        "[KnowledgeStore] Narrative store schema migration failed on `%s`: %s. Grant this role DDL rights, or provision the schema out of band and compose with SchemaMode = VerifyOnly."
                        ((sql.Split '\n').[0])
                        ex.Message
                )

        exec Ddl.MigrationLock (param "lock_key" ("toolup-narratives:" + o.TableName))
        statement (Ddl.narrativeTable o)

        for index in Ddl.narrativeIndexes o do
            statement index

        tx.Commit()
    | VerifyOnly ->
        let present = scalarSync dataSource Probe.TablePresent (param "table" o.TableName)

        if present <> Some(box true) then
            fail (
                sprintf
                    "[KnowledgeStore] Table '%s' does not exist and SchemaMode = VerifyOnly. Provision it with the DDL, or compose with SchemaMode = AutoMigrate."
                    o.TableName
            )