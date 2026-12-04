// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.DatasetStoreTests

open System
open System.Text.Json
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Testing

// ─── IDatasetStore conformance ──────────────────────────────────────────
//
// Binds the `IDatasetStoreContract` pack to the blob-backed `BlobDatasetStore`
// over a `DataObjectStore` over `LocalFileStorage` — the full default stack.
// Each factory call gets a fresh temp directory so tests never share state; a
// Parquet companion codec would run the same pack via `createWithCodec`.
//
// The `Ranged-read paging` list below covers the streamed `ReadPage` over
// bounded ranged reads: a range-decodable
// test codec + an instrumented store prove that the streamed path pages
// without downloading the whole content blob, matches the whole-blob path
// result-for-result, and falls back to it when ranged reads are refused (the
// encryption decorator's posture).

let internal freshDir () = TempDir.forRun "ds-test"

let internal baseDataObjects (dir: TempDir) =
    let blob = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
    DataObjectStore(blob) :> IDataObjectStore

// ─── Streaming test codec ────────────────────────────────────────────────
//
// A deliberately simple range-decodable wire: big-endian length-prefixed JSON
// frames — `[4-byte schema length][schema JSON]` then, per row,
// `[4-byte row length][row JSON]`. `DecodeChunk` re-reads the schema header on
// every call (the codec is stateless between calls — rule 4; the resume state
// is the byte-offset cursor) and then decodes at most `rowsPerChunk` rows,
// each via bounded range reads. Small `rowsPerChunk` values force genuinely
// multi-chunk paging in the tests.

let private writeLen (n: int) : byte[] = [| byte (n >>> 24); byte (n >>> 16); byte (n >>> 8); byte n |]

let private readLen (b: byte[]) (i: int) : int =
    (int b[i] <<< 24)
    ||| (int b[i + 1] <<< 16)
    ||| (int b[i + 2] <<< 8)
    ||| int b[i + 3]

type private ChunkedJsonCodec(rowsPerChunk: int) =
    static let jsonOptions = PlatformJson.options

    let frame (payload: byte[]) =
        Array.append (writeLen payload.Length) payload

    interface IDatasetCodec with
        member _.Format = "toolup-test-chunked-v1"

        member _.Encode(schema: DatasetSchema, rows: DatasetRow list) : byte[] =
            let head = frame (JsonSerializer.SerializeToUtf8Bytes(schema, jsonOptions))

            let body =
                rows
                |> List.map (fun r -> frame (JsonSerializer.SerializeToUtf8Bytes(r, jsonOptions)))

            Array.concat (head :: body)

        member _.Decode(content: byte[]) : Result<DatasetSchema * DatasetRow list, string> =
            try
                let schemaLen = readLen content 0

                let schema =
                    JsonSerializer.Deserialize<DatasetSchema>(Array.sub content 4 schemaLen, jsonOptions)

                let rows = ResizeArray<DatasetRow>()
                let mutable pos = 4 + schemaLen

                while pos < content.Length do
                    let rowLen = readLen content pos

                    rows.Add(JsonSerializer.Deserialize<DatasetRow>(Array.sub content (pos + 4) rowLen, jsonOptions))

                    pos <- pos + 4 + rowLen

                Ok(schema, List.ofSeq rows)
            with ex ->
                Error ex.Message

    interface IStreamingDatasetCodec with
        member _.DecodeChunk(readRange, size, cursor) = async {
            match! readRange 0L 4 with
            | Error e -> return Error e
            | Ok lenBytes when lenBytes.Length < 4 -> return Error "chunked frame: truncated schema length"
            | Ok lenBytes ->
                let schemaLen = readLen lenBytes 0

                match! readRange 4L schemaLen with
                | Error e -> return Error e
                | Ok schemaBytes ->
                    try
                        let schema = JsonSerializer.Deserialize<DatasetSchema>(schemaBytes, jsonOptions)

                        let start =
                            match cursor with
                            | Some c -> int64 c
                            | None -> int64 (4 + schemaLen)

                        let rec readRows (pos: int64) (acc: DatasetRow list) (count: int) = async {
                            if count >= rowsPerChunk || pos >= size then
                                let next = if pos >= size then None else Some(string pos)
                                return Ok(List.rev acc, next)
                            else
                                match! readRange pos 4 with
                                | Error e -> return Error e
                                | Ok lb when lb.Length < 4 -> return Error "chunked frame: truncated row length"
                                | Ok lb ->
                                    let rowLen = readLen lb 0

                                    match! readRange (pos + 4L) rowLen with
                                    | Error e -> return Error e
                                    | Ok rb when rb.Length < rowLen -> return Error "chunked frame: truncated row"
                                    | Ok rb ->
                                        let row = JsonSerializer.Deserialize<DatasetRow>(rb, jsonOptions)

                                        return! readRows (pos + 4L + int64 rowLen) (row :: acc) (count + 1)
                        }

                        match! readRows start [] 0 with
                        | Error e -> return Error e
                        | Ok(rows, next) -> return Ok(schema, rows, next)
                    with ex ->
                        return Error ex.Message
        }

