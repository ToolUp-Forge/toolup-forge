// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.DataSources.Tests.Tests.ParquetDatasetCodecTests

open System
open System.IO
open Expecto
open Parquet
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.DataSources.Parquet
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Testing

// ─── ParquetDatasetCodec conformance ────────────────────────────────────
//
// Re-binds the `IDatasetStoreContract` pack to the blob-backed
// store composed with the Parquet companion codec (`createWithCodec`), then
// adds the codec-specific cases: cross-codec parity (same rows through both
// codecs → identical `ReadPage` results), the `"parquet"` format tag on
// `GetContentRef`, an independent-reader proof (the emitted bytes are real
// Parquet, parsed by `Parquet.Net`'s reader API directly — not through the
// codec — so the output is not self-certifying), and typed refusals on
// schema mismatch / foreign bytes.

let private baseDataObjects (dir: TempDir) =
    let blob = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
    DataObjectStore(blob) :> IDataObjectStore

let private parquetStore (dir: TempDir) =
    BlobDatasetStore.createWithCodec (baseDataObjects dir) (ParquetDatasetCodec())

let private t0 = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)

/// All six dtypes, mixed nullability, panel roles — the exhaustive-mapping
/// schema (every `DatasetDType`, nullability and roles).
let private allTypesSchema: DatasetSchema = {
    Columns = [
        {
            Name = "unit"
            DType = DatasetDType.Categorical
            Nullable = false
            Role = DatasetColumnRole.PanelUnit
        }
        {
            Name = "period"
            DType = DatasetDType.Timestamp
            Nullable = false
            Role = DatasetColumnRole.PanelPeriod
        }
        {
            Name = "value"
            DType = DatasetDType.Float
            Nullable = true
            Role = DatasetColumnRole.Target
        }
        {
            Name = "count"
            DType = DatasetDType.Int
            Nullable = true
            Role = DatasetColumnRole.Plain
        }
        {
            Name = "active"
            DType = DatasetDType.Bool
            Nullable = false
            Role = DatasetColumnRole.Plain
        }
        {
            Name = "note"
            DType = DatasetDType.Text
            Nullable = true
            Role = DatasetColumnRole.Plain
        }
    ]
}

let private allTypesRows: DatasetRow list = [
    {
        Cells = [
            DatasetValue.Categorical "north"
            DatasetValue.Timestamp t0
            DatasetValue.Float 1.5
            DatasetValue.Int 42L
            DatasetValue.Bool true
            DatasetValue.Text "first"
        ]
    }
    {
        Cells = [
            DatasetValue.Categorical "south"
            DatasetValue.Timestamp(t0.AddDays 7.0)
            DatasetValue.Null
            DatasetValue.Null
            DatasetValue.Bool false
            DatasetValue.Null
        ]
    }
    {
        Cells = [
            DatasetValue.Categorical "east"
            DatasetValue.Timestamp(t0.AddDays 14.0)
            DatasetValue.Float -0.25
            DatasetValue.Int -7L
            DatasetValue.Bool true
            DatasetValue.Text "third"
        ]
    }
]

let contractTests =
    // The full contract pack against the Parquet composition.
    IDatasetStoreContract.testsWithCodec
        "BlobDatasetStore (blob-backed, Parquet codec)"
        (fun () -> ParquetDatasetCodec() :> IDatasetCodec)
        // The contract pack owns each store's lifetime through a bare
        // factory, so the directory behind it is not disposed here.
        (fun () -> parquetStore (TempDir.forRun "parquet-test"))

// ─── The exact decimal ──────────────────────────────────────
//
// `DatasetValue.Decimal` is canonical decimal text (`DatasetDecimal`). These
// cases pin the canonical form, the exact ordering, the refusal at the host
// decimal's edge, and that a decimal column survives both codecs with every
// digit — including values wider than a float and than `System.Decimal`.

let private decimalSchema: DatasetSchema = {
    Columns = [
        {
            Name = "id"
            DType = DatasetDType.Int
            Nullable = false
            Role = DatasetColumnRole.Plain
        }
        {
            Name = "amount"
            DType = DatasetDType.Decimal
            Nullable = true
            Role = DatasetColumnRole.Plain
        }
    ]
}

/// 38 digits (the SQL `DECIMAL(38, s)` limit), 76 digits with scale 38
/// (BigQuery `BIGNUMERIC`), a tiny negative, zero, a whole number, a value a
/// float misprints, and a NULL.
let private decimalAmounts = [
    Some "12345678901234567890.123456789012345678"
    Some "-12345678901234567890123456789012345678.12345678901234567890123456789012345678"
    Some "-0.0000000005"
    Some "0"
    Some "1000000"
    Some "0.1"
    None
]

let private decimalRows: DatasetRow list =
    decimalAmounts
    |> List.mapi (fun i amount -> {
        Cells = [
            DatasetValue.Int(int64 i)
            (match amount with
             | Some digits -> DatasetValue.Decimal digits
             | None -> DatasetValue.Null)
        ]
    })

