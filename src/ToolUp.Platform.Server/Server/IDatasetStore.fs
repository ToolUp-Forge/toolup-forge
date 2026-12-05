// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform.Infra

open ToolUp.Platform

open System

// ─── IDatasetStore ──────────────────────────────────────────────────────
//
// Server-side seam for **immutable, versioned, rectangular typed datasets**.
// A dataset version ("vintage") is the addressable unit downstream work pins
// to. The store rides `IDataObjectStore` for content storage — so blob dedup
// (identical bytes across versions share one content blob) and linear
// per-`(scope, dataset)` versioning are **inherited**, not reimplemented.
//
// **The wire encoding is a pluggable seam, not a hard Parquet dependency
// (GP 1).** The plan fixes Parquet as the production wire format for compute
// handoff (D7), but a Parquet SDK is a heavyweight vendor dependency that may
// not sit in `ToolUp.Platform.*` core (GP 1 — vendor deps live in
// companions). So dataset content is encoded through `IDatasetCodec`: the
// default composition ships the BCL-only `JsonFrameDatasetCodec`
// (`Format = "toolup-frame-v1"`, zero vendor dependency), and a Parquet
// companion registers a `ParquetDatasetCodec` (`Format = "parquet"`) when a
// deployment wants native-Parquet handoff to Python / R fit workers. The
// dataset store, its contract pack, and every consumer are codec-agnostic;
// swapping the codec swaps the wire format with no interface change. This is
// the same shape the SDK uses everywhere (`IBlobStorage` + cloud companions,
// `ITimeSeriesStore` + Timescale) and it satisfies the plan's design-risk
// mitigation (risk #1): a second codec is the cheap "second implementation"
// that proves the seam.
//
// **Six portability rules (GP 12).**
// 1. *Identity by value* — `scopeId` / `datasetId` are strings, versions are
//    ints, schema + rows + pages are records/DUs; a `DatasetContentRef` is a
//    value (scope + id + version + hash + format), not a live blob handle.
// 2. *Async at every boundary* — every method returns `Async<_>`.
// 3. *Behaviour as data* — a page's filters + ordering are the
//    `DatasetPageQuery` record (op + literal), never a caller callback;
//    failures are `DatasetError` data.
// 4. *Stateless between calls* — every call carries its full scope + id +
//    version; the store caches nothing across calls (it derives everything
//    from `IDataObjectStore`, which is itself restart-survivable).
// 5. *No cross-shard ordering* — versions are linear only within one
//    `(scopeId, datasetId)` shard; no ordering promised across datasets or
//    scopes. Row order within a version is the stored insertion order
//    (stable → paging is deterministic), never promised across versions.
// 6. *Precision at the lower bound* — timestamps are `DateTimeOffset`; a
//    codec coarser than its inputs documents that in its companion README.
//    `Int` cells are `int64`; a narrower backend documents any narrowing.
//
// **Two reads, one row-shaped and one column-shaped.** `ReadPage` answers
// typed rows; `ReadColumns` answers a vintage's named columns as typed
// arrays with a validity mask, for a consumer that touches a few columns of
// a wide vintage (a cross-tab over four of a survey's thousand variables).
// A codec that can decode single columns from bounded ranged reads
// (`IColumnarDatasetCodec`) lets the store fetch only the bytes those
// columns occupy; every other codec answers the same block by decoding the
// whole version and projecting it, so every store is correct and only a
// columnar codec is fast.

/// Which columns a column read names: one column by its name, or every
/// column carrying a role (in schema order).
[<RequireQualifiedAccess>]
type DatasetColumnSelector =
    | Named of name: string
    | WithRole of role: DatasetColumnRole

/// A window of rows in stored insertion order: `Count` rows from `Offset`.
/// A window that runs past the last row is clipped there.
type DatasetRowRange = { Offset: int64; Count: int }

/// A column read: the columns, in the order the answer carries them (a column
/// two selectors both name is answered once, at its first position), and an
/// optional row window (`None` reads every row).
type DatasetColumnQuery = {
    Columns: DatasetColumnSelector list
    Rows: DatasetRowRange option
}