// ─── Instrumented store ──────────────────────────────────────────────────
//
// Delegates to a real `DataObjectStore` while counting whole-blob content
// reads vs ranged reads, and optionally refusing the ranged surface — the
// size probe (a store with no range support at all) or the range read itself
// (the `EncryptedBlobStorage` posture: metadata works, mid-blob ciphertext
// ranges are refused).

type internal InstrumentedDataObjectStore(inner: IDataObjectStore, refuseSize: bool, refuseRange: bool) =
    let innerRanged = inner :?> IContentRangeReader
    let mutable contentReads = 0
    let mutable rangeReads = 0
    let mutable bytesRead = 0L

    member _.ContentReads = contentReads
    member _.RangeReads = rangeReads
    /// Every content byte handed back, whole or ranged.
    member _.BytesRead = bytesRead

    interface IDataObjectStore with
        member _.Save(a, b, c, d, e, f, g) = inner.Save(a, b, c, d, e, f, g)
        member _.Get(a, b) = inner.Get(a, b)
        member _.GetVersion(a, b, c) = inner.GetVersion(a, b, c)

        member _.GetContent(a, b) = async {
            contentReads <- contentReads + 1
            let! result = inner.GetContent(a, b)
            result |> Result.iter (fun bytes -> bytesRead <- bytesRead + int64 bytes.Length)
            return result
        }

        member _.ListVersions(a, b) = inner.ListVersions(a, b)
        member _.ListObjects(a) = inner.ListObjects(a)
        member _.Recover(a, b, c, d) = inner.Recover(a, b, c, d)
        member _.Delete(a, b) = inner.Delete(a, b)
        member _.Evict(a, b) = inner.Evict(a, b)
        member _.Purge(a) = inner.Purge(a)
        member _.Erase(a, b, c, d) = inner.Erase(a, b, c, d)

    interface IContentRangeReader with
        member _.GetContentSize(a, b) =
            if refuseSize then
                async { return Error(DataObjectError.StorageFailure "ranged reads refused (test double)") }
            else
                innerRanged.GetContentSize(a, b)

        member _.ReadContentRange(a, b, c, d) =
            if refuseRange then
                async { return Error(DataObjectError.StorageFailure "ranged reads refused (test double)") }
            else
                async {
                    rangeReads <- rangeReads + 1
                    let! result = innerRanged.ReadContentRange(a, b, c, d)
                    result |> Result.iter (fun bytes -> bytesRead <- bytesRead + int64 bytes.Length)
                    return result
                }

// ─── Ranged-read paging tests ────────────────────────────────────────────

let private schema: DatasetSchema = {
    Columns = [
        {
            Name = "name"
            DType = DatasetDType.Text
            Nullable = false
            Role = DatasetColumnRole.Plain
        }
        {
            Name = "value"
            DType = DatasetDType.Float
            Nullable = false
            Role = DatasetColumnRole.Plain
        }
    ]
}

let private mkRow (i: int) : DatasetRow = {
    Cells = [ DatasetValue.Text $"row-{i}"; DatasetValue.Float(float i * 10.0) ]
}

let private nineRows = List.init 9 mkRow