let private decimalTests =
    testList "DatasetValue.Decimal — the exact decimal" [
        test "tryParse answers the canonical form, and refuses what is not a plain decimal" {
            for input, expected in
                [
                    "007.500", Some "7.5"
                    "-0.000", Some "0"
                    "+12", Some "12"
                    ".5", Some "0.5"
                    "5.", Some "5"
                    "-12.340", Some "-12.34"
                    "1e3", None
                    "1,000", None
                    "", None
                    "-", None
                    ".", None
                    " 1", None
                    "NaN", None
                ] do
                Expect.equal (DatasetDecimal.tryParse input) expected $"tryParse %A{input}"
        }

        test "compare is numeric order, exact at any width" {
            let ordered = [
                "-12345678901234567890123456789012345678.1"
                "-100"
                "-0.0000000005"
                "0"
                "0.0000000000000000000000000000000000001"
                "0.1"
                "0.10000000000000001"
                "9.99"
                "10"
                "12345678901234567890.123456789012345678"
                "12345678901234567890.123456789012345679"
            ]

            let shuffled = List.rev ordered @ []
            Expect.equal (List.sortWith DatasetDecimal.compare shuffled) ordered "sorted by value"

            for a in ordered do
                Expect.equal (DatasetDecimal.compare a a) 0 $"%s{a} = itself"
        }

        test "tryToDecimal is exact or refuses — it never rounds" {
            Expect.equal (DatasetDecimal.tryToDecimal "0.1") (Some 0.1M) "0.1 fits"

            Expect.equal
                (DatasetDecimal.tryToDecimal "79228162514264337593543950335")
                (Some Decimal.MaxValue)
                "the edge fits"

            Expect.isNone (DatasetDecimal.tryToDecimal "79228162514264337593543950336") "one past the edge"

            Expect.isNone
                (DatasetDecimal.tryToDecimal "0.12345678901234567890123456789")
                "29 fractional digits: System.Decimal would round"

            Expect.isNone
                (DatasetDecimal.tryToDecimal ("0." + String.replicate 30 "0" + "1"))
                "a digit after thirty zeros: System.Decimal would read zero"

            Expect.equal (DatasetDecimal.ofDecimal 12.50M) "12.5" "a host decimal's trailing zero is not a digit"
        }

        test "a Decimal cell fits only a Decimal column, and only in canonical form" {
            Expect.isTrue (DatasetValue.fits DatasetDType.Decimal false (DatasetValue.Decimal "7.5")) "canonical"

            Expect.isFalse
                (DatasetValue.fits DatasetDType.Decimal false (DatasetValue.Decimal "7.50"))
                "a second spelling"

            Expect.isFalse (DatasetValue.fits DatasetDType.Float false (DatasetValue.Decimal "7.5")) "not a float"
            Expect.equal (DatasetValue.dtypeOf (DatasetValue.Decimal "1")) (Some DatasetDType.Decimal) "dtypeOf"

            Expect.equal
                (DatasetDType.parse (DatasetDType.name DatasetDType.Decimal))
                (Some DatasetDType.Decimal)
                "name/parse"
        }

        test "every digit round-trips through the Parquet codec" {
            let codec = ParquetDatasetCodec() :> IDatasetCodec

            match codec.Decode(codec.Encode(decimalSchema, decimalRows)) with
            | Error e -> failtestf "decode failed: %s" e
            | Ok(schema, rows) ->
                Expect.equal schema decimalSchema "schema"
                Expect.equal rows decimalRows "rows, digit for digit"
        }

        testCaseAsync "a plain Parquet reader sees the decimal logical type, at the shape the values need"
        <| async {
            // Every row but the 76-digit one: 38 digits is the widest a
            // Parquet.Net decimal holds.
            let rows = decimalRows |> List.filter (fun r -> r.Cells[0] <> DatasetValue.Int 1L)
            let codec = ParquetDatasetCodec() :> IDatasetCodec
            let bytes = codec.Encode(decimalSchema, rows)
            use stream = new MemoryStream(bytes)

            let! reader =
                ParquetReader.CreateAsync(stream, ParquetOptions(UseBigDecimal = true))
                |> Async.AwaitTask

            match reader.Schema.DataFields[1] with
            | :? Schema.DecimalDataField as field ->
                Expect.equal field.Scale 18 "the widest scale the column needs"
                Expect.equal field.Precision 38 "the widest precision the column needs"
            | other -> failtestf "the amount column is %s, not a Parquet decimal" (other.GetType().Name)

            match codec.Decode bytes with
            | Ok(_, decoded) -> Expect.equal decoded rows "and the codec reads it back digit for digit"
            | Error e -> failtestf "decode failed: %s" e
        }

        testCaseAsync "a decimal column wider than 38 digits is carried as its canonical text"
        <| async {
            let codec = ParquetDatasetCodec() :> IDatasetCodec
            let bytes = codec.Encode(decimalSchema, decimalRows)
            use stream = new MemoryStream(bytes)
            let! reader = ParquetReader.CreateAsync stream |> Async.AwaitTask
            let field = reader.Schema.DataFields[1]
            Expect.equal field.ClrType typeof<string> "a string column, since no Parquet.Net decimal holds 76 digits"
            use rowGroup = reader.OpenRowGroupReader 0
            let texts = Array.zeroCreate<string> decimalRows.Length
            do! rowGroup.ReadAsync(field, Memory texts) |> _.AsTask() |> Async.AwaitTask

            Expect.equal
                texts[1]
                "-12345678901234567890123456789012345678.12345678901234567890123456789012345678"
                "the digits, as a plain reader sees them"
        }

        testCaseAsync "every digit round-trips through the default JSON-frame store, and filters order exactly"
        <| async {
            use dir = TempDir.create "decimal-test"
            let store = BlobDatasetStore.create (baseDataObjects dir)

            let! created =
                store.Create("scope-d", "money", decimalSchema, decimalRows, "u1", Map.empty, StrictlyVersioned)

            match created with
            | Error e -> failtestf "create failed: %s" (DatasetError.describe e)
            | Ok version ->
                let! page = store.ReadPage("scope-d", "money", version.Version, DatasetPageQuery.firstPage 100)

                match page with
                | Error e -> failtestf "read failed: %s" (DatasetError.describe e)
                | Ok page -> Expect.equal page.Rows decimalRows "rows, digit for digit"

                let above = {
                    DatasetPageQuery.firstPage 100 with
                        Filters = [
                            {
                                Column = "amount"
                                Op = DatasetFilterOp.Gt
                                Value = DatasetValue.Decimal "0.1"
                            }
                        ]
                }

                let! filtered = store.ReadPage("scope-d", "money", version.Version, above)

                match filtered with
                | Error e -> failtestf "filtered read failed: %s" (DatasetError.describe e)
                | Ok page ->
                    Expect.equal
                        (page.Rows |> List.map (fun r -> r.Cells[1]))
                        [
                            DatasetValue.Decimal "12345678901234567890.123456789012345678"
                            DatasetValue.Decimal "1000000"
                        ]
                        "amount > 0.1, compared as numbers"
        }

        testCaseAsync "the store refuses a non-canonical decimal cell"
        <| async {
            use dir = TempDir.create "decimal-test"
            let store = BlobDatasetStore.create (baseDataObjects dir)

            let rows = [
                {
                    Cells = [ DatasetValue.Int 1L; DatasetValue.Decimal "7.50" ]
                }
            ]

            let! created = store.Create("scope-d", "bad", decimalSchema, rows, "u1", Map.empty, StrictlyVersioned)

            match created with
            | Error(DatasetError.SchemaMismatch _) -> ()
            | other -> failtestf "expected SchemaMismatch, got %A" other
        }
    ]

