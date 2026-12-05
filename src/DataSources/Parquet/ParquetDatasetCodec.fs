// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.DataSources.Parquet

open System
open System.IO
open System.Numerics
open System.Text.Json
open Parquet
open Parquet.Data
open Parquet.Schema
open ToolUp.Platform
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Infra

// ─── ParquetDatasetCodec ────────────────────────────────────
//
// The Parquet companion implementation of the `IDatasetCodec` seam: encodes
// a typed dataset vintage as **native Parquet**, so a
// deployment composing it via `BlobDatasetStore.createWithCodec` hands
// external compute workers a blob any Python / R Parquet reader parses with
// no ToolUp code (plan D7). The BCL `JsonFrameDatasetCodec` stays the
// default composition (GP 13); this companion isolates the `Parquet.Net`
// vendor dependency behind the seam (GP 1) and is the seam's second
// implementation (GP 12).
//
// **Column mapping.** `Float` → double, `Int` → int64, `Bool` → bool,
// `Text` / `Categorical` → UTF-8 string, `Timestamp` → Parquet timestamp
// (micros, UTC-adjusted), `Decimal` → the Parquet decimal logical type
// (precision and scale are the widest the column's values need,
// so every digit round-trips). A decimal column needing more than 38 digits
// of precision is written as its canonical text in a UTF-8 string column
// instead: Parquet.Net writes a decimal of at most 16 bytes (38 digits), and
// a narrower type would lose digits. Nullability maps to Parquet optional
// columns.
// `Text` vs `Categorical` (and the column `Role`s) are not distinguishable
// from the Parquet physical schema alone, so the full declared
// `DatasetSchema` travels in the file's custom key/value metadata under
// `toolup.dataset.schema`; `Decode` verifies the physical schema against it
// and refuses on any mismatch (a typed refusal the store lifts to
// `DatasetError.StorageFailure`).
//
// **Precision contract (GP 12 rule 6).** Parquet timestamps are instants:
// a `DatasetValue.Timestamp`'s UTC instant round-trips at microsecond
// precision; the original offset is not preserved (an offset-carrying value
// re-reads as the same instant at offset zero — `DateTimeOffset` equality,
// which compares instants, is preserved). Sub-microsecond ticks truncate.
// Documented in this companion's README.

/// The bridge between the Parquet decimal logical type
/// (`Parquet.Data.BigDecimal`: an unscaled integer and a scale) and the
/// canonical exact-decimal text of `DatasetValue.Decimal`. Shared by the
/// dataset codec and the Parquet connector, so the two directions cannot
/// drift. Read Parquet decimals with `ParquetOptions.UseBigDecimal = true`:
/// without it Parquet.Net reads through `System.Decimal` and SILENTLY
/// truncates a value wider than 29 digits.
module ParquetDecimal =

    /// The widest precision Parquet.Net 6 writes as a decimal logical type
    /// (a 16-byte unscaled value). Measured: a 76-digit value is refused
    /// with `NotSupportedException` ("result must fit into 16 bytes").
    [<Literal>]
    let MaxWritablePrecision = 38

    /// Reader options that read every Parquet decimal as a `BigDecimal`.
    let readerOptions () = ParquetOptions(UseBigDecimal = true)

    /// The canonical decimal text of a Parquet decimal. Exact at any
    /// precision: the digits are the unscaled integer's, the point is
    /// placed by the scale.
    let toText (value: BigDecimal) : string =
        let unscaled = value.UnscaledValue

        let digits =
            BigInteger.Abs(unscaled).ToString(Globalization.CultureInfo.InvariantCulture)

        let scale = value.Scale
        let padded = digits.PadLeft(scale + 1, '0')
        let point = padded.Length - scale

        let magnitude =
            if scale = 0 then
                padded
            else
                padded.Substring(0, point) + "." + padded.Substring point

        let text = if unscaled.Sign < 0 then "-" + magnitude else magnitude

        match DatasetDecimal.tryParse text with
        | Some canonical -> canonical
        | None -> failwith $"a Parquet decimal rendered as non-decimal text: {text}"

    /// The (precision, scale) a Parquet decimal column needs to hold every
    /// one of `values` (canonical texts) exactly: the widest scale, and
    /// the widest integer part beside it. At least `(1, 0)`.
    let shapeOf (values: string seq) : int * int =
        let integerAndScale (text: string) =
            let magnitude = text.TrimStart '-'

            let integerPart, fractionPart =
                match magnitude.IndexOf '.' with
                | -1 -> magnitude, ""
                | i -> magnitude.Substring(0, i), magnitude.Substring(i + 1)

            (if integerPart = "0" then 0 else integerPart.Length), fractionPart.Length

        let shapes = values |> Seq.map integerAndScale |> List.ofSeq
        let integerDigits = shapes |> List.fold (fun acc (i, _) -> max acc i) 0
        let scale = shapes |> List.fold (fun acc (_, f) -> max acc f) 0
        max 1 (integerDigits + scale), scale

    /// A canonical decimal text as a Parquet decimal of the given shape.
    /// The shape must hold it (`shapeOf` guarantees that for its inputs).
    let ofText (precision: int) (scale: int) (text: string) : BigDecimal =
        let negative = text.StartsWith "-"
        let magnitude = text.TrimStart '-'

        let integerPart, fractionPart =
            match magnitude.IndexOf '.' with
            | -1 -> magnitude, ""
            | i -> magnitude.Substring(0, i), magnitude.Substring(i + 1)

        let unscaled =
            BigInteger.Parse(
                integerPart + fractionPart.PadRight(scale, '0'),
                Globalization.CultureInfo.InvariantCulture
            )

        BigDecimal((if negative then BigInteger.Negate unscaled else unscaled), precision, scale)

