// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform.Infra

open ToolUp.Platform

open System
open System.Text.Json
open ToolUp.Remoting.Json.SystemTextJson

// ─── BlobDatasetStore (the default IDatasetStore) ───────────────────────
//
// The default `IDatasetStore`, layered over `IDataObjectStore`: each dataset
// version is one data object (content blob = encoded rows; metadata sidecar =
// schema + row count + format). Content dedup and linear per-`(scope, id)`
// versioning are **inherited** from `IDataObjectStore` — a `Create` whose
// bytes match an existing version writes only the metadata sidecar; a new
// vintage is a new object version, prior versions untouched (GP 5). The store
// holds no per-call state (rule 4): any instance over the same
// `IDataObjectStore` serves any dataset.
//
// The row bytes are encoded through the composed `IDatasetCodec`. The default
// codec here is `JsonFrameDatasetCodec` — a BCL-only self-describing JSON
// frame (`Format = "toolup-frame-v1"`), so the default composition pulls in
// **no vendor Parquet dependency** (GP 1 / GP 13). A deployment that wants
// native-Parquet compute handoff composes a Parquet companion codec via
// `BlobDatasetStore.createWithCodec`.

/// BCL-only default dataset codec: a self-describing JSON frame over the
/// shared `FableConverters` STJ converter set (the same wire the SDK uses for
/// non-Remoting JSON). Zero vendor dependency. `Encode` / `Decode` are pure
/// with respect to their inputs (GP 12 rule 4).
type JsonFrameDatasetCodec() =
    static let jsonOptions = FableConverters.shared

    interface IDatasetCodec with
        member _.Format = "toolup-frame-v1"

        member _.Encode(schema: DatasetSchema, rows: DatasetRow list) : byte[] =
            // Frame = (schema, rows) tuple — the FableConverters set handles
            // tuples, so no dedicated (api-surface-polluting) frame record.
            JsonSerializer.SerializeToUtf8Bytes((schema, rows), jsonOptions)

        member _.Decode(content: byte[]) : Result<DatasetSchema * DatasetRow list, string> =
            try
                let schema, rows =
                    JsonSerializer.Deserialize<DatasetSchema * DatasetRow list>(content, jsonOptions)

                Ok(schema, rows)
            with ex ->
                Error ex.Message