let internal okv =
    function
    | Ok v -> v
    | Error e -> failtestf "expected Ok; got %s" (DatasetError.describe e)

/// Create the same nine-row dataset in a fresh store built by `mkStore`.
let private seeded (mkStore: IDataObjectStore -> IDatasetStore) (dataObjects: IDataObjectStore) = async {
    let store = mkStore dataObjects
    let! created = store.Create("scope-a", "ds", schema, nineRows, "u1", Map.empty, StrictlyVersioned)
    okv created |> ignore
    return store
}

let private rangedReadTests =
    testList "Ranged-read paging (448.D #3)" [
        testCaseAsync "streamed ReadPage pages without downloading the whole content blob"
        <| async {
            use dir = freshDir ()
            let instr = InstrumentedDataObjectStore(baseDataObjects dir, false, false)

            let! store = seeded (fun d -> BlobDatasetStore.createWithCodec d (ChunkedJsonCodec(2))) instr

            let! page = store.ReadPage("scope-a", "ds", 1, { Offset = 3L; Limit = 2; Filters = [] })
            let p = okv page
            Expect.equal p.Rows [ mkRow 3; mkRow 4 ] "the offset window's rows come back typed"
            Expect.equal p.TotalRows 9L "unfiltered total comes from the row-count sidecar"
            Expect.equal p.Schema schema "the page is self-describing"
            Expect.equal instr.ContentReads 0 "the whole content blob is never downloaded"
            Expect.isGreaterThan instr.RangeReads 0 "the page is served by bounded ranged reads"
        }

        testCaseAsync "streamed ReadPage matches the whole-blob path result-for-result"
        <| async {
            use wholeBlobDir = freshDir ()
            use streamedDir = freshDir ()
            let! wholeBlob = seeded BlobDatasetStore.create (baseDataObjects wholeBlobDir)

            let! streamed =
                seeded (fun d -> BlobDatasetStore.createWithCodec d (ChunkedJsonCodec(2))) (baseDataObjects streamedDir)

            let queries: DatasetPageQuery list = [
                DatasetPageQuery.firstPage 100
                { Offset = 0L; Limit = 2; Filters = [] }
                { Offset = 2L; Limit = 3; Filters = [] }
                { Offset = 8L; Limit = 5; Filters = [] }
                {
                    Offset = 100L
                    Limit = 2
                    Filters = []
                }
                {
                    Offset = 0L
                    Limit = 100
                    Filters = [
                        {
                            Column = "value"
                            Op = DatasetFilterOp.Gte
                            Value = DatasetValue.Float 50.0
                        }
                    ]
                }
                {
                    Offset = 1L
                    Limit = 2
                    Filters = [
                        {
                            Column = "value"
                            Op = DatasetFilterOp.Gte
                            Value = DatasetValue.Float 50.0
                        }
                    ]
                }
            ]

            for query in queries do
                let! expected = wholeBlob.ReadPage("scope-a", "ds", 1, query)
                let! actual = streamed.ReadPage("scope-a", "ds", 1, query)
                Expect.equal (okv actual) (okv expected) $"streamed page equals whole-blob page for %A{query}"

            // A filter that does not fit the schema errors identically on both
            // paths — it is a semantic error, not a fallback trigger.
            let badFilter = {
                Offset = 0L
                Limit = 10
                Filters = [
                    {
                        Column = "value"
                        Op = DatasetFilterOp.Gt
                        Value = DatasetValue.Text "oops"
                    }
                ]
            }

            let! expectedErr = wholeBlob.ReadPage("scope-a", "ds", 1, badFilter)
            let! actualErr = streamed.ReadPage("scope-a", "ds", 1, badFilter)

            match expectedErr, actualErr with
            | Error(DatasetError.SchemaMismatch _), Error(DatasetError.SchemaMismatch _) -> ()
            | other -> failtestf "expected SchemaMismatch on both paths; got %A" other
        }

        testCaseAsync "refused range reads fall back to the whole-blob path (encryption posture)"
        <| async {
            // The EncryptedBlobStorage shape: the size probe works (ciphertext
            // metadata) but the mid-blob range read is refused.
            use dir = freshDir ()
            let instr = InstrumentedDataObjectStore(baseDataObjects dir, false, true)

            let! store = seeded (fun d -> BlobDatasetStore.createWithCodec d (ChunkedJsonCodec(2))) instr

            let! page = store.ReadPage("scope-a", "ds", 1, { Offset = 3L; Limit = 2; Filters = [] })
            let p = okv page
            Expect.equal p.Rows [ mkRow 3; mkRow 4 ] "the fallback serves the identical window"
            Expect.equal p.TotalRows 9L "the fallback computes the identical total"
            Expect.isGreaterThan instr.ContentReads 0 "the fallback downloaded the whole blob"
        }

        testCaseAsync "a refused size probe falls back to the whole-blob path"
        <| async {
            use dir = freshDir ()
            let instr = InstrumentedDataObjectStore(baseDataObjects dir, true, true)

            let! store = seeded (fun d -> BlobDatasetStore.createWithCodec d (ChunkedJsonCodec(2))) instr

            let! page = store.ReadPage("scope-a", "ds", 1, DatasetPageQuery.firstPage 100)
            let p = okv page
            Expect.equal p.Rows nineRows "all rows via the fallback"
            Expect.equal p.TotalRows 9L "total via the fallback"
            Expect.isGreaterThan instr.ContentReads 0 "the fallback downloaded the whole blob"
        }

        testCaseAsync "DataObjectStore serves bounded content ranges by content hash"
        <| async {
            use dir = freshDir ()
            let dataObjects = baseDataObjects dir
            let ranged = dataObjects :?> IContentRangeReader
            let content = Array.init 100 byte

            let! saved = dataObjects.Save("scope-a", "obj", content, "test.bytes", "u1", Map.empty, Versioned)

            let hash =
                match saved with
                | Ok d -> d.ContentHash
                | Error e -> failtestf "save failed: %A" e

            match! ranged.GetContentSize("scope-a", hash) with
            | Ok size -> Expect.equal size 100L "size probe reports the content length"
            | Error e -> failtestf "size probe failed: %A" e

            let! first = ranged.ReadContentRange("scope-a", hash, 0L, 40)
            let! second = ranged.ReadContentRange("scope-a", hash, 40L, 60)
            let! overshoot = ranged.ReadContentRange("scope-a", hash, 40L, 1000)
            let! pastEof = ranged.ReadContentRange("scope-a", hash, 100L, 10)

            match first, second, overshoot, pastEof with
            | Ok a, Ok b, Ok o, Ok p ->
                Expect.equal (Array.append a b) content "concatenated ranges byte-equal the content"
                Expect.equal o b "an overshooting length clamps at EOF"
                Expect.isEmpty p "a past-EOF offset reads empty, not an error"
            | other -> failtestf "expected Ok ranges; got %A" other
        }
    ]