/// One column's values as a typed array. The slot of an absent row holds the
/// type's default (`0`, `false`, `""`, `DateTimeOffset.MinValue`); read the
/// column's `Present` mask before the value. `Decimal` holds canonical
/// decimal text, as `DatasetValue.Decimal` does.
[<RequireQualifiedAccess>]
type DatasetColumnValues =
    | Float of float[]
    | Int of int64[]
    | Bool of bool[]
    | Text of string[]
    | Timestamp of DateTimeOffset[]
    | Categorical of string[]
    | Decimal of digits: string[]

/// One column of a column read: its declared column, its values, and its
/// validity mask (`true` where the row is present), positionally aligned.
type DatasetColumnData = {
    Column: DatasetColumn
    Values: DatasetColumnValues
    Present: bool[]
}

/// The answer to a column read: one entry per requested column, each
/// `RowCount` long, covering the rows from `Offset`. `ContentHash` is the
/// version's content hash, so a consumer can key what it derives from the
/// block; `None` for a read with no stored content (a virtual binding).
type DatasetColumns = {
    Columns: DatasetColumnData list
    Offset: int64
    RowCount: int
    ContentHash: string option
}

/// Building and reading column blocks. The validation every `ReadColumns`
/// implementer applies, and the projection a store without a columnar codec
/// answers with, live here so every implementer refuses and answers alike.
[<RequireQualifiedAccess>]
module DatasetColumnRead =

    /// The most cells (rows times columns) one column read answers. A wider
    /// read is refused naming the cap; read it in row windows instead.
    [<Literal>]
    let MaxCells = 10_000_000L

    /// The schema indices a query names, in answer order, each once.
    /// `SchemaMismatch` naming the column and the available set for an
    /// unknown name, or naming the role for a role no column carries;
    /// `InvalidPage` for an empty selector list or a malformed row window.
    let resolve (schema: DatasetSchema) (query: DatasetColumnQuery) : Result<int list, DatasetError> =
        let available () =
            schema.Columns |> List.map _.Name |> String.concat ", "

        let selected (selector: DatasetColumnSelector) =
            match selector with
            | DatasetColumnSelector.Named name ->
                match DatasetSchema.indexOf name schema with
                | Some i -> Ok [ i ]
                | None ->
                    Error(
                        DatasetError.SchemaMismatch $"column '{name}' is not in the schema; available: {available ()}"
                    )
            | DatasetColumnSelector.WithRole role ->
                match
                    schema.Columns
                    |> List.indexed
                    |> List.filter (fun (_, c) -> c.Role = role)
                    |> List.map fst
                with
                | [] -> Error(DatasetError.SchemaMismatch $"no column carries the role {DatasetColumnRole.name role}")
                | indices -> Ok indices

        match query.Rows with
        | Some r when r.Offset < 0L -> Error(DatasetError.InvalidPage "row offset must be non-negative")
        | Some r when r.Count <= 0 -> Error(DatasetError.InvalidPage "row count must be positive")
        | _ when List.isEmpty query.Columns -> Error(DatasetError.InvalidPage "a column read names at least one column")
        | _ ->
            let rec gather (acc: int list) (selectors: DatasetColumnSelector list) =
                match selectors with
                | [] -> Ok(acc |> List.rev |> List.distinct)
                | s :: rest ->
                    match selected s with
                    | Error e -> Error e
                    | Ok indices -> gather (List.rev indices @ acc) rest

            gather [] query.Columns

    /// The row window a query reads over a version of `rowCount` rows: the
    /// first row and the most rows to read. `InvalidPage` naming the cap when
    /// the window times `columnCount` exceeds `MaxCells`.
    let window (rowCount: int64) (columnCount: int) (query: DatasetColumnQuery) : Result<int64 * int, DatasetError> =
        let offset, requested =
            match query.Rows with
            | Some r -> r.Offset, int64 r.Count
            | None -> 0L, Int64.MaxValue

        let rows = max 0L (min requested (rowCount - offset))
        let cells = rows * int64 columnCount

        if cells > MaxCells then
            Error(
                DatasetError.InvalidPage
                    $"the read asks for {cells} cells ({rows} rows by {columnCount} columns); the cap is {MaxCells}"
            )
        else
            Ok(offset, int (min requested (int64 Int32.MaxValue)))

    /// One column's block from its decoded cells. A cell is assumed to fit the
    /// column (the store validated it at `Create`, the codec at decode); one
    /// that does not reads as absent.
    let ofCells (column: DatasetColumn) (cells: DatasetValue[]) : DatasetColumnData =
        let typed (pick: DatasetValue -> 'T option) (absent: 'T) =
            cells |> Array.map (pick >> Option.defaultValue absent)

        let present =
            cells
            |> Array.map (fun c ->
                match c with
                | DatasetValue.Null -> false
                | c -> DatasetValue.dtypeOf c = Some column.DType)

        let values =
            match column.DType with
            | DatasetDType.Float ->
                DatasetColumnValues.Float(
                    typed
                        (function
                        | DatasetValue.Float v -> Some v
                        | _ -> None)
                        0.0
                )
            | DatasetDType.Int ->
                DatasetColumnValues.Int(
                    typed
                        (function
                        | DatasetValue.Int v -> Some v
                        | _ -> None)
                        0L
                )
            | DatasetDType.Bool ->
                DatasetColumnValues.Bool(
                    typed
                        (function
                        | DatasetValue.Bool v -> Some v
                        | _ -> None)
                        false
                )
            | DatasetDType.Text ->
                DatasetColumnValues.Text(
                    typed
                        (function
                        | DatasetValue.Text v -> Some v
                        | _ -> None)
                        ""
                )
            | DatasetDType.Timestamp ->
                DatasetColumnValues.Timestamp(
                    typed
                        (function
                        | DatasetValue.Timestamp v -> Some v
                        | _ -> None)
                        DateTimeOffset.MinValue
                )
            | DatasetDType.Categorical ->
                DatasetColumnValues.Categorical(
                    typed
                        (function
                        | DatasetValue.Categorical v -> Some v
                        | _ -> None)
                        ""
                )
            | DatasetDType.Decimal ->
                DatasetColumnValues.Decimal(
                    typed
                        (function
                        | DatasetValue.Decimal v -> Some v
                        | _ -> None)
                        ""
                )

        {
            Column = column
            Values = values
            Present = present
        }

    /// Row `i` of a column block as the cell `ReadPage` answers for it.
    let cell (data: DatasetColumnData) (i: int) : DatasetValue =
        if not data.Present[i] then
            DatasetValue.Null
        else
            match data.Values with
            | DatasetColumnValues.Float a -> DatasetValue.Float a[i]
            | DatasetColumnValues.Int a -> DatasetValue.Int a[i]
            | DatasetColumnValues.Bool a -> DatasetValue.Bool a[i]
            | DatasetColumnValues.Text a -> DatasetValue.Text a[i]
            | DatasetColumnValues.Timestamp a -> DatasetValue.Timestamp a[i]
            | DatasetColumnValues.Categorical a -> DatasetValue.Categorical a[i]
            | DatasetColumnValues.Decimal a -> DatasetValue.Decimal a[i]

    /// The whole-decode answer: project the columns at `indices` out of a
    /// version's decoded rows, over the window `offset` / `count`.
    let project
        (schema: DatasetSchema)
        (indices: int list)
        (offset: int64)
        (count: int)
        (contentHash: string option)
        (rows: DatasetRow list)
        : DatasetColumns =
        let window =
            let all = Array.ofList rows
            let start = int (min offset (int64 all.Length))
            Array.sub all start (min count (all.Length - start))

        {
            Columns =
                indices
                |> List.map (fun i ->
                    ofCells (List.item i schema.Columns) (window |> Array.map (fun r -> List.item i r.Cells)))
            Offset = offset
            RowCount = window.Length
            ContentHash = contentHash
        }