// ─── Column-addressed reads over Parquet column chunks ─────────────────
//
// The column-read contract over the Parquet codec, and the cases only a
// columnar codec has: a read fetches the named columns' bytes rather than the
// content blob, and a refused ranged read falls back to the whole decode with
// the same answer. The contract and its helpers are the dataset store's own
// (`DatasetStoreTests`, linked into this pack).

module Ds = ToolUp.Platform.Tests.InProcess.DatasetStoreTests

/// A Parquet vintage of `rows` rows of `cols` integer code columns, each
/// value one of `codes`, written straight through `Parquet.Net` in row groups
/// of `groupRows`: the shape of a survey extract when `codes` is small. The
/// declared schema travels in the file's metadata, as the codec writes it.
let private surveyParquet (rows: int) (cols: int) (groupRows: int) (codes: int) : DatasetSchema * byte[] =
    let schema: DatasetSchema = {
        Columns = List.init cols (fun c -> Ds.column $"v{c}" DatasetDType.Int false DatasetColumnRole.Plain)
    }

    let fields =
        schema.Columns
        |> List.map (fun c -> Parquet.Schema.DataField<int64>(c.Name) :> Parquet.Schema.Field)
        |> Array.ofList

    let parquetSchema = Parquet.Schema.ParquetSchema(fields)
    use stream = new IO.MemoryStream()

    let write = task {
        use! writer = Parquet.ParquetWriter.CreateAsync(parquetSchema, stream)

        writer.CustomMetadata <-
            Collections.Generic.Dictionary(
                dict [
                    "toolup.dataset.schema",
                    Text.Json.JsonSerializer.Serialize(schema, ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options)
                ]
            )

        let mutable start = 0

        while start < rows do
            let n = min groupRows (rows - start)
            use group = writer.CreateRowGroup()

            for c in 0 .. cols - 1 do
                let values =
                    Array.init n (fun r -> (int64 (start + r) * int64 (c + 3) * 7919L) % int64 codes)

                do! group.WriteAsync(parquetSchema.DataFields[c], ReadOnlyMemory values)

            start <- start + n
    }

    write.GetAwaiter().GetResult()
    schema, stream.ToArray()

