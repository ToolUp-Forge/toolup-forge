// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

// The converter set recognises a `[<Pojo>]` union by the attribute's full
// name, `Fable.Core.PojoAttribute`; the Fable.Core this pack compiles against
// declares its attribute elsewhere, so the pins declare one of that name.
namespace Fable.Core

[<System.AttributeUsage(System.AttributeTargets.Class)>]
type PojoAttribute() =
    inherit System.Attribute()

namespace ToolUp.Platform.Tests.Remoting

/// The F# converter set's reads, held to what they answered before they
/// read members from the serializer's reader instead of from a parsed
/// document: the bytes each shape writes, the value each accepted text
/// reads to (the lenient shapes included), and for each malformed text the
/// exception's type, its path and its message, read through a string, a
/// stream whose buffer holds one byte at a time, and the argument seam.
/// The pins were captured from the converter set before the change.
module StjStreamingReadTests =

    open System
    open System.IO
    open System.Text
    open System.Text.Json
    open Expecto
    open ToolUp.Remoting.Json.SystemTextJson

    type Inner = { Count: int; Label: string }

    type Shape =
        | Empty
        | Circle of float
        | Rect of w: float * h: float

    type Outer = {
        Name: string
        Inner: Inner
        Items: Inner list
        Maybe: Inner option
        Tags: Map<string, int>
        Kind: Shape
    }

    type Chain = { Next: Chain list }

    type Values = {
        N: int64
        I: int
        D: DateTime
        G: Guid
        B: bool
        M: decimal
        S: Shape
    }

    [<CLIMutable>]
    type Mutable = { A: int; B: string; C: Inner option }

    type Tier =
        | Bronze
        | Gold

    [<Fable.Core.StringEnum>]
    type Colour =
        | Red
        | [<CompiledName "dark-blue">] DarkBlue

    [<Fable.Core.Pojo>]
    type Event =
        | Clicked of x: int * y: int
        | Closed

    type Holder = {
        Colour: Colour
        Event: Event
        Pair: int * string
        Set: Set<int>
        ByTier: Map<Tier, int>
        ByNumber: Map<int, string>
        Mutable: Mutable
    }

    let private options = FableConverters.create ()

    /// `options` read through a stream one byte at a time, so every value a
    /// converter is handed sits in a reader that is not the final block.
    let private trickle =
        let o = JsonSerializerOptions(FableConverters.create ())
        o.DefaultBufferSize <- 1
        o

    let private fromString<'T> (json: string) : 'T =
        JsonSerializer.Deserialize<'T>(json, options)

    let private fromStream<'T> (json: string) : 'T =
        use stream = new MemoryStream(Encoding.UTF8.GetBytes json)

        JsonSerializer.DeserializeAsync<'T>(stream, trickle).AsTask().GetAwaiter().GetResult()

    /// The refusal as `Type|Path|Message`, or `accepted` when it read.
    let private outcome (read: unit -> 'T) : string =
        try
            read () |> ignore
            "accepted"
        with ex ->
            let path =
                match ex with
                | :? JsonException as j -> string j.Path
                | _ -> "-"

            sprintf "%s|%s|%s" (ex.GetType().Name) path ex.Message

    /// The refusal the argument seam names, as `path / expected / found`.
    let private seam<'T> (json: string) : string =
        match
            (try
                Some(JsonDocument.Parse json)
             with :? JsonException ->
                 None)
        with
        | None -> "not parsed"
        | Some document ->
            use document = document

            match FableConverters.tryDeserialiseElement None document.RootElement typeof<'T> options with
            | Ok _ -> "accepted"
            | Error refusal -> sprintf "%s / %s / %s" (String.Join(".", refusal.Path)) refusal.Expected refusal.Found

    let private inner = { Count = 3; Label = "three" }

    let private outer = {
        Name = "o"
        Inner = inner
        Items = [ inner; { Count = 4; Label = "four" } ]
        Maybe = Some inner
        Tags = Map.ofList [ "a", 1; "b.c", 2 ]
        Kind = Rect(1.5, 2.0)
    }

    let private values = {
        N = 42L
        I = -7
        D = DateTime(2026, 12, 18, 10, 11, 12, DateTimeKind.Utc)
        G = Guid("11111111-2222-3333-4444-555555555555")
        B = true
        M = 1.250m
        S = Circle 0.5
    }

    let private holder = {
        Colour = DarkBlue
        Event = Clicked(1, 2)
        Pair = (7, "seven")
        Set = Set.ofList [ 3; 1; 2 ]
        ByTier = Map.ofList [ Gold, 2; Bronze, 1 ]
        ByNumber = Map.ofList [ 10, "ten"; 2, "two" ]
        Mutable = { A = 1; B = null; C = Some inner }
    }

    let rec private chain (depth: int) : Chain =
        if depth = 0 then
            { Next = [] }
        else
            { Next = [ chain (depth - 1) ] }

    let private chainText (depth: int) =
        String.replicate depth "{\"Next\":["
        + "{\"Next\":[]}"
        + String.replicate depth "]}"

    // ─── The bytes each shape writes ─────────────────────────────

    let private writes =
        testList "the bytes each shape writes" [
            testCase "a record with nested records, a list, an option, a map and a union"
            <| fun () ->
                Expect.equal
                    (JsonSerializer.Serialize(outer, options))
                    """{"Name":"o","Inner":{"Count":3,"Label":"three"},"Items":[{"Count":3,"Label":"three"},{"Count":4,"Label":"four"}],"Maybe":{"Count":3,"Label":"three"},"Tags":{"a":1,"b.c":2},"Kind":{"Rect":[1.5,2.0]}}"""
                    "as written before"

            testCase "value-typed members and a one-field case"
            <| fun () ->
                Expect.equal
                    (JsonSerializer.Serialize(values, options))
                    """{"N":"+42","I":-7,"D":"2026-12-18T10:11:12.0000000Z","G":"11111111-2222-3333-4444-555555555555","B":true,"M":1.250,"S":{"Circle":0.5}}"""
                    "as written before"

            testCase "string-enum, pojo, tuple, set, keyed maps and a CLIMutable record"
            <| fun () ->
                Expect.equal
                    (JsonSerializer.Serialize(holder, options))
                    """{"Colour":"dark-blue","Event":{"type":"Clicked","x":1,"y":2},"Pair":[7,"seven"],"Set":[1,2,3],"ByTier":{"\"Bronze\"":1,"\"Gold\"":2},"ByNumber":{"2":"two","10":"ten"},"Mutable":{"A":1,"C":{"Count":3,"Label":"three"}}}"""
                    "as written before"

            testCase "a no-field case, a pojo case without fields and a chain"
            <| fun () ->
                Expect.equal
                    (JsonSerializer.Serialize([ Empty; Circle 1.0 ], options))
                    """["Empty",{"Circle":1.0}]"""
                    "as written before"

                Expect.equal (JsonSerializer.Serialize(Closed, options)) """{"type":"Closed"}""" "as written before"
                Expect.equal (JsonSerializer.Serialize(chain 2, options)) (chainText 2) "as written before"
        ]

    // ─── Accepted texts ──────────────────────────────────────────

    let private both<'T when 'T: equality> (json: string) (expected: 'T) (what: string) =
        Expect.equal (fromString<'T> json) expected (what + ", from a string")
        Expect.equal (fromStream<'T> json) expected (what + ", from a stream")

    let private bothBy<'T, 'P when 'P: equality> (json: string) (project: 'T -> 'P) (expected: 'P) (what: string) =
        Expect.equal (project (fromString<'T> json)) expected (what + ", from a string")
        Expect.equal (project (fromStream<'T> json)) expected (what + ", from a stream")

    let private accepted =
        testList "the texts each shape accepts" [
            testCase "every shape reads back what it wrote"
            <| fun () ->
                both (JsonSerializer.Serialize(outer, options)) outer "the record"
                both (JsonSerializer.Serialize(values, options)) values "the value-typed record"
                both (JsonSerializer.Serialize(holder, options)) holder "the holder"
                both (JsonSerializer.Serialize([ Empty; Circle 1.0 ], options)) [ Empty; Circle 1.0 ] "the list"
                both (chainText 30) (chain 30) "a chain thirty deep"

            testCase "member names match without regard to case, unknown members are ignored and the last repeat wins"
            <| fun () ->
                bothBy
                    """{"name":"o","INNER":{"count":3,"label":"three"},"Zzz":{"Count":"not read"},"Name":"p","Name":"q"}"""
                    (fun (r: Outer) ->
                        r.Name, r.Inner, isNull (box r.Items), r.Maybe, isNull (box r.Tags), isNull (box r.Kind))
                    ("q", inner, true, None, true, true)
                    "the record"

            testCase "member and case names are compared unescaped, and with case where the options say so"
            <| fun () ->
                bothBy
                    """{"N\u0061me":"o","Kind":{"Circl\u0065":1}}"""
                    (fun (r: Outer) -> r.Name, r.Kind)
                    ("o", Circle 1.0)
                    "escaped names"

                let strict = FableConverters.create ()
                strict.PropertyNameCaseInsensitive <- false

                let read =
                    JsonSerializer.Deserialize<Outer>("""{"name":"o","Name":"p","inner":{"Count":1}}""", strict)

                Expect.equal read.Name "p" "only the exact name is read"
                Expect.isTrue (isNull (box read.Inner)) "a name in another case is not read"

            testCase "a lenient shape inside a record read from the reader"
            <| fun () ->
                bothBy
                    """{"Items":[{"Count":1,"Label":"a"}],"Kind":{"tag":2,"name":"Rect","fields":[1,2]},"Tags":[["a",1]]}"""
                    (fun (r: Outer) -> r.Items, r.Kind, r.Tags)
                    ([ { Count = 1; Label = "a" } ], Rect(1.0, 2.0), Map.ofList [ "a", 1 ])
                    "the runtime form and the pair form, members of a record"

            testCase "missing members are their type's default, null members are null"
            <| fun () ->
                bothBy
                    "{}"
                    (fun (r: Values) -> r.N, r.I, r.D, r.G, r.B, r.M, isNull (box r.S))
                    (0L, 0, DateTime(), Guid.Empty, false, 0m, true)
                    "a record of value types"

                // A null member is null, a list's and a map's included: the
                // serializer answers a null token for a reference type itself.
                bothBy
                    """{"Inner":null,"Items":null,"Maybe":null,"Tags":null,"Kind":null}"""
                    (fun (r: Outer) ->
                        isNull (box r.Inner), isNull (box r.Items), r.Maybe, isNull (box r.Tags), isNull (box r.Kind))
                    (true, true, None, true, true)
                    "null members"

                bothBy "null" (fun (r: Outer) -> isNull (box r)) true "a null record"

                both
                    """[null,{"Count":1,"Label":"x"}]"""
                    [ Unchecked.defaultof<Inner>; { Count = 1; Label = "x" } ]
                    "a null list item"

            testCase "every union shape the reader accepts"
            <| fun () ->
                both "\"Empty\"" Empty "a case name"
                both """{"Rect":[1,2]}""" (Rect(1.0, 2.0)) "the writer's object"
                both """{"Circle":1,"Rect":[1,2]}""" (Circle 1.0) "an object of two members is its first"
                both """{"Empty":[1,2,3]}""" Empty "a no-field case ignores its value"
                both """{"tag":2,"name":"Rect","fields":[1,2]}""" (Rect(1.0, 2.0)) "the runtime form"
                both """{"fields":[3],"name":"Circle","tag":1}""" (Circle 3.0) "the runtime form, members reordered"
                both """["Rect",1,2]""" (Rect(1.0, 2.0)) "the array form"
                both """["Empty"]""" Empty "the array form of a no-field case"

            testCase "the map, set and tuple shapes the readers accept"
            <| fun () ->
                both """[["a",1],["b",2]]""" (Map.ofList [ "a", 1; "b", 2 ]) "a string-keyed map's pair form"
                both """{"a":1,"a":2}""" (Map.ofList [ "a", 2 ]) "a repeated key's last value"
                both """[[2,"two"],[10,"ten"]]""" (Map.ofList [ 2, "two"; 10, "ten" ]) "a keyed map's pair form"
                both """{"Gold":2,"\"Bronze\"":1}""" (Map.ofList [ Gold, 2; Bronze, 1 ]) "a union key quoted or not"
                both """{"10":"ten"}""" (Map.ofList [ 10, "ten" ]) "a number key"
                both "[3,1,3]" (Set.ofList [ 1; 3 ]) "a set"
                both """[7,"seven",8]""" (7, "seven") "a tuple ignores what it does not hold"
                bothBy "null" (fun (m: Map<string, int>) -> isNull (box m)) true "a null map read on its own"
                bothBy "null" (fun (l: int list) -> isNull (box l)) true "a null list read on its own"

            testCase "the string-enum, pojo and CLIMutable readers"
            <| fun () ->
                both "\"red\"" Red "a string enum"
                both """{"y":2,"type":"Clicked"}""" (Clicked(0, 2)) "a pojo case missing a field"
                both """{"B":"b","A":1,"Extra":true}""" { A = 1; B = "b"; C = None } "a CLIMutable record"
                both "{}" { A = 0; B = null; C = None } "an empty CLIMutable record"
        ]

    // ─── Refusals ────────────────────────────────────────────────

    /// One malformed text, read as `'T` through a string, a stream and the
    /// argument seam, with each refusal as it was before the change.
    let private refusal<'T> (name: string) (json: string) (expected: string list) =
        testCase name
        <| fun () ->
            let actual = [
                outcome (fun () -> fromString<'T> json)
                outcome (fun () -> fromStream<'T> json)
                seam<'T> json
            ]

            if actual <> expected then
                failtestf
                    "the refusal moved.\n  text: %s\n  actual:\n%s"
                    json
                    (actual |> List.map (fun a -> "    \"\"\"" + a + "\"\"\"") |> String.concat "\n")

    let private deep = chainText 40

    let private refusals =
        testList "each refusal's type, path and message" [
            refusal<Outer> "a nested member of the wrong type" """{"Name":"o","Inner":{"Count":"x"}}""" [
                """JsonException|$.Inner.Count|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """JsonException|$.Inner.Count|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """Inner.Count / Outer / Object (The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
            ]
            refusal<Outer> "a list item's member" """{"Items":[{"Count":1},{"Count":"x"}]}""" [
                """JsonException|$.Items[1].Count|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """JsonException|$.Items[1].Count|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """Items[1].Count / Outer / Object (The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
            ]
            refusal<Outer> "an option's member" """{"Maybe":{"Count":true}}""" [
                """JsonException|$.Maybe.Count|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 4."""
                """JsonException|$.Maybe.Count|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 4."""
                """Maybe.Count / Outer / Object (The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 4.)"""
            ]
            refusal<Outer> "a map value under a dotted key" """{"Tags":{"a.b":"x"}}""" [
                """JsonException|$.Tags['a.b']|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """JsonException|$.Tags['a.b']|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """Tags['a.b'] / Outer / Object (The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
            ]
            refusal<Outer> "an unknown case" """{"Kind":{"Nope":1}}""" [
                """Exception|-|Unknown case 'Nope' for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """Exception|-|Unknown case 'Nope' for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """ / Outer / Object (Unknown case 'Nope' for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape)"""
            ]
            refusal<Outer> "a case's fields short" """{"Kind":{"Rect":[1]}}""" [
                """Exception|-|Union case 'Rect' of ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape expected 2 fields, got 1"""
                """Exception|-|Union case 'Rect' of ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape expected 2 fields, got 1"""
                """ / Outer / Object (Union case 'Rect' of ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape expected 2 fields, got 1)"""
            ]
            refusal<Outer> "a case's fields not an array" """{"Kind":{"Rect":1}}""" [
                """Exception|-|Union case 'Rect' of ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape has 2 fields but JSON value is Number, not an array"""
                """Exception|-|Union case 'Rect' of ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape has 2 fields but JSON value is Number, not an array"""
                """ / Outer / Object (Union case 'Rect' of ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape has 2 fields but JSON value is Number, not an array)"""
            ]
            refusal<Outer> "a case's field of the wrong type" """{"Kind":{"Rect":[1,"x"]}}""" [
                """JsonException|$.Kind.Rect[1]|The JSON value could not be converted to System.Double. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """JsonException|$.Kind.Rect[1]|The JSON value could not be converted to System.Double. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """Kind.Rect[1] / Outer / Object (The JSON value could not be converted to System.Double. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
            ]
            refusal<Outer> "an empty union object" """{"Kind":{}}""" [
                """Exception|-|Empty object cannot be deserialised as union ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """Exception|-|Empty object cannot be deserialised as union ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """ / Outer / Object (Empty object cannot be deserialised as union ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape)"""
            ]
            refusal<Outer> "a union number" """{"Kind":5}""" [
                """Exception|-|Unexpected token Number when reading union ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """Exception|-|Unexpected token Number when reading union ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """ / Outer / Object (Unexpected token Number when reading union ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape)"""
            ]
            refusal<Outer> "an unknown case name" """{"Kind":"Nope"}""" [
                """Exception|-|Unknown case 'Nope' for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """Exception|-|Unknown case 'Nope' for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """ / Outer / Object (Unknown case 'Nope' for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape)"""
            ]
            refusal<Outer>
                "the runtime form's fields not an array"
                """{"Kind":{"tag":1,"name":"Circle","fields":"x"}}"""
                [
                    """JsonException|$.Kind|The JSON value could not be converted to ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape. Path: $ | LineNumber: 0 | BytePositionInLine: 38."""
                    """JsonException|$.Kind|The JSON value could not be converted to ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape. Path: $ | LineNumber: 0 | BytePositionInLine: 38."""
                    """Kind / Outer / Object (The JSON value could not be converted to ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape. Path: $ | LineNumber: 0 | BytePositionInLine: 38.)"""
                ]
            refusal<Outer> "the runtime form's unknown case" """{"Kind":{"tag":1,"name":"Nope","fields":[]}}""" [
                """Exception|-|Unknown case 'Nope' (Fable-runtime shape) for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """Exception|-|Unknown case 'Nope' (Fable-runtime shape) for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """ / Outer / Object (Unknown case 'Nope' (Fable-runtime shape) for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape)"""
            ]
            refusal<Outer> "the array form's unknown case" """{"Kind":["Nope"]}""" [
                """Exception|-|Unknown case 'Nope' (array shape) for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """Exception|-|Unknown case 'Nope' (array shape) for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """ / Outer / Object (Unknown case 'Nope' (array shape) for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape)"""
            ]
            refusal<Outer> "the array form empty" """{"Kind":[]}""" [
                """Exception|-|Empty array cannot be deserialised as union ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """Exception|-|Empty array cannot be deserialised as union ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape"""
                """ / Outer / Object (Empty array cannot be deserialised as union ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Shape)"""
            ]
            refusal<Outer> "the array form short" """{"Kind":["Rect",1]}""" [
                """IndexOutOfRangeException|-|Index was outside the bounds of the array."""
                """IndexOutOfRangeException|-|Index was outside the bounds of the array."""
                """ / Outer / Object (Index was outside the bounds of the array.)"""
            ]
            refusal<Outer>
                "a repeated member whose first value is malformed"
                """{"Inner":{"Count":"x"},"Inner":{"Count":1}}"""
                [
                    """JsonException|$.Inner.Count|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                    """JsonException|$.Inner.Count|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                    """Inner.Count / Outer / Object (The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
                ]
            refusal<Outer> "a record read from an array" """{"Inner":[1]}""" [
                """Exception|-|Unexpected token StartArray when reading record ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Inner"""
                """Exception|-|Unexpected token StartArray when reading record ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Inner"""
                """ / Outer / Object (Unexpected token StartArray when reading record ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Inner)"""
            ]
            refusal<Outer> "a case's number as a string" """{"Kind":{"Circle":"4"}}""" [
                """JsonException|$.Kind.Circle|The JSON value could not be converted to System.Double. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """JsonException|$.Kind.Circle|The JSON value could not be converted to System.Double. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """Kind.Circle / Outer / Object (The JSON value could not be converted to System.Double. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
            ]
            refusal<Outer> "a list read from an object" """{"Items":{"Count":1}}""" [
                """Exception|-|Unexpected token StartObject when reading ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Inner list"""
                """Exception|-|Unexpected token StartObject when reading ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Inner list"""
                """ / Outer / Object (Unexpected token StartObject when reading ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Inner list)"""
            ]
            refusal<Outer> "a trailing comma inside a member" """{"Name":"o","Inner":{"Count":1,}}""" [
                """JsonException|$|The JSON object contains a trailing comma at the end which is not supported in this mode. Change the reader options. Path: $ | LineNumber: 0 | BytePositionInLine: 31."""
                """JsonException|$|The JSON object contains a trailing comma at the end which is not supported in this mode. Change the reader options. Path: $ | LineNumber: 0 | BytePositionInLine: 31."""
                """not parsed"""
            ]
            refusal<Outer> "a leading zero inside a list item" """{"Items":[{"Count":01}]}""" [
                """JsonException|$|Invalid leading zero before '1'. Path: $ | LineNumber: 0 | BytePositionInLine: 20."""
                """JsonException|$|Invalid leading zero before '1'. Path: $ | LineNumber: 0 | BytePositionInLine: 20."""
                """not parsed"""
            ]
            refusal<Outer> "a text cut short inside a member" """{"Name":"o","Items":[{"Count":1}""" [
                """JsonException|$|Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed. Path: $ | LineNumber: 0 | BytePositionInLine: 32."""
                """JsonException|$|Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed. Path: $ | LineNumber: 0 | BytePositionInLine: 32."""
                """not parsed"""
            ]
            refusal<Values> "a null wide integer" """{"N":null}""" [
                """JsonException|$.N|expected Int64 as a JSON number or a signed string ("+42", "-7"), got null"""
                """JsonException|$.N|expected Int64 as a JSON number or a signed string ("+42", "-7"), got null"""
                """N / Values / Object (expected Int64 as a JSON number or a signed string ("+42", "-7"), got null)"""
            ]
            refusal<Values> "a null int" """{"I":null}""" [
                """JsonException|$.I|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 4."""
                """JsonException|$.I|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 4."""
                """I / Values / Object (The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 4.)"""
            ]
            refusal<Values> "a malformed date" """{"D":"yesterday"}""" [
                """FormatException|-|The string 'yesterday' was not recognized as a valid DateTime. There is an unknown word starting at index '0'."""
                """FormatException|-|The string 'yesterday' was not recognized as a valid DateTime. There is an unknown word starting at index '0'."""
                """ / Values / Object (The string 'yesterday' was not recognized as a valid DateTime. There is an unknown word starting at index '0'.)"""
            ]
            refusal<Values> "a malformed guid" """{"G":"not-a-guid"}""" [
                """JsonException|$.G|The JSON value could not be converted to System.Guid. Path: $ | LineNumber: 0 | BytePositionInLine: 12."""
                """JsonException|$.G|The JSON value could not be converted to System.Guid. Path: $ | LineNumber: 0 | BytePositionInLine: 12."""
                """G / Values / Object (The JSON value could not be converted to System.Guid. Path: $ | LineNumber: 0 | BytePositionInLine: 12.)"""
            ]
            refusal<Values> "a union value member of the wrong type" """{"S":{"Circle":"x"}}""" [
                """JsonException|$.S.Circle|The JSON value could not be converted to System.Double. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """JsonException|$.S.Circle|The JSON value could not be converted to System.Double. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """S.Circle / Values / Object (The JSON value could not be converted to System.Double. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
            ]
            refusal<Chain> "a chain deeper than the reader allows" deep [
                """JsonException|$|The maximum configured depth of 64 has been exceeded. Cannot read next JSON object. Path: $ | LineNumber: 0 | BytePositionInLine: 288."""
                """JsonException|$|The maximum configured depth of 64 has been exceeded. Cannot read next JSON object. Path: $ | LineNumber: 0 | BytePositionInLine: 288."""
                """not parsed"""
            ]
            refusal<Chain> "a chain item of the wrong type" """{"Next":[{"Next":[1]}]}""" [
                """Exception|-|Unexpected token Number when reading record ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Chain"""
                """Exception|-|Unexpected token Number when reading record ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Chain"""
                """ / Chain / Object (Unexpected token Number when reading record ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Chain)"""
            ]
            refusal<Holder> "a tuple short" """{"Pair":[7]}""" [
                """IndexOutOfRangeException|-|Index was outside the bounds of the array."""
                """IndexOutOfRangeException|-|Index was outside the bounds of the array."""
                """ / Holder / Object (Index was outside the bounds of the array.)"""
            ]
            refusal<Holder> "a tuple item of the wrong type" """{"Pair":["x","y"]}""" [
                """JsonException|$.Pair[0]|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """JsonException|$.Pair[0]|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """Pair[0] / Holder / Object (The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
            ]
            refusal<Holder> "a set item of the wrong type" """{"Set":[1,"x"]}""" [
                """JsonException|$.Set[1]|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """JsonException|$.Set[1]|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """Set[1] / Holder / Object (The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
            ]
            refusal<Holder> "a number key that is not a number" """{"ByNumber":{"x":"a"}}""" [
                """JsonException|$.ByNumber|'x' is an invalid start of a value. Path: $ | LineNumber: 0 | BytePositionInLine: 0."""
                """JsonException|$.ByNumber|'x' is an invalid start of a value. Path: $ | LineNumber: 0 | BytePositionInLine: 0."""
                """ByNumber / Holder / Object ('x' is an invalid start of a value. Path: $ | LineNumber: 0 | BytePositionInLine: 0.)"""
            ]
            refusal<Holder> "a union key that names no case" """{"ByTier":{"Silver":1}}""" [
                """JsonException|$.ByTier|'S' is an invalid start of a value. Path: $ | LineNumber: 0 | BytePositionInLine: 0."""
                """JsonException|$.ByTier|'S' is an invalid start of a value. Path: $ | LineNumber: 0 | BytePositionInLine: 0."""
                """ByTier / Holder / Object ('S' is an invalid start of a value. Path: $ | LineNumber: 0 | BytePositionInLine: 0.)"""
            ]
            refusal<Holder> "a keyed map's pair of the wrong type" """{"ByNumber":[["x","a"]]}""" [
                """JsonException|$.ByNumber[0][0]|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """JsonException|$.ByNumber[0][0]|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """ByNumber[0][0] / Holder / Object (The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
            ]
            refusal<Holder> "a string-enum value that names no case" """{"Colour":"green"}""" [
                """Exception|-|Unknown StringEnum value 'green' for ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Colour"""
                """Exception|-|Unknown StringEnum value 'green' for ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Colour"""
                """ / Holder / Object (Unknown StringEnum value 'green' for ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Colour)"""
            ]
            refusal<Holder> "a pojo case that names no case" """{"Event":{"type":"Opened"}}""" [
                """Exception|-|Unknown PojoDU case 'Opened' for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Event"""
                """Exception|-|Unknown PojoDU case 'Opened' for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Event"""
                """ / Holder / Object (Unknown PojoDU case 'Opened' for union type ToolUp.Platform.Tests.Remoting.StjStreamingReadTests+Event)"""
            ]
            refusal<Holder> "a pojo field of the wrong type" """{"Event":{"type":"Clicked","x":"x"}}""" [
                """JsonException|$.Event.x|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """JsonException|$.Event.x|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """Event.x / Holder / Object (The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
            ]
            refusal<Holder> "a CLIMutable member of the wrong type" """{"Mutable":{"A":"x"}}""" [
                """JsonException|$.Mutable.A|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """JsonException|$.Mutable.A|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """Mutable.A / Holder / Object (The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
            ]
            refusal<Map<string, int>> "a pair-form map value of the wrong type" """[["a","x"]]""" [
                """JsonException|$[0][1]|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """JsonException|$[0][1]|The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3."""
                """[0][1] / FSharpMap`2 / Array (The JSON value could not be converted to System.Int32. Path: $ | LineNumber: 0 | BytePositionInLine: 3.)"""
            ]
        ]

    // ─── Allocation ──────────────────────────────────────────────

    /// The bytes one read of `json` as `'T` allocates on this thread, after
    /// warming the converter set's caches.
    let private allocated<'T> (json: string) =
        let bytes = Encoding.UTF8.GetBytes json

        for _ in 1..3 do
            JsonSerializer.Deserialize<'T>(ReadOnlySpan bytes, options) |> ignore

        let before = GC.GetAllocatedBytesForCurrentThread()
        JsonSerializer.Deserialize<'T>(ReadOnlySpan bytes, options) |> ignore
        GC.GetAllocatedBytesForCurrentThread() - before

    let private allocation =
        testList "a member is read from the reader, not from a document of it" [
            testCase "a nested level allocates its own values and little more"
            <| fun () ->
                // A read that parses each member's text into a document of
                // its own allocates a document, its enumerators and a nested
                // read for every member it reads: about 800 bytes a level of
                // this chain. Read from the reader, a level allocates its
                // record, its list cell and the constructor's arguments.
                let bytes = allocated<Chain> (chainText 31)
                printfn "chain read, 32 levels: %d B, %d B a level" bytes (bytes / 32L)
                Expect.isLessThan (bytes / 32L) 300L "a level allocates under 300 bytes"

            testCase "a list of records allocates its records and little more"
            <| fun () ->
                // About 770 bytes a record read through a document of each,
                // about 160 read from the reader: the record, its label, the
                // boxed count, the constructor's arguments and the list cell.
                let rows = List.init 1000 (fun i -> { Count = i; Label = "row" })
                let bytes = allocated<Inner list> (JsonSerializer.Serialize(rows, options))
                printfn "list read, 1000 records: %d B, %d B a record" bytes (bytes / 1000L)
                Expect.isLessThan (bytes / 1000L) 300L "a record allocates under 300 bytes"
        ]

    [<Tests>]
    let tests =
        testList "STJ converters read from the reader" [ writes; accepted; refusals; allocation ]