module private ParquetMapping =

    /// The custom key/value metadata key carrying the declared
    /// `DatasetSchema` JSON (the same `FableConverters` STJ wire the SDK
    /// uses for non-Remoting JSON).
    [<Literal>]
    let SchemaMetadataKey = "toolup.dataset.schema"

    let jsonOptions = PlatformJson.options

    /// The canonical texts of a decimal column's present cells.
    let decimalTexts (colIndex: int) (rows: DatasetRow list) : string list =
        rows
        |> List.choose (fun r ->
            match List.item colIndex r.Cells with
            | DatasetValue.Decimal digits -> Some digits
            | _ -> None)

    /// The Parquet field for one declared dataset column. A `Decimal`
    /// column's precision and scale come from its values (`ParquetDecimal.shapeOf`).
    let toParquetField (rows: DatasetRow list) (colIndex: int) (col: DatasetColumn) : Field =
        match col.DType with
        | DatasetDType.Float -> DataField(col.Name, typeof<float>, isNullable = col.Nullable) :> Field
        | DatasetDType.Int -> DataField(col.Name, typeof<int64>, isNullable = col.Nullable) :> Field
        | DatasetDType.Bool -> DataField(col.Name, typeof<bool>, isNullable = col.Nullable) :> Field
        | DatasetDType.Text
        | DatasetDType.Categorical ->
            // Parquet.Net strings are always physically optional; declared
            // non-nullability is enforced by the codec on decode, not by the
            // physical schema.
            DataField(col.Name, typeof<string>, isNullable = true) :> Field
        | DatasetDType.Timestamp ->
            DateTimeDataField(col.Name, DateTimeFormat.DateAndTimeMicros, isNullable = col.Nullable) :> Field
        | DatasetDType.Decimal ->
            let precision, scale = ParquetDecimal.shapeOf (decimalTexts colIndex rows)

            if precision <= ParquetDecimal.MaxWritablePrecision then
                BigDecimalDataField(col.Name, precision, scale, isNullable = col.Nullable) :> Field
            else
                // Wider than Parquet.Net writes as a decimal: the canonical
                // text, exactly (strings are physically optional, as above).
                DataField(col.Name, typeof<string>, isNullable = true) :> Field

    /// The CLR value type a declared dtype maps to in the physical schema
    /// (a `Decimal` column may also be the canonical-text string column
    /// `toParquetField` writes past `MaxWritablePrecision`).
    let expectedClrType (dtype: DatasetDType) : Type =
        match dtype with
        | DatasetDType.Float -> typeof<float>
        | DatasetDType.Int -> typeof<int64>
        | DatasetDType.Bool -> typeof<bool>
        | DatasetDType.Text
        | DatasetDType.Categorical -> typeof<string>
        | DatasetDType.Timestamp -> typeof<DateTime>
        | DatasetDType.Decimal -> typeof<BigDecimal>

    /// Cell extraction failure — raised inside `Encode` (whose seam
    /// contract is "throws only on caller error"; the store validates rows
    /// before encoding, so this is defensive).
    let private badCell (col: DatasetColumn) (v: DatasetValue) =
        failwith $"cell for column '{col.Name}' does not fit its declared dtype: %A{v}"

    let private cellsOf (colIndex: int) (rows: DatasetRow list) =
        rows |> List.map (fun r -> List.item colIndex r.Cells)

    /// Write one declared column's cells into the row group with the
    /// dtype-appropriate `WriteAsync` overload.
    let writeColumn
        (rowGroup: ParquetRowGroupWriter)
        (field: DataField)
        (col: DatasetColumn)
        (colIndex: int)
        (rows: DatasetRow list)
        =
        task {
            let cells = cellsOf colIndex rows

            match col.DType with
            | DatasetDType.Float ->
                if col.Nullable then
                    let arr =
                        cells
                        |> List.map (fun v ->
                            match v with
                            | DatasetValue.Float f -> Nullable f
                            | DatasetValue.Null -> Nullable()
                            | other -> badCell col other)
                        |> List.toArray

                    do! rowGroup.WriteAsync(field, ReadOnlyMemory arr)
                else
                    let arr =
                        cells
                        |> List.map (fun v ->
                            match v with
                            | DatasetValue.Float f -> f
                            | other -> badCell col other)
                        |> List.toArray

                    do! rowGroup.WriteAsync(field, ReadOnlyMemory arr)
            | DatasetDType.Int ->
                if col.Nullable then
                    let arr =
                        cells
                        |> List.map (fun v ->
                            match v with
                            | DatasetValue.Int i -> Nullable i
                            | DatasetValue.Null -> Nullable()
                            | other -> badCell col other)
                        |> List.toArray

                    do! rowGroup.WriteAsync(field, ReadOnlyMemory arr)
                else
                    let arr =
                        cells
                        |> List.map (fun v ->
                            match v with
                            | DatasetValue.Int i -> i
                            | other -> badCell col other)
                        |> List.toArray

                    do! rowGroup.WriteAsync(field, ReadOnlyMemory arr)
            | DatasetDType.Bool ->
                if col.Nullable then
                    let arr =
                        cells
                        |> List.map (fun v ->
                            match v with
                            | DatasetValue.Bool b -> Nullable b
                            | DatasetValue.Null -> Nullable()
                            | other -> badCell col other)
                        |> List.toArray

                    do! rowGroup.WriteAsync(field, ReadOnlyMemory arr)
                else
                    let arr =
                        cells
                        |> List.map (fun v ->
                            match v with
                            | DatasetValue.Bool b -> b
                            | other -> badCell col other)
                        |> List.toArray

                    do! rowGroup.WriteAsync(field, ReadOnlyMemory arr)
            | DatasetDType.Text ->
                let arr: string[] =
                    cells
                    |> List.map (fun v ->
                        match v with
                        | DatasetValue.Text s -> s
                        | DatasetValue.Null when col.Nullable -> null
                        | other -> badCell col other)
                    |> List.toArray

                do! rowGroup.WriteAsync(field, (arr :> System.Collections.Generic.IReadOnlyCollection<string>))
            | DatasetDType.Categorical ->
                let arr: string[] =
                    cells
                    |> List.map (fun v ->
                        match v with
                        | DatasetValue.Categorical s -> s
                        | DatasetValue.Null when col.Nullable -> null
                        | other -> badCell col other)
                    |> List.toArray

                do! rowGroup.WriteAsync(field, (arr :> System.Collections.Generic.IReadOnlyCollection<string>))
            | DatasetDType.Timestamp ->
                if col.Nullable then
                    let arr =
                        cells
                        |> List.map (fun v ->
                            match v with
                            | DatasetValue.Timestamp t -> Nullable t.UtcDateTime
                            | DatasetValue.Null -> Nullable()
                            | other -> badCell col other)
                        |> List.toArray

                    do! rowGroup.WriteAsync(field, ReadOnlyMemory arr)
                else
                    let arr =
                        cells
                        |> List.map (fun v ->
                            match v with
                            | DatasetValue.Timestamp t -> t.UtcDateTime
                            | other -> badCell col other)
                        |> List.toArray

                    do! rowGroup.WriteAsync(field, ReadOnlyMemory arr)
            | DatasetDType.Decimal when not (field :? DecimalDataField) ->
                let arr: string[] =
                    cells
                    |> List.map (fun v ->
                        match v with
                        | DatasetValue.Decimal digits -> digits
                        | DatasetValue.Null when col.Nullable -> null
                        | other -> badCell col other)
                    |> List.toArray

                do! rowGroup.WriteAsync(field, (arr :> System.Collections.Generic.IReadOnlyCollection<string>))
            | DatasetDType.Decimal ->
                let declared = field :?> DecimalDataField
                let toBig = ParquetDecimal.ofText declared.Precision declared.Scale

                if col.Nullable then
                    let arr =
                        cells
                        |> List.map (fun v ->
                            match v with
                            | DatasetValue.Decimal digits -> Nullable(toBig digits)
                            | DatasetValue.Null -> Nullable()
                            | other -> badCell col other)
                        |> List.toArray

                    do! rowGroup.WriteAsync(field, ReadOnlyMemory arr)
                else
                    let arr =
                        cells
                        |> List.map (fun v ->
                            match v with
                            | DatasetValue.Decimal digits -> toBig digits
                            | other -> badCell col other)
                        |> List.toArray

                    do! rowGroup.WriteAsync(field, ReadOnlyMemory arr)
        }

    /// A decoded UTC timestamp cell.
    let private timestampValue (dt: DateTime) =
        DatasetValue.Timestamp(DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)))

    /// Read one declared column's cells from the row group with the
    /// dtype-appropriate `ReadAsync` overload. `Error` on a null cell in a
    /// declared-non-nullable column.
    let readColumn
        (rowGroup: ParquetRowGroupReader)
        (field: DataField)
        (col: DatasetColumn)
        (rowCount: int)
        : Threading.Tasks.Task<Result<DatasetValue[], string>> =
        task {
            let nullRefused () =
                Error $"column '{col.Name}' is declared non-nullable but the content has a null cell"

            match col.DType with
            | DatasetDType.Float ->
                if col.Nullable then
                    let arr = Array.zeroCreate<Nullable<float>> rowCount
                    do! rowGroup.ReadAsync(field, Memory arr)

                    return
                        Ok(
                            arr
                            |> Array.map (fun v ->
                                if v.HasValue then
                                    DatasetValue.Float v.Value
                                else
                                    DatasetValue.Null)
                        )
                else
                    let arr = Array.zeroCreate<float> rowCount
                    do! rowGroup.ReadAsync(field, Memory arr)
                    return Ok(arr |> Array.map DatasetValue.Float)
            | DatasetDType.Int ->
                if col.Nullable then
                    let arr = Array.zeroCreate<Nullable<int64>> rowCount
                    do! rowGroup.ReadAsync(field, Memory arr)

                    return
                        Ok(
                            arr
                            |> Array.map (fun v ->
                                if v.HasValue then
                                    DatasetValue.Int v.Value
                                else
                                    DatasetValue.Null)
                        )
                else
                    let arr = Array.zeroCreate<int64> rowCount
                    do! rowGroup.ReadAsync(field, Memory arr)
                    return Ok(arr |> Array.map DatasetValue.Int)
            | DatasetDType.Bool ->
                if col.Nullable then
                    let arr = Array.zeroCreate<Nullable<bool>> rowCount
                    do! rowGroup.ReadAsync(field, Memory arr)

                    return
                        Ok(
                            arr
                            |> Array.map (fun v ->
                                if v.HasValue then
                                    DatasetValue.Bool v.Value
                                else
                                    DatasetValue.Null)
                        )
                else
                    let arr = Array.zeroCreate<bool> rowCount
                    do! rowGroup.ReadAsync(field, Memory arr)
                    return Ok(arr |> Array.map DatasetValue.Bool)
            | DatasetDType.Text ->
                let arr = Array.zeroCreate<string> rowCount
                do! rowGroup.ReadAsync(field, Memory arr)

                if not col.Nullable && arr |> Array.exists isNull then
                    return nullRefused ()
                else
                    return
                        Ok(
                            arr
                            |> Array.map (fun s -> if isNull s then DatasetValue.Null else DatasetValue.Text s)
                        )
            | DatasetDType.Categorical ->
                let arr = Array.zeroCreate<string> rowCount
                do! rowGroup.ReadAsync(field, Memory arr)

                if not col.Nullable && arr |> Array.exists isNull then
                    return nullRefused ()
                else
                    return
                        Ok(
                            arr
                            |> Array.map (fun s ->
                                if isNull s then
                                    DatasetValue.Null
                                else
                                    DatasetValue.Categorical s)
                        )
            | DatasetDType.Timestamp ->
                if col.Nullable then
                    let arr = Array.zeroCreate<Nullable<DateTime>> rowCount
                    do! rowGroup.ReadAsync(field, Memory arr)

                    return
                        Ok(
                            arr
                            |> Array.map (fun v ->
                                if v.HasValue then
                                    timestampValue v.Value
                                else
                                    DatasetValue.Null)
                        )
                else
                    let arr = Array.zeroCreate<DateTime> rowCount
                    do! rowGroup.ReadAsync(field, Memory arr)
                    return Ok(arr |> Array.map timestampValue)
            | DatasetDType.Decimal when field.ClrType = typeof<string> ->
                let arr = Array.zeroCreate<string> rowCount
                do! rowGroup.ReadAsync(field, Memory arr)

                if not col.Nullable && arr |> Array.exists isNull then
                    return nullRefused ()
                else
                    match arr |> Array.tryFind (fun s -> not (isNull s || DatasetDecimal.isCanonical s)) with
                    | Some bad ->
                        return Error $"column '{col.Name}' is Decimal but holds '{bad}', not canonical decimal text"
                    | None ->
                        return
                            Ok(
                                arr
                                |> Array.map (fun s ->
                                    if isNull s then
                                        DatasetValue.Null
                                    else
                                        DatasetValue.Decimal s)
                            )
            | DatasetDType.Decimal ->
                let decimalValue (v: BigDecimal) =
                    DatasetValue.Decimal(ParquetDecimal.toText v)

                if col.Nullable then
                    let arr = Array.zeroCreate<Nullable<BigDecimal>> rowCount
                    do! rowGroup.ReadAsync(field, Memory arr)

                    return
                        Ok(
                            arr
                            |> Array.map (fun v ->
                                if v.HasValue then
                                    decimalValue v.Value
                                else
                                    DatasetValue.Null)
                        )
                else
                    let arr = Array.zeroCreate<BigDecimal> rowCount
                    do! rowGroup.ReadAsync(field, Memory arr)
                    return Ok(arr |> Array.map decimalValue)
        }

    /// Verify the physical Parquet schema matches the declared dataset
    /// schema: same column count, names, and per-dtype physical type, in
    /// order. Returns the first mismatch reason.
    let verifyPhysicalSchema (declared: DatasetSchema) (physical: DataField[]) : Result<unit, string> =
        if physical.Length <> List.length declared.Columns then
            Error
                $"content has {physical.Length} columns; the declared schema has {List.length declared.Columns} — schema mismatch"
        else
            List.zip declared.Columns (List.ofArray physical)
            |> List.tryPick (fun (col, field) ->
                if field.Name <> col.Name then
                    Some $"content column '{field.Name}' does not match declared column '{col.Name}'"
                elif
                    field.ClrType <> expectedClrType col.DType
                    && not (col.DType = DatasetDType.Decimal && field.ClrType = typeof<string>)
                then
                    Some
                        $"content column '{col.Name}' has physical type {field.ClrType.Name}; the declared dtype is {DatasetDType.name col.DType}"
                else
                    None)
            |> function
                | Some reason -> Error reason
                | None -> Ok()

    /// The declared dataset schema a ToolUp-tagged Parquet file carries in
    /// its custom metadata, verified against the file's physical schema. Its
    /// absence means the bytes are not a ToolUp-tagged Parquet frame.
    let declaredSchema (reader: ParquetReader) : Result<DatasetSchema, string> =
        match reader.CustomMetadata.TryGetValue SchemaMetadataKey with
        | false, _ -> Error "parquet content carries no declared dataset schema metadata"
        | true, json ->
            let declared = JsonSerializer.Deserialize<DatasetSchema>(json, jsonOptions)

            verifyPhysicalSchema declared reader.Schema.DataFields
            |> Result.map (fun () -> declared)

    /// Decode the columns named `names`, in that order, over the rows
    /// `offset` to `offset + count` (clipped at the last row). Only the row
    /// groups the window overlaps are opened, and in them only the named
    /// columns' chunks are read.
    let decodeColumns
        (stream: Stream)
        (names: string list)
        (offset: int64)
        (count: int)
        : Threading.Tasks.Task<Result<DatasetColumnData list, string>> =
        task {
            use! reader = ParquetReader.CreateAsync(stream, ParquetDecimal.readerOptions ())

            match declaredSchema reader with
            | Error reason -> return Error reason
            | Ok declared ->
                let found =
                    names
                    |> List.map (fun n ->
                        DatasetSchema.indexOf n declared
                        |> Option.map (fun i -> i, List.item i declared.Columns))

                match List.tryFindIndex Option.isNone found with
                | Some missing -> return Error $"parquet content holds no column '{List.item missing names}'"
                | None ->
                    let wanted = List.choose id found
                    let cells = wanted |> List.map (fun _ -> ResizeArray<DatasetValue>())
                    let windowEnd = offset + int64 count
                    let mutable groupStart = 0L
                    let mutable failure = None

                    for groupIndex in 0 .. reader.RowGroupCount - 1 do
                        if Option.isNone failure then
                            use rowGroup = reader.OpenRowGroupReader groupIndex
                            let groupRows = rowGroup.RowCount
                            let groupEnd = groupStart + groupRows

                            if groupEnd > offset && groupStart < windowEnd then
                                let first = int (max 0L (offset - groupStart))
                                let last = int (min groupRows (windowEnd - groupStart))

                                for (index, col), acc in List.zip wanted cells do
                                    if Option.isNone failure then
                                        let! decoded =
                                            readColumn rowGroup reader.Schema.DataFields[index] col (int groupRows)

                                        match decoded with
                                        | Error reason -> failure <- Some reason
                                        | Ok values -> acc.AddRange(Array.sub values first (last - first))

                            groupStart <- groupEnd

                    match failure with
                    | Some reason -> return Error reason
                    | None ->
                        return
                            Ok(
                                List.map2
                                    (fun (_, col) (acc: ResizeArray<DatasetValue>) ->
                                        DatasetColumnRead.ofCells col (acc.ToArray()))
                                    wanted
                                    cells
                            )
        }