/// Row filtering and paging shared by the stored and the virtual read paths,
/// so a filtered page reads the same over either.
module internal DatasetRows =

    /// Whether a comparison `sign` satisfies a filter op. `Null`-literal
    /// equality is handled before this is reached.
    let private opHolds (op: DatasetFilterOp) (sign: int) : bool =
        match op with
        | DatasetFilterOp.Eq -> sign = 0
        | DatasetFilterOp.Ne -> sign <> 0
        | DatasetFilterOp.Lt -> sign < 0
        | DatasetFilterOp.Lte -> sign <= 0
        | DatasetFilterOp.Gt -> sign > 0
        | DatasetFilterOp.Gte -> sign >= 0

    /// Validate the filters against the schema, then apply them (AND-combined)
    /// preserving row order. `Error` on a filter whose column is absent or
    /// whose literal dtype does not match its column.
    let applyFilters
        (schema: DatasetSchema)
        (filters: DatasetFilter list)
        (rows: DatasetRow list)
        : Result<DatasetRow list, string> =
        let resolved =
            filters
            |> List.map (fun f ->
                match DatasetSchema.indexOf f.Column schema with
                | None -> Error $"filter column '{f.Column}' is not in the schema"
                | Some idx ->
                    let col = List.item idx schema.Columns

                    match f.Value with
                    | DatasetValue.Null -> Ok(idx, f.Op, f.Value)
                    | _ when DatasetValue.dtypeOf f.Value = Some col.DType -> Ok(idx, f.Op, f.Value)
                    | _ -> Error $"filter literal for column '{f.Column}' does not match its dtype")

        match
            resolved
            |> List.tryPick (fun r ->
                match r with
                | Error e -> Some e
                | Ok _ -> None)
        with
        | Some reason -> Error reason
        | None ->
            let preds =
                resolved
                |> List.choose (fun r ->
                    match r with
                    | Ok v -> Some v
                    | Error _ -> None)

            let rowPasses (row: DatasetRow) =
                preds
                |> List.forall (fun (idx, op, literal) ->
                    let cell = List.item idx row.Cells

                    match op, literal with
                    | DatasetFilterOp.Eq, DatasetValue.Null -> cell = DatasetValue.Null
                    | DatasetFilterOp.Ne, DatasetValue.Null -> cell <> DatasetValue.Null
                    | _ ->
                        match DatasetValue.compare cell literal with
                        | Some sign -> opHolds op sign
                        | None -> false)

            Ok(rows |> List.filter rowPasses)

    /// Filter, then page, a version's whole row set: the in-memory page every
    /// whole-decode read answers. `SchemaMismatch` on a filter that does not
    /// fit the schema.
    let page
        (schema: DatasetSchema)
        (maxLimit: int)
        (query: DatasetPageQuery)
        (rows: DatasetRow list)
        : Result<DatasetPage, DatasetError> =
        match applyFilters schema query.Filters rows with
        | Error reason -> Error(DatasetError.SchemaMismatch reason)
        | Ok filtered ->
            let count = List.length filtered

            let skipN =
                if query.Offset >= int64 count then
                    count
                else
                    int query.Offset

            Ok {
                Schema = schema
                Rows = filtered |> List.skip skipN |> List.truncate (min query.Limit maxLimit)
                Offset = query.Offset
                TotalRows = int64 count
            }

