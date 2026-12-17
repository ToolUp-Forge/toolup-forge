// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open System
open System.Buffers
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Text.Json.Serialization
open ToolUp.Remoting.Json.SystemTextJson

// ─── The stored JSON shape of a fact's members ───────────────────────
//
// Fact-table row images, staged batches, run options and the metric
// surface's value column hold a fact's period and value as JSON. That JSON
// was written while a period's endpoints were `DateTime`s and a value's
// numbers were `decimal`s, and the stored documents are not rewritten. The
// platform converters would write the instant and decimal-text types in a
// shape of their own and refuse the stored one, so the documents that embed
// them are written and read through these options instead:
//
//   - an `Instant` is the date-time string the platform writes for a
//     `DateTime` (always UTC); a stored string read back with an
//     `Unspecified` kind is read as UTC, the instant's own rule;
//   - a `FactValue` is one member named for its case, with every number a
//     JSON number token holding the exact decimal text. A series is its
//     address string, as before; a series carrying a locator, which the
//     stored shape cannot hold, is an [address, locator] pair;
//   - a row's `Map<string, FactValue>` is the platform's map shape, its
//     object form read value by value from the same reader.
//
// A persisted `Fact` is not written through these options: it is written in
// the specification's encoding (`FactWire.writeFact`) and read with
// `FactStoreCodec.read`.