/// A read-only, seekable stream over bounded range reads of a content blob,
/// so the Parquet reader fetches the footer and the column chunks it reads
/// and nothing else. Reads are served from one small read-ahead block, which
/// keeps the reader's small reads to a handful of range requests while a
/// narrow column chunk does not drag its neighbours' bytes in with it. A
/// failed range read raises `IOException`, which the codec returns as an
/// `Error`.
type internal RangedReadStream(readRange: int64 -> int -> Async<Result<byte[], string>>, size: int64) =
    inherit Stream()

    [<Literal>]
    static let BlockSize = 8192

    let mutable position = 0L
    let mutable blockStart = 0L
    let mutable block: byte[] = [||]

    override _.CanRead = true
    override _.CanSeek = true
    override _.CanWrite = false
    override _.Length = size

    override _.Position
        with get () = position
        and set value = position <- value

    override _.Flush() = ()

    override _.Seek(offset: int64, origin: SeekOrigin) =
        position <-
            match origin with
            | SeekOrigin.Begin -> offset
            | SeekOrigin.Current -> position + offset
            | _ -> size + offset

        position

    override _.SetLength _ =
        raise (NotSupportedException "the stream is read-only")

    override _.Write(_: byte[], _: int, _: int) =
        raise (NotSupportedException "the stream is read-only")

    override _.Read(buffer: byte[], offset: int, count: int) =
        let mutable copied = 0
        let mutable atEnd = false

        while copied < count && not atEnd && position < size do
            if position < blockStart || position >= blockStart + int64 block.Length then
                match readRange position (max (count - copied) BlockSize) |> Async.RunSynchronously with
                | Ok bytes ->
                    blockStart <- position
                    block <- bytes
                | Error reason -> raise (IOException reason)

            if block.Length = 0 then
                atEnd <- true
            else
                let from = int (position - blockStart)
                let n = min (count - copied) (block.Length - from)
                Array.blit block from buffer (offset + copied) n
                copied <- copied + n
                position <- position + int64 n

        copied