/// Pluggable dataset wire-format codec (GP 1 — keeps the vendor Parquet
/// dependency in a companion). Encodes a schema + rows to opaque content
/// bytes and back. A codec is stateless and pure with respect to its inputs
/// (rule 4). Implementations: `JsonFrameDatasetCodec` (BCL default),
/// `ParquetDatasetCodec` (companion).
type IDatasetCodec =
    /// Stable format id written into each version's metadata + surfaced on a
    /// `DatasetContentRef` (`"toolup-frame-v1"`, `"parquet"`, …). A reader
    /// compares it before attempting `Decode`.
    abstract Format: string

    /// Encode `schema` + `rows` to self-describing content bytes. The bytes
    /// carry enough to reconstruct both schema and rows on `Decode`.
    abstract Encode: schema: DatasetSchema * rows: DatasetRow list -> byte[]

    /// Decode content bytes back to `(schema, rows)`. `Error reason` when the
    /// bytes are malformed for this codec (the store lifts it to
    /// `DatasetError.StorageFailure`). A codec returns `Error` — never throws
    /// — for content it recognises as its own format but cannot parse.
    abstract Decode: content: byte[] -> Result<DatasetSchema * DatasetRow list, string>

/// Optional streaming capability a codec MAY additionally implement: decode
/// rows **incrementally** from bounded ranged reads, so a paged read over a
/// multi-GB vintage never materialises the whole content blob. Detected by
/// type test at the read site — the BCL `JsonFrameDatasetCodec` does not
/// implement it (a JSON frame is not range-decodable), so the default
/// composition takes the whole-blob path unchanged.
type IStreamingDatasetCodec =
    inherit IDatasetCodec

    /// Decode the next bounded chunk of rows. `readRange offset length`
    /// reads a byte window of the content (semantics of
    /// `IBlobStorage.DownloadRange`: past-EOF → `Ok [||]`, short reads at
    /// the end). The accessor is a per-call data-access capability scoped to
    /// this invocation — not a supervision callback (GP 12 rule 3 is about
    /// retry/failure policy, which stays with the store); the codec itself
    /// stays stateless (rule 4): anything it needs across calls rides the
    /// `cursor`, an opaque codec-defined resume token. `size` is the total
    /// content length in bytes. `cursor = None` starts a decode; a returned
    /// `Some token` resumes it on the next call; a returned `None` marks the
    /// chunk as the last. Every chunk echoes the (identical) schema so any
    /// chunk is self-describing. Chunk row-count is codec-chosen and MUST be
    /// bounded — it is the streaming read path's memory high-water mark.
    /// `Error reason` on malformed content or a failed / refused range read;
    /// the store treats any chunk error as "streaming unavailable" and falls
    /// back to the whole-blob path, which is always correct.
    abstract DecodeChunk:
        readRange: (int64 -> int -> Async<Result<byte[], string>>) * size: int64 * cursor: string option ->
            Async<Result<DatasetSchema * DatasetRow list * string option, string>>