/// Default blob-backed `IDatasetStore` over an `IDataObjectStore` and a
/// dataset codec. Construct via `BlobDatasetStore.create` (JSON-frame codec)
/// or `createWithCodec` (a Parquet companion codec).
type BlobDatasetStore(dataObjects: IDataObjectStore, codec: IDatasetCodec) =

    [<Literal>]
    static let DataType = "toolup.dataset"

    [<Literal>]
    static let SchemaKey = "dataset.schema"

    [<Literal>]
    static let RowCountKey = "dataset.rowCount"

    [<Literal>]
    static let FormatKey = "dataset.format"

    /// Cap on rows returned in a single page. On the whole-blob path it is
    /// the large-dataset guard; on the streamed path (ranged reads +
    /// streaming codec) it bounds the page's memory alongside the codec's
    /// chunk size.
    [<Literal>]
    static let MaxPageLimit = 10000

    static let jsonOptions = FableConverters.shared

    /// Reserved metadata keys the store owns; stripped from the user-facing
    /// `Metadata` on read.
    let isReservedKey (k: string) =
        k.StartsWith("dataset.", StringComparison.Ordinal)

    let buildMetadata (userMeta: Map<string, string>) (schema: DatasetSchema) (rowCount: int64) (format: string) =
        let schemaJson = JsonSerializer.Serialize(schema, jsonOptions)

        // The privacy-provenance label sidecar shares the
        // `dataset.` reserved prefix, so the reserved-key filter would strip
        // it. Preserve it explicitly: a producing executor propagates labels
        // by stamping this key into the metadata it hands `Create`, and the
        // store must carry it through rather than treat it as user noise.
        let carriedLabels = Map.tryFind DataProvenanceLabels.MetadataKey userMeta

        userMeta
        |> Map.filter (fun k _ -> not (isReservedKey k))
        |> Map.add SchemaKey schemaJson
        |> Map.add RowCountKey (string rowCount)
        |> Map.add FormatKey format
        |> fun m ->
            match carriedLabels with
            | Some json -> Map.add DataProvenanceLabels.MetadataKey json m
            | None -> m

    let mapDataObjectError (e: DataObjectError) : DatasetError =
        match e with
        | DataObjectError.NotFound -> DatasetError.NotFound
        | DataObjectError.VersionNotFound v -> DatasetError.VersionNotFound v
        | DataObjectError.DeleteForbidden -> DatasetError.DeleteForbidden
        | DataObjectError.PolicyMismatch _ -> DatasetError.StorageFailure "dataset versioning policy mismatch"
        | DataObjectError.StorageFailure m -> DatasetError.StorageFailure m

    /// Reconstruct a `DatasetVersion` from a data object's metadata sidecar
    /// (no content download).
    let toVersion (dobj: DataObject) : Result<DatasetVersion, DatasetError> =
        match Map.tryFind SchemaKey dobj.Metadata with
        | None -> Error(DatasetError.StorageFailure "dataset metadata is missing its schema sidecar")
        | Some schemaJson ->
            try
                let schema = JsonSerializer.Deserialize<DatasetSchema>(schemaJson, jsonOptions)

                let rowCount =
                    match Map.tryFind RowCountKey dobj.Metadata with
                    | Some s ->
                        match Int64.TryParse s with
                        | true, n -> n
                        | _ -> 0L
                    | None -> 0L

                let format = Map.tryFind FormatKey dobj.Metadata |> Option.defaultValue codec.Format

                let userMeta = dobj.Metadata |> Map.filter (fun k _ -> not (isReservedKey k))

                Ok {
                    DatasetId = dobj.ObjectId
                    Version = dobj.Version
                    ScopeId = dobj.ScopeId
                    Schema = schema
                    RowCount = rowCount
                    Format = format
                    ContentHash = dobj.ContentHash
                    CreatedAt = DateTimeOffset(DateTime.SpecifyKind(dobj.CreatedAt, DateTimeKind.Utc))
                    CreatedBy = dobj.CreatedBy
                    Metadata = userMeta
                    // Surface the carried privacy-provenance labels
                    // (read from the full stored metadata, which still holds the
                    // reserved sidecar; `[]` for an unlabelled version).
                    Labels = DataProvenanceLabels.readFrom dobj.Metadata
                }
            with ex ->
                Error(DatasetError.StorageFailure $"dataset schema sidecar is unreadable: {ex.Message}")

    /// Find one version's metadata via `ListVersions` (no content download).
    /// Distinguishes `NotFound` (no versions at all) from `VersionNotFound`.
    let findVersion (scopeId: string) (datasetId: string) (version: int) : Async<Result<DataObject, DatasetError>> = async {
        let! versions = dataObjects.ListVersions(scopeId, datasetId)

        match versions |> List.tryFind (fun d -> d.Version = version) with
        | Some dobj -> return Ok dobj
        | None when List.isEmpty versions -> return Error DatasetError.NotFound
        | None -> return Error(DatasetError.VersionNotFound version)
    }

    let save
        (scopeId: string)
        (datasetId: string)
        (content: byte[])
        (schema: DatasetSchema)
        (rowCount: int64)
        (format: string)
        (createdBy: string)
        (metadata: Map<string, string>)
        (policy: VersioningPolicy)
        : Async<Result<DatasetVersion, DatasetError>> =
        async {
            let meta = buildMetadata metadata schema rowCount format

            match! dataObjects.Save(scopeId, datasetId, content, DataType, createdBy, meta, policy) with
            | Ok dobj -> return toVersion dobj
            | Error e -> return Error(mapDataObjectError e)
        }

    /// v1 whole-blob page: download the version's content blob (one
    /// content-addressed read), decode it through the composed codec, then
    /// filter + page in memory. Correct for every codec; capped by
    /// `MaxPageLimit`. The streaming path below falls back here whenever
    /// ranged reads are unavailable or refused.
    let readPageWholeBlob
        (scopeId: string)
        (dobj: DataObject)
        (query: DatasetPageQuery)
        : Async<Result<DatasetPage, DatasetError>> =
        async {
            match! dataObjects.GetContent(scopeId, dobj.ContentHash) with
            | Error e -> return Error(mapDataObjectError e)
            | Ok bytes ->
                match codec.Decode bytes with
                | Error reason -> return Error(DatasetError.StorageFailure reason)
                | Ok(schema, rows) -> return DatasetRows.page schema MaxPageLimit query rows
        }

    /// A byte-window reader over one content blob, its failures as text: the
    /// accessor a ranged codec decodes through.
    let rangeReader (ranged: IContentRangeReader) (scopeId: string) (contentHash: string) =
        fun (offset: int64) (length: int) -> async {
            let! result = ranged.ReadContentRange(scopeId, contentHash, offset, length)

            return
                result
                |> Result.mapError (fun e ->
                    match e with
                    | DataObjectError.StorageFailure m -> m
                    | other -> $"%A{other}")
        }

    /// Streamed page over bounded ranged reads: pull codec-sized chunks, filter + collect the
    /// requested window, and never hold more than one chunk plus one page
    /// in memory. Filtered queries still scan every chunk (`TotalRows` is
    /// the exact filtered count, matching the whole-blob path) — bounded
    /// memory, full-scan I/O; unfiltered queries stop as soon as the page
    /// fills, taking `TotalRows` from the version's row-count sidecar.
    /// Returns `None` when the ranged-read infrastructure is unavailable at
    /// runtime — the size probe or a chunk decode failed (e.g. the
    /// encryption decorator's honest refusal of mid-blob ciphertext
    /// ranges) — signalling the caller to fall back to the whole-blob path.
    /// Store-level semantic errors (a filter that does not fit the schema)
    /// surface directly: they carry no I/O dependence and would reproduce
    /// identically whole-blob.
    let readPageStreamed
        (ranged: IContentRangeReader)
        (streaming: IStreamingDatasetCodec)
        (scopeId: string)
        (dobj: DataObject)
        (query: DatasetPageQuery)
        : Async<Result<DatasetPage, DatasetError> option> =
        async {
            let effLimit = min query.Limit MaxPageLimit
            let noFilters = List.isEmpty query.Filters

            // The sidecar row count enables the unfiltered early exit; when
            // it is unreadable (a foreign writer), stream to EOF instead —
            // exact, just not early.
            let sidecarRowCount =
                Map.tryFind RowCountKey dobj.Metadata
                |> Option.bind (fun s ->
                    match Int64.TryParse s with
                    | true, n -> Some n
                    | _ -> None)

            match! ranged.GetContentSize(scopeId, dobj.ContentHash) with
            | Error _ -> return None // no ranged infrastructure — whole-blob fallback
            | Ok size ->
                let readRange = rangeReader ranged scopeId dobj.ContentHash

                let rec loop (cursor: string option) (matched: int64) (collected: int) (pageRev: DatasetRow list) = async {
                    match! streaming.DecodeChunk(readRange, size, cursor) with
                    | Error _ -> return None // refused / malformed — whole-blob fallback
                    | Ok(schema, rows, next) ->
                        match DatasetRows.applyFilters schema query.Filters rows with
                        | Error reason -> return Some(Error(DatasetError.SchemaMismatch reason))
                        | Ok passing ->
                            let mutable m = matched
                            let mutable c = collected
                            let mutable acc = pageRev

                            for r in passing do
                                if m >= query.Offset && c < effLimit then
                                    acc <- r :: acc
                                    c <- c + 1

                                m <- m + 1L

                            let page (totalRows: int64) = {
                                Schema = schema
                                Rows = List.rev acc
                                Offset = query.Offset
                                TotalRows = totalRows
                            }

                            match next with
                            | None -> return Some(Ok(page m)) // EOF — m is the exact matched total
                            | Some _ when noFilters && c >= effLimit && Option.isSome sidecarRowCount ->
                                // Unfiltered page full: every row matches, so
                                // the sidecar count is the total — stop reading.
                                return Some(Ok(page sidecarRowCount.Value))
                            | Some _ -> return! loop next m c acc
                }

                return! loop None 0L 0 []
        }

    /// Column read over bounded ranged reads of the columns' own bytes.
    /// `None` when the ranged infrastructure or the codec's column decode is
    /// unavailable at runtime, signalling the whole-decode fallback.
    let readColumnsRanged
        (ranged: IContentRangeReader)
        (columnar: IColumnarDatasetCodec)
        (scopeId: string)
        (dobj: DataObject)
        (names: string list)
        (offset: int64)
        (count: int)
        : Async<DatasetColumns option> =
        async {
            match! ranged.GetContentSize(scopeId, dobj.ContentHash) with
            | Error _ -> return None
            | Ok size ->
                match!
                    columnar.DecodeColumns(rangeReader ranged scopeId dobj.ContentHash, size, names, offset, count)
                with
                | Error _ -> return None
                | Ok columns ->
                    return
                        Some {
                            Columns = columns
                            Offset = offset
                            RowCount =
                                match columns with
                                | first :: _ -> first.Present.Length
                                | [] -> 0
                            ContentHash = Some dobj.ContentHash
                        }
        }

    /// Column read by decoding the whole version and projecting: correct for
    /// every codec.
    let readColumnsWhole
        (scopeId: string)
        (dobj: DataObject)
        (names: string list)
        (offset: int64)
        (count: int)
        : Async<Result<DatasetColumns, DatasetError>> =
        async {
            match! dataObjects.GetContent(scopeId, dobj.ContentHash) with
            | Error e -> return Error(mapDataObjectError e)
            | Ok bytes ->
                match codec.Decode bytes with
                | Error reason -> return Error(DatasetError.StorageFailure reason)
                | Ok(schema, rows) ->
                    // The decoded schema is the one `ReadPage` answers with, so
                    // the columns are found in it by name.
                    match names |> List.map (fun n -> DatasetSchema.indexOf n schema) with
                    | indices when List.forall Option.isSome indices ->
                        let indices = List.choose id indices

                        return Ok(DatasetColumnRead.project schema indices offset count (Some dobj.ContentHash) rows)
                    | _ ->
                        return
                            Error(
                                DatasetError.StorageFailure
                                    "the content does not hold every column its schema sidecar names"
                            )
        }

    interface IDatasetStore with
        member _.Create(scopeId, datasetId, schema, rows, createdBy, metadata, policy) = async {
            // Schema-mismatch rejection: every row must fit the schema.
            let firstBad =
                rows
                |> List.tryPick (fun r ->
                    match DatasetSchema.validateRow schema r with
                    | Ok() -> None
                    | Error e -> Some e)

            match firstBad with
            | Some reason -> return Error(DatasetError.SchemaMismatch reason)
            | None ->
                let content = codec.Encode(schema, rows)
                let rowCount = int64 (List.length rows)
                return! save scopeId datasetId content schema rowCount codec.Format createdBy metadata policy
        }

        member _.CreateFromContent(scopeId, datasetId, schema, content, format, rowCount, createdBy, metadata, policy) =
            // Pre-encoded bytes (e.g. an upstream Parquet file): store verbatim
            // in the declared `format`; no re-encode, no row validation (the
            // bytes are opaque to the store until a matching codec reads them).
            save scopeId datasetId content schema rowCount format createdBy metadata policy

        member _.GetVersion(scopeId, datasetId, version) = async {
            match! findVersion scopeId datasetId version with
            | Ok dobj -> return toVersion dobj
            | Error e -> return Error e
        }

        member _.GetLatest(scopeId, datasetId) = async {
            let! versions = dataObjects.ListVersions(scopeId, datasetId)

            match versions |> List.sortByDescending (fun d -> d.Version) with
            | latest :: _ -> return toVersion latest
            | [] -> return Error DatasetError.NotFound
        }

        member _.ListVersions(scopeId, datasetId) = async {
            let! versions = dataObjects.ListVersions(scopeId, datasetId)

            return
                versions
                |> List.sortBy (fun d -> d.Version)
                |> List.choose (fun d ->
                    match toVersion d with
                    | Ok v -> Some v
                    | Error _ -> None)
        }

        member _.ReadPage(scopeId, datasetId, version, query) = async {
            if query.Offset < 0L then
                return Error(DatasetError.InvalidPage "offset must be non-negative")
            elif query.Limit <= 0 then
                return Error(DatasetError.InvalidPage "limit must be positive")
            else
                match! findVersion scopeId datasetId version with
                | Error e -> return Error e
                | Ok dobj ->
                    let storedFormat =
                        Map.tryFind FormatKey dobj.Metadata |> Option.defaultValue codec.Format

                    if storedFormat <> codec.Format then
                        return Error(DatasetError.UnreadableFormat storedFormat)
                    else
                        // Streaming fast path: taken only
                        // when BOTH the data-object store serves bounded
                        // content ranges AND the composed codec decodes
                        // incrementally. Absent either — the default
                        // JSON-frame composition, or a backing storage that
                        // refuses ranges (the encryption decorator) — the
                        // whole-blob v1 path runs unchanged.
                        match box dataObjects, box codec with
                        | (:? IContentRangeReader as ranged), (:? IStreamingDatasetCodec as streaming) ->
                            match! readPageStreamed ranged streaming scopeId dobj query with
                            | Some result -> return result
                            | None -> return! readPageWholeBlob scopeId dobj query
                        | _ -> return! readPageWholeBlob scopeId dobj query
        }

        member _.ReadColumns(scopeId, datasetId, version, query) = async {
            match! findVersion scopeId datasetId version with
            | Error e -> return Error e
            | Ok dobj ->
                match toVersion dobj with
                | Error e -> return Error e
                | Ok v when v.Format <> codec.Format -> return Error(DatasetError.UnreadableFormat v.Format)
                | Ok v ->
                    match DatasetColumnRead.resolve v.Schema query with
                    | Error e -> return Error e
                    | Ok indices ->
                        match DatasetColumnRead.window v.RowCount indices.Length query with
                        | Error e -> return Error e
                        | Ok(offset, count) ->
                            // Columnar fast path: taken only when the data-object
                            // store serves content ranges AND the codec decodes
                            // single columns; otherwise, or when either refuses
                            // at runtime, decode whole and project.
                            let names = indices |> List.map (fun i -> (List.item i v.Schema.Columns).Name)

                            let whole () =
                                readColumnsWhole scopeId dobj names offset count

                            match box dataObjects, box codec with
                            | (:? IContentRangeReader as ranged), (:? IColumnarDatasetCodec as columnar) ->
                                match! readColumnsRanged ranged columnar scopeId dobj names offset count with
                                | Some columns -> return Ok columns
                                | None -> return! whole ()
                            | _ -> return! whole ()
        }

        member _.GetContentRef(scopeId, datasetId, version) = async {
            match! findVersion scopeId datasetId version with
            | Error e -> return Error e
            | Ok dobj ->
                match toVersion dobj with
                | Error e -> return Error e
                | Ok v ->
                    return
                        Ok {
                            ScopeId = scopeId
                            DatasetId = datasetId
                            Version = version
                            ContentHash = dobj.ContentHash
                            Format = v.Format
                            RowCount = v.RowCount
                        }
        }

        member _.Delete(scopeId, datasetId) = async {
            match! dataObjects.Delete(scopeId, datasetId) with
            | Ok() -> return Ok()
            | Error e -> return Error(mapDataObjectError e)
        }