// ─── Column-addressed reads ──────────────────────────────────────────────
//
// `ReadColumns` answers a vintage's named columns as typed arrays, and every
// answer is checked cell for cell against `ReadPage` over the same rows. The
// contract runs here over the JSON-frame codec (the whole-decode projection);
// the Parquet pack runs it over the Parquet codec (column chunks over bounded
// ranged reads) beside the cases only a columnar codec has, which is why the
// helpers below are internal and this file is linked into that pack.

let private colT0 = DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)

let internal column (name: string) (dtype: DatasetDType) (nullable: bool) (role: DatasetColumnRole) : DatasetColumn = {
    Name = name
    DType = dtype
    Nullable = nullable
    Role = role
}

/// Every dtype, nullable columns holding nulls, and two roles.
let internal wideSchema: DatasetSchema = {
    Columns = [
        column "unit" DatasetDType.Categorical false DatasetColumnRole.PanelUnit
        column "at" DatasetDType.Timestamp false DatasetColumnRole.PanelPeriod
        column "score" DatasetDType.Float true DatasetColumnRole.Plain
        column "count" DatasetDType.Int true DatasetColumnRole.Plain
        column "flag" DatasetDType.Bool true DatasetColumnRole.Plain
        column "note" DatasetDType.Text true DatasetColumnRole.Plain
        column "amount" DatasetDType.Decimal true DatasetColumnRole.Plain
        column "outcome" DatasetDType.Float false DatasetColumnRole.Target
    ]
}

