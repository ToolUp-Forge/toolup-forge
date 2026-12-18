namespace ToolUp.Remoting.Json.SystemTextJson

open System
open System.Collections.Generic
open System.Collections.Concurrent
open System.IO
open System.Reflection
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Serialization
open System.Text.Json.Serialization.Metadata
open System.Text.Unicode
open FSharp.Reflection
open Microsoft.FSharp.Core.CompilerServices
// The closed decode-refusal vocabulary (`DecodeError`), used
// by `FableConverters.tryDeserialiseElement` at the bottom of this file.
open ToolUp.Remoting

// =============================================================================
// Reflection caches
// =============================================================================

/// The value a member the JSON does not name takes, by its type.
module private TypeDefaults =
    let private cache = ConcurrentDictionary<Type, obj>()

    /// The type's zero, boxed once per type, for a value type; null otherwise.
    let zeroOf (t: Type) : obj =
        if t.IsValueType then
            cache.GetOrAdd(t, (fun t -> Activator.CreateInstance t))
        else
            null

[<AutoOpen>]
module private UnionReflection =
    let bindingFlags =
        BindingFlags.Public ||| BindingFlags.NonPublic ||| BindingFlags.Instance

    type UnionCase = {
        Uci: UnionCaseInfo
        FieldTypes: Type[]
        FieldReader: ValueOption<obj -> obj[]>
        Constructor: obj[] -> obj
    }

    type UnionInfo = {
        UnionType: Type
        TagReader: obj -> int
        Cases: UnionCase[]
        CaseByName: IReadOnlyDictionary<string, UnionCase>
        /// Each case's name as UTF-8, in case order.
        Utf8Names: byte[][]
    }

    let private cache = ConcurrentDictionary<Type, UnionInfo>()

    let private canonicalUnion (t: Type) =
        FSharpType.GetUnionCases(t, bindingFlags).[0].DeclaringType

    let getInfo (t: Type) : UnionInfo =
        cache.GetOrAdd(
            canonicalUnion t,
            fun union ->
                let cases =
                    FSharpType.GetUnionCases(union, bindingFlags)
                    |> Array.map (fun uci ->
                        let fields = uci.GetFields()

                        let reader =
                            if fields.Length > 0 then
                                FSharpValue.PreComputeUnionReader(uci, bindingFlags) |> ValueSome
                            else
                                ValueNone

                        {
                            Uci = uci
                            FieldTypes = fields |> Array.map _.PropertyType
                            FieldReader = reader
                            Constructor = FSharpValue.PreComputeUnionConstructor(uci, bindingFlags)
                        })

                let byName =
                    let d = Dictionary<string, UnionCase>(cases.Length)

                    for c in cases do
                        d.Add(c.Uci.Name, c)

                    d :> IReadOnlyDictionary<_, _>

                {
                    UnionType = union
                    TagReader = FSharpValue.PreComputeUnionTagReader(union, bindingFlags)
                    Cases = cases
                    CaseByName = byName
                    Utf8Names = cases |> Array.map (fun c -> Encoding.UTF8.GetBytes c.Uci.Name)
                }
        )

[<AutoOpen>]
module private RecordReflection =
    open System.Reflection

    type RecordInfo = {
        RecordType: Type
        FieldNames: string[]
        FieldTypes: Type[]
        Reader: obj -> obj[]
        Constructor: obj[] -> obj
        FieldIndexByName: IReadOnlyDictionary<string, int>
        FieldIndexByNameInsensitive: IReadOnlyDictionary<string, int>
        /// Each field's name as UTF-8, in declaration order.
        Utf8Names: byte[][]
        /// The value a field the JSON does not name takes: its type's zero,
        /// boxed once, for a value type (a record constructor unboxes each
        /// position, so a null there would throw), and null otherwise.
        Defaults: obj[]
    }

    let private cache = ConcurrentDictionary<Type, RecordInfo>()

    let getInfo (t: Type) : RecordInfo =
        cache.GetOrAdd(
            t,
            fun t ->
                let fields = FSharpType.GetRecordFields(t, UnionReflection.bindingFlags)

                let nameIndex =
                    let d = Dictionary<string, int>(fields.Length)

                    for i in 0 .. fields.Length - 1 do
                        d.Add(fields.[i].Name, i)

                    d :> IReadOnlyDictionary<_, _>
                // Case-insensitive lookup table used when the consumer's
                // JsonSerializerOptions sets PropertyNameCaseInsensitive = true
                // (the default in FableConverters.create — preserves
                // Newtonsoft.Json-default behaviour for camelCase → PascalCase
                // round-trips that pre-migration consumers relied on).
                let nameIndexInsensitive =
                    let d = Dictionary<string, int>(fields.Length, StringComparer.OrdinalIgnoreCase)

                    for i in 0 .. fields.Length - 1 do
                        d.Add(fields.[i].Name, i)

                    d :> IReadOnlyDictionary<_, _>

                {
                    RecordType = t
                    FieldNames = fields |> Array.map _.Name
                    FieldTypes = fields |> Array.map _.PropertyType
                    Reader = FSharpValue.PreComputeRecordReader(t, UnionReflection.bindingFlags)
                    Constructor = FSharpValue.PreComputeRecordConstructor(t, UnionReflection.bindingFlags)
                    FieldIndexByName = nameIndex
                    FieldIndexByNameInsensitive = nameIndexInsensitive
                    Utf8Names = fields |> Array.map (fun f -> Encoding.UTF8.GetBytes f.Name)
                    Defaults = fields |> Array.map (fun f -> TypeDefaults.zeroOf f.PropertyType)
                }
        )

[<AutoOpen>]
module private TupleReflection =
    type TupleInfo = {
        TupleType: Type
        ElementTypes: Type[]
        Reader: obj -> obj[]
        Constructor: obj[] -> obj
    }

    let private cache = ConcurrentDictionary<Type, TupleInfo>()

    let getInfo (t: Type) : TupleInfo =
        cache.GetOrAdd(
            t,
            fun t -> {
                TupleType = t
                ElementTypes = FSharpType.GetTupleElements(t)
                Reader = FSharpValue.PreComputeTupleReader(t)
                Constructor = FSharpValue.PreComputeTupleConstructor(t)
            }
        )

// =============================================================================
// Nested member reads
// =============================================================================
//
// The document reads of the record, union, tuple, collection and map
// converters below read each member through a NESTED
// `JsonElement.Deserialize`, which starts a fresh System.Text.Json read with
// its own path. A refusal raised inside a member therefore carried the member's own root (`$`) and no member name, and the
// argument seam (`FableConverters.tryDeserialiseElement`) reported it at the
// argument. Each nested read now goes through `NestedRead`, which re-raises
// a `JsonException` with the member's segment prefixed onto the inner path:
// `$.Inner.Count`, `$.Items[1].Count`, `$.Holds.Count`. STJ fills a
// converter's path only while it is still null, so the prefixed path reaches
// the seam intact, and a converter nested in another composes.

module private NestedRead =

    /// The path segment STJ writes for a property name: `.Name`, or the
    /// bracketed form for a name that would not read back as one segment.
    let property (name: string) : string =
        if
            name.Length > 0
            && name |> Seq.forall (fun c -> Char.IsLetterOrDigit c || c = '_' || c = '-')
        then
            "." + name
        else
            "['" + name + "']"

    /// The path segment for an array position.
    let index (i: int) : string = sprintf "[%d]" i

    /// `segment` joined onto the path a nested read reported (`$`-rooted, or
    /// null when it reported none).
    let prefixed (segment: string) (innerPath: string) : string =
        match innerPath with
        | null
        | ""
        | "$" -> "$" + segment
        | p when p.StartsWith "$" -> "$" + segment + p.Substring 1
        | p -> "$" + segment + "." + p

    let private rethrow (segment: string) (ex: JsonException) : 'a =
        raise (JsonException(ex.Message, prefixed segment ex.Path, ex.LineNumber, ex.BytePositionInLine, ex))

    /// `element.Deserialize(t, options)`, a refusal inside it carrying
    /// `segment` on its path.
    let read (segment: string) (element: JsonElement) (t: Type) (options: JsonSerializerOptions) : obj =
        try
            element.Deserialize(t, options)
        with :? JsonException as ex ->
            rethrow segment ex

    /// The generic twin of `read`.
    let readAs<'V> (segment: string) (element: JsonElement) (options: JsonSerializerOptions) : 'V =
        try
            element.Deserialize<'V>(options)
        with :? JsonException as ex ->
            rethrow segment ex

// =============================================================================
// Reading from the serializer's reader
// =============================================================================
//
// The record, union, list, set, tuple and map converters read the shapes their
// writers emit straight from the serializer's reader, member by member, each
// member through the serializer with the member type's `JsonTypeInfo`. Their
// document reads beside them (`JsonDocument.ParseValue`, then each member's
// element through `NestedRead`) are the definition of every other shape they
// accept and of every refusal. A shape the reader read does not take, and any
// fault met reading one, sends the value back to where it began and through
// the document read, and while that runs every converter it reaches reads
// through its own document read too, so a malformed text is refused with the
// type, path, message and positions the document read gives it.

/// A shape the reader read leaves to the document read.
type private ReadElsewhere() =
    inherit Exception("the value is read through its document")

/// A read of one value from where the reader stands.
type private ReadValue<'T> = delegate of byref<Utf8JsonReader> * JsonSerializerOptions -> 'T