/// Optional columnar capability a codec MAY additionally implement: decode
/// only the named columns of a row window from bounded ranged reads, so a
/// column read fetches the bytes those columns occupy and never the whole
/// content blob. Detected by type test at the read site; a codec without it
/// answers a column read by decoding whole and projecting. The Parquet
/// companion codec implements it over its column chunks.
type IColumnarDatasetCodec =
    inherit IDatasetCodec

    /// Decode the columns named `columns`, in that order, over the rows
    /// `offset` to `offset + count` (clipped at the last row). `readRange` and
    /// `size` are as for `IStreamingDatasetCodec.DecodeChunk`. `Error reason`
    /// on malformed content, a column the content does not hold, or a failed
    /// or refused range read; the store treats any error as "columnar read
    /// unavailable" and falls back to the whole decode, which is always
    /// correct.
    abstract DecodeColumns:
        readRange: (int64 -> int -> Async<Result<byte[], string>>) *
        size: int64 *
        columns: string list *
        offset: int64 *
        count: int ->
            Async<Result<DatasetColumnData list, string>>

/// A value-typed reference to a dataset version's content blob, for handing a
/// vintage to an external compute worker (the plan's `GetParquetRef`, made
/// **format-honest**: `Format` names the actual encoding rather than
/// asserting Parquet unconditionally, so a worker inspects the tag and a
/// non-Parquet default composition can never silently ship the wrong bytes to
/// a Parquet-expecting kernel). When a Parquet codec is composed,
/// `Format = "parquet"` and the blob is native Parquet — read by any
/// Python / R kernel directly.
type DatasetContentRef = {
    ScopeId: string
    DatasetId: string
    Version: int
    ContentHash: string
    Format: string
    RowCount: int64
}