module BlobDatasetStore =
    /// The default blob-backed dataset store with the BCL-only JSON-frame
    /// codec (no vendor dependency).
    let create (dataObjects: IDataObjectStore) : IDatasetStore =
        BlobDatasetStore(dataObjects, JsonFrameDatasetCodec()) :> IDatasetStore

    /// A blob-backed dataset store with an explicit codec (e.g. a Parquet
    /// companion codec for native compute handoff).
    let createWithCodec (dataObjects: IDataObjectStore) (codec: IDatasetCodec) : IDatasetStore =
        BlobDatasetStore(dataObjects, codec) :> IDatasetStore

/// Reads over any `IDatasetStore`.
[<RequireQualifiedAccess>]
module DatasetStore =
    /// The window `readAll` pages in. A store may cap `Limit` below it; the
    /// loop pages until the store's own total, so a smaller cap only adds
    /// round trips.
    [<Literal>]
    let PageSize = 1000

    /// Read every row of a vintage, paging in fixed windows until the
    /// store's `TotalRows` is reached (or a page comes back empty). Returns
    /// the schema the last page carried and the rows in store order; the
    /// first failing page's `DatasetError` is returned as it stands.
    let readAll
        (store: IDatasetStore)
        (scopeId: string)
        (datasetId: string)
        (version: int)
        : Async<Result<DatasetSchema * DatasetRow list, DatasetError>> =
        let rec loop (offset: int64) (pages: DatasetRow list list) = async {
            let query: DatasetPageQuery = {
                Offset = offset
                Limit = PageSize
                Filters = []
            }

            match! store.ReadPage(scopeId, datasetId, version, query) with
            | Error e -> return Error e
            | Ok page ->
                let pages = page.Rows :: pages
                let read = offset + int64 (List.length page.Rows)

                if List.isEmpty page.Rows || read >= page.TotalRows then
                    return Ok(page.Schema, pages |> List.rev |> List.concat)
                else
                    return! loop read pages
        }

        loop 0L []