let private wideRow (i: int) : DatasetRow =
    let orNull (keep: bool) (v: DatasetValue) = if keep then v else DatasetValue.Null

    {
        Cells = [
            DatasetValue.Categorical $"u{i % 4}"
            DatasetValue.Timestamp(colT0.AddDays(float i))
            orNull (i % 3 <> 0) (DatasetValue.Float(float i / 4.0))
            orNull (i % 5 <> 0) (DatasetValue.Int(int64 (i * 7)))
            orNull (i % 2 = 0) (DatasetValue.Bool(i % 4 = 0))
            orNull (i % 6 <> 1) (DatasetValue.Text $"note {i}")
            orNull (i % 7 <> 2) (DatasetValue.Decimal $"{i}.25")
            DatasetValue.Float(float i * 1.5)
        ]
    }

let internal wideRows = List.init 40 wideRow

let internal named (names: string list) (rows: DatasetRowRange option) : DatasetColumnQuery = {
    Columns = names |> List.map DatasetColumnSelector.Named
    Rows = rows
}

/// A store over an instrumented data-object store, seeded with the wide rows.
let internal wideStore (dir: TempDir) (codec: IDatasetCodec) (refuseRange: bool) = async {
    let instr = InstrumentedDataObjectStore(baseDataObjects dir, false, refuseRange)
    let store = BlobDatasetStore.createWithCodec instr codec
    let! created = store.Create("scope-a", "wide", wideSchema, wideRows, "u1", Map.empty, StrictlyVersioned)
    okv created |> ignore
    return store, instr
}

/// Assert a column block equals, cell for cell, the same columns of a page.
let internal expectMatchesPage (columns: DatasetColumns) (page: DatasetPage) (names: string list) =
    Expect.equal columns.RowCount (List.length page.Rows) "the block holds the page's rows"
    Expect.equal (columns.Columns |> List.map _.Column.Name) names "the columns come back in the order asked"

    for data in columns.Columns do
        let index = DatasetSchema.indexOf data.Column.Name page.Schema |> Option.get

        let expected = page.Rows |> List.map (fun r -> List.item index r.Cells)
        let actual = List.init columns.RowCount (DatasetColumnRead.cell data)
        Expect.equal actual expected $"column '{data.Column.Name}' equals the page's column"

        Expect.equal
            (List.ofArray data.Present)
            (expected |> List.map (fun c -> c <> DatasetValue.Null))
            $"column '{data.Column.Name}' marks the page's nulls absent"

let private allRows: DatasetPageQuery = {
    Offset = 0L
    Limit = 1000
    Filters = []
}

