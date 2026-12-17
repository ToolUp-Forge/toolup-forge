// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.FactStorageJsonDecodeTests

// ─── The stored JSON of a fact's value, read from the reader ─────────
//
// `FactStorageJson`'s value converter reads a stored value straight from
// the `Utf8JsonReader` it is handed, and a row's map of values has a
// converter of its own. Before, each value was parsed into a document of its
// own and each map read every value through a nested deserialisation. That
// reader is kept below as the REFERENCE, exactly as it stood, and this pack
// holds the two to one language:
//
//   1. every stored fixture the tier holds, every value a delegated store
//      writes, and generated values of every `FactValue` case read to equal
//      values through both;
//   2. every malformed input is refused by both, with the same exception
//      type and path, and each refusal is the one the case means to reach;
//   3. after a value the reader stands where the reference left it: inside
//      an array, inside a map, and followed by another member;
//   4. what is written is unchanged.
//
// The timing test prints one block's decode through each; it asserts
// nothing about time.

open System
open System.Diagnostics
open System.Text
open System.Text.Json
open System.Text.Json.Serialization
open Expecto
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.Infra
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.KernelFixtures
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Remoting.Json.SystemTextJson

// ─── The reference: the reader as it stood ───────────────────────────

/// The converters `FactStorageJson.options` held before values were read
/// from the reader, verbatim but for their names.
module private Reference =

    type InstantConverter() =
        inherit JsonConverter<Instant>()

        override _.Write(writer: Utf8JsonWriter, value: Instant, _: JsonSerializerOptions) =
            JsonSerializer.Serialize(writer, Instant.toDateTime value, PlatformJson.options)

        override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
            JsonSerializer.Deserialize<DateTime>(&reader, PlatformJson.options)
            |> Instant.ofDateTime

    let private number (e: JsonElement) =
        if e.ValueKind <> JsonValueKind.Number then
            raise (JsonException "a stored fact value's number is not a JSON number")

        DecimalText.parse (e.GetRawText())

    let private address (e: JsonElement) =
        match SeriesAddress.tryParse (e.GetString()) with
        | Some a -> a
        | None -> raise (JsonException "a stored series address does not parse")

    let private pair (e: JsonElement) =
        e.ValueKind = JsonValueKind.Array && e.GetArrayLength() = 2

    let private valueOf (element: JsonElement) : FactValue =
        let members =
            if element.ValueKind = JsonValueKind.Object then
                List.ofSeq (element.EnumerateObject())
            else
                []

        match members with
        | [ p ] ->
            let v = p.Value

            match p.Name, v.ValueKind with
            | "Scalar", _ -> Scalar(number v)
            | "Interval", _ when pair v -> Interval(number v[0], number v[1])
            | "Series", JsonValueKind.String -> Series(address v, None)
            | "Series", _ when pair v -> Series(address v[0], Some(v[1].GetString()))
            | "Distribution", JsonValueKind.Object ->
                v.EnumerateObject()
                |> Seq.map (fun b -> b.Name, number b.Value)
                |> Map.ofSeq
                |> Distribution
            | "Categorical", JsonValueKind.String -> Categorical(v.GetString())
            | "Absent", JsonValueKind.String -> Absent(v.GetString())
            | name, _ -> raise (JsonException(sprintf "a stored fact value has an unreadable case '%s'" name))
        | _ -> raise (JsonException "a stored fact value is not a one-member object")

    type FactValueConverter() =
        inherit JsonConverter<FactValue>()

        override _.Write(w: Utf8JsonWriter, value: FactValue, _: JsonSerializerOptions) =
            let number (d: DecimalText) = w.WriteRawValue d.Text
            w.WriteStartObject()

            match value with
            | Scalar d ->
                w.WritePropertyName "Scalar"
                number d
            | Interval(low, high) ->
                w.WritePropertyName "Interval"
                w.WriteStartArray()
                number low
                number high
                w.WriteEndArray()
            | Series(seriesAddress, None) -> w.WriteString("Series", seriesAddress.Text)
            | Series(seriesAddress, Some locator) ->
                w.WritePropertyName "Series"
                w.WriteStartArray()
                w.WriteStringValue seriesAddress.Text
                w.WriteStringValue locator
                w.WriteEndArray()
            | Distribution buckets ->
                w.WritePropertyName "Distribution"
                w.WriteStartObject()

                for KeyValue(bucket, v) in buckets do
                    w.WritePropertyName bucket
                    number v

                w.WriteEndObject()
            | Categorical label -> w.WriteString("Categorical", label)
            | Absent reason -> w.WriteString("Absent", reason)

            w.WriteEndObject()

        override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
            use document = JsonDocument.ParseValue(&reader)
            valueOf document.RootElement

    let options: JsonSerializerOptions =
        let o = FableConverters.create ()
        o.Converters.Insert(0, InstantConverter())
        o.Converters.Insert(0, FactValueConverter())
        o

// ─── A delegated table, written and compacted in memory ──────────────