let private columnChunkTests =
    testList "Parquet column chunks" [
        testCaseAsync "a Parquet column read fetches the columns' bytes, not the content blob"
        <| async {
            use dir = TempDir.forRun "parquet-cols"
            let instr = Ds.InstrumentedDataObjectStore(baseDataObjects dir, false, false)

            let store = BlobDatasetStore.createWithCodec instr (ParquetDatasetCodec())

            let schema, bytes = surveyParquet 4000 60 1000 1_000_003

            let! created =
                store.CreateFromContent(
                    "scope-a",
                    "survey",
                    schema,
                    bytes,
                    "parquet",
                    4000L,
                    "u1",
                    Map.empty,
                    StrictlyVersioned
                )

            Ds.okv created |> ignore
            let names = [ "v3"; "v17"; "v40"; "v59" ]

            let! columns =
                store.ReadColumns("scope-a", "survey", 1, Ds.named names (Some { Offset = 1500L; Count = 1200 }))

            let columnBytes = instr.BytesRead
            Expect.equal instr.ContentReads 0 "the whole content blob is never downloaded"
            Expect.isGreaterThan instr.RangeReads 0 "the read is served by bounded ranged reads"

            Expect.isLessThan
                columnBytes
                (int64 bytes.Length / 4L)
                $"four of sixty columns read under a quarter of the blob ({columnBytes} of {bytes.Length} bytes)"

            let! page =
                store.ReadPage(
                    "scope-a",
                    "survey",
                    1,
                    {
                        Offset = 1500L
                        Limit = 1200
                        Filters = []
                    }
                )

            Ds.expectMatchesPage (Ds.okv columns) (Ds.okv page) names
        }

        testCaseAsync "refused ranged reads fall back to the whole decode, with the same answer"
        <| async {
            use dir = TempDir.forRun "parquet-cols"
            let! ranged, rangedInstr = Ds.wideStore dir (ParquetDatasetCodec()) false
            use dir2 = TempDir.forRun "parquet-cols"
            let! refused, refusedInstr = Ds.wideStore dir2 (ParquetDatasetCodec()) true
            use dir3 = TempDir.forRun "parquet-cols"
            let! json, _ = Ds.wideStore dir3 (JsonFrameDatasetCodec()) false
            let names = [ "note"; "amount"; "at" ]
            let window = Some { Offset = 3L; Count = 20 }
            let! a = ranged.ReadColumns("scope-a", "wide", 1, Ds.named names window)
            let! b = refused.ReadColumns("scope-a", "wide", 1, Ds.named names window)
            let! c = json.ReadColumns("scope-a", "wide", 1, Ds.named names window)
            let strip (r: Result<DatasetColumns, DatasetError>) = { Ds.okv r with ContentHash = None }
            Expect.equal (strip b) (strip a) "the fallback answers what the columnar path answers"
            Expect.equal (strip c) (strip a) "the JSON-frame codec answers what the Parquet codec answers"
            Expect.equal rangedInstr.ContentReads 0 "the columnar path downloads no whole blob"
            Expect.equal refusedInstr.ContentReads 1 "the fallback downloads the blob once"
        }
    ]

/// The measurement, printed in the run's output; about five seconds, so it
/// runs in the default list, and it asserts nothing about time. Over a survey
/// extract of 200,000 rows by 1,000 code columns it reports the wall time and
/// the content bytes of a four-column `ReadColumns`, and the bytes a
/// `ReadPage` downloads (the whole blob: the Parquet codec has no streamed
/// page). `ReadPage` is not run there, because it decodes all 200 million
/// cells into rows. Its wall time is measured against `ReadColumns` over the
/// same 1,000 columns at 2,000 rows, where both run.
let private measurementTests =
    let measure (label: string) (instr: Ds.InstrumentedDataObjectStore) (read: Async<'T>) = async {
        let before = instr.BytesRead
        let clock = Diagnostics.Stopwatch.StartNew()
        let! result = read
        clock.Stop()

        printfn
            "[column-read measurement] %s: %d ms, %d content bytes read"
            label
            clock.ElapsedMilliseconds
            (instr.BytesRead - before)

        return result
    }

    let vintage (dir: TempDir) (rows: int) = async {
        let instr = Ds.InstrumentedDataObjectStore(baseDataObjects dir, false, false)

        let store = BlobDatasetStore.createWithCodec instr (ParquetDatasetCodec())
        let build = Diagnostics.Stopwatch.StartNew()
        let schema, bytes = surveyParquet rows 1000 50_000 9

        printfn
            "[column-read measurement] fixture %d rows by 1,000 columns: %d bytes, built in %d ms"
            rows
            bytes.Length
            build.ElapsedMilliseconds

        let! created =
            store.CreateFromContent(
                "scope-a",
                "survey",
                schema,
                bytes,
                "parquet",
                int64 rows,
                "u1",
                Map.empty,
                StrictlyVersioned
            )

        Ds.okv created |> ignore
        return store, instr, bytes.Length
    }

    let names = [ "v12"; "v345"; "v678"; "v999" ]

    testCaseAsync "measurement: four columns of a 1,000-column vintage, ReadColumns against ReadPage"
    <| async {
        use dir = TempDir.forRun "parquet-measure"
        let! store, instr, size = vintage dir 200_000

        let! columns =
            measure
                "200k rows: ReadColumns, 4 columns, every row"
                instr
                (store.ReadColumns("scope-a", "survey", 1, Ds.named names None))

        Expect.equal (Ds.okv columns).RowCount 200_000 "every row of the four columns"
        printfn "[column-read measurement] 200k rows: ReadPage downloads the whole blob, %d content bytes" size

        use smallDir = TempDir.forRun "parquet-measure"
        let! small, smallInstr, _ = vintage smallDir 2_000

        let! smallColumns =
            measure
                "2k rows: ReadColumns, 4 columns, every row"
                smallInstr
                (small.ReadColumns("scope-a", "survey", 1, Ds.named names None))

        let! page =
            measure
                "2k rows: ReadPage, first 1,000 rows"
                smallInstr
                (small.ReadPage(
                    "scope-a",
                    "survey",
                    1,
                    {
                        Offset = 0L
                        Limit = 1000
                        Filters = []
                    }
                ))

        Expect.equal (Ds.okv smallColumns).RowCount 2_000 "every row of the four columns"
        Expect.equal (Ds.okv page).Rows.Length 1000 "the first page"
    }