/// The column-read cases every codec answers alike, over a store composed
/// with `codec`.
let columnReadContract (name: string) (codec: unit -> IDatasetCodec) =
    testList name [
        testCaseAsync "a projection equals the same columns of ReadPage, nulls masked alike"
        <| async {
            use dir = freshDir ()
            let! store, _ = wideStore dir (codec ()) false
            let names = [ "amount"; "unit"; "score"; "flag"; "note"; "count"; "at" ]
            let! columns = store.ReadColumns("scope-a", "wide", 1, named names None)
            let! page = store.ReadPage("scope-a", "wide", 1, allRows)
            let columns = okv columns
            expectMatchesPage columns (okv page) names
            Expect.equal columns.Offset 0L "an unwindowed read starts at the first row"
        }

        testCaseAsync "a row window equals the same window of ReadPage"
        <| async {
            use dir = freshDir ()
            let! store, _ = wideStore dir (codec ()) false
            let names = [ "score"; "note" ]
            let! columns = store.ReadColumns("scope-a", "wide", 1, named names (Some { Offset = 7L; Count = 11 }))

            let! page =
                store.ReadPage(
                    "scope-a",
                    "wide",
                    1,
                    {
                        Offset = 7L
                        Limit = 11
                        Filters = []
                    }
                )

            expectMatchesPage (okv columns) (okv page) names
            Expect.equal (okv columns).Offset 7L "the block says where its rows start"
        }

        testCaseAsync "a window past the last row is clipped there"
        <| async {
            use dir = freshDir ()
            let! store, _ = wideStore dir (codec ()) false

            let! columns =
                store.ReadColumns("scope-a", "wide", 1, named [ "count" ] (Some { Offset = 35L; Count = 50 }))

            Expect.equal (okv columns).RowCount 5 "only the five rows that exist come back"
        }

        testCaseAsync "a role selector names its columns, and a column named twice comes back once"
        <| async {
            use dir = freshDir ()
            let! store, _ = wideStore dir (codec ()) false

            let query: DatasetColumnQuery = {
                Columns = [
                    DatasetColumnSelector.WithRole DatasetColumnRole.Target
                    DatasetColumnSelector.Named "outcome"
                    DatasetColumnSelector.WithRole DatasetColumnRole.PanelUnit
                ]
                Rows = None
            }

            let! columns = store.ReadColumns("scope-a", "wide", 1, query)
            let! page = store.ReadPage("scope-a", "wide", 1, allRows)
            expectMatchesPage (okv columns) (okv page) [ "outcome"; "unit" ]
        }

        testCaseAsync "the answer carries the version's content hash"
        <| async {
            use dir = freshDir ()
            let! store, _ = wideStore dir (codec ()) false
            let! columns = store.ReadColumns("scope-a", "wide", 1, named [ "unit" ] None)
            let! version = store.GetVersion("scope-a", "wide", 1)
            Expect.equal (okv columns).ContentHash (Some (okv version).ContentHash) "the hash is the version's"
        }

        testCaseAsync "an unknown column is refused by name, with the available set"
        <| async {
            use dir = freshDir ()
            let! store, _ = wideStore dir (codec ()) false
            let! refused = store.ReadColumns("scope-a", "wide", 1, named [ "unit"; "weight" ] None)

            match refused with
            | Error(DatasetError.SchemaMismatch reason) ->
                Expect.stringContains reason "'weight'" "the refusal names the unknown column"
                Expect.stringContains reason "unit, at, score" "the refusal names the available columns"
            | other -> failtestf "expected SchemaMismatch; got %A" other
        }

        testCaseAsync "a role no column carries is refused by name"
        <| async {
            use dir = freshDir ()
            let! store, _ = wideStore dir (codec ()) false

            let query: DatasetColumnQuery = {
                Columns = [
                    DatasetColumnSelector.Named "unit"
                    DatasetColumnSelector.WithRole DatasetColumnRole.Target
                ]
                Rows = None
            }

            let! ok = store.ReadColumns("scope-a", "wide", 1, query)
            Expect.isOk ok "a role some column carries is answered"

            let schemaNoTarget = {
                Columns = wideSchema.Columns |> List.filter (fun c -> c.Role <> DatasetColumnRole.Target)
            }

            let rowsNoTarget =
                wideRows |> List.map (fun r -> { Cells = List.truncate 7 r.Cells })

            let! created = store.Create("scope-a", "plain", schemaNoTarget, rowsNoTarget, "u1", Map.empty, Versioned)
            okv created |> ignore
            let! refused = store.ReadColumns("scope-a", "plain", 1, query)

            match refused with
            | Error(DatasetError.SchemaMismatch reason) ->
                Expect.stringContains reason "Target" "the refusal names the role"
            | other -> failtestf "expected SchemaMismatch; got %A" other
        }

        testCaseAsync "a read wider than the cap is refused naming the cap, before any content is read"
        <| async {
            use dir = freshDir ()
            let! store, instr = wideStore dir (codec ()) false
            let c = codec ()
            // The recorded row count, not the bytes, sizes the read: a vintage
            // declaring 20 million rows asks for 40 million cells over two columns.
            let! big =
                store.CreateFromContent(
                    "scope-a",
                    "big",
                    wideSchema,
                    c.Encode(wideSchema, wideRows),
                    c.Format,
                    20_000_000L,
                    "u1",
                    Map.empty,
                    StrictlyVersioned
                )

            okv big |> ignore
            let before = instr.BytesRead
            let! refused = store.ReadColumns("scope-a", "big", 1, named [ "unit"; "score" ] None)

            match refused with
            | Error(DatasetError.InvalidPage reason) ->
                Expect.stringContains reason (string DatasetColumnRead.MaxCells) "the refusal names the cap"
            | other -> failtestf "expected InvalidPage; got %A" other

            Expect.equal instr.BytesRead before "nothing was read to refuse"

            let! windowed =
                store.ReadColumns("scope-a", "big", 1, named [ "unit"; "score" ] (Some { Offset = 0L; Count = 10 }))

            Expect.equal (okv windowed).RowCount 10 "the same read in a row window is answered"
        }

        testCaseAsync "malformed queries are refused"
        <| async {
            use dir = freshDir ()
            let! store, _ = wideStore dir (codec ()) false

            let! empty = store.ReadColumns("scope-a", "wide", 1, { Columns = []; Rows = None })
            let! negative = store.ReadColumns("scope-a", "wide", 1, named [ "unit" ] (Some { Offset = -1L; Count = 1 }))
            let! zero = store.ReadColumns("scope-a", "wide", 1, named [ "unit" ] (Some { Offset = 0L; Count = 0 }))
            let! missing = store.ReadColumns("scope-a", "wide", 9, named [ "unit" ] None)

            for r in [ empty; negative; zero ] do
                match r with
                | Error(DatasetError.InvalidPage _) -> ()
                | other -> failtestf "expected InvalidPage; got %A" other

            Expect.equal missing (Error(DatasetError.VersionNotFound 9)) "a missing version is typed"
        }
    ]