/// Whether a document read is under way on this thread. A converter's read
/// runs to completion on the thread that started it.
type private DocumentRead() =
    [<ThreadStatic; DefaultValue>]
    static val mutable private depth: int

    static member Active = DocumentRead.depth > 0

    /// `document` from where the reader stands, every converter it reaches
    /// reading through its document read.
    static member Read(reader: byref<Utf8JsonReader>, options: JsonSerializerOptions, document: ReadValue<'T>) : 'T =
        DocumentRead.depth <- DocumentRead.depth + 1

        try
            document.Invoke(&reader, options)
        finally
            DocumentRead.depth <- DocumentRead.depth - 1

module private Streamed =

    /// Leaves the value to the document read.
    let elsewhere () : 'a = raise (ReadElsewhere())

    /// The value the reader stands on, read by `stream`, or by `document`
    /// from the same place when `stream` does not finish it.
    let read
        (reader: byref<Utf8JsonReader>)
        (options: JsonSerializerOptions)
        (stream: ReadValue<'T>)
        (document: ReadValue<'T>)
        : 'T =
        if DocumentRead.Active then
            document.Invoke(&reader, options)
        else
            let start = reader

            try
                stream.Invoke(&reader, options)
            with _ ->
                reader <- start
                DocumentRead.Read(&reader, options, document)

    /// Moves to the next token, which the value holds.
    let next (reader: byref<Utf8JsonReader>) =
        if not (reader.Read()) then
            elsewhere ()

    /// Moves to the last token of the value the reader stands on.
    let skip (reader: byref<Utf8JsonReader>) =
        if not (reader.TrySkip()) then
            elsewhere ()

    /// The place in `names` of the name the reader stands on, compared
    /// unescaped and exactly, trying `hint` first, or -1.
    let indexOf (reader: byref<Utf8JsonReader>) (names: byte[][]) (hint: int) : int =
        if
            hint >= 0
            && hint < names.Length
            && reader.ValueTextEquals(ReadOnlySpan names.[hint])
        then
            hint
        else
            let mutable found = -1
            let mutable i = 0

            while found < 0 && i < names.Length do
                if reader.ValueTextEquals(ReadOnlySpan names.[i]) then
                    found <- i

                i <- i + 1

            found

/// Each member type's `JsonTypeInfo` under the options a converter last
/// used, resolved once per options instance.
type private MemberInfos(types: Type[]) =
    let mutable cached: (JsonSerializerOptions * JsonTypeInfo[]) =
        Unchecked.defaultof<_>

    member _.For(options: JsonSerializerOptions) : JsonTypeInfo[] =
        let last = cached

        if not (isNull (box last)) && obj.ReferenceEquals(fst last, options) then
            snd last
        else
            let infos = types |> Array.map options.GetTypeInfo
            cached <- (options, infos)
            infos

/// The `JsonTypeInfo` of one type under the options a converter last used.
type private ValueInfo<'V>() =
    let mutable cached: (JsonSerializerOptions * JsonTypeInfo<'V>) =
        Unchecked.defaultof<_>

    member _.For(options: JsonSerializerOptions) : JsonTypeInfo<'V> =
        let last = cached

        if not (isNull (box last)) && obj.ReferenceEquals(fst last, options) then
            snd last
        else
            let info = options.GetTypeInfo typeof<'V> :?> JsonTypeInfo<'V>
            cached <- (options, info)
            info

// =============================================================================
// F# Union converter (Kind.Union)
// =============================================================================
//
// Wire format (matches ToolUp.Remoting.Json.FableJsonConverter byte-for-byte):
//
//   No-field case  : "<CaseName>"
//   1-field case   : {"<CaseName>": <field>}
//   N-field case   : {"<CaseName>": [<f1>, ..., <fN>]}
//
// Reader accepts five input shapes per BYTE-COMPAT-MAP.md §3.9:
//   1. JsonTokenType.String          → no-field lookup by name
//   2. StartObject single property   → case = property name (writer's output)
//   3. StartObject with __typename   → union-of-records, case-insensitive match
//   4. StartObject {tag,name,fields} → Fable runtime form
//   5. StartArray ["<Case>", ...]    → string-prefixed array form
//
// Shapes 2 and 5 are read from the reader; shapes 3 and 4, and an object of
// more than one member, from a document of the value.

type FSharpUnionConverter<'T>() =
    inherit JsonConverter<'T>()

    let info = UnionReflection.getInfo typeof<'T>

    let unionOfRecords =
        info.Cases
        |> Array.forall (fun case -> case.FieldTypes.Length = 1 && FSharpType.IsRecord(case.FieldTypes.[0]))

    let lookupCaseInsensitive (name: string) =
        let upper = name.ToUpperInvariant()
        info.Cases |> Array.tryFind (fun c -> c.Uci.Name.ToUpperInvariant() = upper)

    let fields = info.Cases |> Array.map (fun case -> MemberInfos case.FieldTypes)

    /// The case the member name or string the reader stands on names.
    let caseAt (reader: byref<Utf8JsonReader>) : UnionCase =
        match Streamed.indexOf &reader info.Utf8Names -1 with
        | -1 -> Streamed.elsewhere ()
        | i -> info.Cases.[i]

    /// The writer's object, `{"<Case>": <field>}` or `{"<Case>": [<f1>, ...]}`,
    /// and the array form, `["<Case>", <f1>, ...]`: a value the reader stands
    /// on, read from it. An object of any other number of members is the
    /// document read's.
    let stream =
        ReadValue<'T>(fun reader options ->
            match reader.TokenType with
            | JsonTokenType.StartObject ->
                Streamed.next &reader

                if reader.TokenType <> JsonTokenType.PropertyName then
                    Streamed.elsewhere ()

                let case = caseAt &reader
                let infos = fields.[case.Uci.Tag].For options
                Streamed.next &reader

                let values =
                    match case.FieldTypes.Length with
                    | 0 ->
                        Streamed.skip &reader
                        [||]
                    | 1 -> [| JsonSerializer.Deserialize(&reader, infos.[0]) |]
                    | n ->
                        if reader.TokenType <> JsonTokenType.StartArray then
                            Streamed.elsewhere ()

                        let values = Array.zeroCreate n

                        for i in 0 .. n - 1 do
                            Streamed.next &reader

                            if reader.TokenType = JsonTokenType.EndArray then
                                Streamed.elsewhere ()

                            values.[i] <- JsonSerializer.Deserialize(&reader, infos.[i])

                        Streamed.next &reader

                        if reader.TokenType <> JsonTokenType.EndArray then
                            Streamed.elsewhere ()

                        values

                Streamed.next &reader

                if reader.TokenType <> JsonTokenType.EndObject then
                    Streamed.elsewhere ()

                case.Constructor values :?> 'T
            | _ ->
                Streamed.next &reader

                if reader.TokenType <> JsonTokenType.String then
                    Streamed.elsewhere ()

                let case = caseAt &reader
                let infos = fields.[case.Uci.Tag].For options
                let values = Array.zeroCreate case.FieldTypes.Length

                for i in 0 .. values.Length - 1 do
                    Streamed.next &reader

                    if reader.TokenType = JsonTokenType.EndArray then
                        Streamed.elsewhere ()

                    values.[i] <- JsonSerializer.Deserialize(&reader, infos.[i])

                // Members past the case's fields are not read.
                Streamed.next &reader

                while reader.TokenType <> JsonTokenType.EndArray do
                    Streamed.skip &reader
                    Streamed.next &reader

                case.Constructor values :?> 'T)

    /// Every shape the converter accepts, from a document of the value: the
    /// writer's object, the `__typename` form of a union of records, the
    /// Fable runtime form `{tag, name, fields}` and the array form.
    let document =
        ReadValue<'T>(fun reader options ->
            match reader.TokenType with
            | JsonTokenType.StartObject ->
                use doc = JsonDocument.ParseValue(&reader)
                let root = doc.RootElement

                // Shape 4: Fable runtime form {tag, name, fields}.
                let hasTagShape =
                    let tagP, _ = root.TryGetProperty("tag")
                    let nameP, _ = root.TryGetProperty("name")
                    let fieldsP, _ = root.TryGetProperty("fields")
                    tagP && nameP && fieldsP

                // Shape 3: __typename-keyed (union of records).
                let hasTypename, typenameElement = root.TryGetProperty("__typename")

                if hasTagShape then
                    let caseName = root.GetProperty("name").GetString()

                    let case =
                        match info.CaseByName.TryGetValue(caseName) with
                        | true, c -> c
                        | false, _ ->
                            failwithf
                                "Unknown case '%s' (Fable-runtime shape) for union type %s"
                                caseName
                                typeof<'T>.FullName

                    let fieldsArr = root.GetProperty("fields")

                    if case.FieldTypes.Length = 0 then
                        case.Constructor [||] :?> 'T
                    elif case.FieldTypes.Length = 1 then
                        // Per Newtonsoft path: single-field case reads fields.[0].
                        let element = fieldsArr.[0]
                        let v = NestedRead.read ".fields[0]" element case.FieldTypes.[0] options
                        case.Constructor [| v |] :?> 'T
                    else
                        let elements = fieldsArr.EnumerateArray() |> Seq.toArray

                        let values =
                            Array.init case.FieldTypes.Length (fun i ->
                                NestedRead.read (sprintf ".fields[%d]" i) elements.[i] case.FieldTypes.[i] options)

                        case.Constructor values :?> 'T

                elif hasTypename && unionOfRecords then
                    let caseName = typenameElement.GetString()

                    let case =
                        match lookupCaseInsensitive caseName with
                        | Some c -> c
                        | None -> failwithf "Unknown __typename '%s' for union type %s" caseName typeof<'T>.FullName
                    // The whole root deserialises to the single record field.
                    let v = root.Deserialize(case.FieldTypes.[0], options)
                    case.Constructor [| v |] :?> 'T

                else
                    // Shape 2: single-property writer roundtrip — {"<Case>": value-or-array}.
                    let mutable enumerator = root.EnumerateObject()

                    if not (enumerator.MoveNext()) then
                        failwithf "Empty object cannot be deserialised as union %s" typeof<'T>.FullName

                    let prop = enumerator.Current
                    let caseName = prop.Name

                    match info.CaseByName.TryGetValue(caseName) with
                    | true, case ->
                        let values =
                            if case.FieldTypes.Length = 0 then
                                [||]
                            elif case.FieldTypes.Length = 1 then
                                [|
                                    NestedRead.read
                                        (NestedRead.property caseName)
                                        prop.Value
                                        case.FieldTypes.[0]
                                        options
                                |]
                            else
                                if prop.Value.ValueKind <> JsonValueKind.Array then
                                    failwithf
                                        "Union case '%s' of %s has %d fields but JSON value is %A, not an array"
                                        caseName
                                        typeof<'T>.FullName
                                        case.FieldTypes.Length
                                        prop.Value.ValueKind

                                let elements = prop.Value.EnumerateArray() |> Seq.toArray

                                if elements.Length <> case.FieldTypes.Length then
                                    failwithf
                                        "Union case '%s' of %s expected %d fields, got %d"
                                        caseName
                                        typeof<'T>.FullName
                                        case.FieldTypes.Length
                                        elements.Length

                                Array.init case.FieldTypes.Length (fun i ->
                                    NestedRead.read
                                        (NestedRead.property caseName + NestedRead.index i)
                                        elements.[i]
                                        case.FieldTypes.[i]
                                        options)

                        case.Constructor values :?> 'T
                    | false, _ -> failwithf "Unknown case '%s' for union type %s" caseName typeof<'T>.FullName
            | _ ->
                // Shape 5: ["<Case>", <f1>, ...].
                use doc = JsonDocument.ParseValue(&reader)
                let elements = doc.RootElement.EnumerateArray() |> Seq.toArray

                if elements.Length = 0 then
                    failwithf "Empty array cannot be deserialised as union %s" typeof<'T>.FullName

                let caseName = elements.[0].GetString()

                let case =
                    match info.CaseByName.TryGetValue(caseName) with
                    | true, c -> c
                    | false, _ ->
                        failwithf "Unknown case '%s' (array shape) for union type %s" caseName typeof<'T>.FullName

                if case.FieldTypes.Length = 0 then
                    case.Constructor [||] :?> 'T
                else
                    let values =
                        Array.init case.FieldTypes.Length (fun i ->
                            NestedRead.read (NestedRead.index (i + 1)) elements.[i + 1] case.FieldTypes.[i] options)

                    case.Constructor values :?> 'T)

    override _.Write(writer: Utf8JsonWriter, value: 'T, options: JsonSerializerOptions) =
        let case = info.Cases.[info.TagReader(box value)]

        match case.FieldReader with
        | ValueNone -> writer.WriteStringValue(case.Uci.Name)
        | ValueSome reader ->
            let values = reader (box value)
            let infos = fields.[case.Uci.Tag].For options
            writer.WriteStartObject()
            writer.WritePropertyName(case.Uci.Name)

            if values.Length = 1 then
                JsonSerializer.Serialize(writer, values.[0], infos.[0])
            else
                writer.WriteStartArray()

                for i in 0 .. values.Length - 1 do
                    JsonSerializer.Serialize(writer, values.[i], infos.[i])

                writer.WriteEndArray()

            writer.WriteEndObject()

    override _.Read(reader: byref<Utf8JsonReader>, _typeToConvert: Type, options: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> Unchecked.defaultof<'T>

        | JsonTokenType.String ->
            let name = reader.GetString()

            match info.CaseByName.TryGetValue(name) with
            | true, case -> case.Constructor [||] :?> 'T
            | false, _ -> failwithf "Unknown case '%s' for union type %s" name typeof<'T>.FullName

        | JsonTokenType.StartObject
        | JsonTokenType.StartArray -> Streamed.read &reader options stream document

        | other -> failwithf "Unexpected token %A when reading union %s" other typeof<'T>.FullName

/// Detect Fable.Core.PojoAttribute / StringEnumAttribute on a type without
/// requiring a reference to Fable.Core (matches by attribute FullName, same
/// approach as the Newtonsoft path's `getUnionKind`).
module private UnionAttributes =
    let hasPojoAttribute (t: Type) =
        t.GetCustomAttributes(false)
        |> Array.exists (fun a -> a.GetType().FullName = "Fable.Core.PojoAttribute")

    let hasStringEnumAttribute (t: Type) =
        t.GetCustomAttributes(false)
        |> Array.exists (fun a -> a.GetType().FullName = "Fable.Core.StringEnumAttribute")

    /// A single-case, single-field union marked `[<Fable.Core.Erase>]`: Fable
    /// compiles its value AS the field, so the wire carries the bare field.
    let isErasedWrapper (t: Type) =
        t.GetCustomAttributes(false)
        |> Array.exists (fun a -> a.GetType().FullName = "Fable.Core.EraseAttribute")
        && (let cases = FSharpType.GetUnionCases(t, UnionReflection.bindingFlags)
            cases.Length = 1 && cases.[0].GetFields().Length = 1)

type FSharpUnionConverterFactory() =
    inherit JsonConverterFactory()

    static let isUnionTypeWeConvert (t: Type) =
        t.Name <> "FSharpList`1"
        && t.Name <> "FSharpOption`1"
        && FSharpType.IsUnion(t, UnionReflection.bindingFlags)
        && not (UnionAttributes.hasPojoAttribute t)
        && not (UnionAttributes.hasStringEnumAttribute t)
        && not (UnionAttributes.isErasedWrapper t)

    override _.CanConvert(typeToConvert: Type) = isUnionTypeWeConvert typeToConvert

    override _.CreateConverter(typeToConvert: Type, _options: JsonSerializerOptions) =
        let converterType =
            typedefof<FSharpUnionConverter<_>>.MakeGenericType(typeToConvert)

        Activator.CreateInstance(converterType) :?> JsonConverter

// =============================================================================
// F# `[<Fable.Core.Pojo>]` DU converter (Kind.PojoDU)
// =============================================================================
//
// Wire format (matches the Fable JSON converter byte-for-byte):
//
//   {"type": "<CaseName>", "<Field1>": <v1>, "<Field2>": <v2>, ...}
//
// "type" is the case discriminator; remaining keys are the union case's
// declared field names (from FSharpType.GetUnionCases(t).[i].GetFields()).

type FSharpPojoDUConverter<'T>() =
    inherit JsonConverter<'T>()

    let info = UnionReflection.getInfo typeof<'T>

    [<Literal>]
    let PojoDuTag = "type"

    /// Each case's field names, in case order.
    let fieldNames =
        info.Cases |> Array.map (fun case -> case.Uci.GetFields() |> Array.map _.Name)

    let fields = info.Cases |> Array.map (fun case -> MemberInfos case.FieldTypes)

    override _.Write(writer: Utf8JsonWriter, value: 'T, options: JsonSerializerOptions) =
        let case = info.Cases.[info.TagReader(box value)]
        writer.WriteStartObject()
        writer.WriteString(PojoDuTag, case.Uci.Name)

        match case.FieldReader with
        | ValueNone -> ()
        | ValueSome reader ->
            let values = reader (box value)
            let names = fieldNames.[case.Uci.Tag]
            let infos = fields.[case.Uci.Tag].For options

            for i in 0 .. values.Length - 1 do
                writer.WritePropertyName(names.[i])
                JsonSerializer.Serialize(writer, values.[i], infos.[i])

        writer.WriteEndObject()

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, options: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> Unchecked.defaultof<'T>
        | JsonTokenType.StartObject ->
            use doc = JsonDocument.ParseValue(&reader)
            let root = doc.RootElement

            match root.TryGetProperty(PojoDuTag) with
            | true, typeElement ->
                let caseName = typeElement.GetString()

                let case =
                    match info.CaseByName.TryGetValue(caseName) with
                    | true, c -> c
                    | false, _ -> failwithf "Unknown PojoDU case '%s' for union type %s" caseName typeof<'T>.FullName
                // Missing PojoDU fields → type-appropriate default; same
                // reasoning as FSharpRecordConverter (value-type positions
                // cannot accept null at union-constructor time).
                let values =
                    fieldNames.[case.Uci.Tag]
                    |> Array.mapi (fun i name ->
                        match root.TryGetProperty(name) with
                        | true, fieldEl ->
                            NestedRead.read (NestedRead.property name) fieldEl case.FieldTypes.[i] options
                        | false, _ -> TypeDefaults.zeroOf case.FieldTypes.[i])

                case.Constructor values :?> 'T
            | false, _ -> failwithf "PojoDU JSON missing 'type' discriminator for %s" typeof<'T>.FullName
        | other -> failwithf "Unexpected token %A when reading PojoDU %s" other typeof<'T>.FullName

type FSharpPojoDUConverterFactory() =
    inherit JsonConverterFactory()

    override _.CanConvert(t: Type) =
        FSharpType.IsUnion(t, UnionReflection.bindingFlags)
        && UnionAttributes.hasPojoAttribute t

    override _.CreateConverter(t: Type, _options: JsonSerializerOptions) =
        let converterType = typedefof<FSharpPojoDUConverter<_>>.MakeGenericType(t)
        Activator.CreateInstance(converterType) :?> JsonConverter

// =============================================================================
// F# `[<Fable.Core.StringEnum>]` DU converter (Kind.StringEnum)
// =============================================================================
//
// Wire format (matches the Fable JSON converter byte-for-byte):
//
//   "<caseName>"   — default: case name with first char lowercased
//   "<compiled>"   — if the case has [<CompiledName "...">], that override
//
// Reader accepts either shape (CompiledName override + lowercased convention).

type FSharpStringEnumConverter<'T>() =
    inherit JsonConverter<'T>()

    let info = UnionReflection.getInfo typeof<'T>

    /// Each case's wire name, in case order.
    let names =
        info.Cases
        |> Array.map (fun case ->
            match case.Uci.GetCustomAttributes(typeof<CompiledNameAttribute>) with
            | [| :? CompiledNameAttribute as att |] -> att.CompiledName
            | _ -> case.Uci.Name.Substring(0, 1).ToLowerInvariant() + case.Uci.Name.Substring(1))

    override _.Write(writer: Utf8JsonWriter, value: 'T, _: JsonSerializerOptions) =
        writer.WriteStringValue(names.[info.TagReader(box value)])

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> Unchecked.defaultof<'T>
        | JsonTokenType.String ->
            let wire = reader.GetString()

            // The first case whose wire name it is.
            match Array.IndexOf(names, wire) with
            | -1 -> failwithf "Unknown StringEnum value '%s' for %s" wire typeof<'T>.FullName
            | i -> info.Cases.[i].Constructor [||] :?> 'T
        | other -> failwithf "Unexpected token %A when reading StringEnum %s" other typeof<'T>.FullName

type FSharpStringEnumConverterFactory() =
    inherit JsonConverterFactory()

    override _.CanConvert(t: Type) =
        FSharpType.IsUnion(t, UnionReflection.bindingFlags)
        && UnionAttributes.hasStringEnumAttribute t

    override _.CreateConverter(t: Type, _options: JsonSerializerOptions) =
        let converterType = typedefof<FSharpStringEnumConverter<_>>.MakeGenericType(t)
        Activator.CreateInstance(converterType) :?> JsonConverter

// =============================================================================
// F# `[<Fable.Core.Erase>]` single-case wrapper converter (Kind.Erased)
// =============================================================================
//
// Wire format: the wrapped field, exactly as it would be written on its own.
// Fable compiles an erased single-case union to its field (no allocation, and
// its reflection reports the field's type), so a browser writes `"alice"` for
// a `UserId "alice"`; this converter writes and reads the same bytes on .NET,
// which is what lets a typed identity field replace a `string` one without
// moving a byte on the wire or at rest.

type FSharpErasedWrapperConverter<'T>() =
    inherit JsonConverter<'T>()

    let case = (UnionReflection.getInfo typeof<'T>).Cases.[0]
    let fieldType = case.FieldTypes.[0]

    override _.Write(writer: Utf8JsonWriter, value: 'T, options: JsonSerializerOptions) =
        let field = (case.FieldReader.Value(box value)).[0]
        JsonSerializer.Serialize(writer, field, fieldType, options)

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, options: JsonSerializerOptions) =
        let field = JsonSerializer.Deserialize(&reader, fieldType, options)
        case.Constructor [| field |] :?> 'T

type FSharpErasedWrapperConverterFactory() =
    inherit JsonConverterFactory()

    override _.CanConvert(t: Type) =
        FSharpType.IsUnion(t, UnionReflection.bindingFlags)
        && UnionAttributes.isErasedWrapper t

    override _.CreateConverter(t: Type, _options: JsonSerializerOptions) =
        let converterType = typedefof<FSharpErasedWrapperConverter<_>>.MakeGenericType(t)
        Activator.CreateInstance(converterType) :?> JsonConverter

// =============================================================================
// F# Option converter (Kind.Option)
// =============================================================================
//
// Wire: Some x → JSON of x; None → null (handled by STJ default for ref types).

type FSharpOptionConverter<'T>() =
    inherit JsonConverter<'T option>()

    let inner = ValueInfo<'T>()

    override _.Write(writer: Utf8JsonWriter, value: 'T option, options: JsonSerializerOptions) =
        match value with
        | Some value -> JsonSerializer.Serialize(writer, value, inner.For options)
        | None ->
            // Defensive — STJ's default null-handling means this is unlikely
            // to fire (None has runtime value null for the ref-typed Option<'T>).
            writer.WriteNullValue()

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, options: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> None
        | _ ->
            let value = JsonSerializer.Deserialize<'T>(&reader, inner.For options)
            if isNull (box value) then None else Some value

type FSharpOptionConverterFactory() =
    inherit JsonConverterFactory()

    override _.CanConvert(t: Type) =
        t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<_ option>

    override _.CreateConverter(t: Type, _options: JsonSerializerOptions) =
        let innerType = t.GetGenericArguments().[0]
        let converterType = typedefof<FSharpOptionConverter<_>>.MakeGenericType(innerType)
        Activator.CreateInstance(converterType) :?> JsonConverter

// =============================================================================
// F# Tuple converter (Kind.Tuple)
// =============================================================================
//
// Wire: (a, b, c) → [a, b, c]. Each element serialised with its declared type.

type FSharpTupleConverter<'T>() =
    inherit JsonConverter<'T>()

    let info = TupleReflection.getInfo typeof<'T>
    let members = MemberInfos info.ElementTypes

    /// The elements in order; elements past the tuple's are not read.
    let stream =
        ReadValue<'T>(fun reader options ->
            let infos = members.For options
            let values = Array.zeroCreate infos.Length

            for i in 0 .. values.Length - 1 do
                Streamed.next &reader

                if reader.TokenType = JsonTokenType.EndArray then
                    Streamed.elsewhere ()

                values.[i] <- JsonSerializer.Deserialize(&reader, infos.[i])

            Streamed.next &reader

            while reader.TokenType <> JsonTokenType.EndArray do
                Streamed.skip &reader
                Streamed.next &reader

            info.Constructor values :?> 'T)

    let document =
        ReadValue<'T>(fun reader options ->
            use doc = JsonDocument.ParseValue(&reader)
            let elements = doc.RootElement.EnumerateArray() |> Seq.toArray

            let values =
                Array.init info.ElementTypes.Length (fun i ->
                    NestedRead.read (NestedRead.index i) elements.[i] info.ElementTypes.[i] options)

            info.Constructor values :?> 'T)

    override _.Write(writer: Utf8JsonWriter, value: 'T, options: JsonSerializerOptions) =
        let elements = info.Reader(box value)
        let infos = members.For options
        writer.WriteStartArray()

        for i in 0 .. elements.Length - 1 do
            JsonSerializer.Serialize(writer, elements.[i], infos.[i])

        writer.WriteEndArray()

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, options: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> Unchecked.defaultof<'T>
        | JsonTokenType.StartArray -> Streamed.read &reader options stream document
        | other -> failwithf "Unexpected token %A when reading tuple %s" other typeof<'T>.FullName

type FSharpTupleConverterFactory() =
    inherit JsonConverterFactory()

    override _.CanConvert(t: Type) = FSharpType.IsTuple t

    override _.CreateConverter(t: Type, _options: JsonSerializerOptions) =
        let converterType = typedefof<FSharpTupleConverter<_>>.MakeGenericType(t)
        Activator.CreateInstance(converterType) :?> JsonConverter

// =============================================================================
// F# Record converter (Kind.Other / Newtonsoft default for F# records)
// =============================================================================
//
// Wire: {"Field1": v1, "Field2": v2, ...} — declaration order.

type FSharpRecordConverter<'T>() =
    inherit JsonConverter<'T>()

    let info = RecordReflection.getInfo typeof<'T>
    let members = MemberInfos info.FieldTypes

    /// The field a member name the reader stands on names, or -1: exactly,
    /// trying `hint` first, then without regard to case where the options
    /// match that way.
    let fieldAt (reader: byref<Utf8JsonReader>) (options: JsonSerializerOptions) (hint: int) : int =
        match Streamed.indexOf &reader info.Utf8Names hint with
        | -1 when options.PropertyNameCaseInsensitive ->
            match info.FieldIndexByNameInsensitive.TryGetValue(reader.GetString()) with
            | true, idx -> idx
            | false, _ -> -1
        | idx -> idx

    /// Every member in document order: a field's member read from the
    /// reader, a repeat replacing the earlier value, and a member that names
    /// no field skipped.
    let stream =
        ReadValue<'T>(fun reader options ->
            let infos = members.For options
            let values = Array.copy info.Defaults
            let mutable hint = 0
            Streamed.next &reader

            while reader.TokenType <> JsonTokenType.EndObject do
                let idx = fieldAt &reader options hint
                Streamed.next &reader

                if idx < 0 then
                    Streamed.skip &reader
                else
                    values.[idx] <- JsonSerializer.Deserialize(&reader, infos.[idx])
                    hint <- idx + 1

                Streamed.next &reader

            info.Constructor values :?> 'T)

    let document =
        ReadValue<'T>(fun reader options ->
            use doc = JsonDocument.ParseValue(&reader)
            // A field the JSON does not name takes its type's default
            // (`RecordInfo.Defaults`), which matches the Newtonsoft.Json
            // behaviour of leniently absorbing missing properties.
            let values = Array.copy info.Defaults
            // Newtonsoft's default JsonConvert.DeserializeObject is
            // case-insensitive for record property matching; FableConverters
            // sets PropertyNameCaseInsensitive = true by default so the
            // Fable.SimpleJson PascalCase wire shape AND external camelCase
            // emitters (e.g. fast-path-resolver companions) both round-trip
            // into PascalCase F# fields. Consumers wanting strict case
            // matching can override via `options.PropertyNameCaseInsensitive
            // <- false` BEFORE first serialise.
            let lookup =
                if options.PropertyNameCaseInsensitive then
                    info.FieldIndexByNameInsensitive
                else
                    info.FieldIndexByName

            for prop in doc.RootElement.EnumerateObject() do
                match lookup.TryGetValue(prop.Name) with
                | true, idx ->
                    values.[idx] <-
                        NestedRead.read (NestedRead.property prop.Name) prop.Value info.FieldTypes.[idx] options
                | false, _ -> () // ignore extra fields

            info.Constructor values :?> 'T)

    override _.Write(writer: Utf8JsonWriter, value: 'T, options: JsonSerializerOptions) =
        let values = info.Reader(box value)
        let infos = members.For options
        writer.WriteStartObject()

        for i in 0 .. info.FieldNames.Length - 1 do
            writer.WritePropertyName(info.FieldNames.[i])
            JsonSerializer.Serialize(writer, values.[i], infos.[i])

        writer.WriteEndObject()

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, options: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> Unchecked.defaultof<'T>
        | JsonTokenType.StartObject -> Streamed.read &reader options stream document
        | other -> failwithf "Unexpected token %A when reading record %s" other typeof<'T>.FullName

type FSharpRecordConverterFactory() =
    inherit JsonConverterFactory()

    static let hasCliMutableAttribute (t: Type) =
        t.GetCustomAttributes(false)
        |> Array.exists (fun att -> att.GetType().FullName.EndsWith "CLIMutableAttribute")

    // Plain F# records only — CLIMutable records take a separate path because
    // Newtonsoft writes them via Type.GetProperties (different order possible)
    // AND omits null-valued properties.
    override _.CanConvert(t: Type) =
        FSharpType.IsRecord(t, UnionReflection.bindingFlags)
        && not (hasCliMutableAttribute t)

    override _.CreateConverter(t: Type, _options: JsonSerializerOptions) =
        let converterType = typedefof<FSharpRecordConverter<_>>.MakeGenericType(t)
        Activator.CreateInstance(converterType) :?> JsonConverter

// =============================================================================
// CLIMutable Record converter (Kind.MutableRecord)
// =============================================================================
//
// Wire: {"<Prop>": v, ...} via Type.GetProperties, NULL-VALUED PROPERTIES OMITTED.

type FSharpCliMutableRecordConverter<'T>() =
    inherit JsonConverter<'T>()

    // A non-public record (`private` / `internal`, or any record inside a
    // non-public module) compiles its field getters AND its constructors
    // at assembly accessibility, so the Public-only property scan returns
    // nothing — the record would serialise as `{}` and deserialisation
    // would fail with `MissingMethodException: Constructor on type … not
    // found`. Fall back to the record-field view (declaration order, which
    // matches the primary constructor's parameter order) when the public
    // scan comes back empty; public records keep the Type.GetProperties
    // enumeration byte-for-byte (Newtonsoft-order compat, see above).
    let properties =
        let publicProperties =
            typeof<'T>.GetProperties(BindingFlags.Instance ||| BindingFlags.Public)

        if publicProperties.Length > 0 then
            publicProperties
        else
            FSharpType.GetRecordFields(typeof<'T>, UnionReflection.bindingFlags)

    let propertyTypes = properties |> Array.map _.PropertyType
    let members = MemberInfos propertyTypes
    let names = properties |> Array.map (fun p -> Encoding.UTF8.GetBytes p.Name)
    let defaults = propertyTypes |> Array.map TypeDefaults.zeroOf

    // NonPublic binding so non-public records (assembly-level constructor)
    // construct as well as public ones.
    let constructorFlags =
        BindingFlags.Instance
        ||| BindingFlags.Public
        ||| BindingFlags.NonPublic
        ||| BindingFlags.CreateInstance

    /// The constructor taking the properties in order, where the type has
    /// one; otherwise the binder chooses on every construction, as it did.
    let construct =
        match typeof<'T>.GetConstructor(constructorFlags, null, propertyTypes, null) with
        | null -> fun (args: obj[]) -> Activator.CreateInstance(typeof<'T>, constructorFlags, null, args, null)
        | ctor -> fun args -> ctor.Invoke args

    /// Each property's member, compared exactly; a property named twice is
    /// the document read's, which reads one of the two.
    let stream =
        ReadValue<'T>(fun reader options ->
            let infos = members.For options
            let args = Array.copy defaults
            let seen = Array.zeroCreate<bool> args.Length
            let mutable hint = 0
            Streamed.next &reader

            while reader.TokenType <> JsonTokenType.EndObject do
                let idx = Streamed.indexOf &reader names hint
                Streamed.next &reader

                if idx < 0 then
                    Streamed.skip &reader
                else
                    if seen.[idx] then
                        Streamed.elsewhere ()

                    seen.[idx] <- true
                    args.[idx] <- JsonSerializer.Deserialize(&reader, infos.[idx])
                    hint <- idx + 1

                Streamed.next &reader

            construct args :?> 'T)

    let document =
        ReadValue<'T>(fun reader options ->
            use doc = JsonDocument.ParseValue(&reader)
            let root = doc.RootElement
            // A property the JSON does not name takes its type's default: a
            // value type's zero (null would unbox to a NullReferenceException
            // in the constructor), null otherwise.
            let args =
                properties
                |> Array.mapi (fun i prop ->
                    match root.TryGetProperty(prop.Name) with
                    | true, el -> NestedRead.read (NestedRead.property prop.Name) el prop.PropertyType options
                    | false, _ -> defaults.[i])

            construct args :?> 'T)

    override _.Write(writer: Utf8JsonWriter, value: 'T, options: JsonSerializerOptions) =
        let infos = members.For options
        writer.WriteStartObject()

        for i in 0 .. properties.Length - 1 do
            let v = properties.[i].GetValue(value, null)

            if not (isNull v) then
                writer.WritePropertyName(properties.[i].Name)
                JsonSerializer.Serialize(writer, v, infos.[i])

        writer.WriteEndObject()

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, options: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> Unchecked.defaultof<'T>
        | JsonTokenType.StartObject -> Streamed.read &reader options stream document
        | other -> failwithf "Unexpected token %A when reading CLIMutable record %s" other typeof<'T>.FullName

type FSharpCliMutableRecordConverterFactory() =
    inherit JsonConverterFactory()

    static let hasCliMutableAttribute (t: Type) =
        t.GetCustomAttributes(false)
        |> Array.exists (fun att -> att.GetType().FullName.EndsWith "CLIMutableAttribute")

    override _.CanConvert(t: Type) =
        FSharpType.IsRecord(t, UnionReflection.bindingFlags) && hasCliMutableAttribute t

    override _.CreateConverter(t: Type, _options: JsonSerializerOptions) =
        let converterType = typedefof<FSharpCliMutableRecordConverter<_>>.MakeGenericType(t)
        Activator.CreateInstance(converterType) :?> JsonConverter

// =============================================================================
// F# Set converter
// =============================================================================
//
// Wire: Set<T> → [v1, v2, ...]. F# Set's IEnumerable iterates in sorted order
// (since Set requires `comparison`).

type FSharpSetConverter<'T when 'T: comparison>() =
    inherit JsonConverter<Set<'T>>()

    let item = ValueInfo<'T>()

    let stream =
        ReadValue<Set<'T>>(fun reader options ->
            let info = item.For options
            let mutable result = Set.empty
            Streamed.next &reader

            while reader.TokenType <> JsonTokenType.EndArray do
                result <- Set.add (JsonSerializer.Deserialize<'T>(&reader, info)) result
                Streamed.next &reader

            result)

    let document =
        ReadValue<Set<'T>>(fun reader options ->
            use doc = JsonDocument.ParseValue(&reader)
            let mutable result = Set.empty

            for i, el in doc.RootElement.EnumerateArray() |> Seq.indexed do
                let item = NestedRead.readAs<'T> (NestedRead.index i) el options
                result <- Set.add item result

            result)

    override _.Write(writer: Utf8JsonWriter, value: Set<'T>, options: JsonSerializerOptions) =
        let info = item.For options
        writer.WriteStartArray()

        for v in value do
            JsonSerializer.Serialize(writer, v, info)

        writer.WriteEndArray()

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, options: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> Set.empty
        | JsonTokenType.StartArray -> Streamed.read &reader options stream document
        | other -> failwithf "Unexpected token %A when reading Set<%s>" other typeof<'T>.FullName

type FSharpSetConverterFactory() =
    inherit JsonConverterFactory()

    override _.CanConvert(t: Type) =
        t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<Set<_>>

    override _.CreateConverter(t: Type, _options: JsonSerializerOptions) =
        let innerType = t.GetGenericArguments().[0]
        let converterType = typedefof<FSharpSetConverter<_>>.MakeGenericType(innerType)
        Activator.CreateInstance(converterType) :?> JsonConverter

// =============================================================================
// F# List converter
// =============================================================================
//
// Wire: list<T> → [v1, v2, ...]. F# list iterates in declaration order via
// IEnumerable. STJ defaults handle this correctly via IList<T> resolution,
// but an explicit converter lets us guarantee the per-element type dispatch
// and avoids ambiguity with the Union factory (FSharpList is also technically
// a union, hence the exclusion in FSharpUnionConverterFactory.CanConvert).

type FSharpListConverter<'T>() =
    inherit JsonConverter<'T list>()

    let item = ValueInfo<'T>()

    let stream =
        ReadValue<'T list>(fun reader options ->
            let info = item.For options
            let mutable items = ListCollector<'T>()
            Streamed.next &reader

            while reader.TokenType <> JsonTokenType.EndArray do
                items.Add(JsonSerializer.Deserialize<'T>(&reader, info))
                Streamed.next &reader

            items.Close())

    let document =
        ReadValue<'T list>(fun reader options ->
            use doc = JsonDocument.ParseValue(&reader)

            doc.RootElement.EnumerateArray()
            |> Seq.mapi (fun i el -> NestedRead.readAs<'T> (NestedRead.index i) el options)
            |> List.ofSeq)

    override _.Write(writer: Utf8JsonWriter, value: 'T list, options: JsonSerializerOptions) =
        let info = item.For options
        writer.WriteStartArray()

        for v in value do
            JsonSerializer.Serialize(writer, v, info)

        writer.WriteEndArray()

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, options: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> []
        | JsonTokenType.StartArray -> Streamed.read &reader options stream document
        | other -> failwithf "Unexpected token %A when reading %s list" other typeof<'T>.FullName

type FSharpListConverterFactory() =
    inherit JsonConverterFactory()

    override _.CanConvert(t: Type) =
        t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<list<_>>

    override _.CreateConverter(t: Type, _options: JsonSerializerOptions) =
        let innerType = t.GetGenericArguments().[0]
        let converterType = typedefof<FSharpListConverter<_>>.MakeGenericType(innerType)
        Activator.CreateInstance(converterType) :?> JsonConverter

// =============================================================================
// Map<string, V> converter (Kind.MapWithStringKey)
// =============================================================================
//
// Wire: {"k": v, ...} — F# Map iterates keys in sorted order.

type FSharpMapStringKeyConverter<'V>() =
    inherit JsonConverter<Map<string, 'V>>()

    let valueInfo = ValueInfo<'V>()

    /// The object form, member by member.
    let stream =
        ReadValue<Map<string, 'V>>(fun reader options ->
            let info = valueInfo.For options
            let mutable result = Map.empty
            Streamed.next &reader

            while reader.TokenType <> JsonTokenType.EndObject do
                let key = reader.GetString()
                Streamed.next &reader
                result <- Map.add key (JsonSerializer.Deserialize<'V>(&reader, info)) result
                Streamed.next &reader

            result)

    let document =
        ReadValue<Map<string, 'V>>(fun reader options ->
            match reader.TokenType with
            | JsonTokenType.StartObject ->
                use doc = JsonDocument.ParseValue(&reader)
                let mutable result = Map.empty

                for prop in doc.RootElement.EnumerateObject() do
                    let v = NestedRead.readAs<'V> (NestedRead.property prop.Name) prop.Value options
                    result <- Map.add prop.Name v result

                result
            | _ ->
                // Accept array-of-pairs form: [["k", v], ...]
                use doc = JsonDocument.ParseValue(&reader)
                let mutable result = Map.empty

                for i, pair in doc.RootElement.EnumerateArray() |> Seq.indexed do
                    let elements = pair.EnumerateArray() |> Seq.toArray
                    let k = elements.[0].GetString()

                    let v =
                        NestedRead.readAs<'V> (NestedRead.index i + NestedRead.index 1) elements.[1] options

                    result <- Map.add k v result

                result)

    override _.Write(writer: Utf8JsonWriter, value: Map<string, 'V>, options: JsonSerializerOptions) =
        let info = valueInfo.For options
        writer.WriteStartObject()

        for KeyValue(k, v) in value do
            writer.WritePropertyName(k)
            JsonSerializer.Serialize(writer, v, info)

        writer.WriteEndObject()

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, options: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> Map.empty
        | JsonTokenType.StartObject -> Streamed.read &reader options stream document
        // The array-of-pairs form, `[["k", v], ...]`, is read from its document.
        | JsonTokenType.StartArray -> DocumentRead.Read(&reader, options, document)
        | other -> failwithf "Unexpected token %A when reading Map<string,%s>" other typeof<'V>.FullName

type FSharpMapStringKeyConverterFactory() =
    inherit JsonConverterFactory()

    override _.CanConvert(t: Type) =
        t.IsGenericType
        && t.GetGenericTypeDefinition() = typedefof<Map<_, _>>
        && t.GetGenericArguments().[0] = typeof<string>

    override _.CreateConverter(t: Type, _options: JsonSerializerOptions) =
        let valueType = t.GetGenericArguments().[1]

        let converterType =
            typedefof<FSharpMapStringKeyConverter<_>>.MakeGenericType(valueType)

        Activator.CreateInstance(converterType) :?> JsonConverter

// =============================================================================
// Map<K, V> non-string-key converter (Kind.MapOrDictWithNonStringKey)
// =============================================================================
//
// Wire: writer serialises each key via STJ, takes the resulting JSON string
// (including surrounding quotes for primitives), and uses it verbatim as the
// property name. This produces escaped-quote property names like
// {"\"Red\"":10} for Map<Color,int>, matching Newtonsoft's wire format.

type FSharpMapNonStringKeyConverter<'K, 'V when 'K: comparison>() =
    inherit JsonConverter<Map<'K, 'V>>()

    let writerOptionsFor (options: JsonSerializerOptions) =
        // Copy the relevant encoder so key-side serialisation produces the same
        // raw-UTF-8 bytes the value-side does (no \uXXXX escapes). Fall back
        // to UnsafeRelaxedJsonEscaping (NOT JavaScriptEncoder.Default — the
        // latter escapes far more aggressively and would diverge from the
        // value-side encoder set by FableConverters.addTo).
        JsonWriterOptions(
            Encoder =
                (if isNull options.Encoder then
                     JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                 else
                     options.Encoder),
            Indented = false,
            SkipValidation = false
        )

    let isUnionCaseWithoutFields (t: Type) (name: string) =
        if FSharpType.IsUnion(t, UnionReflection.bindingFlags) then
            let info = UnionReflection.getInfo t

            match info.CaseByName.TryGetValue(name) with
            | true, case -> case.FieldTypes.Length = 0
            | false, _ -> false
        else
            false

    // Fable clients (via Fable.SimpleJson) emit Map<K, V> object form with
    // unquoted property names: `{"<value>": ...}`. When the JSON parser
    // extracts prop.Name, it strips the surrounding `"`s (they're JSON
    // delimiters). For types whose wire form is a JSON STRING (`"value"`),
    // our STJ converter expects a JsonTokenType.String — so we must re-add
    // the quotes before feeding prop.Name back into JsonSerializer.Deserialize.
    //
    // The list below pins which types' wire form IS a JSON string:
    //   - int64 / uint64: our Int64Converter / UInt64Converter writes "+N" / "N"
    //   - BigInteger:     our BigIntConverter writes "N"
    //   - DateTime / DateTimeOffset: our DateTimeConverter writes "<ISO>"
    //   - TimeOnly:       our TimeOnlyConverter writes "<ticks>"
    //
    // Types deliberately EXCLUDED (their wire form is a JSON number, and
    // either STJ default handling or our converter reads from the number
    // token directly — no quoting needed):
    //   - int32 / uint32 / int16 / uint16 / sbyte / byte: STJ default
    //   - decimal / float / float32: STJ default
    //     (NumberHandling.AllowReadingFromString below also lets the reader
    //      accept the alternate quoted-string form Fable.SimpleJson uses
    //      for direct decimal args.)
    //   - DateOnly: our DateOnlyConverter accepts both Number (day number)
    //              and String (stringified day number); no quoting needed.
    //   - TimeSpan: our TimeSpanConverter writes a JSON Number (ms).
    //
    // Before the IntegrationTests CI regression (PR #393), this list quoted
    // int/decimal/float (causing STJ to reject the quoted form) and did NOT
    // quote TimeOnly (causing STJ to see a number instead of a string). The
    // current list aligns the read-side quoting with each type's actual
    // wire form.
    let isNonStringPrimitive (t: Type) =
        t = typeof<DateTimeOffset>
        || t = typeof<DateTime>
        || t = typeof<TimeOnly>
        || t = typeof<int64>
        || t = typeof<uint64>
        || t = typeof<System.Numerics.BigInteger>

    let quoted (s: string) = s.StartsWith "\"" && s.EndsWith "\""

    /// The key a member name reads to.
    let keyOf (name: string) (options: JsonSerializerOptions) : 'K =
        if typeof<'K> = typeof<Guid> then
            let cleaned = name.Replace("\"", "")
            box (Guid.Parse cleaned) :?> 'K
        else
            let shouldQuoteKey =
                not (quoted name)
                && (isUnionCaseWithoutFields typeof<'K> name || isNonStringPrimitive typeof<'K>)

            let quotedKey = if shouldQuoteKey then "\"" + name + "\"" else name

            JsonSerializer.Deserialize<'K>(quotedKey, options)

    let keyInfo = ValueInfo<'K>()
    let valueInfo = ValueInfo<'V>()

    /// The object form, member by member.
    let stream =
        ReadValue<Map<'K, 'V>>(fun reader options ->
            let info = valueInfo.For options
            let mutable result = Map.empty
            Streamed.next &reader

            while reader.TokenType <> JsonTokenType.EndObject do
                let key = keyOf (reader.GetString()) options
                Streamed.next &reader
                result <- Map.add key (JsonSerializer.Deserialize<'V>(&reader, info)) result
                Streamed.next &reader

            result)

    let document =
        ReadValue<Map<'K, 'V>>(fun reader options ->
            match reader.TokenType with
            | JsonTokenType.StartObject ->
                use doc = JsonDocument.ParseValue(&reader)
                let mutable result = Map.empty

                for prop in doc.RootElement.EnumerateObject() do
                    let key = keyOf prop.Name options
                    let value = NestedRead.readAs<'V> (NestedRead.property prop.Name) prop.Value options
                    result <- Map.add key value result

                result
            | _ ->
                // Array-of-pairs form: [[k, v], ...] where each k uses its native JSON form.
                use doc = JsonDocument.ParseValue(&reader)
                let mutable result = Map.empty

                for i, pair in doc.RootElement.EnumerateArray() |> Seq.indexed do
                    let elements = pair.EnumerateArray() |> Seq.toArray

                    let k =
                        NestedRead.readAs<'K> (NestedRead.index i + NestedRead.index 0) elements.[0] options

                    let v =
                        NestedRead.readAs<'V> (NestedRead.index i + NestedRead.index 1) elements.[1] options

                    result <- Map.add k v result

                result)

    override _.Write(writer: Utf8JsonWriter, value: Map<'K, 'V>, options: JsonSerializerOptions) =
        let keyInfo = keyInfo.For options
        let valueInfo = valueInfo.For options
        // Allocate the temp stream + writer ONCE per Map (not per key) — reset
        // between keys via stream.SetLength(0L) + keyWriter.Reset(). Saves N
        // pairs of allocations for an N-entry map; correctness unchanged
        // because each key is independently serialised and the buffer is
        // emptied before the next.
        use stream = new MemoryStream()
        use keyWriter = new Utf8JsonWriter(stream, writerOptionsFor options)
        writer.WriteStartObject()

        for KeyValue(k, v) in value do
            // Serialise key via STJ to capture its JSON form, then use that
            // string verbatim as the property name. Newtonsoft does the same
            // by routing through a temp StringWriter.
            stream.SetLength 0L
            keyWriter.Reset()
            JsonSerializer.Serialize(keyWriter, k, keyInfo)
            keyWriter.Flush()
            let keyJson = Encoding.UTF8.GetString(stream.GetBuffer(), 0, int stream.Length)
            writer.WritePropertyName(keyJson)
            JsonSerializer.Serialize(writer, v, valueInfo)

        writer.WriteEndObject()

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, options: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> Map.empty
        | JsonTokenType.StartObject -> Streamed.read &reader options stream document
        | JsonTokenType.StartArray -> DocumentRead.Read(&reader, options, document)
        | other -> failwithf "Unexpected token %A when reading Map<%s,%s>" other typeof<'K>.FullName typeof<'V>.FullName

type FSharpMapNonStringKeyConverterFactory() =
    inherit JsonConverterFactory()

    override _.CanConvert(t: Type) =
        t.IsGenericType
        && t.GetGenericTypeDefinition() = typedefof<Map<_, _>>
        && t.GetGenericArguments().[0] <> typeof<string>

    override _.CreateConverter(t: Type, _options: JsonSerializerOptions) =
        let args = t.GetGenericArguments()

        let converterType =
            typedefof<FSharpMapNonStringKeyConverter<_, _>>.MakeGenericType(args.[0], args.[1])

        Activator.CreateInstance(converterType) :?> JsonConverter

// =============================================================================
// Int64 / UInt64 / BigInt (Kind.Long, Kind.BigInt)
// =============================================================================
//
// Wire: JSON string. Int64 has a leading '+' sign for non-negative; UInt64 does not.
//
// The read accepts exactly the two forms `JsonDecode.asInt64` /
// `asUInt64` accept: a JSON number or the writer's string. The Fable/Long.js
// runtime object `{"high","low","unsigned"}` — which these converters used to
// rebuild from `high` and `low`, ignoring `unsigned` — is refused, as is any
// other token, naming the type and both accepted forms. No SDK writer emits
// the object form, and v0.23.0 refused it.

/// The refusal both wide-integer converters raise, in the words
/// the JSON algebra's `asInt64` / `asUInt64` use. A `JsonException` so the
/// argument seam (`refusalOf`) carries STJ's path to the offending member.
module private WideIntegerRefusal =

    let int64Forms = "Int64 as a JSON number or a signed string (\"+42\", \"-7\")"

    let uint64Forms = "UInt64 as a JSON number or a digit string (\"42\")"

    let private describe (token: JsonTokenType) =
        match token with
        | JsonTokenType.StartObject -> "object"
        | JsonTokenType.StartArray -> "array"
        | JsonTokenType.True -> "bool true"
        | JsonTokenType.False -> "bool false"
        | JsonTokenType.Null -> "null"
        | other -> string other

    let fail (forms: string) (token: JsonTokenType) : 'T =
        raise (JsonException(sprintf "expected %s, got %s" forms (describe token)))

type Int64Converter() =
    inherit JsonConverter<int64>()

    override _.Write(writer: Utf8JsonWriter, value: int64, _: JsonSerializerOptions) =
        writer.WriteStringValue(sprintf "%+i" value)

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.String -> Int64.Parse(reader.GetString())
        | JsonTokenType.Number -> reader.GetInt64()
        | other -> WideIntegerRefusal.fail WideIntegerRefusal.int64Forms other

type UInt64Converter() =
    inherit JsonConverter<uint64>()

    override _.Write(writer: Utf8JsonWriter, value: uint64, _: JsonSerializerOptions) =
        writer.WriteStringValue(string value)

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.String -> UInt64.Parse(reader.GetString())
        | JsonTokenType.Number -> reader.GetUInt64()
        | other -> WideIntegerRefusal.fail WideIntegerRefusal.uint64Forms other

type BigIntConverter() =
    inherit JsonConverter<System.Numerics.BigInteger>()

    override _.Write(writer: Utf8JsonWriter, value: System.Numerics.BigInteger, _: JsonSerializerOptions) =
        writer.WriteStringValue(string value)

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.String -> System.Numerics.BigInteger.Parse(reader.GetString())
        | JsonTokenType.Number -> System.Numerics.BigInteger(reader.GetInt64())
        | other -> failwithf "Unexpected token %A when reading BigInteger" other

// =============================================================================
// DateTime / TimeSpan (Kind.DateTime, Kind.TimeSpan)
// =============================================================================
//
// DateTime wire: ISO-8601 round-trip ("O") with 7-digit fractional seconds.
//   Kind.Utc          → emits 'Z' suffix.
//   Kind.Local        → converted to UTC first → emits 'Z'.
//   Kind.Unspecified  → passes through unchanged → emits NO zone marker
//                       (BYTE-COMPAT-MAP §10.2 — surprise vs. source comment).
//
// TimeSpan wire: total milliseconds as JSON number (float).

type DateTimeConverter() =
    inherit JsonConverter<DateTime>()

    override _.Write(writer: Utf8JsonWriter, value: DateTime, _: JsonSerializerOptions) =
        let universal =
            if value.Kind = DateTimeKind.Local then
                value.ToUniversalTime()
            else
                value

        writer.WriteStringValue(universal.ToString("O", System.Globalization.CultureInfo.InvariantCulture))

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.String ->
            // DateTime.Parse with default DateTimeStyles forces "Z"-suffixed
            // UTC inputs through a UTC→Local conversion: same instant, but
            // the returned DateTime has Kind=Local and Ticks expressed in
            // the local frame. Two DateTimes representing the same instant
            // in different Kinds have DIFFERENT Ticks values (Ticks count
            // from 0001-01-01 in the specified Kind's frame), so structural
            // equality fails on round-trip through a non-UTC machine.
            //
            // `DateTimeStyles.RoundtripKind` preserves the Kind embedded in
            // the source string — Z-suffixed inputs round-trip to Kind=Utc
            // with Ticks unchanged, matching the value the writer emitted.
            DateTime.Parse(
                reader.GetString(),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind
            )
        | other -> failwithf "Unexpected token %A when reading DateTime" other

// =============================================================================
// String converter
// =============================================================================
//
// STJ's UnsafeRelaxedJsonEscaping still escapes supplementary-plane codepoints
// (emoji etc.) to \uXXXX\uXXXX surrogate pairs. Newtonsoft passes them through
// as raw UTF-8 bytes. To match byte-equally, we manually escape only the
// characters RFC 8259 requires (", \, control chars U+0000..U+001F), then
// use WriteRawValue to bypass STJ's encoder.

type StringConverter() =
    inherit JsonConverter<string>()

    static let appendEscaped (sb: StringBuilder) (c: char) =
        let cp = int c

        match cp with
        | 0x22 -> sb.Append('\\').Append('"') |> ignore
        | 0x5C -> sb.Append('\\').Append('\\') |> ignore
        | 0x08 -> sb.Append('\\').Append('b') |> ignore
        | 0x0C -> sb.Append('\\').Append('f') |> ignore
        | 0x0A -> sb.Append('\\').Append('n') |> ignore
        | 0x0D -> sb.Append('\\').Append('r') |> ignore
        | 0x09 -> sb.Append('\\').Append('t') |> ignore
        | cp when cp <= 0x1F -> sb.AppendFormat("\\u{0:x4}", cp) |> ignore
        | _ -> sb.Append(c) |> ignore

    override _.Write(writer: Utf8JsonWriter, value: string, _: JsonSerializerOptions) =
        if isNull value then
            writer.WriteNullValue()
        else
            let sb = StringBuilder(value.Length + 2)
            sb.Append('"') |> ignore

            for c in value do
                appendEscaped sb c

            sb.Append('"') |> ignore
            // skipInputValidation=true because we know the produced JSON string
            // is well-formed by construction.
            writer.WriteRawValue(sb.ToString(), true)

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> null
        | JsonTokenType.String -> reader.GetString()
        | other -> failwithf "Unexpected token %A when reading string" other

module private DoubleFormat =
    /// Format a double the way Newtonsoft does: always preserve a decimal point
    /// for whole-valued doubles. STJ's WriteNumberValue(double) writes "0" for
    /// 0.0, but Newtonsoft writes "0.0" — the latter is the wire-format contract.
    let newtonsoftStyle (v: double) : string =
        let s = v.ToString("R", System.Globalization.CultureInfo.InvariantCulture)

        if
            s.Contains('.')
            || s.Contains('e')
            || s.Contains('E')
            || s = "NaN"
            || s = "Infinity"
            || s = "-Infinity"
        then
            s
        else
            s + ".0"

/// Double converter — matches Newtonsoft's preserve-trailing-zero behaviour
/// for whole-valued floats.
type DoubleConverter() =
    inherit JsonConverter<double>()

    override _.Write(writer: Utf8JsonWriter, value: double, _: JsonSerializerOptions) =
        let s: string = DoubleFormat.newtonsoftStyle value
        writer.WriteRawValue(s)

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) = reader.GetDouble()

type TimeSpanConverter() =
    inherit JsonConverter<TimeSpan>()

    override _.Write(writer: Utf8JsonWriter, value: TimeSpan, _: JsonSerializerOptions) =
        // TotalMilliseconds is a double; reuse the Newtonsoft-style format so
        // whole-millisecond TimeSpans round-trip as "X.0" not "X".
        let s: string = DoubleFormat.newtonsoftStyle value.TotalMilliseconds
        writer.WriteRawValue(s)

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Number -> TimeSpan.FromMilliseconds(reader.GetDouble())
        | other -> failwithf "Unexpected token %A when reading TimeSpan" other

// =============================================================================
// DateOnly / TimeOnly (NET6_0_OR_GREATER — present in our net8.0 target)
// =============================================================================
//
// DateOnly wire: day number as JSON integer.
// TimeOnly wire: ticks as JSON string.

type DateOnlyConverter() =
    inherit JsonConverter<DateOnly>()

    override _.Write(writer: Utf8JsonWriter, value: DateOnly, _: JsonSerializerOptions) =
        writer.WriteNumberValue(value.DayNumber)

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Number -> DateOnly.FromDayNumber(reader.GetInt32())
        | JsonTokenType.String -> DateOnly.FromDayNumber(Int32.Parse(reader.GetString()))
        | other -> failwithf "Unexpected token %A when reading DateOnly" other

type TimeOnlyConverter() =
    inherit JsonConverter<TimeOnly>()

    override _.Write(writer: Utf8JsonWriter, value: TimeOnly, _: JsonSerializerOptions) =
        writer.WriteStringValue(string value.Ticks)

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.String -> TimeOnly(Int64.Parse(reader.GetString()))
        | JsonTokenType.Number -> TimeOnly(reader.GetInt64())
        | other -> failwithf "Unexpected token %A when reading TimeOnly" other

// =============================================================================
// byte[] (lenient read; matches Newtonsoft + Fable.SimpleJson)
// =============================================================================
//
// Wire shape divergence between server-side libraries and Fable clients:
//
//   - Newtonsoft.Json default: writes byte[] as a base64 JSON string ("AQID")
//                              and is lenient on read — accepts BOTH a JSON
//                              array of byte-valued numbers ([1,2,3]) AND a
//                              base64 string.
//   - System.Text.Json default: writes byte[] as a base64 JSON string
//                               and is STRICT on read — accepts ONLY the
//                               base64 string. Throws on [1,2,3].
//   - Fable.SimpleJson (browser client): writes byte[] arguments as a JSON
//                                        array of numbers ([1,2,3]) on the
//                                        request body wire.
//
// Without this converter, IBinaryServer.binaryContentInOut and any other
// endpoint that takes a byte[] argument from a Fable client fails to
// deserialize the request body under the new STJ default. The converter
// accepts both forms on read so consumers don't see a regression; the write
// side stays base64 (byte-equal to the Newtonsoft default), so existing
// byte-pin tests don't regress.

type ByteArrayConverter() =
    inherit JsonConverter<byte[]>()

    override _.Write(writer: Utf8JsonWriter, value: byte[], _: JsonSerializerOptions) =
        if isNull value then
            writer.WriteNullValue()
        else
            writer.WriteBase64StringValue(ReadOnlySpan(value))

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> null
        | JsonTokenType.String ->
            // Standard base64 form — matches Newtonsoft / STJ default write.
            reader.GetBytesFromBase64()
        | JsonTokenType.StartArray ->
            // Fable.SimpleJson sends byte[] arguments as [n, n, ...].
            // Newtonsoft accepted this by default; STJ default does not, so
            // we re-add the leniency here for Fable client compatibility.
            let result = ResizeArray<byte>()
            let mutable continueLoop = true

            while continueLoop do
                if not (reader.Read()) then
                    failwith "Unexpected end of stream while reading byte[]"
                else
                    match reader.TokenType with
                    | JsonTokenType.EndArray -> continueLoop <- false
                    | JsonTokenType.Number -> result.Add(reader.GetByte())
                    | other -> failwithf "Unexpected token %A inside byte[] array body (expected number)" other

            result.ToArray()
        | other -> failwithf "Unexpected token %A when reading byte[]" other

// =============================================================================
// DataTable / DataSet
// =============================================================================
//
// Wire: {"schema": "<xml>", "data": "<xml>"} — schema is the result of
// WriteXmlSchema; data is WriteXml.

type DataTableConverter() =
    inherit JsonConverter<System.Data.DataTable>()

    override _.Write(writer: Utf8JsonWriter, value: System.Data.DataTable, _: JsonSerializerOptions) =
        use schemaWriter = new StringWriter()
        use dataWriter = new StringWriter()
        value.WriteXmlSchema(schemaWriter)
        value.WriteXml(dataWriter)
        writer.WriteStartObject()
        writer.WriteString("schema", schemaWriter.ToString())
        writer.WriteString("data", dataWriter.ToString())
        writer.WriteEndObject()

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> null
        | JsonTokenType.StartObject ->
            use doc = JsonDocument.ParseValue(&reader)
            let schema = doc.RootElement.GetProperty("schema").GetString()
            let data = doc.RootElement.GetProperty("data").GetString()
            let table = new System.Data.DataTable()
            table.ReadXmlSchema(new StringReader(schema))
            table.ReadXml(new StringReader(data)) |> ignore
            table
        | other -> failwithf "Unexpected token %A when reading DataTable" other

type DataSetConverter() =
    inherit JsonConverter<System.Data.DataSet>()

    override _.Write(writer: Utf8JsonWriter, value: System.Data.DataSet, _: JsonSerializerOptions) =
        use schemaWriter = new StringWriter()
        use dataWriter = new StringWriter()
        value.WriteXmlSchema(schemaWriter)
        value.WriteXml(dataWriter)
        writer.WriteStartObject()
        writer.WriteString("schema", schemaWriter.ToString())
        writer.WriteString("data", dataWriter.ToString())
        writer.WriteEndObject()

    override _.Read(reader: byref<Utf8JsonReader>, _: Type, _: JsonSerializerOptions) =
        match reader.TokenType with
        | JsonTokenType.Null -> null
        | JsonTokenType.StartObject ->
            use doc = JsonDocument.ParseValue(&reader)
            let schema = doc.RootElement.GetProperty("schema").GetString()
            let data = doc.RootElement.GetProperty("data").GetString()
            let dataset = new System.Data.DataSet()
            dataset.ReadXmlSchema(new StringReader(schema))
            dataset.ReadXml(new StringReader(data)) |> ignore
            dataset
        | other -> failwithf "Unexpected token %A when reading DataSet" other

// =============================================================================
// Setup helper — register the full converter set on a JsonSerializerOptions
// =============================================================================
//
// Order matters: more-specific factories first (Option, Tuple, Set, Map*, List
// before Union/Record), so STJ's CanConvert scan picks the right converter.
// The encoder is forced to UnsafeRelaxedJsonEscaping to match Newtonsoft's
// raw-UTF-8 passthrough behaviour (BYTE-COMPAT-MAP §10.1).

module FableConverters =
    /// Register the full ToolUp.Remoting STJ converter set on an existing
    /// JsonSerializerOptions. The encoder is overwritten to
    /// UnsafeRelaxedJsonEscaping for byte-compat with Newtonsoft's wire format.
    let addTo (options: JsonSerializerOptions) : unit =
        // STJ freezes JsonSerializerOptions after first use against a
        // JsonSerializer. addTo mutates options.Encoder and options.Converters,
        // so it has to be called BEFORE any serialize call. Fail fast with a
        // clear message if the options have already been used (the default
        // STJ error is opaque — "this instance is in use").
        if options.IsReadOnly then
            invalidOp
                "FableConverters.addTo must be called before the JsonSerializerOptions \
                 has been used for serialization. Either pass a fresh \
                 JsonSerializerOptions instance, or use FableConverters.create() \
                 to get one configured from scratch."

        // UnsafeRelaxedJsonEscaping is the closest STJ pre-built encoder to
        // Newtonsoft's behaviour for most characters (no escaping of +, <, >,
        // &, ', and inline " uses \" not "). It still escapes
        // supplementary-plane codepoints (e.g. emoji surrogate pairs) to
        // \uXXXX\uXXXX, so the explicit StringConverter below handles strings
        // via WriteRawValue to bypass the encoder entirely. See
        // BYTE-COMPAT-MAP.md §12.
        options.Encoder <- JavaScriptEncoder.UnsafeRelaxedJsonEscaping

        // Case-insensitive record-property matching by default. Newtonsoft
        // matches case-insensitively without a custom contract resolver;
        // the FSharpRecordConverter consults this flag to pick the
        // insensitive lookup table built in RecordReflection.getInfo. This
        // preserves the camelCase → PascalCase round-trip that pre-
        // migration external clients (fast-path-resolver companion, any
        // hand-rolled curl POST) rely on. Consumers wanting strict case
        // matching set this back to false BEFORE first serialise.
        options.PropertyNameCaseInsensitive <- true

        // Newtonsoft is lenient about reading numeric primitives from JSON
        // strings: JsonConvert.DeserializeObject<int>("\"42\"") returns 42,
        // and the same holds for decimal / float / int16 / byte / etc. STJ
        // default is strict — it throws on the quoted form. Two paths in the
        // Fable.SimpleJson wire format depend on this leniency:
        //
        //   1. Map<K, V> non-string-key reader (this file): the keys come
        //      through as bare property names; for primitive numeric keys
        //      the wire is `{"10": ...}` and we want to read `10` as int /
        //      decimal / etc. With AllowReadingFromString, either form
        //      (quoted "10" or bare 10) is accepted.
        //   2. Direct decimal arguments: Fable.SimpleJson writes decimal
        //      values as JSON strings ("3.14") on the wire, even though
        //      the byte-pin contract for our server writes decimals as
        //      JSON numbers (3.14). Without AllowReadingFromString, a
        //      decimal request argument from a Fable client fails to
        //      deserialize on the server.
        //
        // Lenient READ does not change WRITE — our writers continue to emit
        // bare JSON numbers for decimal / int / etc., so byte-pin tests
        // remain green. AllowNamedFloatingPointLiterals additionally
        // accepts "NaN" / "Infinity" / "-Infinity" on read, which
        // Fable.SimpleJson emits for NaN doubles.
        options.NumberHandling <-
            JsonNumberHandling.AllowReadingFromString
            ||| JsonNumberHandling.AllowNamedFloatingPointLiterals

        // Factories — order from most-specific to most-general.
        options.Converters.Add(FSharpOptionConverterFactory())
        options.Converters.Add(FSharpListConverterFactory())
        options.Converters.Add(FSharpSetConverterFactory())
        options.Converters.Add(FSharpMapStringKeyConverterFactory())
        options.Converters.Add(FSharpMapNonStringKeyConverterFactory())
        options.Converters.Add(FSharpTupleConverterFactory())
        options.Converters.Add(FSharpCliMutableRecordConverterFactory())
        options.Converters.Add(FSharpRecordConverterFactory())
        // Pojo, StringEnum and erased-wrapper DU factories must come BEFORE the
        // regular union factory so the attribute-tagged DUs are caught first (the regular
        // union factory's CanConvert excludes them, but ordering guards
        // against future factory edits that might forget the exclusion).
        options.Converters.Add(FSharpPojoDUConverterFactory())
        options.Converters.Add(FSharpStringEnumConverterFactory())
        options.Converters.Add(FSharpErasedWrapperConverterFactory())
        options.Converters.Add(FSharpUnionConverterFactory())

        // Single-type converters — strings (raw UTF-8 passthrough), then numbers/dates.
        options.Converters.Add(StringConverter())
        options.Converters.Add(Int64Converter())
        options.Converters.Add(UInt64Converter())
        options.Converters.Add(BigIntConverter())
        options.Converters.Add(DoubleConverter())
        options.Converters.Add(DateTimeConverter())
        options.Converters.Add(TimeSpanConverter())
        options.Converters.Add(DateOnlyConverter())
        options.Converters.Add(TimeOnlyConverter())
        options.Converters.Add(ByteArrayConverter())
        options.Converters.Add(DataTableConverter())
        options.Converters.Add(DataSetConverter())

    /// Create a fresh JsonSerializerOptions with the full ToolUp.Remoting STJ
    /// converter set registered. A call site that does not change the
    /// options after creating them uses `PlatformJson.options` instead; a
    /// fresh instance is for a site that adds a converter or overrides a
    /// default before first use.
    let create () : JsonSerializerOptions =
        let opts = JsonSerializerOptions()
        addTo opts
        opts

    /// Splits an STJ path on the `.` that separates members. A `.` inside a
    /// quoted bracket (`['a.b']`) belongs to the name it is in, so a key STJ
    /// brackets for its dot stays inside one segment. A path rooted at an index
    /// (`$[1].Count`) keeps the index as its first segment.
    let private pathSegments (path: string) : string list =
        let segments = ResizeArray<string>()
        let current = System.Text.StringBuilder()
        let mutable quoted = false

        path
        |> Seq.iteri (fun i c ->
            let next = if i + 1 < path.Length then path[i + 1] else '\000'

            if quoted && c = '\'' && next = ']' then
                quoted <- false
            elif not quoted && c = '[' && next = '\'' then
                quoted <- true

            if c = '.' && not quoted then
                segments.Add(current.ToString())
                current.Clear() |> ignore
            else
                current.Append c |> ignore)

        segments.Add(current.ToString())
        List.ofSeq segments

    /// Map a `JsonException` raised anywhere inside
    /// System.Text.Json (its own reader, or one of the converters above)
    /// onto the closed refusal vocabulary.
    ///
    /// `JsonException.Path` is STJ's own `$.a.b[0]` notation, which is the
    /// same dot-joined shape `DecodeError.Path` renders — indexers carried
    /// inside their segment (`b[0]`), never split out. So normalising is
    /// just splitting on `.` and dropping the `$` root marker; the segment
    /// text itself passes through unchanged, and a consumer that re-joins
    /// the list gets STJ's own path back.
    ///
    /// A `null` Path (STJ does not always populate it — a converter that
    /// throws while reading a sub-element often does not) yields an EMPTY
    /// path, which renders as a root refusal. That is the honest answer:
    /// the proxy annotates the argument index on the way out, so the
    /// refusal still says where it was, without this function inventing a
    /// field name it does not know.
    let private pathOfJsonException (ex: JsonException) : string list =
        match ex.Path with
        | null -> []
        | p ->
            pathSegments p
            |> List.map (fun segment ->
                if segment.StartsWith "$" then
                    segment.Substring 1
                else
                    segment)
            |> List.filter (fun segment -> segment <> "")

    /// THE decode seam. Deserialise one `JsonElement` into
    /// `targetType`, returning a named refusal instead of throwing.
    ///
    /// This is the boundary move the phase is about, and it is
    /// deliberately the ONLY thing that moved on this wire: the converter
    /// set above still refuses internally by throwing, and rewriting
    /// those interiors is separate work. Catching here rather than
    /// per-converter is what makes the guarantee total — a converter
    /// added later, or an exception raised by System.Text.Json's own
    /// reader before any converter is consulted, is covered by
    /// construction rather than by remembering to convert it.
    ///
    /// The `| ex ->` arm is not defensive padding: STJ's converters may
    /// raise `InvalidOperationException` / `NotSupportedException` /
    /// `FormatException` for an unsupported shape, and a caller of this
    /// function has been promised a `Result`. An exception escaping here
    /// would land back in the generic unhandled envelope — the exact
    /// outcome the phase removes.
    let private refusalOf (element: JsonElement) (targetType: Type) (ex: exn) : DecodeError = {
        Path =
            match ex with
            | :? JsonException as jsonEx -> pathOfJsonException jsonEx
            | _ -> []
        Expected = targetType.Name
        Found = sprintf "%s (%s)" (string element.ValueKind) ex.Message
    }

    /// THE argument decode seam, record-scoped and under `policy`: the one
    /// match on `Codecs.resolveJson`. A registered decoder (record-scoped
    /// first, then unscoped) reads the element through the closed value model
    /// in one bounded pass; a miss under `VerifiedOnly` is refused naming the
    /// type; a miss under `ReflectionFallback` is `None`, which each caller
    /// answers with System.Text.Json's typed deserialise, exactly as before.
    let private throughCodecs
        (policy: DecodePolicy)
        (recordName: string option)
        (element: JsonElement)
        (targetType: Type)
        : Result<obj, DecodeError> option =
        let scope =
            match recordName with
            | Some name -> Scope.ForRecord name
            | None -> Scope.Unscoped

        match Codecs.resolveJson policy scope targetType with
        | Some(Ok decoder) -> Some(ToolUp.Remoting.Json.JsonRead.tryRead element |> Result.bind decoder)
        | Some(Error refusal) -> Some(Error refusal)
        | None -> None

    /// The erased seam: `throughCodecs`, then the by-`Type` deserialise.
    let tryDeserialiseElementWith
        (policy: DecodePolicy)
        (recordName: string option)
        (element: JsonElement)
        (targetType: Type)
        (options: JsonSerializerOptions)
        : Result<obj, DecodeError> =
        match throughCodecs policy recordName element targetType with
        | Some decoded -> decoded
        | None ->
            try
                Ok(element.Deserialize(targetType, options))
            with ex ->
                Error(refusalOf element targetType ex)

    /// The erased seam under the default posture.
    let tryDeserialiseElement
        (recordName: string option)
        (element: JsonElement)
        (targetType: Type)
        (options: JsonSerializerOptions)
        : Result<obj, DecodeError> =
        tryDeserialiseElementWith DecodePolicy.ReflectionFallback recordName element targetType options

    /// The statically-typed seam, for the dispatcher's argument parse, where
    /// the target type is a type parameter: `throughCodecs`, then the GENERIC
    /// `Deserialize<'T>` overload, so well-formed traffic on the reflective
    /// path is byte-identical rather than routed through a boxing `unbox`.
    let tryDeserialiseWith<'T>
        (policy: DecodePolicy)
        (recordName: string option)
        (element: JsonElement)
        (options: JsonSerializerOptions)
        : Result<'T, DecodeError> =
        match throughCodecs policy recordName element typeof<'T> with
        | Some decoded -> decoded |> Result.map unbox<'T>
        | None ->
            try
                Ok(element.Deserialize<'T>(options))
            with ex ->
                Error(refusalOf element typeof<'T> ex)

    /// `tryDeserialiseWith` under the default posture, record-scoped: the
    /// form the source generator's dispatch tables and the long-running
    /// companions call.
    let tryDeserialiseFor<'T>
        (recordName: string option)
        (element: JsonElement)
        (options: JsonSerializerOptions)
        : Result<'T, DecodeError> =
        tryDeserialiseWith<'T> DecodePolicy.ReflectionFallback recordName element options

    /// `tryDeserialiseFor` with no record to name.
    let tryDeserialise<'T> (element: JsonElement) (options: JsonSerializerOptions) : Result<'T, DecodeError> =
        tryDeserialiseFor<'T> None element options

    /// Lazily-initialised singleton for the canonical default-shape options.
    /// Hidden behind the `shared` accessor below — direct mutation is
    /// neither possible (STJ freezes the instance on first use) nor
    /// supported (re-use is the whole point).
    let private cached = lazy (create ())

    /// Canonical singleton JsonSerializerOptions for default-shape
    /// serialisation. Prefer this over `create ()` at every call site that
    /// uses the default-shape options — one shared instance reuses the
    /// reflection-cache warm-up across the process.
    ///
    /// Use `create ()` instead only when you need a fresh mutable instance
    /// to override one of the defaults (e.g. `WriteIndented = true` for
    /// diagnostics output). STJ's `JsonSerializerOptions` becomes read-only
    /// on first `Serialize` / `Deserialize` call, so re-use is the correct
    /// shape and per-call construction wastes the converter set's first-
    /// touch reflection cost.
    let shared: JsonSerializerOptions = cached.Value

    /// The shipped converter set as the JSON wire's
    /// registration oracle (`ToolUp.Remoting.Json.JsonDecoderOracle`):
    /// `shared` writes each draw exactly as a client writes an argument,
    /// `JsonRead.tryParse` is the value-model pass the argument seam runs,
    /// and `Decode` is STJ's own typed read of the same text. `Decode`
    /// calls `JsonSerializer.Deserialize` DIRECTLY rather than through
    /// `tryDeserialiseElement`, which consults the decoder table first and
    /// would compare a registered candidate with itself. `Losses` declares
    /// the one place this converter set is known to read the writer's text
    /// into a different value (`TimeSpan`), so the gate says so on a draw
    /// the algebra reads exactly rather than refusing the exact decoder.
    let decoderOracle: ToolUp.Remoting.Json.JsonDecoderOracle = {
        Write = fun (target: Type) (value: obj) -> JsonSerializer.Serialize(value, target, shared)
        Read = ToolUp.Remoting.Json.JsonRead.tryParse
        Decode =
            fun (target: Type) (text: string) ->
                try
                    use document = JsonDocument.Parse text
                    Ok(document.RootElement.Deserialize(target, shared))
                with ex ->
                    Error(DecodeError.create target.Name (sprintf "%s: %s" (ex.GetType().Name) ex.Message))
        Losses = [
            {
                Type = typeof<TimeSpan>
                Reason =
                    "TimeSpanConverter.Read goes through a double (TimeSpan.FromMilliseconds of GetDouble), so a value whose ticks do not survive float64 comes back a tick off (Phase 784); the algebra's asTimeSpan reads the millisecond text exactly to the nearest tick (Phase 799, 785.F)"
            }
        ]
    }

    /// `JsonDecoders.verifyWith` against the shipped converter
    /// set: draw `draws` values of `'T` from `seed` and refuse on the first
    /// draw the candidate decodes differently from STJ. It runs over
    /// BOTH writers (`JsonDecoders.verifyBothWith`): each draw written by
    /// the converter set AND by the browser's writer
    /// (`JsonDecoders.browserOracle decoderOracle`), since the text a server
    /// decodes from a browser is the latter's.
    let verifyDecoder<'T>
        (draws: int)
        (seed: int)
        (decoder: ToolUp.Remoting.Json.JsonDecoder<'T>)
        : Result<ToolUp.Remoting.Json.JsonDecoderVerification, DecoderRefusal> =
        ToolUp.Remoting.Json.JsonDecoders.verifyBothWith<'T> decoderOracle draws seed decoder

    /// Register `decoder` UNSCOPED only if it agrees with the
    /// shipped converter set (`JsonDecoders.registerVerifiedWith`); a
    /// refusal registers nothing and says why.
    let registerVerified<'T>
        (decoder: ToolUp.Remoting.Json.JsonDecoder<'T>)
        : Result<ToolUp.Remoting.Json.JsonDecoderVerification, DecoderRefusal> =
        ToolUp.Remoting.Json.JsonDecoders.registerVerifiedWith<'T> decoderOracle decoder

    /// The record-scoped twin of `registerVerified`
    /// (`JsonDecoders.registerVerifiedForWith`).
    let registerVerifiedFor<'T>
        (recordName: string)
        (decoder: ToolUp.Remoting.Json.JsonDecoder<'T>)
        : Result<ToolUp.Remoting.Json.JsonDecoderVerification, DecoderRefusal> =
        ToolUp.Remoting.Json.JsonDecoders.registerVerifiedForWith<'T> decoderOracle recordName decoder

/// The platform's one JSON options instance: `FableConverters.shared`, the full
/// F# converter set (Option, unions, records, lists, maps, dates, byte arrays)
/// with the wire's relaxed escaping. Durable documents, SSE payloads and every
/// other non-remoting JSON in the server tier serialise through it, so one
/// reflection cache warms once per process and two stores cannot disagree on
/// how a type is written. A site that needs different options creates its own
/// with `FableConverters.create ()` and says why.
module PlatformJson =

    /// The shared options. Read-only once first used.
    let options: JsonSerializerOptions = FableConverters.shared

    /// `value` as UTF-8 JSON bytes.
    let serialize<'T> (value: 'T) : byte[] =
        JsonSerializer.SerializeToUtf8Bytes<'T>(value, options)

    // `None` and the unit value are null at runtime and are legitimate reads
    // of the JSON literal null; every other reference type read as null is a
    // document that holds no value.
    let private nullIsAValue (t: Type) =
        t.IsValueType
        || t = typeof<unit>
        || (t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<option<_>>)

    /// UTF-8 JSON bytes as a `'T`; a malformed or mistyped document is
    /// `Error` with the serializer's reason, never an exception.
    let deserialize<'T> (bytes: byte[]) : Result<'T, string> =
        try
            match JsonSerializer.Deserialize<'T>(ReadOnlySpan<byte>(bytes), options) with
            | value when isNull (box value) && not (nullIsAValue typeof<'T>) ->
                Error "the document is the JSON literal null"
            | value -> Ok value
        with ex ->
            Error ex.Message