/// JSON options for stored documents that embed a fact's period or value.
module internal FactStorageJson =

    type private InstantConverter() =
        inherit JsonConverter<Instant>()

        override _.Write(writer: Utf8JsonWriter, value: Instant, _: JsonSerializerOptions) =
            JsonSerializer.Serialize(writer, Instant.toDateTime value, PlatformJson.options)

        override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
            JsonSerializer.Deserialize<DateTime>(&reader, PlatformJson.options)
            |> Instant.ofDateTime

    // ─── A stored value, read from the reader ────────────────────────
    //
    // A value is read where the serializer's reader stands, token by token,
    // with nothing parsed into a document first, and a value is refused in
    // this order:
    //
    //   1. JSON that is malformed anywhere in the value is the reader's own
    //      fault, raised before anything else, and the reader is left on the
    //      value's first token;
    //   2. a value that is not an object of exactly one member is refused as
    //      such, whatever its member holds;
    //   3. otherwise its case decides, and the first fault in document order
    //      is raised: an interval or a series pair is a pair before its
    //      members are read.
    //
    // A value read, and a refusal under 2 or 3, leave the reader on the
    // value's last token. A member is read in full before its fault is
    // raised, so a fault is held (`Held`) until the value's end.

    let private notOneMember () =
        JsonException "a stored fact value is not a one-member object"

    let private unreadable (case: string) =
        JsonException(sprintf "a stored fact value has an unreadable case '%s'" case)

    /// A member's value, or the fault reading it met: `None` when its case
    /// is not one a value has.
    type private Held = Result<FactValue, ExceptionDispatchInfo option>

    let private held (fault: exn) : Result<'T, ExceptionDispatchInfo option> =
        Error(Some(ExceptionDispatchInfo.Capture fault))

    /// Refuses a value whose JSON is not whole, from a copy of the reader, so
    /// the reader itself stays on the value's first token.
    let private whole (reader: byref<Utf8JsonReader>) =
        let mutable probe = reader

        // The serializer hands a converter only a value it holds whole, so a
        // value the probe cannot finish is one the buffer does not hold.
        if not (probe.TrySkip()) then
            raise (JsonException "a stored fact value is cut short")

    /// Moves the reader to the last token of the value it stands on, a value
    /// already known to be whole.
    let private skip (reader: byref<Utf8JsonReader>) = reader.TrySkip() |> ignore

    let private number (reader: byref<Utf8JsonReader>) : DecimalText =
        if reader.TokenType <> JsonTokenType.Number then
            raise (JsonException "a stored fact value's number is not a JSON number")

        if reader.HasValueSequence then
            DecimalText.parse (Encoding.UTF8.GetString(reader.ValueSequence.ToArray()))
        else
            DecimalText.parse (Encoding.UTF8.GetString reader.ValueSpan)

    let private address (reader: byref<Utf8JsonReader>) : SeriesAddress =
        match SeriesAddress.tryParse (reader.GetString()) with
        | Some a -> a
        | None -> raise (JsonException "a stored series address does not parse")

    let private caseNames = [| "Scalar"; "Interval"; "Series"; "Distribution"; "Categorical"; "Absent" |]

    let private cases =
        caseNames |> Array.map (fun (name: string) -> Encoding.UTF8.GetBytes name)

    /// The case the member name the reader stands on names, by its place in
    /// `caseNames`, or -1. A name that does not read as text names no case.
    let private caseOf (reader: byref<Utf8JsonReader>) : int =
        if reader.HasValueSequence || reader.ValueIsEscaped then
            let name =
                try
                    reader.GetString()
                with :? InvalidOperationException ->
                    null

            Array.IndexOf(caseNames, name)
        else
            let name = reader.ValueSpan
            let mutable found = -1

            for i in 0 .. cases.Length - 1 do
                if found < 0 && name.SequenceEqual(ReadOnlySpan cases[i]) then
                    found <- i

            found

    let private scalar (reader: byref<Utf8JsonReader>) : Held =
        let value =
            try
                Ok(Scalar(number &reader))
            with fault ->
                held fault

        skip &reader
        value

    let private interval (reader: byref<Utf8JsonReader>) : Held =
        if reader.TokenType <> JsonTokenType.StartArray then
            skip &reader
            held (unreadable "Interval")
        else
            let mutable count = 0
            let mutable low = Unchecked.defaultof<DecimalText>
            let mutable high = Unchecked.defaultof<DecimalText>
            let mutable fault = None

            while reader.Read() && reader.TokenType <> JsonTokenType.EndArray do
                count <- count + 1

                if count <= 2 && Option.isNone fault then
                    try
                        if count = 1 then
                            low <- number &reader
                        else
                            high <- number &reader
                    with e ->
                        fault <- Some(ExceptionDispatchInfo.Capture e)

                skip &reader

            if count <> 2 then held (unreadable "Interval")
            elif Option.isSome fault then Error fault
            else Ok(Interval(low, high))

    let private series (reader: byref<Utf8JsonReader>) : Held =
        match reader.TokenType with
        | JsonTokenType.String ->
            try
                Ok(Series(address &reader, None))
            with fault ->
                held fault
        | JsonTokenType.StartArray ->
            let mutable count = 0
            let mutable key = Unchecked.defaultof<SeriesAddress>
            let mutable locator = null
            let mutable fault = None

            while reader.Read() && reader.TokenType <> JsonTokenType.EndArray do
                count <- count + 1

                if count <= 2 && Option.isNone fault then
                    try
                        if count = 1 then
                            key <- address &reader
                        else
                            locator <- reader.GetString()
                    with e ->
                        fault <- Some(ExceptionDispatchInfo.Capture e)

                skip &reader

            if count <> 2 then held (unreadable "Series")
            elif Option.isSome fault then Error fault
            else Ok(Series(key, Some locator))
        | _ ->
            skip &reader
            held (unreadable "Series")

    let private distribution (reader: byref<Utf8JsonReader>) : Held =
        if reader.TokenType <> JsonTokenType.StartObject then
            skip &reader
            held (unreadable "Distribution")
        else
            let mutable buckets = Map.empty
            let mutable bucket = null
            let mutable fault = None

            while reader.Read() && reader.TokenType = JsonTokenType.PropertyName do
                if Option.isNone fault then
                    try
                        bucket <- reader.GetString()
                    with e ->
                        fault <- Some(ExceptionDispatchInfo.Capture e)

                reader.Read() |> ignore

                if Option.isNone fault then
                    try
                        buckets <- Map.add bucket (number &reader) buckets
                    with e ->
                        fault <- Some(ExceptionDispatchInfo.Capture e)

                skip &reader

            if Option.isSome fault then
                Error fault
            else
                Ok(Distribution buckets)

    let private text (case: string) (value: string -> FactValue) (reader: byref<Utf8JsonReader>) : Held =
        if reader.TokenType = JsonTokenType.String then
            try
                Ok(value (reader.GetString()))
            with fault ->
                held fault
        else
            skip &reader
            held (unreadable case)

    /// The stored value whose first token the reader stands on, its JSON
    /// already known to be whole; the reader is left on its last token.
    let private valueOf (reader: byref<Utf8JsonReader>) : FactValue =
        if reader.TokenType <> JsonTokenType.StartObject then
            skip &reader
            raise (notOneMember ())

        reader.Read() |> ignore

        if reader.TokenType = JsonTokenType.EndObject then
            raise (notOneMember ())

        let mutable name = reader
        let case = caseOf &reader
        reader.Read() |> ignore

        let read =
            match case with
            | 0 -> scalar &reader
            | 1 -> interval &reader
            | 2 -> series &reader
            | 3 -> distribution &reader
            | 4 -> text "Categorical" Categorical &reader
            | 5 -> text "Absent" Absent &reader
            | _ ->
                skip &reader
                Error None

        reader.Read() |> ignore

        if reader.TokenType <> JsonTokenType.EndObject then
            while reader.TokenType = JsonTokenType.PropertyName do
                reader.Read() |> ignore
                skip &reader
                reader.Read() |> ignore

            raise (notOneMember ())

        match read with
        | Ok value -> value
        | Error(Some fault) ->
            fault.Throw()
            Unchecked.defaultof<FactValue>
        | Error None -> raise (unreadable (name.GetString()))

    /// The path a refusal inside the map's member `key` reports, joined as
    /// the platform's converters join a member's path onto a nested read's.
    let private memberPath (key: string) (inner: string) : string =
        let segment =
            if
                key.Length > 0
                && key |> Seq.forall (fun c -> Char.IsLetterOrDigit c || c = '_' || c = '-')
            then
                "." + key
            else
                "['" + key + "']"

        match inner with
        | null
        | ""
        | "$" -> "$" + segment
        | p when p.StartsWith "$" -> "$" + segment + p.Substring 1
        | p -> "$" + segment + "." + p

    type private FactValueConverter() =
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
            whole &reader
            valueOf &reader

    /// A row's values: read from the reader, each value as `FactValueConverter`
    /// reads it, in the language of the platform's map converter, which reads
    /// any other shape and writes every map.
    type private FactValueMapConverter() =
        inherit JsonConverter<Map<string, FactValue>>()

        let general = FSharpMapStringKeyConverter<FactValue>()

        override _.Write(w: Utf8JsonWriter, value: Map<string, FactValue>, options: JsonSerializerOptions) =
            general.Write(w, value, options)

        override _.Read(reader: byref<Utf8JsonReader>, typeToConvert: Type, options: JsonSerializerOptions) =
            if reader.TokenType <> JsonTokenType.StartObject then
                general.Read(&reader, typeToConvert, options)
            else
                whole &reader
                let mutable values = Map.empty

                while reader.Read() && reader.TokenType = JsonTokenType.PropertyName do
                    let key = reader.GetString()
                    reader.Read() |> ignore

                    // A null is the null value a nested read of it gave; a
                    // refusal carries the member's segment on its path, and a
                    // string the reader cannot give is the serializer's
                    // refusal, as it was under the nested read.
                    let value =
                        if reader.TokenType = JsonTokenType.Null then
                            Unchecked.defaultof<FactValue>
                        else
                            try
                                valueOf &reader
                            with
                            | :? JsonException as ex ->
                                raise (
                                    JsonException(
                                        ex.Message,
                                        memberPath key ex.Path,
                                        ex.LineNumber,
                                        ex.BytePositionInLine,
                                        ex
                                    )
                                )
                            | :? InvalidOperationException as ex ->
                                raise (JsonException(ex.Message, memberPath key null, Nullable(), Nullable(), ex))

                    values <- Map.add key value values

                values

    /// The platform converter set, with an `Instant`, a `FactValue` and a
    /// row's map of values in their stored shapes ahead of it.
    let options: JsonSerializerOptions =
        let o = FableConverters.create ()
        o.Converters.Insert(0, InstantConverter())
        o.Converters.Insert(0, FactValueConverter())
        o.Converters.Insert(0, FactValueMapConverter())
        o

    /// A confidence's value in the legacy saved shape: a JSON number token,
    /// its text kept exactly. Any other token is read by the platform
    /// converter `general`, as it was before, null included.
    type private LegacyQuantityConverter(general: JsonConverter<DecimalText>) =
        inherit JsonConverter<DecimalText>()

        override _.HandleNull = true

        override _.Read(reader: byref<Utf8JsonReader>, t: Type, o: JsonSerializerOptions) =
            match reader.TokenType with
            | JsonTokenType.Number -> number &reader
            | JsonTokenType.Null when not general.HandleNull -> Unchecked.defaultof<DecimalText>
            | _ -> general.Read(&reader, t, o)

        override _.Write(writer: Utf8JsonWriter, value: DecimalText, o: JsonSerializerOptions) =
            general.Write(writer, value, o)

    /// `options`, reading a confidence's value as the legacy saved shape
    /// writes it: for the id migration's read of a legacy fact
    /// (`FactIdMigrationRead.read`) alone. Nothing is written through it.
    let legacyFactOptions: JsonSerializerOptions =
        let general =
            options.GetConverter typeof<DecimalText> :?> JsonConverter<DecimalText>

        let o = JsonSerializerOptions options
        o.Converters.Insert(0, LegacyQuantityConverter general)
        o