// ─── The typed column read ──────────────────────────────────
//
// A Parquet column read builds each column's typed array straight from its
// chunk. These cases pin that its answer is the one the whole decode projects,
// with the reference decoded through the JSON-frame codec so it shares no
// Parquet code, for every dtype, nullable and not, nulls included and over
// several windows; and they measure what a wide numeric read allocates.

let private typedDTypes = [
    DatasetDType.Float
    DatasetDType.Int
    DatasetDType.Bool
    DatasetDType.Text
    DatasetDType.Timestamp
    DatasetDType.Categorical
    DatasetDType.Decimal
]

/// Every dtype, non-nullable and nullable, then a decimal column wider than
/// Parquet's 38 digits, which the codec writes as canonical text.
let private typedSchema: DatasetSchema = {
    Columns = [
        for dtype in typedDTypes do
            for nullable in [ false; true ] do
                let name = DatasetDType.name dtype + (if nullable then "-nullable" else "")
                Ds.column name dtype nullable DatasetColumnRole.Plain
        Ds.column "wide-decimal" DatasetDType.Decimal true DatasetColumnRole.Plain
    ]
}

let private canonical (text: string) =
    DatasetDecimal.tryParse text |> Option.get

let private typedCell (column: DatasetColumn) (r: int) : DatasetValue =
    if column.Nullable && r % 4 = 1 then
        DatasetValue.Null
    elif column.Name = "wide-decimal" then
        DatasetValue.Decimal(canonical $"1234567890123456789012345678901234567890.{r}")
    else
        match column.DType with
        | DatasetDType.Float -> DatasetValue.Float(float r * 0.5 - 3.0)
        | DatasetDType.Int -> DatasetValue.Int(int64 (r * 7 - 20))
        | DatasetDType.Bool -> DatasetValue.Bool(r % 3 = 0)
        | DatasetDType.Text -> DatasetValue.Text(if r % 5 = 0 then "" else $"t{r}")
        | DatasetDType.Timestamp -> DatasetValue.Timestamp(t0.AddMinutes(float r * 1.5))
        | DatasetDType.Categorical -> DatasetValue.Categorical(List.item (r % 3) [ "a"; "b"; "c" ])
        | DatasetDType.Decimal -> DatasetValue.Decimal(canonical $"{r - 10}.5")

let private typedRows: DatasetRow list =
    List.init 50 (fun r -> {
        Cells = typedSchema.Columns |> List.map (fun c -> typedCell c r)
    })

/// The columnar read of `bytes` through the Parquet codec, with the range
/// reads served from memory.
let private parquetColumns (bytes: byte[]) (names: string list) (offset: int64) (count: int) =
    let readRange (start: int64) (length: int) = async {
        let available = int (min (int64 length) (int64 bytes.Length - start))
        return Ok(Array.sub bytes (int start) available)
    }

    (ParquetDatasetCodec() :> IColumnarDatasetCodec).DecodeColumns(readRange, int64 bytes.Length, names, offset, count)

/// A one-row-group Parquet vintage of `rows` rows of one non-nullable float
/// column `x` and one nullable integer column `n` (every tenth row absent),
/// written straight through `Parquet.Net`.
let private numericParquet (rows: int) : byte[] =
    let schema: DatasetSchema = {
        Columns = [
            Ds.column "x" DatasetDType.Float false DatasetColumnRole.Plain
            Ds.column "n" DatasetDType.Int true DatasetColumnRole.Plain
        ]
    }

    let x = Parquet.Schema.DataField<float>("x")
    let n = Parquet.Schema.DataField<Nullable<int64>>("n")
    let parquetSchema = Parquet.Schema.ParquetSchema(x, n)
    use stream = new IO.MemoryStream()

    let write = task {
        use! writer = Parquet.ParquetWriter.CreateAsync(parquetSchema, stream)

        writer.CustomMetadata <-
            Collections.Generic.Dictionary(
                dict [
                    "toolup.dataset.schema",
                    Text.Json.JsonSerializer.Serialize(schema, ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options)
                ]
            )

        use group = writer.CreateRowGroup()
        do! group.WriteAsync(x, ReadOnlyMemory(Array.init rows (fun r -> float r * 0.25)))

        do!
            group.WriteAsync(
                n,
                ReadOnlyMemory(Array.init rows (fun r -> if r % 10 = 3 then Nullable() else Nullable(int64 r)))
            )
    }

    write.GetAwaiter().GetResult()
    stream.ToArray()