/// Parquet implementation of the `IDatasetCodec` seam
/// (`Format = "parquet"`), and of `IColumnarDatasetCodec`: a column read
/// fetches the footer and the named columns' chunks through bounded range
/// reads. Stateless and pure with respect to its inputs (GP 12 rule 4).
/// Compose via `BlobDatasetStore.createWithCodec`.
type ParquetDatasetCodec() =

    interface IDatasetCodec with
        member _.Format = "parquet"

        member _.Encode(schema: DatasetSchema, rows: DatasetRow list) : byte[] =
            let fields = schema.Columns |> List.mapi (ParquetMapping.toParquetField rows)
            let parquetSchema = ParquetSchema(fields |> List.toArray)

            use stream = new MemoryStream()

            let write = task {
                use! writer = ParquetWriter.CreateAsync(parquetSchema, stream)

                writer.CustomMetadata <-
                    System.Collections.Generic.Dictionary(
                        dict [
                            ParquetMapping.SchemaMetadataKey,
                            JsonSerializer.Serialize(schema, ParquetMapping.jsonOptions)
                        ]
                    )

                use rowGroup = writer.CreateRowGroup()

                for i, col in List.indexed schema.Columns do
                    do! ParquetMapping.writeColumn rowGroup parquetSchema.DataFields[i] col i rows
            }

            write.GetAwaiter().GetResult()
            stream.ToArray()

        member _.Decode(content: byte[]) : Result<DatasetSchema * DatasetRow list, string> =
            try
                let read = task {
                    use stream = new MemoryStream(content)
                    use! reader = ParquetReader.CreateAsync(stream, ParquetDecimal.readerOptions ())

                    match ParquetMapping.declaredSchema reader with
                    | Error reason -> return Error reason
                    | Ok declared ->
                        let rows = ResizeArray<DatasetRow>()
                        let mutable failure = None

                        for groupIndex in 0 .. reader.RowGroupCount - 1 do
                            if Option.isNone failure then
                                use rowGroup = reader.OpenRowGroupReader groupIndex
                                let rowCount = int rowGroup.RowCount

                                let columns =
                                    Array.zeroCreate<Result<DatasetValue[], string>> (List.length declared.Columns)

                                for c, col in List.indexed declared.Columns do
                                    let! decoded =
                                        ParquetMapping.readColumn rowGroup reader.Schema.DataFields[c] col rowCount

                                    columns[c] <- decoded

                                match
                                    columns
                                    |> Array.tryPick (fun r ->
                                        match r with
                                        | Error e -> Some e
                                        | Ok _ -> None)
                                with
                                | Some e -> failure <- Some e
                                | None ->
                                    let decoded =
                                        columns
                                        |> Array.map (fun r ->
                                            match r with
                                            | Ok arr -> arr
                                            | Error _ -> [||])

                                    for r in 0 .. rowCount - 1 do
                                        rows.Add {
                                            Cells = decoded |> Array.toList |> List.map (fun c -> c[r])
                                        }

                        match failure with
                        | Some reason -> return Error reason
                        | None -> return Ok(declared, List.ofSeq rows)
                }

                read.GetAwaiter().GetResult()
            with ex ->
                Error ex.Message

    interface IColumnarDatasetCodec with
        member _.DecodeColumns(readRange, size, columns, offset, count) = async {
            try
                use stream = new RangedReadStream(readRange, size)
                return! ParquetMapping.decodeColumns stream columns offset count |> Async.AwaitTask
            with ex ->
                return Error ex.Message
        }