/// The one read of a stored fact that does not verify its id: the export an
/// id migration plans from. A fact stored under an id an earlier identity
/// rule minted (before the canonical frame) is in the legacy saved shape and
/// is refused by `FactStoreCodec.read`, which is right for every read but the
/// one that exists to re-key it. Nothing else may call `read`; `fault`
/// says which fault a verifying read reports for a text it refuses.
[<RequireQualifiedAccess>]
module FactIdMigrationRead =

    /// The fact a stored text holds: through `FactStoreCodec.read` when it
    /// reads, else — for the legacy saved shape only — as stored, its id
    /// unverified (a confidence's value read as that shape writes it,
    /// `FactStorageJson.legacyFactOptions`).
    let read (text: string) : Result<Fact, Refusal> =
        match FactStoreCodec.read text with
        | Ok f -> Ok f
        | Error _ when not (isNull text) && text.Contains "\"FactId\"" ->
            let refused why =
                Error(Refusal.make RefusalClass.ShapeInvalid "$" why)

            match
                (try
                    Ok(JsonSerializer.Deserialize<Fact>(text, FactStorageJson.legacyFactOptions))
                 with ex ->
                     Error ex.Message)
            with
            | Error why -> refused why
            | Ok f ->
                // A fact missing a member its id is made of has no id to be
                // re-keyed to: refused here, not a fault where it is next read.
                try
                    Fact.computeFor f |> ignore
                    Ok f
                with :? NullReferenceException ->
                    refused "a member the fact's id is made of is missing"
        | Error refusal -> Error refusal

    /// Whether a stored text the verifying read refuses is a fact the id
    /// migration re-keys: one in the legacy saved shape whose stored id is
    /// not the id `Fact.computeFor` gives it. The scope is unmigrated, not
    /// damaged: the migration is an operator's step, and a read after it
    /// answers.
    let awaitsMigration (text: string) : bool =
        match read text with
        | Ok f -> Fact.computeFor f <> f.FactId
        | Error _ -> false

    /// The fault a store reports for the stored fact `factId` whose text
    /// the verifying read refuses with `found`: a `StorageFault` naming the
    /// migration when the fact awaits it (`awaitsMigration`), otherwise an
    /// `IntegrityFault` naming the fact.
    let fault (operation: string) (factId: string) (text: string) (found: Refusal) : FactStoreError =
        if awaitsMigration text then
            FactStoreError.StorageFault(
                operation,
                sprintf
                    "fact %s is stored under an id from before the canonical frame; the fact id migration re-keys it: %s"
                    factId
                    (Refusal.describe found)
            )
        else
            FactStoreError.IntegrityFault(factId, found)