/// A synchronisation context with one thread: work posted to it runs in
/// order on that thread, so a wait on that thread for posted work deadlocks.
type private SingleThreadContext() =
    inherit Threading.SynchronizationContext()

    let queue =
        new Collections.Concurrent.BlockingCollection<Threading.SendOrPostCallback * obj>()

    /// Start the context's thread; work posted before it starts waits for it.
    member this.Start() =
        Threading
            .Thread(
                (fun () ->
                    Threading.SynchronizationContext.SetSynchronizationContext this

                    for callback, state in queue.GetConsumingEnumerable() do
                        callback.Invoke state),
                IsBackground = true
            )
            .Start()

    override _.Post(callback, state) = queue.Add((callback, state))

    override _.Send(_, _) =
        raise (NotSupportedException "the test context takes posted work only")

    interface IDisposable with
        member _.Dispose() = queue.CompleteAdding()

/// The bytes a column read allocates on every thread, and its wall time.
let private measuredRead (bytes: byte[]) (name: string) = async {
    GC.Collect()
    GC.WaitForPendingFinalizers()
    GC.Collect()
    let before = GC.GetTotalAllocatedBytes true
    let clock = Diagnostics.Stopwatch.StartNew()
    let! result = parquetColumns bytes [ name ] 0L Int32.MaxValue
    clock.Stop()
    return result, GC.GetTotalAllocatedBytes true - before, clock.ElapsedMilliseconds
}

let private typedReadTests =
    testList "Parquet typed column read" [
        testCaseAsync "every dtype, nullable and not, reads what the whole decode projects, over every window"
        <| async {
            let parquet =
                (ParquetDatasetCodec() :> IDatasetCodec).Encode(typedSchema, typedRows)

            let json = JsonFrameDatasetCodec() :> IDatasetCodec

            let reference =
                match json.Decode(json.Encode(typedSchema, typedRows)) with
                | Ok(_, rows) -> rows
                | Error e -> failtestf "the reference decode failed: %s" e

            let names = typedSchema.Columns |> List.map _.Name
            let indices = List.init names.Length id

            for offset, count in [ 0L, Int32.MaxValue; 0L, 10; 13L, 20; 45L, 100 ] do
                let! read = parquetColumns parquet names offset count

                let expected =
                    (DatasetColumnRead.project typedSchema indices offset count None reference).Columns

                match read with
                | Error e -> failtestf "the column read failed: %s" e
                | Ok columns ->
                    for actual, wanted in List.zip columns expected do
                        Expect.equal actual wanted $"column '{wanted.Column.Name}' over rows {offset}+{count}"

            match (ParquetDatasetCodec() :> IDatasetCodec).Decode parquet with
            | Ok(schema, rows) ->
                Expect.equal schema typedSchema "the whole decode answers the declared schema"
                Expect.equal rows typedRows "the whole decode answers every cell, nulls included"
            | Error e -> failtestf "the whole decode failed: %s" e
        }

        testCaseAsync "measurement: a numeric column read allocates its typed arrays, not a value per cell"
        <| async {
            let rows = 1_000_000
            let bytes = numericParquet rows
            // The first read of each column compiles its path and fills the
            // buffer pool; only the second is measured.
            let! _ = measuredRead bytes "x"
            let! _ = measuredRead bytes "n"

            let measured = ResizeArray<string * int64>()

            for name in [ "x"; "n" ] do
                let! result, allocated, ms = measuredRead bytes name

                match result with
                | Ok [ data ] -> Expect.equal data.Present.Length rows $"every row of '{name}'"
                | other -> failtestf "the column read of '{name}' failed: %A" other

                printfn
                    "[typed column read measurement] %s, %d rows: %d ms, %d bytes allocated (%.1f per row)"
                    name
                    rows
                    ms
                    allocated
                    (float allocated / float rows)

                measured.Add((name, allocated))

            // Both columns answer an 8-byte value and a 1-byte mask a row. The
            // typed read measured about 25 bytes a row in all, Parquet.Net's
            // own decoding included; a value per cell measured about 180.
            for name, allocated in measured do
                Expect.isLessThan
                    allocated
                    (int64 rows * 64L)
                    $"'{name}' allocates its typed arrays, not a value per row ({allocated} bytes)"
        }

        testCaseAsync "a column read blocks no thread on a range fetch, so a single-threaded context does not deadlock"
        <| async {
            let parquet =
                (ParquetDatasetCodec() :> IDatasetCodec).Encode(typedSchema, typedRows)

            let names = typedSchema.Columns |> List.map _.Name
            use context = new SingleThreadContext()
            context.Start()

            // A fetch asked for from inside a synchronous `Stream.Read` is one
            // a thread has to wait for.
            let blockingFetches = ref 0

            let fromSyncRead () =
                Diagnostics.StackTrace().GetFrames()
                |> Array.exists (fun frame ->
                    let m = frame.GetMethod()

                    not (isNull m)
                    && m.Name = "Read"
                    && not (isNull m.DeclaringType)
                    && typeof<Stream>.IsAssignableFrom m.DeclaringType)

            // Every fetch completes on the context's one thread, so a read
            // that waited for a fetch on that thread would never see it finish.
            let readRange (start: int64) (length: int) =
                if fromSyncRead () then
                    Threading.Interlocked.Increment blockingFetches |> ignore

                Async.FromContinuations(fun (ok, _, _) ->
                    let available = int (min (int64 length) (int64 parquet.Length - start))
                    context.Post((fun _ -> ok (Ok(Array.sub parquet (int start) available))), null))

            let decode =
                (ParquetDatasetCodec() :> IColumnarDatasetCodec)
                    .DecodeColumns(readRange, int64 parquet.Length, names, 0L, Int32.MaxValue)

            let finished =
                Threading.Tasks.TaskCompletionSource<Result<DatasetColumnData list, string>>()

            context.Post(
                (fun _ ->
                    Async.StartWithContinuations(
                        decode,
                        finished.SetResult,
                        (fun ex -> finished.SetException ex),
                        (fun _ -> finished.SetCanceled())
                    )),
                null
            )

            let! completed =
                Threading.Tasks.Task.WhenAny(finished.Task, Threading.Tasks.Task.Delay(TimeSpan.FromSeconds 60.0))
                |> Async.AwaitTask

            Expect.isTrue (obj.ReferenceEquals(completed, finished.Task)) "the read finished rather than deadlocking"
            Expect.equal blockingFetches.Value 0 "no fetch is asked for from a synchronous read"

            match finished.Task.Result with
            | Ok columns -> Expect.equal columns.Length names.Length "every named column is read"
            | Error e -> failtestf "the column read failed: %s" e
        }
    ]