/// Immutable, versioned, scope-isolated store of rectangular typed datasets.
/// Every method is team-scoped by `scopeId` (GP 4 — the scope is a structural
/// partition inherited from `IDataObjectStore`, not a post-filter). A new
/// vintage is a new version, never a mutation (GP 5); the versioning policy is
/// chosen at `Create` and honoured by `Delete`.
type IDatasetStore =
    /// Create a new dataset version from a schema + in-memory rows. The rows
    /// are validated against the schema (`SchemaMismatch` on any bad cell),
    /// encoded through the composed codec, and stored via `IDataObjectStore`
    /// under `policy`. Returns the new `DatasetVersion` (with its assigned
    /// `Version`, `ContentHash`, `Format`). A second `Create` for the same
    /// `datasetId` under `Versioned` / `StrictlyVersioned` yields a new
    /// version with prior versions intact.
    abstract Create:
        scopeId: string *
        datasetId: string *
        schema: DatasetSchema *
        rows: DatasetRow list *
        createdBy: string *
        metadata: Map<string, string> *
        policy: VersioningPolicy ->
            Async<Result<DatasetVersion, DatasetError>>

    /// Create a new dataset version from **pre-encoded content bytes** in a
    /// named `format` (e.g. a Parquet file produced upstream). The store does
    /// not re-encode; it records `schema` + `format` as metadata and stores
    /// the bytes verbatim. `ReadPage` on the result succeeds only when the
    /// composed codec's `Format` matches `format` (else `UnreadableFormat`);
    /// `GetContentRef` always works (handoff needs no decode).
    abstract CreateFromContent:
        scopeId: string *
        datasetId: string *
        schema: DatasetSchema *
        content: byte[] *
        format: string *
        rowCount: int64 *
        createdBy: string *
        metadata: Map<string, string> *
        policy: VersioningPolicy ->
            Async<Result<DatasetVersion, DatasetError>>

    /// Fetch a specific version's metadata (schema, row count, format, hash).
    /// Does not download the content blob. `VersionNotFound` /  `NotFound`
    /// per `IDataObjectStore`.
    abstract GetVersion:
        scopeId: string * datasetId: string * version: int -> Async<Result<DatasetVersion, DatasetError>>

    /// Fetch the latest version's metadata. `NotFound` when the dataset has
    /// no versions in the scope.
    abstract GetLatest: scopeId: string * datasetId: string -> Async<Result<DatasetVersion, DatasetError>>

    /// All versions' metadata for a dataset, ascending by `Version`. Empty
    /// list when the dataset does not exist.
    abstract ListVersions: scopeId: string * datasetId: string -> Async<DatasetVersion list>

    /// Read a paged, filtered window of typed rows from one version. Filters
    /// apply first (AND-combined), then `Offset` / `Limit` page over the
    /// matching rows in stored insertion order (deterministic). Requires the
    /// composed codec to read the version's `Format` (`UnreadableFormat`
    /// otherwise).
    abstract ReadPage:
        scopeId: string * datasetId: string * version: int * query: DatasetPageQuery ->
            Async<Result<DatasetPage, DatasetError>>

    /// Read the named columns of one version as typed arrays with a validity
    /// mask, without materialising the row set where the composed codec can
    /// decode single columns. Each column equals the same column of
    /// `ReadPage` over the same rows. An unknown column or a role no column
    /// carries is `SchemaMismatch` naming it; a read wider than
    /// `DatasetColumnRead.MaxCells` is `InvalidPage` naming the cap; a format
    /// the composed codec cannot read is `UnreadableFormat`. An implementer
    /// with no faster route answers with `DatasetColumnRead.resolve`,
    /// `window` and `project` over its own decoded rows.
    abstract ReadColumns:
        scopeId: string * datasetId: string * version: int * query: DatasetColumnQuery ->
            Async<Result<DatasetColumns, DatasetError>>

    /// A content reference for compute handoff — the blob coordinates +
    /// format tag for a worker to fetch the raw bytes (via `IDataObjectStore`
    /// / `IBlobStorage`) without the store materialising them. No decode, so
    /// it works regardless of the composed codec.
    abstract GetContentRef:
        scopeId: string * datasetId: string * version: int -> Async<Result<DatasetContentRef, DatasetError>>

    /// Delete all versions of a dataset, **honouring the versioning policy**:
    /// a `StrictlyVersioned` dataset (immutable vintages) returns
    /// `DeleteForbidden`; `Versioned` / `Unversioned` delete. Idempotent for
    /// a `Versioned` / `Unversioned` dataset that does not exist (`Ok ()`).
    abstract Delete: scopeId: string * datasetId: string -> Async<Result<unit, DatasetError>>