/// A source answering one frame for any query, encoded by the JSON-frame codec.
let private frameSource (frameSchema: DatasetSchema) (rows: DatasetRow list) =
    let codec = JsonFrameDatasetCodec() :> IDatasetCodec

    { new IDataSource with
        member _.Kind = "InMemory"
        member _.Capabilities = ConnectorCapabilities.none
        member _.Connect _ = async { return Ok() }
        member _.ListTables _ = async { return Ok [] }
        member _.GetSchema(_, _) = async { return Ok { TableName = ""; Columns = [] } }
        member _.Query(_, _) = async { return Ok(codec.Encode(frameSchema, rows)) }
    }

let private virtualColumnTests =
    testCaseAsync "a virtual binding projects its source's columns as ReadPage pages them"
    <| async {
        let config: DataSourceConfig = {
            Id = "insitu"
            Name = "in-situ store"
            Kind = "InMemory"
            ConnectionScope = Map.empty
            CredentialKey = ""
            Tables = None
            Tags = Map.empty
        }

        let binding: VirtualBinding = {
            SourceRef = "InMemory"
            QuerySpec = "SELECT * FROM wide"
            Watermark = "snap-1"
            Fidelity = SnapshotFidelity.Exact
        }

        let reader =
            VirtualDatasetReader(frameSource wideSchema wideRows, JsonFrameDatasetCodec(), wideSchema, config)

        let names = [ "score"; "unit" ]
        let! columns = reader.ReadColumns("scope-a", binding, named names (Some { Offset = 4L; Count = 9 }))
        let! page = reader.ReadPage("scope-a", binding, { Offset = 4L; Limit = 9; Filters = [] })
        expectMatchesPage (okv columns) (okv page) names
        Expect.equal (okv columns).ContentHash None "a virtual read has no stored content to hash"

        let! refused = reader.ReadColumns("scope-a", binding, named [ "weight" ] None)

        match refused with
        | Error(DatasetError.SchemaMismatch reason) -> Expect.stringContains reason "'weight'" "named"
        | other -> failtestf "expected SchemaMismatch; got %A" other
    }

let tests =
    let factory () : IDatasetStore =
        BlobDatasetStore.create (baseDataObjects (freshDir ()))

    testList "DatasetStore" [
        IDatasetStoreContract.tests "BlobDatasetStore (blob-backed, JSON-frame codec)" factory
        rangedReadTests
        testList "Column-addressed reads" [
            columnReadContract "JSON-frame codec" (fun () -> JsonFrameDatasetCodec() :> IDatasetCodec)
            virtualColumnTests
        ]
    ]