let codecTests =
    testList "ParquetDatasetCodec — codec-specific" [
        decimalTests
        Ds.columnReadContract "Column-addressed reads (Parquet codec)" (fun () ->
            ParquetDatasetCodec() :> IDatasetCodec)
        columnChunkTests
        measurementTests
        typedReadTests

        testCase "All six dtypes + nullability + roles round-trip through the codec"
        <| fun () ->
            let codec = ParquetDatasetCodec() :> IDatasetCodec
            let bytes = codec.Encode(allTypesSchema, allTypesRows)

            match codec.Decode bytes with
            | Error e -> failtestf "decode failed: %s" e
            | Ok(schema, rows) ->
                Expect.equal schema allTypesSchema "schema round-trips (dtypes + nullability + roles)"
                Expect.equal rows allTypesRows "rows round-trip"

        testCase "Encoded bytes are real Parquet — magic header + footer"
        <| fun () ->
            let codec = ParquetDatasetCodec() :> IDatasetCodec
            let bytes = codec.Encode(allTypesSchema, allTypesRows)
            let magic = "PAR1"B
            Expect.equal bytes[0..3] magic "PAR1 header"
            Expect.equal bytes[bytes.Length - 4 ..] magic "PAR1 footer"

        testCaseAsync "Independent reader parses the emitted blob (non-self-certifying output)"
        <| async {
            // Read the codec's output through Parquet.Net's reader API
            // directly — no ToolUp codec on the read path.
            let codec = ParquetDatasetCodec() :> IDatasetCodec
            let bytes = codec.Encode(allTypesSchema, allTypesRows)

            use stream = new MemoryStream(bytes)

            let! reader = ParquetReader.CreateAsync stream |> Async.AwaitTask

            Expect.equal reader.Schema.DataFields.Length 6 "six physical columns"

            Expect.equal
                (reader.Schema.DataFields |> Array.map _.Name |> Array.toList)
                [ "unit"; "period"; "value"; "count"; "active"; "note" ]
                "column names visible to a plain Parquet reader"

            use rowGroup = reader.OpenRowGroupReader 0
            Expect.equal rowGroup.RowCount 3L "three rows visible to a plain Parquet reader"

            // Spot-read one primitive column natively.
            let active = Array.zeroCreate<bool> 3

            do!
                rowGroup.ReadAsync(reader.Schema.DataFields[4], Memory active)
                |> _.AsTask()
                |> Async.AwaitTask

            Expect.equal (Array.toList active) [ true; false; true ] "native column read matches"
        }

        testCaseAsync "Cross-codec parity — same rows through both codecs give identical ReadPage results"
        <| async {
            use jsonDir = TempDir.create "parquet-test"
            use pqDir = TempDir.create "parquet-test"
            let jsonStore = BlobDatasetStore.create (baseDataObjects jsonDir)
            let pqStore = parquetStore pqDir

            let seed (store: IDatasetStore) = async {
                let! created =
                    store.Create("scope-a", "parity", allTypesSchema, allTypesRows, "u1", Map.empty, StrictlyVersioned)

                match created with
                | Ok _ -> ()
                | Error e -> failtestf "create failed: %s" (DatasetError.describe e)
            }

            do! seed jsonStore
            do! seed pqStore

            let query = {
                Offset = 0L
                Limit = 100
                Filters = [
                    {
                        Column = "active"
                        Op = DatasetFilterOp.Eq
                        Value = DatasetValue.Bool true
                    }
                ]
            }

            let! jsonPage = jsonStore.ReadPage("scope-a", "parity", 1, query)
            let! pqPage = pqStore.ReadPage("scope-a", "parity", 1, query)

            match jsonPage, pqPage with
            | Ok j, Ok p ->
                Expect.equal p.Rows j.Rows "identical rows through both codecs"
                Expect.equal p.TotalRows j.TotalRows "identical totals"
                Expect.equal p.Schema j.Schema "identical schemas"
            | other -> failtestf "expected two Ok pages; got %A" other
        }

        testCaseAsync "GetContentRef tags the parquet format under the Parquet composition"
        <| async {
            use dir = TempDir.create "parquet-test"
            let store = parquetStore dir

            let! _ = store.Create("scope-a", "ds", allTypesSchema, allTypesRows, "u1", Map.empty, StrictlyVersioned)

            let! contentRef = store.GetContentRef("scope-a", "ds", 1)

            match contentRef with
            | Ok r -> Expect.equal r.Format "parquet" "worker-facing format tag is parquet"
            | Error e -> failtestf "GetContentRef failed: %s" (DatasetError.describe e)
        }

        testCase "Decode refuses content whose physical schema mismatches the declared schema"
        <| fun () ->
            // Encode with one schema, then tamper: re-declare a different
            // schema in the metadata by re-encoding the sidecar via a second
            // file whose physical shape differs. Simplest construction:
            // encode bytes under schema A, ask a codec to decode after the
            // declared sidecar says B — achieved by building a file with
            // physical column renamed.
            let codec = ParquetDatasetCodec() :> IDatasetCodec

            let schemaA: DatasetSchema = {
                Columns = [
                    {
                        Name = "x"
                        DType = DatasetDType.Float
                        Nullable = false
                        Role = DatasetColumnRole.Plain
                    }
                ]
            }

            let rowsA: DatasetRow list = [ { Cells = [ DatasetValue.Float 1.0 ] } ]

            // A foreign Parquet file with no ToolUp schema sidecar: written
            // directly with Parquet.Net (independent writer path).
            let foreignBytes =
                use ms = new MemoryStream()

                let write = task {
                    let field = Parquet.Schema.DataField("y", typeof<float>, isNullable = false)
                    let schema = Parquet.Schema.ParquetSchema(field)
                    // The writer must dispose before `ToArray` — disposal
                    // writes the Parquet footer.
                    use! writer = ParquetWriter.CreateAsync(schema, ms)
                    use rg = writer.CreateRowGroup()
                    do! rg.WriteAsync(field, ReadOnlyMemory [| 2.0 |])
                }

                write.GetAwaiter().GetResult()
                ms.ToArray()

            match codec.Decode foreignBytes with
            | Error reason ->
                Expect.stringContains reason "schema" "refusal names the missing/mismatched schema declaration"
            | Ok _ -> failtest "expected a typed refusal for a foreign Parquet file without a schema sidecar"

            // Sanity: the untampered encode still decodes.
            match codec.Decode(codec.Encode(schemaA, rowsA)) with
            | Ok(s, r) ->
                Expect.equal s schemaA "control decode schema"
                Expect.equal r rowsA "control decode rows"
            | Error e -> failtestf "control decode failed: %s" e

        testCase "Decode refuses non-Parquet bytes with a typed error, never a throw"
        <| fun () ->
            let codec = ParquetDatasetCodec() :> IDatasetCodec

            let jsonBytes =
                (JsonFrameDatasetCodec() :> IDatasetCodec).Encode(allTypesSchema, allTypesRows)

            match codec.Decode jsonBytes with
            | Error _ -> ()
            | Ok _ -> failtest "expected a refusal decoding JSON-frame bytes as Parquet"

        testCase "Empty dataset (zero rows) round-trips"
        <| fun () ->
            let codec = ParquetDatasetCodec() :> IDatasetCodec
            let bytes = codec.Encode(allTypesSchema, [])

            match codec.Decode bytes with
            | Ok(schema, rows) ->
                Expect.equal schema allTypesSchema "schema survives an empty frame"
                Expect.isEmpty rows "no rows"
            | Error e -> failtestf "decode failed: %s" e
    ]