module private Block =

    let TableId = "decode-block"

    let Metrics = [ for i in 0..39 -> sprintf "m%02d" i ]

    let Shops = 160

    let private registry: IMetricRegistry =
        MetricRegistry.build [
            for m in Metrics ->
                {
                    MetricRegistration.Module = "decode"
                    Definition = metric m m "count" "count" ""
                }
        ] [
            {
                SubjectRegistration.Module = "decode"
                Definition = {
                    Id = "sites"
                    Name = "Sites"
                    Levels = [ "region"; "shop" ]
                    Calendar = None
                }
            }
        ]

    let private definition: FactTableDefinition = {
        Id = TableId
        SchemaVersion = 1
        Hierarchy = "sites"
        Level = "shop"
        Columns = [ for m in Metrics -> FactTableDefinition.column m FactTableValueShape.Scalar ]
        PeriodGrain = FactTablePeriodGrain.Day
        ProducingOperation = "decode-load"
        RefreshCadence = TimeSpan.FromDays 1.0
        HistoryMode = FactTableHistoryMode.AppendByRun
        Disclosure = FactTableDisclosure.Surfaceable
        Requirement = FactTableRequirement.Optional
    }

    let private dayStart (n: int) =
        DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(float (n - 1))

    let private day (n: int) : TemporalExtent =
        period (dayStart n) (dayStart (n + 1)) (Some((dayStart n).ToString "yyyy-MM-dd"))

    /// A value of every scale a loaded figure has, and now and then a gap.
    let private valueOf (shop: int) (column: int) (n: int) : FactValue =
        match (shop * 41 + column * 7 + n) % 23 with
        | 0 -> Absent "not reported"
        | k when k % 3 = 0 -> scalar (decimal (shop * 1000 + column * 10 + n))
        | k when k % 3 = 1 -> scalar (decimal (shop * 37 + column) + 0.25m * decimal k)
        | k -> scalar (decimal (shop + column + n) / 1000m - 3.5m)

    let private rowsOf (n: int) : FactTableRow list = [
        for shop in 0 .. Shops - 1 ->
            {
                Subject = [ sprintf "region-%d" (shop % 4); sprintf "shop-%03d" shop ]
                Period = day n
                Values = Map.ofList [ for c, m in List.indexed Metrics -> m, valueOf shop c n ]
            }
    ]

    /// The storage a delegated store wrote `days` daily runs of the table
    /// into and then compacted, and the scope's container.
    let written (days: int) : InMemoryBlobStorage * string =
        let ticks = ref 0

        let clock () =
            ticks.Value <- ticks.Value + 1
            DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(float ticks.Value)

        let memory = InMemoryBlobStorage()
        let blobs = memory :> IBlobStorage
        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

        let mints =
            BlobFactStore.createWithRegistryAndClock blobs events (Some registry) clock

        let tables =
            FactTableRegistry.build [
                {
                    FactTableRegistration.Module = "decode"
                    Definition = definition
                }
            ] [ BindFactTable(TableId, DelegateFact.Destination) ]

        let delegates =
            match DelegateFacts.resolve tables (Some registry) [ TableId ] with
            | Ok ds -> ds
            | Error e -> failtestf "resolve: %s" e

        let store = DelegatedFactStore.create mints blobs delegates (Some registry) clock

        let writer =
            DelegatedFactStore.writer
                None
                blobs
                events
                tables
                (Some registry)
                delegates
                (fun () -> Some(store :> IFactStore))
                clock

        let container = "decode-" + Guid.NewGuid().ToString("N")
        let scope = TestScope.resolved container

        let ok label (r: Async<Result<'T, FactTableWriteError>>) =
            match Async.RunSynchronously r with
            | Ok v -> v
            | Error e -> failtestf "%s: %s" label (FactTableWriteError.describe e)

        for n in 1..days do
            let options =
                FactTableRunOptions.none
                |> FactTableRunOptions.withInputs [ sprintf "sha256:%064d" n ]
                |> FactTableRunOptions.forSlice (day n)

            let run = ok "open" (writer.OpenRun(scope, TableId, options = options))
            ok "write" (writer.WriteRows(scope, run.RunId, rowsOf n)) |> ignore
            ok "commit" (writer.Commit(scope, run.RunId)) |> ignore

        store.Compact scope |> Async.RunSynchronously |> ignore
        memory, container

    /// Every blob under `prefix`, with its bytes.
    let blobsUnder (memory: InMemoryBlobStorage) (container: string) (prefix: string) : (string * byte[]) list =
        let blobs = memory :> IBlobStorage

        blobs.List(container, prefix)
        |> Async.RunSynchronously
        |> List.sort
        |> List.map (fun name ->
            match blobs.Download(container, name) |> Async.RunSynchronously with
            | Ok bytes -> name, bytes
            | Error e -> failtestf "download %s: %s" name e)

    /// The world written once for the pack: 24 daily runs, compacted.
    let world = lazy (written 24)

// ─── One language: what each reads, and where it leaves the reader ───

/// What a read came to: a value, or a refusal's exception type, path and
/// message.
type private Outcome<'T> =
    | Read of 'T
    | Refused of kind: Type * path: string * message: string

let private outcomeOf (read: unit -> 'T) : Outcome<'T> =
    try
        Read(read ())
    with ex ->
        let path =
            match ex with
            | :? JsonException as j -> j.Path
            | _ -> null

        Refused(ex.GetType(), path, ex.Message)

let private deserialised<'T> (options: JsonSerializerOptions) (bytes: byte[]) : Outcome<'T> =
    outcomeOf (fun () -> JsonSerializer.Deserialize<'T>(ReadOnlySpan bytes, options))

/// The reader options the serializer reads with under `options`.
let private readerOptions (options: JsonSerializerOptions) =
    JsonReaderOptions(
        AllowTrailingCommas = options.AllowTrailingCommas,
        CommentHandling = options.ReadCommentHandling,
        MaxDepth = (if options.MaxDepth = 0 then 64 else options.MaxDepth)
    )

/// A buffer of `bytes` in two segments, split at `at`.
type private Segment(memory: ReadOnlyMemory<byte>, index: int64) as this =
    inherit System.Buffers.ReadOnlySequenceSegment<byte>()

    do
        this.Memory <- memory
        this.RunningIndex <- index

    member this.Then(next: ReadOnlyMemory<byte>) =
        let segment = Segment(next, this.RunningIndex + int64 this.Memory.Length)
        this.Next <- segment
        segment

let private split (bytes: byte[]) (at: int) : System.Buffers.ReadOnlySequence<byte> =
    let first = Segment(ReadOnlyMemory(bytes, 0, at), 0L)
    let last = first.Then(ReadOnlyMemory(bytes, at, bytes.Length - at))
    System.Buffers.ReadOnlySequence<byte>(first, 0, last, last.Memory.Length)

/// Where the reader stood after the converter returned or refused, and every
/// token after it: the converter's outcome, the token it left the reader on,
/// the bytes consumed, the depth, and the rest of the document's tokens.
type private Stand = {
    Outcome: Outcome<FactValue>
    Token: JsonTokenType
    Consumed: int64
    Depth: int
    Rest: string list
}

/// `FactValue`'s converter under `options`, driven by hand over `reader`
/// after `before` tokens: the converter as the serializer calls it, sharing
/// the reader with whatever holds the value.
let private drive (options: JsonSerializerOptions) (reader: byref<Utf8JsonReader>) (before: int) : Stand =
    let converter = options.GetConverter typeof<FactValue> :?> JsonConverter<FactValue>

    for _ in 1..before do
        reader.Read() |> ignore

    let outcome =
        try
            Read(converter.Read(&reader, typeof<FactValue>, options))
        with ex ->
            Refused(ex.GetType(), null, ex.Message)

    let token, consumed, depth =
        reader.TokenType, reader.BytesConsumed, reader.CurrentDepth

    let rest = ResizeArray()

    match outcome with
    | Read _ ->
        try
            while reader.Read() do
                rest.Add(string reader.TokenType)
        with ex ->
            rest.Add(ex.GetType().Name + ": " + ex.Message)
    | Refused _ -> ()

    {
        Outcome = outcome
        Token = token
        Consumed = consumed
        Depth = depth
        Rest = List.ofSeq rest
    }

let private driveSpan (options: JsonSerializerOptions) (bytes: byte[]) (before: int) : Stand =
    let mutable reader = Utf8JsonReader(ReadOnlySpan bytes, readerOptions options)
    drive options &reader before

let private driveSplit (options: JsonSerializerOptions) (bytes: byte[]) (at: int) (before: int) : Stand =
    let mutable reader = Utf8JsonReader(split bytes at, readerOptions options)
    drive options &reader before

let private utf8 (text: string) = Encoding.UTF8.GetBytes text

/// The holders a value is read inside, each with the tokens before it:
/// alone, inside an array, inside a map, and followed by another member.
let private holders: (string * (byte[] -> byte[]) * int) list = [
    "alone", id, 1
    "inside an array", (fun v -> Array.concat [ utf8 "[{\"Scalar\":1},"; v; utf8 ",{\"Scalar\":2}]" ]), 6
    "inside a map", (fun v -> Array.concat [ utf8 "{\"a\":{\"Scalar\":1},\"b\":"; v; utf8 "}" ]), 8
    "followed by another member", (fun v -> Array.concat [ utf8 "{\"v\":"; v; utf8 ",\"z\":[1,{\"Scalar\":2}]}" ]), 3
]

/// Every way the two readers can be asked for one value, compared: through
/// the serializer as a value, an array, a dictionary, a map and a row, and
/// driven by hand in each holder over one buffer and over a split one.
///
/// With `wording` false a refusal's message is not compared: the refusal is
/// the reader's own exception beneath the serializer's (a string read from
/// another token, text that does not transcode), and the reader words it as
/// `Utf8JsonReader` does where the reference worded it as `JsonElement` did.
let private sameIn (wording: bool) (label: string) (value: byte[]) =
    let blank (o: Outcome<'T>) =
        match o with
        | Refused(k, p, _) when not wording -> Refused(k, p, "")
        | o -> o

    let both (what: string) (read: JsonSerializerOptions -> Outcome<'T>) =
        Expect.equal
            (blank (read FactStorageJson.options))
            (blank (read Reference.options))
            (sprintf "%s, %s" label what)

    let bothDriven (what: string) (drive: JsonSerializerOptions -> Stand) =
        let stand (o: JsonSerializerOptions) =
            let s = drive o
            { s with Outcome = blank s.Outcome }

        Expect.equal (stand FactStorageJson.options) (stand Reference.options) (sprintf "%s, %s" label what)

    let wrapped (prefix: string) (suffix: string) =
        Array.concat [ utf8 prefix; value; utf8 suffix ]

    both "as a value" (fun o -> deserialised<FactValue> o value)
    both "in an array" (fun o -> deserialised<FactValue[]> o (wrapped "[{\"Scalar\":1}," ",{\"Absent\":\"x\"}]"))
    both "in a list" (fun o -> deserialised<FactValue list> o (wrapped "[{\"Scalar\":1}," "]"))

    both "in a dictionary" (fun o ->
        deserialised<Collections.Generic.Dictionary<string, FactValue>> o (wrapped "{\"a\":" ",\"z\":{\"Scalar\":2}}")
        |> function
            | Read d -> Read(List.ofSeq (Seq.map (fun (KeyValue(k, v)) -> k, v) d))
            | Refused(k, p, m) -> Refused(k, p, m))

    both "in a map" (fun o -> deserialised<Map<string, FactValue>> o (wrapped "{\"a\":" ",\"b\":{\"Scalar\":2}}"))
    both "last in a map" (fun o -> deserialised<Map<string, FactValue>> o (wrapped "{\"a\":{\"Scalar\":2},\"b\":" "}"))
    both "in a map of pairs" (fun o -> deserialised<Map<string, FactValue>> o (wrapped "[[\"a\"," "]]"))

    both "in a row" (fun o ->
        deserialised<FactTableRow>
            o
            (wrapped
                "{\"Subject\":[\"r\",\"s\"],\"Period\":{\"From\":\"2026-01-01T00:00:00.0000000Z\",\"To\":\"2026-01-02T00:00:00.0000000Z\",\"Label\":null},\"Values\":{\"m\":"
                "}}"))

    for holder, hold, before in holders do
        let bytes = hold value
        bothDriven (sprintf "driven %s" holder) (fun o -> driveSpan o bytes before)

        for at in 1 .. bytes.Length - 1 do
            bothDriven (sprintf "driven %s, split at %d" holder at) (fun o -> driveSplit o bytes at before)

let private sameEverywhere = sameIn true

// ─── The values ──────────────────────────────────────────────────────

/// Decimal text at the edges of its form: no point, trailing zeros, the
/// most places, the widest coefficient, and each sign.
let private decimals = [
    "0"
    "1"
    "-1"
    "10"
    "1.0"
    "1.50"
    "1.500"
    "0.10"
    "1234.50"
    "-0.125"
    "0.0000000000000000000000000001"
    "-0.0000000000000000000000000001"
    "7922816251426433759354395033.5"
    "79228162514264337593543950335"
    "-79228162514264337593543950335"
]

let private address = "sha256:" + String('a', 64)

/// Stored values every case may hold, as stored text.
let private accepted = [
    for d in decimals do
        sprintf "{\"Scalar\":%s}" d
        sprintf "{\"Interval\":[%s,%s]}" d d
        sprintf "{\"Distribution\":{\"p10\":%s,\"p50\":1}}" d

    sprintf "{\"Series\":\"%s\"}" address
    "{\"Series\":\"objects/throughput@v12\"}"
    sprintf "{\"Series\":[\"%s\",\"sheet!A1:B2\"]}" address
    sprintf "{\"Series\":[\"%s\",null]}" address
    "{\"Distribution\":{}}"
    "{\"Distribution\":{\"p90\":3,\"p10\":1.10}}"
    "{\"Distribution\":{\"p10\":1,\"p10\":2}}"
    "{\"Distribution\":{\"p\\u0031\":1,\"\\u00e9t\\u00e9\":2.5}}"
    "{\"Categorical\":\"red\"}"
    "{\"Categorical\":\"\"}"
    "{\"Categorical\":\"a\\\"b\\\\c\\u00e9\\ud83d\\ude00/\\n\"}"
    "{\"Categorical\":\"été 😀\"}"
    "{\"Absent\":\"no data loaded\"}"
    "{\"\\u0053calar\":1.5}"
    "{\"Absent\":\"\\u0000\"}"
    " { \"Scalar\" : 2 } "
    "{\n  \"Interval\": [\n    1,\n    2\n  ]\n}"
]

/// Random values of every case, seeded.
let private generated (count: int) : FactValue list =
    let random = Random 1719

    let decimalText () =
        match random.Next 4 with
        | 0 -> DecimalText.ofDecimal (decimal (random.Next()) / 100m)
        | 1 -> DecimalText.ofDecimal (-(decimal (random.Next 1000)) / 1000m)
        | 2 -> DecimalText.parse (List.item (random.Next decimals.Length) decimals)
        | _ -> DecimalText.ofDecimal (decimal (random.Next 100000))

    let text () =
        String [| for _ in 0 .. random.Next 12 -> char (random.Next(32, 0x2FFF)) |]

    let series () =
        let key =
            match
                SeriesAddress.tryParse (
                    if random.Next 2 = 0 then
                        address
                    else
                        sprintf "objects/s%d" (random.Next 99)
                )
            with
            | Some a -> a
            | None -> failtest "a series address the fixture writes does not parse"

        key

    [
        for i in 1..count ->
            match i % 7 with
            | 0 -> Scalar(decimalText ())
            | 1 -> Interval(decimalText (), decimalText ())
            | 2 -> Series(series (), None)
            | 3 -> Series(series (), Some(text ()))
            | 4 -> Distribution(Map.ofList [ for b in 0 .. random.Next 5 -> sprintf "b%d" b, decimalText () ])
            | 5 -> Categorical(text ())
            | _ -> Absent(text ())
    ]

// ─── Malformed values, and the stage each is meant to reach ──────────

/// A malformed stored value, and the text its refusal must carry through
/// the reference and through the reader: proof the case reached the stage
/// it is about rather than an earlier refusal both happen to share.
///
/// `Inner` marks a stage the converter's own exception names, beneath the
/// serializer's generic refusal: it is read from the converter driven by
/// hand, ignoring case.
type private Malformed = {
    Name: string
    Bytes: byte[]
    Stage: string
    Inner: bool
}

let private malformed (name: string) (text: string) (stage: string) = {
    Name = name
    Bytes = utf8 text
    Stage = stage
    Inner = false
}

let private beneath (name: string) (bytes: byte[]) (stage: string) = {
    Name = name
    Bytes = bytes
    Stage = stage
    Inner = true
}

let private NotOne = "is not a one-member object"
let private NotNumber = "number is not a JSON number"
let private Unreadable (case: string) = sprintf "unreadable case '%s'" case
let private DecimalRefusal = "decimal"
let private Structure = "LineNumber"
let private NullAddress = "null"

let private refusals: Malformed list = [
    malformed "a duplicated member" "{\"Scalar\":1,\"Scalar\":2}" NotOne
    malformed "a second, unknown member" "{\"Scalar\":1,\"Bogus\":1}" NotOne
    malformed "a bad value and a second member" "{\"Scalar\":\"x\",\"Bogus\":1}" NotOne
    malformed "a bad series and a second member" "{\"Series\":[\"sha256:zz\",1],\"X\":1}" NotOne
    malformed "an unknown member" "{\"Bogus\":1}" (Unreadable "Bogus")
    malformed "a case named in lower case" "{\"scalar\":1}" (Unreadable "scalar")
    malformed "an escaped unknown member" "{\"B\\u006fgus\":[1,{}]}" (Unreadable "Bogus")
    malformed "no member" "{}" NotOne
    malformed "an array" "[{\"Scalar\":1}]" NotOne
    malformed "a number" "5" NotOne
    malformed "a string" "\"Scalar\"" NotOne
    malformed "true" "true" NotOne
    malformed "an interval missing its high" "{\"Interval\":[1]}" (Unreadable "Interval")
    malformed "an interval of three" "{\"Interval\":[1,2,3]}" (Unreadable "Interval")
    malformed "an interval of three with a bad first" "{\"Interval\":[\"x\",1,2]}" (Unreadable "Interval")
    malformed "an interval as an object" "{\"Interval\":{\"a\":1,\"b\":2}}" (Unreadable "Interval")
    malformed "a series pair of one" (sprintf "{\"Series\":[\"%s\"]}" address) (Unreadable "Series")
    malformed "a series as a number" "{\"Series\":1}" (Unreadable "Series")
    malformed "null for a scalar" "{\"Scalar\":null}" NotNumber
    malformed "null for a category" "{\"Categorical\":null}" (Unreadable "Categorical")
    malformed "null for a series" "{\"Series\":null}" (Unreadable "Series")
    malformed "null for an interval" "{\"Interval\":null}" (Unreadable "Interval")
    malformed "null in an interval" "{\"Interval\":[1,null]}" NotNumber
    malformed "null for a bucket" "{\"Distribution\":{\"p\":null}}" NotNumber
    malformed "null for a distribution" "{\"Distribution\":null}" (Unreadable "Distribution")
    malformed "a number as text" "{\"Scalar\":\"1\"}" NotNumber
    malformed "a bucket as text" "{\"Distribution\":{\"p\":1,\"q\":\"2\"}}" NotNumber
    malformed "a high as text" "{\"Interval\":[1,\"2\"]}" NotNumber
    malformed "a scalar as an object" "{\"Scalar\":{\"v\":1}}" NotNumber
    malformed "text as a number" "{\"Categorical\":1}" (Unreadable "Categorical")
    malformed "a reason as a number" "{\"Absent\":1}" (Unreadable "Absent")
    malformed "a distribution as an array" "{\"Distribution\":[1,2]}" (Unreadable "Distribution")
    malformed "an exponent" "{\"Scalar\":1e5}" DecimalRefusal
    malformed "an upper-case exponent in an interval" "{\"Interval\":[1,2E1]}" DecimalRefusal
    malformed "a minus zero" "{\"Scalar\":-0}" DecimalRefusal
    malformed "a minus zero with places" "{\"Scalar\":-0.00}" DecimalRefusal
    malformed "29 places" "{\"Scalar\":0.00000000000000000000000000001}" DecimalRefusal
    malformed "a coefficient past 96 bits" "{\"Scalar\":79228162514264337593543950336}" DecimalRefusal
    malformed
        "29 digits past 96 bits in a bucket"
        "{\"Distribution\":{\"p\":99999999999999999999999999999}}"
        DecimalRefusal
    malformed "a series address that does not parse" "{\"Series\":\"sha256:abc\"}" "does not parse"
    malformed "a series pair whose address does not parse" "{\"Series\":[\"sha256:abc\",\"x\"]}" "does not parse"
    malformed "an empty series address" "{\"Series\":\"\"}" "does not parse"
    beneath "a series pair whose address is a number" (utf8 "{\"Series\":[1,\"x\"]}") "string"
    beneath "a series pair whose address is an object" (utf8 "{\"Series\":[{},\"x\"]}") "string"
    beneath "a series pair whose locator is a number" (utf8 (sprintf "{\"Series\":[\"%s\",2]}" address)) "string"
    malformed "a series pair whose address is null" "{\"Series\":[null,\"x\"]}" NullAddress
    malformed "a comment" "{\"Scalar\":1/* c */}" Structure
    malformed "a trailing comma" "{\"Scalar\":1,}" Structure
    malformed "a trailing comma in an interval" "{\"Interval\":[1,2,]}" Structure
    malformed "a trailing comma after a bad value" "{\"Scalar\":\"x\",}" Structure
    malformed "a value cut short" "{\"Scalar\":1" Structure
    malformed "an interval cut short" "{\"Interval\":[1," Structure
    malformed "a distribution cut short" "{\"Distribution\":{\"p\":1" Structure
    malformed "a bad number" "{\"Scalar\":01}" Structure
    malformed "an unquoted name" "{Scalar:1}" Structure
    beneath "a lone surrogate in a one-member name" (utf8 "{\"\\udc00\":1}") "surrogate"
    malformed "a lone surrogate in a second name" "{\"Scalar\":1,\"\\udc00\":1}" NotOne
    beneath "a lone surrogate in a category" (utf8 "{\"Categorical\":\"\\ud800\"}") "surrogate"
    malformed "deep nesting" ("{\"Distribution\":{\"p\":" + String('[', 70) + String(']', 70) + "}}") Structure
    beneath
        "invalid UTF-8 in a category"
        (Array.concat [ utf8 "{\"Categorical\":\""; [| 0xC3uy; 0x28uy |]; utf8 "\"}" ])
        "utf-8"
    beneath "invalid UTF-8 in a one-member name" (Array.concat [ utf8 "{\""; [| 0xFFuy |]; utf8 "\":1}" ]) "utf-8"
    {
        malformed "invalid UTF-8 in a second name" "" NotOne with
            Bytes = Array.concat [ utf8 "{\"Scalar\":1,\""; [| 0xFFuy |]; utf8 "\":1}" ]
    }
    beneath
        "invalid UTF-8 in a bucket name"
        (Array.concat [ utf8 "{\"Distribution\":{\""; [| 0xFFuy |]; utf8 "\":1}}" ])
        "utf-8"
]

/// The stage a refusal reached, read from its message or its type.
let private reached (stage: string) (outcome: Outcome<'T>) =
    match outcome with
    | Refused(kind, _, message) ->
        if stage = DecimalRefusal then
            kind = typeof<ArgumentException>
        elif stage = NullAddress then
            kind = typeof<ArgumentNullException>
            || kind = typeof<NullReferenceException>
            || message.Contains "parse"
        else
            message.Contains(stage, StringComparison.Ordinal)
    | Read _ -> false

// ─── The stored fixtures ─────────────────────────────────────────────

/// The saved facts the kernel equivalence proof holds: the tier's stored
/// fixtures of the legacy saved shape, read where they are kept.
let private savedFacts () : string list =
    let holder =
        typeof<Stand>.Assembly.GetType("ToolUp.Platform.Tests.FactKernelEquivalenceTests", true)

    let flags =
        Reflection.BindingFlags.Static
        ||| Reflection.BindingFlags.NonPublic
        ||| Reflection.BindingFlags.Public

    let stored =
        match holder.GetProperty("stored", flags) with
        | null -> failtest "the kernel equivalence proof no longer holds its stored facts as `stored`"
        | p -> p.GetValue null :?> Collections.IEnumerable

    [
        for s in stored ->
            s.GetType().GetProperty("Saved", flags ||| Reflection.BindingFlags.Instance).GetValue s :?> string
    ]

// ─── Timing ──────────────────────────────────────────────────────────

/// The median, lowest and highest of `runs` timings of each of `works`,
/// in milliseconds, after `warm` untimed rounds. The works take turns
/// within each round, each after a collection, so the garbage one leaves
/// and the machine's other load fall on all of them alike.
let private timed (warm: int) (runs: int) (works: (unit -> unit) list) : (float * float * float) list =
    let sample (work: unit -> unit) =
        GC.Collect()
        GC.WaitForPendingFinalizers()
        let sw = Stopwatch.StartNew()
        work ()
        sw.Elapsed.TotalMilliseconds

    for _ in 1..warm do
        for work in works do
            sample work |> ignore

    let samples = [ for _ in 1..runs -> [ for work in works -> sample work ] ]

    [
        for k in 0 .. works.Length - 1 ->
            let sorted = samples |> List.map (List.item k) |> List.sort |> Array.ofList
            sorted[sorted.Length / 2], sorted[0], sorted[sorted.Length - 1]
    ]

[<Tests>]
let tests =
    testList "FactStorageJson decode" [
        testCase "every accepted stored value reads to an equal value, wherever it is held"
        <| fun () ->
            for text in accepted do
                let value = utf8 text

                match deserialised<FactValue> Reference.options value with
                | Read _ -> ()
                | refused -> failtestf "the reference refuses the accepted value %s: %A" text refused

                sameEverywhere text value

        testCase "a decimal keeps its exact text, trailing zeros and all"
        <| fun () ->
            for d in decimals do
                match JsonSerializer.Deserialize<FactValue>(sprintf "{\"Scalar\":%s}" d, FactStorageJson.options) with
                | Scalar read -> Expect.equal read.Text d "the stored text, exactly"
                | other -> failtestf "%s read as %A" d other

        testCase "generated values of every case read equal through both, and are written as before"
        <| fun () ->
            let values = generated 700

            let case =
                function
                | Scalar _ -> 0
                | Interval _ -> 1
                | Series(_, None) -> 2
                | Series(_, Some _) -> 3
                | Distribution _ -> 4
                | Categorical _ -> 5
                | Absent _ -> 6

            Expect.equal
                (values |> List.map case |> List.distinct |> List.length)
                7
                "every case of FactValue is generated, a series with and without a locator"

            for v in values do
                let written = JsonSerializer.Serialize(v, FactStorageJson.options)

                Expect.equal written (JsonSerializer.Serialize(v, Reference.options)) "a value is written as before"

                Expect.equal
                    (JsonSerializer.Deserialize<FactValue>(written, FactStorageJson.options))
                    v
                    "the reader reads back the value written"

                sameEverywhere written (utf8 written)

            let map = Map.ofList [ for i, v in List.indexed values -> sprintf "m%03d" i, v ]

            Expect.equal
                (JsonSerializer.Serialize(map, FactStorageJson.options))
                (JsonSerializer.Serialize(map, Reference.options))
                "a map of values is written as before"

        testCase "every malformed value is refused by both, at the stage it is about, the reader left where it was"
        <| fun () ->
            for m in refusals do
                let reference = deserialised<FactValue> Reference.options m.Bytes
                let reader = deserialised<FactValue> FactStorageJson.options m.Bytes

                for who, options, outcome in
                    [
                        "the reference", Reference.options, reference
                        "the reader", FactStorageJson.options, reader
                    ] do
                    let stage =
                        if m.Inner then
                            match (driveSpan options m.Bytes 1).Outcome with
                            | Refused(_, _, message) -> Refused(typeof<exn>, null, message.ToLowerInvariant())
                            | read -> read
                        else
                            outcome

                    Expect.isTrue
                        (reached m.Stage stage)
                        (sprintf "%s: %s reaches its stage '%s': %A" m.Name who m.Stage stage)

                match reference, reader with
                | Refused(rk, rp, rm), Refused(k, p, msg) ->
                    Expect.equal k rk (sprintf "%s: the same exception type" m.Name)
                    Expect.equal p rp (sprintf "%s: the same path" m.Name)
                    Expect.equal msg rm (sprintf "%s: the same message" m.Name)
                | _ -> failtestf "%s: refused by both" m.Name

                sameIn (not m.Inner) m.Name m.Bytes

        testCase "a null value, an empty map, keys out of order and a repeated key read as before"
        <| fun () ->
            for text in
                [
                    "{}"
                    "{\"a\":null}"
                    "{\"b\":{\"Scalar\":2},\"a\":{\"Scalar\":1}}"
                    "{\"a\":{\"Scalar\":1},\"a\":{\"Scalar\":2}}"
                    "{\"a\":{\"Scalar\":1},\"a\":null}"
                    "{\"\\u0061\":{\"Scalar\":1},\"a\":{\"Scalar\":3}}"
                    "[[\"a\",{\"Scalar\":1}],[\"a\",{\"Scalar\":2}]]"
                    "{\"a\":{\"Scalar\":\"x\"},\"b\":{\"Scalar\":1}}"
                    "{\"a.b\":{\"Bogus\":1}}"
                    "{\"a\":{\"Scalar\":1},\"b\":{\"Series\":[1,\"x\"]}}"
                    "{\"a\":{\"Scalar\":1e5}}"
                    "{\"a\":{\"Scalar\":1},\"b\":{\"Scalar\":2},}"
                    "{\"a\":{\"Scalar\":\"x\"},\"b\":{\"Scalar\":1}"
                    "5"
                    "null"
                ] do
                let value = utf8 text
                let reference = deserialised<Map<string, FactValue>> Reference.options value
                let reader = deserialised<Map<string, FactValue>> FactStorageJson.options value

                match reference, reader with
                | Refused(rk, rp, _), Refused(k, p, _) ->
                    Expect.equal k rk (sprintf "%s: the same exception type" text)
                    Expect.equal p rp (sprintf "%s: the same path" text)
                | _ -> Expect.equal reader reference text

                let row =
                    utf8 (
                        "{\"Subject\":[\"r\"],\"Values\":"
                        + text
                        + ",\"Period\":{\"From\":\"2026-01-01T00:00:00.0000000Z\",\"To\":\"2026-01-02T00:00:00.0000000Z\",\"Label\":null}}"
                    )

                let reference = deserialised<FactTableRow> Reference.options row
                let reader = deserialised<FactTableRow> FactStorageJson.options row

                match reference, reader with
                | Refused(rk, rp, _), Refused(k, p, _) ->
                    Expect.equal k rk (sprintf "%s in a row: the same exception type" text)
                    Expect.equal p rp (sprintf "%s in a row: the same path" text)
                | _ -> Expect.equal reader reference (text + " in a row")

        testCase "the stored fixtures of the tier read equal through both"
        <| fun () ->
            let saved = savedFacts ()
            Expect.isGreaterThanOrEqual saved.Length 9 "the kernel equivalence proof's stored facts are read"

            for text in saved do
                // The saved text as the id migration's fallback reads it.
                Expect.equal
                    (deserialised<Fact> FactStorageJson.options (utf8 text))
                    (deserialised<Fact> Reference.options (utf8 text))
                    "a stored fact, read whole"

                // Its value, alone.
                use document = JsonDocument.Parse text
                let value = utf8 (document.RootElement.GetProperty("Value").GetRawText())

                match deserialised<FactValue> Reference.options value with
                | Read _ -> sameEverywhere "a stored fact's value" value
                | refused -> failtestf "the reference refuses a stored fixture's value: %A" refused

                // The fact as a store writes it through these options.
                match FactStoreCodec.read text with
                | Ok fact ->
                    let written = JsonSerializer.Serialize(fact, Reference.options)

                    Expect.equal
                        (JsonSerializer.Serialize(fact, FactStorageJson.options))
                        written
                        "a fact is written as before"

                    Expect.equal
                        (deserialised<Fact> FactStorageJson.options (utf8 written))
                        (deserialised<Fact> Reference.options (utf8 written))
                        "a fact written through these options"
                | Error refusal -> failtestf "a stored fixture does not read: %s" (Refusal.describe refusal)

            let memory, container = Block.world.Force()

            let check (prefix: string) (read: JsonSerializerOptions -> byte[] -> Outcome<'T>) =
                let blobs = Block.blobsUnder memory container prefix
                Expect.isNonEmpty blobs (sprintf "the store wrote %s" prefix)

                for name, bytes in blobs do
                    let reference = read Reference.options bytes

                    match reference with
                    | Read value ->
                        Expect.equal (read FactStorageJson.options bytes) reference name

                        Expect.equal
                            (JsonSerializer.Serialize(value, FactStorageJson.options))
                            (Encoding.UTF8.GetString bytes)
                            (name + " is written as it was stored")
                    | refused -> failtestf "the reference refuses %s: %A" name refused

            check "_delegate-tables/blocks/" (fun o b -> deserialised<DelegateBlock> o b)
            check "_delegate-tables/chunks/" (fun o b -> deserialised<DelegateChunk> o b)

        testCase "one block's decode, timed through the reference and the reader (prints; asserts no time)"
        <| fun () ->
            let memory, container = Block.world.Force()

            let blocks = Block.blobsUnder memory container "_delegate-tables/blocks/"

            Expect.isNonEmpty blocks "the compaction wrote blocks"

            let name, bytes = blocks |> List.maxBy (fun (_, b) -> b.Length)
            let text = Encoding.UTF8.GetString bytes

            let block = JsonSerializer.Deserialize<DelegateBlock>(text, Reference.options)

            Expect.equal
                (JsonSerializer.Deserialize<DelegateBlock>(text, FactStorageJson.options))
                block
                "the timed block reads equal through both"

            let values = block.Rows |> List.sumBy (fun r -> r.Values.Count)

            let emptied =
                JsonSerializer.Serialize(
                    {
                        block with
                            Rows = block.Rows |> List.map (fun r -> { r with Values = Map.empty })
                    },
                    Reference.options
                )

            let maps =
                JsonSerializer.Serialize(block.Rows |> List.map (fun r -> r.Values), Reference.options)

            let figure label (median, low, high) =
                printfn "  %-52s median %7.3f ms  (low %7.3f, high %7.3f)" label median low high

            let runs = 31

            printfn
                "decode of one block (%d runs each, interleaved): %s, %d bytes, %d rows, %d values"
                runs
                name
                bytes.Length
                block.Rows.Length
                values

            let floor = fun () -> (JsonDocument.Parse text).Dispose()

            let deserialise (json: string) (read: string -> JsonSerializerOptions -> unit) = [
                (fun () -> read json Reference.options)
                (fun () -> read json FactStorageJson.options)
            ]

            let shapes = [
                "the block", deserialise text (fun j o -> JsonSerializer.Deserialize<DelegateBlock>(j, o) |> ignore)
                "the block, its maps emptied",
                deserialise emptied (fun j o -> JsonSerializer.Deserialize<DelegateBlock>(j, o) |> ignore)
                "the maps of values alone",
                deserialise maps (fun j o -> JsonSerializer.Deserialize<Map<string, FactValue> list>(j, o) |> ignore)
            ]

            let figures = timed 10 runs (floor :: List.collect snd shapes) |> Array.ofList

            figure "JsonDocument.Parse, the structural floor" figures[0]

            for k, (shape, _) in List.indexed shapes do
                let (before, _, _) as reference = figures[1 + 2 * k]
                let (after, _, _) as reader = figures[2 + 2 * k]
                figure (shape + ", the reference") reference
                figure (shape + ", the reader") reader
                printfn "  %-52s %7.2f times as fast" (shape + ", median over median") (before / after)
    ]

// ─── The id migration's read of a legacy fact ────────────────────────

/// The id migration's read as it stood before it read a confidence: its
/// fallback through the stored-document options.
let private migrationReadBefore (text: string) : Result<Fact, Refusal> =
    match FactStoreCodec.read text with
    | Ok f -> Ok f
    | Error _ when not (isNull text) && text.Contains "\"FactId\"" ->
        try
            Ok(JsonSerializer.Deserialize<Fact>(text, FactStorageJson.options))
        with ex ->
            Error(Refusal.make RefusalClass.ShapeInvalid "$" ex.Message)
    | Error refusal -> Error refusal

/// What a store makes of a stored text the migration read answers: a fact
/// awaiting migration, a fact read with no id to move it to (it faults
/// where it is next read), or a refusal; with the fact rendered (it may
/// hold a null) and its confidence apart, or the refusal's text.
type private Answer = {
    Kind: string
    Fact: string
    Confidence: (string * string option) option
    Refusal: string
}

let private answered (read: string -> Result<Fact, Refusal>) (text: string) : Answer =
    match read text with
    | Ok f ->
        let kind =
            try
                if Fact.computeFor f <> f.FactId then
                    "awaits migration"
                else
                    "reads"
            with :? NullReferenceException ->
                "no id"

        {
            Kind = kind
            Fact = sprintf "%A" { f with Confidence = None }
            Confidence =
                f.Confidence
                |> Option.map (fun c -> (if isNull (box c.Value) then "null" else c.Value.Text), c.Basis)
            Refusal = ""
        }
    | Error refusal -> {
        Kind = "refused"
        Fact = ""
        Confidence = None
        Refusal = Refusal.describe refusal
      }

/// The kernel equivalence proof's saved scalar, which carries a confidence,
/// held under its pre-canonical id.
let private legacyScalar () =
    let saved =
        savedFacts ()
        |> List.find (fun s -> s.Contains "\"Confidence\":{\"Value\":0.9,\"Basis\":null}")

    let fact =
        match FactStoreCodec.read saved with
        | Ok f -> f
        | Error refusal -> failtestf "the saved fact reads: %s" (Refusal.describe refusal)

    saved.Replace(fact.FactId, Contracts.IFactStoreContract.legacyFactId fact)

let private confidence0 = "\"Confidence\":{\"Value\":0.9,\"Basis\":null}"

let private withConfidence (value: string) (text: string) =
    text.Replace(confidence0, sprintf "\"Confidence\":{\"Value\":%s,\"Basis\":null}" value)

let private validConfidences = [
    "0.9"
    "0.90"
    "0.9000"
    "0.0000001"
    "0.1234567890123456789012345678"
    "7922816251426433759354395033.5"
]

/// A legacy fact damaged in a member other than its confidence, and what
/// the migration read made of it before, where that has moved.
let private damages: (string * (string -> string)) list =
    let swap (a: string) (b: string) (text: string) =
        if text.Contains a then
            text.Replace(a, b)
        else
            failtestf "the saved fact holds no %s" a

    [
        "undamaged", id
        "a value changed", swap "{\"Scalar\":1234.50}" "{\"Scalar\":1234.51}"
        "a value of the wrong type", swap "{\"Scalar\":1234.50}" "{\"Scalar\":\"1234.50\"}"
        "a value of an unknown case", swap "{\"Scalar\":1234.50}" "{\"Scalar2\":1}"
        "the value missing", swap "\"Value\":{\"Scalar\":1234.50}," ""
        "the subject missing", swap "\"Subject\":{\"Hierarchy\":\"area\",\"Path\":[\"west\",\"harbour\"]}," ""
        "a path that is a string", swap "\"Path\":[\"west\",\"harbour\"]" "\"Path\":\"west\""
        "the metric missing", swap "\"Metric\":{\"MetricRef\":\"throughput\"}," ""
        "the method missing", swap "\"Method\":{\"Computed\":[\"op.sum\",\"v1\",\"p0\"]}," ""
        "a method of an unknown case", swap "{\"Computed\":[\"op.sum\",\"v1\",\"p0\"]}" "{\"Guessed\":\"x\"}"
        "an as-of that is not a time", swap "\"AsOf\":\"2026-04-02T06:30:00.5000000Z\"" "\"AsOf\":\"yesterday\""
        "an as-of with an offset",
        swap "\"AsOf\":\"2026-04-02T06:30:00.5000000Z\"" "\"AsOf\":\"2026-04-02T06:30:00.5+01:00\""
        "a supersession that is not an id", swap "\"Supersedes\":null" "\"Supersedes\":\"legacy-7\""
        "the disclosure missing", swap ",\"Disclosure\":\"Surfaceable\"" ""
        "a disclosure of an unknown case", swap "\"Disclosure\":\"Surfaceable\"" "\"Disclosure\":\"Public\""
        "an id that is a number",
        (fun text -> Text.RegularExpressions.Regex.Replace(text, "\"FactId\":\"[0-9a-f]{64}\"", "\"FactId\":7"))
        "cut short", (fun text -> text.Substring(0, text.Length - 1))
    ]

/// The fault a store reports for the text, held under the id it states.
let private faultOf (text: string) =
    let found =
        match FactStoreCodec.read text with
        | Error refusal -> refusal
        | Ok _ -> failtest "a verifying read refuses a legacy id"

    try
        match FactIdMigrationRead.fault "read" "held-under" text found with
        | FactStoreError.StorageFault _ -> "awaits migration"
        | FactStoreError.IntegrityFault _ -> "damaged"
        | other -> FactStoreError.describe other
    with ex ->
        "raises " + ex.GetType().Name

let legacyTests =
    testList "FactStorageJson legacy fact for the id migration" [

        testCase "a numeric confidence no longer decides what a legacy fact is answered as"
        <| fun () ->
            let legacy = legacyScalar ()
            let without = legacy.Replace(confidence0, "\"Confidence\":null")
            let mutable moved = []

            for name, damage in damages do
                let plain = damage without
                let before = answered migrationReadBefore plain
                let after = answered FactIdMigrationRead.read plain

                // Without a confidence, a fact read before reads the same
                // now, unless it had no id: then it is refused.
                if before.Kind = "no id" then
                    Expect.equal after.Kind "refused" (name + ": a fact with no id is refused")
                    moved <- name :: moved
                else
                    Expect.equal after before (name + ", without a confidence: as before")

                let fault = faultOf plain

                Expect.equal
                    fault
                    (if after.Kind = "awaits migration" then
                         "awaits migration"
                     else
                         "damaged")
                    (name + ": its fault")

                for value in validConfidences do
                    let text = damage (withConfidence value legacy)
                    let label = sprintf "%s, confidence %s" name value

                    Expect.equal
                        (answered migrationReadBefore text).Kind
                        "refused"
                        (label + ": before, every confidence was refused")

                    let read = answered FactIdMigrationRead.read text
                    Expect.equal read.Kind after.Kind (label + ": answered as the confidence-free fact")
                    Expect.equal (faultOf text) fault (label + ": the confidence-free fact's fault")

                    if read.Kind <> "refused" then
                        Expect.equal read.Fact after.Fact (label + ": the same fact")
                        Expect.equal read.Confidence (Some(value, None)) (label + ": the confidence's text, exactly")

            // A missing member the id is made of: the fact read before with
            // no id, and a fault raised where it was next read.
            Expect.equal
                (List.rev moved)
                [ "the subject missing"; "the metric missing"; "the method missing" ]
                "the cases that moved, from no id to refused"

        testCase "a confidence that is not a number token is answered as before"
        <| fun () ->
            let legacy = legacyScalar ()

            for shape in
                [
                    "\"Confidence\":{\"Value\":\"0.9\",\"Basis\":null}"
                    "\"Confidence\":{\"Value\":null,\"Basis\":null}"
                    "\"Confidence\":{\"Value\":{},\"Basis\":null}"
                    "\"Confidence\":{\"Value\":[0.9],\"Basis\":null}"
                    "\"Confidence\":{\"Value\":true,\"Basis\":null}"
                    "\"Confidence\":{\"Basis\":null}"
                    "\"Confidence\":\"0.9\""
                    "\"Confidence\":0.9"
                    "\"Confidence\":[0.9]"
                ] do
                let text = legacy.Replace(confidence0, shape)
                Expect.equal (answered FactIdMigrationRead.read text) (answered migrationReadBefore text) shape

        testCase "a number token the kernel refuses as a decimal is still refused, and the fact damaged"
        <| fun () ->
            let legacy = legacyScalar ()

            for value in
                [
                    "1E-7"
                    "1e-7"
                    "9.0E-1"
                    "-0"
                    "0.12345678901234567890123456789"
                    "79228162514264337593543950336"
                ] do
                let text = withConfidence value legacy
                Expect.equal (answered FactIdMigrationRead.read text).Kind "refused" (value + ": refused")
                Expect.equal (faultOf text) "damaged" (value + ": damaged")

            // A number the kernel reads, beside a basis that is not a string:
            // refused now for its basis, as before for its number.
            let text = legacy.Replace(confidence0, "\"Confidence\":{\"Value\":0.9,\"Basis\":7}")
            Expect.equal (answered FactIdMigrationRead.read text).Kind "refused" "a basis that is a number: refused"
            Expect.equal (faultOf text) "damaged" "a basis that is a number: damaged"
    ]