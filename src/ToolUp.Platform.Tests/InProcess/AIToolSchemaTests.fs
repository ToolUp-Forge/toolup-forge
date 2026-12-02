module ToolUp.Platform.Tests.InProcess.AIToolSchemaTests

open System
open System.Text.Json
open Expecto
open ToolUp.Platform
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform.Providers
open ToolUp.AI
open ToolUp.AI.AICompose
open ToolUp.AI.AIToolRegistry
open ToolUp.AI.ToolHelpers
open ToolUp.Facts.Presentation
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Compose

// ─── Rich AI tool parameter schemas ──────────────────────────────────
//
// The phase lifts one bottleneck: every shipped provider accepts full
// JSON Schema for a tool's parameters, and the registry was emitting a
// flat type name and a description, so a structured argument had to
// arrive as a string and be hand-parsed. What the pack has to hold is
// therefore three properties, not five tasks:
//
//   * **Flat declarations do not move.** GP 11 is the whole licence for
//     shipping this into a released surface, so the pin is the pre-508
//     emission formula written out independently below and asserted byte
//     for byte — not a recorded snapshot of whatever the current code
//     happens to produce, which would ratify a regression as readily as
//     it would catch one.
//
//   * **A rich declaration reaches the wire intact, escaped.** Nested
//     member names and enum values are new places a quote or a backslash
//     can terminate a JSON string early; the flat path has always had to
//     handle that for three fields, and this extends it to arbitrarily
//     many. The check is a property over adversarial strings, because
//     examples only cover the metacharacters somebody thought of.
//
//   * **The declaration is usable at BOTH ends.** A schema that only
//     describes the call is half a feature: the executor still walks the
//     document by hand. So the decode helper is held to the same
//     declaration, and its refusals have to name the path that was
//     wrong.

// ─── Fixtures ────────────────────────────────────────────────────────

let private defWith (name: string) (parameters: ToolParameterSchema list) : AIToolDefinition = {
    Name = name
    Description = "schema test tool"
    Parameters = parameters
    SourceModule = "test"
    EmitsActions = None
    Location = ServerResident
    Surface = Both
    IsLiveInterface = false
    ResultBudget = DefaultResultBudget
    Effects = UndeclaredEffects
}

let private flat (name: string) (typeName: string) (description: string) (required: bool) : ToolParameterSchema = {
    Name = name
    Type = typeName
    Description = description
    Required = required
    Default = None
}

/// The pre-508 emission formula, written out here independently of the
/// implementation. This is the GP-11 oracle: if `toProviderDef` ever
/// changes what a FLAT declaration produces, this disagrees, and a
/// consumer's tool definitions would have changed under them on an SDK
/// upgrade.
let private pre508InputSchema (def: AIToolDefinition) : string =
    let escape (s: string) =
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t")

    let properties =
        def.Parameters
        |> List.map (fun p ->
            "\""
            + escape p.Name
            + "\":{\"type\":\""
            + escape p.Type
            + "\",\"description\":\""
            + escape p.Description
            + "\"}")
        |> String.concat ","

    let required =
        def.Parameters
        |> List.filter _.Required
        |> List.map (fun p -> "\"" + escape p.Name + "\"")
        |> String.concat ","

    "{\"type\":\"object\",\"properties\":{"
    + properties
    + "},\"required\":["
    + required
    + "]}"

/// The canonical rich declaration this phase exists for: a nested object
/// and an array of enum values, the two shapes the acceptance names.
let private richParameters = [
    flat "dataset" "string" "Dataset id." true
    ToolSchema.parameter
        "filter"
        "Row filter."
        true
        (ToolSchema.objectOf [
            ToolSchema.field "metric" "Metric to compute." true (ToolSchema.enumOf [ "revenue"; "units"; "margin" ])
            ToolSchema.field "weeks" "Weeks of history." false ToolSchema.integer
            ToolSchema.field
                "region"
                "Optional region restriction."
                false
                (ToolSchema.objectOf [
                    ToolSchema.field "country" "ISO-3166 alpha-2." true ToolSchema.text
                    ToolSchema.field "includeSubregions" "" false ToolSchema.boolean
                ])
        ])
    ToolSchema.parameter
        "units"
        "Units to report in."
        false
        (ToolSchema.arrayOf (ToolSchema.enumOf [ "metric"; "imperial" ]))
]

let private richSchemaNode =
    ToolSchema.objectOf [
        ToolSchema.field "metric" "Metric to compute." true (ToolSchema.enumOf [ "revenue"; "units"; "margin" ])
        ToolSchema.field "weeks" "Weeks of history." false ToolSchema.integer
    ]

// ─── GP 11 — flat declarations emit exactly what they always did ─────

let private flatUnchangedTests =
    testList "flat declarations are byte-for-byte unchanged (GP 11)" [

        test "the canonical flat tool matches the pre-508 formula" {
            let def =
                defWith "my_module.analyse" [
                    flat "item_ids" "array" "List of item IDs." true
                    flat "metric" "string" "Metric to compute." true
                    flat "weeks" "number" "Weeks of history." false
                ]

            Expect.equal (toProviderDef def).InputSchema (pre508InputSchema def) "flat emission is unchanged"
        }

        test "a flat tool with no parameters is unchanged" {
            let def = defWith "my_module.ping" []

            Expect.equal (toProviderDef def).InputSchema (pre508InputSchema def) "empty parameter list is unchanged"
        }

        test "flat emission is unchanged for names, types and descriptions carrying JSON metacharacters" {
            // Same adversarial set the rich path is held to below, so a
            // divergence between the two escapers shows up here first.
            let nasty = [
                "quote\"inside"
                "back\\slash"
                "new\nline"
                "carriage\rreturn"
                "tab\there"
                "brace{but not a schema"
            ]

            for s in nasty do
                let def = defWith "t" [ flat s s s true ]

                Expect.equal
                    (toProviderDef def).InputSchema
                    (pre508InputSchema def)
                    (sprintf "flat emission unchanged for %A" s)
        }

        test "no bare JSON-Schema type name is mistaken for a rendered schema" {
            for typeName in [ "string"; "number"; "integer"; "boolean"; "object"; "array"; "null"; "" ] do
                Expect.isFalse (ToolSchema.isRendered typeName) $"'{typeName}' is a bare type name"

            Expect.isFalse (ToolSchema.isRendered null) "a null Type is not a rendered schema"
        }
    ]

// ─── The rendered schema ─────────────────────────────────────────────

let private rendererTests =
    testList "the recursive schema renders to JSON Schema" [

        test "a rendered schema is recognised as one" {
            Expect.isTrue (ToolSchema.isRendered (ToolSchema.render "" richSchemaNode)) "rendered schemas are rendered"
        }

        test "a nested object and an enum array reach the provider definition intact" {
            let schema =
                (toProviderDef (defWith "my_module.analyse" richParameters)).InputSchema

            use doc = JsonDocument.Parse schema
            let props = doc.RootElement.GetProperty "properties"

            // The flat parameter beside the rich ones still renders flat.
            let dataset = props.GetProperty "dataset"
            Expect.equal (dataset.GetProperty("type").GetString()) "string" "flat parameter keeps its type name"

            let filter = props.GetProperty "filter"
            Expect.equal (filter.GetProperty("type").GetString()) "object" "nested parameter is an object"
            Expect.equal (filter.GetProperty("description").GetString()) "Row filter." "carries its description"

            let metric = filter.GetProperty("properties").GetProperty "metric"

            let allowed =
                metric.GetProperty("enum").EnumerateArray()
                |> Seq.map _.GetString()
                |> List.ofSeq

            Expect.equal allowed [ "revenue"; "units"; "margin" ] "the enum reaches the wire in declaration order"

            let filterRequired =
                filter.GetProperty("required").EnumerateArray()
                |> Seq.map _.GetString()
                |> List.ofSeq

            Expect.equal filterRequired [ "metric" ] "only the required member is listed as required"

            // Two levels down, to prove the recursion is not one deep.
            let country =
                filter.GetProperty("properties").GetProperty("region").GetProperty("properties").GetProperty "country"

            Expect.equal (country.GetProperty("type").GetString()) "string" "a member of a nested object"

            let units = props.GetProperty "units"
            Expect.equal (units.GetProperty("type").GetString()) "array" "array parameter"

            let itemValues =
                units.GetProperty("items").GetProperty("enum").EnumerateArray()
                |> Seq.map _.GetString()
                |> List.ofSeq

            Expect.equal itemValues [ "metric"; "imperial" ] "an array of enum values"
        }

        test "the top-level required list still reads a rich parameter's Required flag" {
            let schema =
                (toProviderDef (defWith "my_module.analyse" richParameters)).InputSchema

            use doc = JsonDocument.Parse schema

            let required =
                doc.RootElement.GetProperty("required").EnumerateArray()
                |> Seq.map _.GetString()
                |> List.ofSeq

            // `units` is optional, `dataset` (flat) and `filter` (rich)
            // are required — the rich parameter is an ordinary
            // `ToolParameterSchema` to every reader but the renderer.
            Expect.equal required [ "dataset"; "filter" ] "rich parameters participate in the required list"
        }

        test "an empty description omits the keyword rather than emitting a blank one" {
            let rendered = ToolSchema.render "" ToolSchema.text
            Expect.equal rendered "{\"type\":\"string\"}" "no empty description keyword"
        }

        test "the renderer produces the exact schema the provider wire goldens are pinned to" {
            // `src/ToolUp.AI.Wire.Tests/WireFixtures.fs` hand-authors this
            // string and each mapper's golden embeds it, proving Claude,
            // OpenAI (and so the Copilot companion, which compiles the
            // OpenAI mapper source verbatim) and Gemini all carry a nested
            // schema to the wire byte for byte. That pack cannot reference
            // this tier, so this is the join: if the renderer's output
            // moves, the goldens over there are pinning a schema the SDK
            // no longer emits, and this case says so.
            let wireGolden =
                """{"type":"object","properties":{"filter":{"type":"object","description":"Row filter.","properties":{"metric":{"type":"string","description":"Metric.","enum":["revenue","units"]},"weeks":{"type":"integer"}},"required":["metric"]},"units":{"type":"array","description":"Units.","items":{"type":"string","enum":["metric","imperial"]}}},"required":["filter"]}"""

            let def =
                defWith "analyse" [
                    ToolSchema.parameter
                        "filter"
                        "Row filter."
                        true
                        (ToolSchema.objectOf [
                            ToolSchema.field "metric" "Metric." true (ToolSchema.enumOf [ "revenue"; "units" ])
                            ToolSchema.field "weeks" "" false ToolSchema.integer
                        ])
                    ToolSchema.parameter
                        "units"
                        "Units."
                        false
                        (ToolSchema.arrayOf (ToolSchema.enumOf [ "metric"; "imperial" ]))
                ]

            Expect.equal
                (toProviderDef def).InputSchema
                wireGolden
                "the wire packs' nestedToolInputSchema fixture is still what the registry emits"
        }

        test "the emission is stable — the same declaration renders the same bytes" {
            let once = (toProviderDef (defWith "t" richParameters)).InputSchema
            let twice = (toProviderDef (defWith "t" richParameters)).InputSchema
            Expect.equal once twice "rendering is deterministic"
        }
    ]

// ─── Escaping, as a property ─────────────────────────────────────────

let private escapingTests =
    testList "nested names, descriptions and enum values are escaped" [

        test "adversarial strings in every nested position still yield parseable JSON" {
            // Enumerated rather than randomly generated so a failure is
            // reproducible, but exhaustive over the positions: the flat
            // path only ever had three places to get this wrong, and a
            // recursive schema has one per member and one per value.
            let nasty = [
                "quote\"inside"
                "back\\slash"
                "new\nline"
                "carriage\rreturn"
                "tab\there"
                "\"},\"injected\":{\"type\":\"string\""
                "\\"
                "\"\"\""
            ]

            for s in nasty do
                let def =
                    defWith "t" [
                        ToolSchema.parameter
                            s
                            s
                            true
                            (ToolSchema.objectOf [
                                ToolSchema.field s s true (ToolSchema.enumOf [ s; "plain" ])
                                ToolSchema.field "arr" s false (ToolSchema.arrayOf (ToolSchema.enumOf [ s ]))
                            ])
                    ]

                let schema = (toProviderDef def).InputSchema

                use doc =
                    try
                        JsonDocument.Parse schema
                    with ex ->
                        failtestf "emission for %A is not parseable JSON (%s): %s" s ex.Message schema

                let outer = doc.RootElement.GetProperty("properties").GetProperty s
                let inner = outer.GetProperty("properties").GetProperty s

                Expect.equal
                    (inner.GetProperty("description").GetString())
                    s
                    (sprintf "description round-trips for %A" s)

                let values =
                    inner.GetProperty("enum").EnumerateArray()
                    |> Seq.map _.GetString()
                    |> List.ofSeq

                Expect.equal values [ s; "plain" ] (sprintf "enum values round-trip for %A" s)
        }

        test "an injection-shaped member name cannot add a sibling property" {
            let injected = "\"},\"escaped\":{\"type\":\"string\""

            let def =
                defWith "t" [
                    ToolSchema.parameter
                        "p"
                        ""
                        true
                        (ToolSchema.objectOf [ ToolSchema.field injected "" true ToolSchema.text ])
                ]

            use doc = JsonDocument.Parse (toProviderDef def).InputSchema

            let props =
                doc.RootElement.GetProperty("properties").GetProperty("p").GetProperty "properties"

            let names = props.EnumerateObject() |> Seq.map _.Name |> List.ofSeq

            Expect.equal names [ injected ] "the name is one property, not two"
        }

        test "the two escapers are one implementation" {
            // `AIToolRegistry`'s escaper delegates to the Core one; this
            // is the assertion that keeps them from drifting apart if
            // somebody re-inlines it.
            let probe = "a\"b\\c\nd\re\tf"
            let def = defWith "t" [ flat probe "string" probe true ]

            use doc = JsonDocument.Parse (toProviderDef def).InputSchema

            let name = doc.RootElement.GetProperty("properties").EnumerateObject() |> Seq.head

            Expect.equal name.Name probe "the flat path escapes exactly as ToolSchema.jsonEscape does"
            Expect.equal (ToolSchema.jsonEscape probe) "a\\\"b\\\\c\\nd\\re\\tf" "the Core escaper's own output"
        }
    ]

// ─── A hand-written fragment is a composition error ──────────────────

let private malformedTests =
    testList "a malformed rendered schema is refused at compose time" [

        test "the refusal names the tool and the parameter" {
            let def =
                defWith "my_module.broken" [ flat "arg" "{\"type\":\"object\"" "hand-written" true ]

            Expect.throwsC (fun () -> toProviderDef def |> ignore) (fun ex ->
                Expect.stringContains ex.Message "my_module.broken" "the refusal names the tool"
                Expect.stringContains ex.Message "arg" "the refusal names the parameter"
                Expect.stringContains ex.Message "ToolSchema.parameter" "the refusal names the remedy")
        }

        test "the refusal lands at createTool, beside the budget refusal" {
            let def = defWith "my_module.broken" [ flat "arg" "{not json}" "hand-written" true ]

            let executor: Microsoft.AspNetCore.Http.HttpContext -> string -> Async<string> =
                fun _ _ -> async { return "{}" }

            Expect.throws (fun () -> createTool def executor |> ignore) "compose-time, not turn-time"
        }
    ]

// ─── The same declaration decodes the arguments ──────────────────────

type Filter = { metric: string; weeks: int option }

let private decodeTests =
    testList "schema-validated argument decoding" [

        test "conforming arguments decode into the executor's record" {
            use doc = JsonDocument.Parse """{"filter":{"metric":"units","weeks":8}}"""

            match decodeArg<Filter> doc.RootElement "filter" richSchemaNode with
            | Ok value ->
                Expect.equal value.metric "units" "the enum member"
                Expect.equal value.weeks (Some 8) "the optional integer"
            | Error refusal -> failtestf "expected Ok; got %s" (ToolArgumentRefusal.toMessage refusal)
        }

        test "a value outside the enum is refused, naming the path and the allowed set" {
            use doc = JsonDocument.Parse """{"filter":{"metric":"furlongs"}}"""

            match decodeArg<Filter> doc.RootElement "filter" richSchemaNode with
            | Ok _ ->
                failtest
                    "an out-of-enum value was accepted — the deserialiser alone cannot catch this, which is why validation runs first"
            | Error refusal ->
                Expect.equal refusal.Path "filter.metric" "the refusal names the member, not just the argument"
                Expect.stringContains refusal.Expected "revenue" "the refusal quotes the allowed set"
                Expect.stringContains (ToolArgumentRefusal.toMessage refusal) "furlongs" "and what arrived"
        }

        test "a missing required member is refused before deserialisation" {
            use doc = JsonDocument.Parse """{"filter":{"weeks":4}}"""

            match decodeArg<Filter> doc.RootElement "filter" richSchemaNode with
            | Ok _ -> failtest "a missing required member was accepted"
            | Error refusal ->
                Expect.equal refusal.Path "filter.metric" "names the missing member"
                Expect.equal refusal.Received "" "nothing arrived to quote"
        }

        test "an absent optional member is not a refusal" {
            use doc = JsonDocument.Parse """{"filter":{"metric":"margin"}}"""

            match decodeArg<Filter> doc.RootElement "filter" richSchemaNode with
            | Ok value -> Expect.equal value.weeks None "optional members stay optional"
            | Error refusal -> failtestf "expected Ok; got %s" (ToolArgumentRefusal.toMessage refusal)
        }

        test "a JSON null on an optional member reads as absent" {
            use doc = JsonDocument.Parse """{"filter":{"metric":"margin","weeks":null}}"""

            match validateSchema richSchemaNode (doc.RootElement.GetProperty "filter") with
            | Ok() -> ()
            | Error refusal -> failtestf "null on an optional member should read as absent; got %A" refusal
        }

        test "a wrong element type inside an array names its index" {
            let schema = ToolSchema.arrayOf (ToolSchema.enumOf [ "metric"; "imperial" ])
            use doc = JsonDocument.Parse """{"units":["metric",3]}"""

            match decodeArg<string list> doc.RootElement "units" schema with
            | Ok _ -> failtest "a non-string array element was accepted"
            | Error refusal -> Expect.equal refusal.Path "units[1]" "the refusal names the offending index"
        }

        test "a fractional value is refused against an integer member" {
            use doc = JsonDocument.Parse """{"filter":{"metric":"units","weeks":1.5}}"""

            match decodeArg<Filter> doc.RootElement "filter" richSchemaNode with
            | Ok _ -> failtest "a fractional value was accepted against an integer declaration"
            | Error refusal -> Expect.equal refusal.Path "filter.weeks" "names the member"
        }

        test "a missing argument is refused" {
            use doc = JsonDocument.Parse """{}"""

            match decodeArg<Filter> doc.RootElement "filter" richSchemaNode with
            | Ok _ -> failtest "a missing argument was accepted"
            | Error refusal -> Expect.equal refusal.Path "filter" "names the argument"
        }

        test "decodeOptionalArg returns None for an absent argument and still validates a present one" {
            use present = JsonDocument.Parse """{"filter":{"metric":"nope"}}"""
            use absent = JsonDocument.Parse """{}"""

            match decodeOptionalArg<Filter> absent.RootElement "filter" richSchemaNode with
            | Ok None -> ()
            | other -> failtestf "absent should be Ok None; got %A" other

            match decodeOptionalArg<Filter> present.RootElement "filter" richSchemaNode with
            | Error refusal ->
                Expect.equal refusal.Path "filter.metric" "a present optional argument is still validated"
            | Ok _ -> failtest "an optional argument that is present must still match its schema"
        }

        test "requireDecoded raises the ToolArgumentError the agent loop classifies as InvalidArguments" {
            use doc = JsonDocument.Parse """{"filter":{"metric":"furlongs"}}"""

            // The field is read rather than `Message`, so the assertion
            // is about what was raised and not about how F# renders it.
            Expect.throwsC
                (fun () -> requireDecoded<Filter> doc.RootElement "filter" richSchemaNode |> ignore)
                (fun ex ->
                    match ex with
                    | ToolArgumentError message ->
                        Expect.stringContains message "filter.metric" "the raised message carries the path"
                    | other -> failtestf "expected ToolArgumentError; got %s" (other.GetType().Name))
        }
    ]

// ─── The layout tools in the census ──────────────────────────────────
//
// Nine rich declarations join the census: each renders a JSON Schema the
// provider definition carries intact, the eight proposing tools take the page
// they edit and no save argument, and only the save declares a write. And a
// deployment that composes no layout tools — or composes them without a page
// store — registers exactly the tool list it registered before, byte for byte.

/// The composition fixture: an AI composition with or without the fact store
/// and the page store, over a provider factory and profile that answer nothing.
module LayoutCensus =

    let private factory =
        { new IAIProviderFactory with
            member _.Available = []
            member _.PlatformDescriptors = []
            member _.PlatformDescriptor = None
            member _.Resolve _ = async { return Error NoProviderConfigured }
            member _.TryResolveByLabel(_, _) = async { return Error NoProviderConfigured }
            member _.BuildPlatform(_, _, _) = None
        }

    let private profile =
        { new IProviderProfile with
            member _.Get _ = async { return None }
            member _.Set(_, _) = async { return Ok() }
            member _.Clear _ = async { return () }
            member _.ResolveEntry(_, _, _) = async { return None }
            member _.SetEntryHealth(_, _, _) = async { return Ok() }
        }

    /// An AI composition with or without the fact store and the page store.
    let aiApp (factStore: FeatureMode) (pageStore: bool) : ServerApp * AIOptions =
        let app = {
            ServerApp.empty with
                Config = {
                    ServerConfig.defaults with
                        Stores = {
                            ServerConfig.defaults.Stores with
                                FactStore = factStore
                        }
                }
        }

        (if pageStore then
             PageDocumentStoreCompose.withPageDocumentStore PageStoreOptions.defaults app
         else
             app),
        AIOptions.create factory profile

    /// Every provider definition the composed registry lists, as the text a
    /// provider receives, in order.
    let providerDefinitions ((app, ai): ServerApp * AIOptions) : string list =
        let services = ServiceCollection() :> IServiceCollection

        match ServerApp.serviceConfig (app |> withAI ai) with
        | Some configure -> configure services |> ignore
        | None -> failtest "composeAI registers its services"

        let registry =
            services
            |> Seq.pick (fun d ->
                match d.ImplementationInstance with
                | :? AIToolRegistry as r when d.ServiceType = typeof<AIToolRegistry> -> Some r
                | _ -> None)

        registry.GetAll()
        |> List.map (fun tool ->
            let def = toProviderDef tool.Definition
            def.Name + "\n" + def.Description + "\n" + def.InputSchema)

let private layoutCensusTests =
    testList "the layout tools" [

        test "nine definitions, each rendering a schema the provider definition carries intact" {
            Expect.equal
                (LayoutTools.all |> List.map LayoutTools.name)
                [
                    "layout_add_block"
                    "layout_remove_block"
                    "layout_move_block"
                    "layout_set_request"
                    "layout_retitle"
                    "layout_set_section"
                    "layout_set_default"
                    "layout_reset"
                    "layout_save"
                ]
                "the eight verbs and the save"

            for tool in LayoutTools.all do
                let def = LayoutTools.definition tool
                use doc = JsonDocument.Parse (toProviderDef def).InputSchema
                let properties = doc.RootElement.GetProperty "properties"

                let named = properties.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq

                Expect.equal
                    named
                    (def.Parameters |> List.map _.Name |> Set.ofList)
                    (sprintf "%s: every parameter" def.Name)

                for required in doc.RootElement.GetProperty("required").EnumerateArray() do
                    Expect.isTrue (named.Contains(required.GetString())) (sprintf "%s: required is declared" def.Name)

                Expect.equal def.Location ServerResident (sprintf "%s is server-resident" def.Name)

                match tool with
                | LayoutTool.Save ->
                    Expect.isTrue
                        (ToolEffectDeclaration.classes def.Effects
                         |> Set.contains ToolEffectClass.WriteState)
                        "the save declares its write"
                | _ ->
                    Expect.isTrue
                        (named.Contains "module" && named.Contains "page")
                        (sprintf "%s names its page" def.Name)

                    Expect.isFalse
                        (named.Contains "layer" && tool <> LayoutTool.Reset)
                        (sprintf "%s carries no save argument" def.Name)

                    Expect.isFalse
                        (ToolEffectDeclaration.classes def.Effects
                         |> Set.contains ToolEffectClass.WriteState)
                        (sprintf "%s writes nothing" def.Name)
        }

        test
            "a deployment composing no layout tools, or composing them without a page store, lists the same tools byte for byte" {
            let without =
                LayoutCensus.providerDefinitions (LayoutCensus.aiApp FeatureMode.Enabled false)

            let withoutPageStore =
                LayoutCensus.providerDefinitions (
                    LayoutCensus.aiApp FeatureMode.Enabled false
                    |> PresentationCompose.withLayoutTools
                )

            Expect.equal withoutPageStore without "no page store: the same list"

            let pageStoreOnly =
                LayoutCensus.providerDefinitions (LayoutCensus.aiApp FeatureMode.Enabled true)

            Expect.equal pageStoreOnly without "a page store alone adds no tool"

            let composed =
                LayoutCensus.providerDefinitions (
                    LayoutCensus.aiApp FeatureMode.Enabled true
                    |> PresentationCompose.withLayoutTools
                )

            Expect.equal (List.length composed) (List.length without + 9) "composed: nine more"
            Expect.equal (composed |> List.take (List.length without)) without "and the rest unchanged"
        }
    ]

// ─── Comparison offsets in the census ────────────────────────────────
//
// A deployment that offers comparison day offsets tells the model about them
// in render_chart's, layout_add_block's and layout_set_request's compareTo; one
// that offers none lists every tool exactly as it did, byte for byte.

let private offsetCensusTests =
    let composedAll () =
        LayoutCensus.aiApp FeatureMode.Enabled true
        |> PresentationCompose.withRenderTools
        |> PresentationCompose.withLayoutTools

    /// The compareTo enum values each composed tool's schema declares.
    let compareToValues (definitions: string list) : (string * string list) list =
        definitions
        |> List.choose (fun text ->
            let name = text.Substring(0, text.IndexOf '\n')
            use doc = JsonDocument.Parse(text.Substring(text.LastIndexOf '\n' + 1))

            let rec find (e: JsonElement) : JsonElement option =
                match e.ValueKind with
                | JsonValueKind.Object ->
                    match e.TryGetProperty "properties" with
                    | true, props ->
                        match props.TryGetProperty "compareTo" with
                        | true, c -> Some c
                        | _ -> props.EnumerateObject() |> Seq.tryPick (fun p -> find p.Value)
                    | _ -> None
                | _ -> None

            find doc.RootElement
            |> Option.map (fun c ->
                name, c.GetProperty("enum").EnumerateArray() |> Seq.map _.GetString() |> List.ofSeq))

    testList "comparison offsets" [
        test "a deployment offering no comparison offsets lists the same tools byte for byte" {
            let without = LayoutCensus.providerDefinitions (composedAll ())

            let offeringNone =
                LayoutCensus.providerDefinitions (composedAll () |> PresentationCompose.withComparisonOffsets [])

            Expect.equal offeringNone without "offering none changes nothing"

            Expect.equal
                (compareToValues without)
                [
                    "render_chart", [ "previousDelivery" ]
                    "layout_add_block", [ "previousDelivery" ]
                    "layout_set_request", [ "previousDelivery" ]
                ]
                "the delivery before is the one baseline offered"

            Expect.equal
                (RenderTools.definitionOffering [] RenderTool.Chart)
                (RenderTools.definition RenderTool.Chart)
                "the definition with no offsets is the definition"
        }

        test "offered offsets are listed as baselines, and every other tool is unchanged" {
            let without = LayoutCensus.providerDefinitions (composedAll ())

            let offered =
                LayoutCensus.providerDefinitions (
                    composedAll () |> PresentationCompose.withComparisonOffsets [ 7; 364 ]
                )

            Expect.equal (List.length offered) (List.length without) "no tool added"

            Expect.equal
                (compareToValues offered)
                [
                    "render_chart", [ "previousDelivery"; "daysBefore:7"; "daysBefore:364" ]
                    "layout_add_block", [ "previousDelivery"; "daysBefore:7"; "daysBefore:364" ]
                    "layout_set_request", [ "previousDelivery"; "daysBefore:7"; "daysBefore:364" ]
                ]
                "each offset is a baseline"

            let changed =
                List.zip without offered
                |> List.filter (fun (a, b) -> a <> b)
                |> List.map (fun (a, _) -> a.Substring(0, a.IndexOf '\n'))

            Expect.equal
                changed
                [ "render_chart"; "layout_add_block"; "layout_set_request" ]
                "only the three baselines move"
        }

        test "offering composes the render tools, and refuses an offset out of bounds or offered twice" {
            let offered =
                LayoutCensus.aiApp FeatureMode.Enabled false
                |> PresentationCompose.withComparisonOffsets [ 364 ]
                |> LayoutCensus.providerDefinitions

            Expect.equal
                (compareToValues offered)
                [ "render_chart", [ "previousDelivery"; "daysBefore:364" ] ]
                "the render tools are composed, offering the offset"

            for bad in [ [ 0 ]; [ 3661 ]; [ 7; 7 ] ] do
                Expect.throwsT<ArgumentException>
                    (fun () ->
                        LayoutCensus.aiApp FeatureMode.Enabled false
                        |> PresentationCompose.withComparisonOffsets bad
                        |> ignore)
                    (sprintf "%A is refused at composition" bad)

            let disabled = LayoutCensus.aiApp FeatureMode.Disabled false

            Expect.equal
                ((snd (disabled |> PresentationCompose.withComparisonOffsets [ 7 ])).AIAnsweringTools
                 |> List.map fst)
                ((snd disabled).AIAnsweringTools |> List.map fst)
                "without the fact store nothing changes"
        }
    ]

// ─── The period forms in the census ──────────────────────────────────
//
// Every composed tool whose schema takes a presentation period declares the
// one period schema, with the anchor a period may follow; the render tools
// also declare the delivery a following period is drawn at.

let private periodCensusTests =
    /// Each composed tool's period schemas, as (tool, the period's member
    /// names, its anchor's enum).
    let periods (definitions: string list) : (string * string list * string list) list =
        definitions
        |> List.collect (fun text ->
            let name = text.Substring(0, text.IndexOf '\n')
            use doc = JsonDocument.Parse(text.Substring(text.LastIndexOf '\n' + 1))

            let rec find (e: JsonElement) : (string list * string list) list =
                match e.ValueKind with
                | JsonValueKind.Object -> [
                    match e.TryGetProperty "properties" with
                    | true, props ->
                        for p in props.EnumerateObject() do
                            if p.Name = "period" then
                                let members =
                                    p.Value.GetProperty("properties").EnumerateObject()
                                    |> Seq.map _.Name
                                    |> List.ofSeq

                                let anchors =
                                    match p.Value.GetProperty("properties").TryGetProperty "anchor" with
                                    | true, a ->
                                        a.GetProperty("enum").EnumerateArray() |> Seq.map _.GetString() |> List.ofSeq
                                    | _ -> []

                                members, anchors
                            else
                                yield! find p.Value
                    | _ -> ()
                    match e.TryGetProperty "items" with
                    | true, items -> yield! find items
                    | _ -> ()
                  ]
                | _ -> []

            find doc.RootElement
            |> List.map (fun (members, anchors) -> name, members, anchors))

    testList "period forms" [
        test "every period a composed tool takes may follow the reader's delivery" {
            let definitions =
                LayoutCensus.aiApp FeatureMode.Enabled true
                |> PresentationCompose.withRenderTools
                |> PresentationCompose.withLayoutTools
                |> LayoutCensus.providerDefinitions

            let found = periods definitions

            Expect.equal
                (found |> List.map (fun (name, _, _) -> name) |> List.distinct)
                [
                    "render_chart"
                    "render_table"
                    "layout_add_block"
                    "layout_set_request"
                    "layout_set_default"
                ]
                "the tools that take a period"

            for name, members, anchors in found do
                Expect.equal
                    members
                    [ "day"; "anchor"; "rangeDays"; "from"; "to" ]
                    (sprintf "%s declares every period form" name)

                Expect.equal anchors [ PresentationRequest.DeliveryAnchor ] (sprintf "%s: the one anchor" name)
        }

        test "the render tools and every resolving layout tool name the delivery, optional" {
            let definitions = [
                yield! [ RenderTool.Chart; RenderTool.Table ] |> List.map RenderTools.definition
                yield!
                    LayoutTools.all
                    |> List.filter (fun tool -> tool <> LayoutTool.Save)
                    |> List.map LayoutTools.definition
            ]

            for def in definitions do
                match def.Parameters |> List.tryFind (fun p -> p.Name = RenderTools.DeliveryArgument) with
                | Some p -> Expect.isFalse p.Required (sprintf "%s: optional" def.Name)
                | None -> failtestf "%s declares no '%s'" def.Name RenderTools.DeliveryArgument

            Expect.isFalse
                ((LayoutTools.definition LayoutTool.Save).Parameters
                 |> List.exists (fun p -> p.Name = RenderTools.DeliveryArgument))
                "layout_save resolves nothing, so takes none"
        }
    ]

/// Every built-in tool runs on its typed executor over a declared schema: one
/// case per tool, each sending an empty argument object and reading the fault
/// that names the first required argument's path.
let private builtInSchemaTests =
    testList "every built-in tool decodes a declared schema" [
        for tool in PlatformAITools.builtIn @ NarrativeTools.builtInTools do
            let def = tool.Definition

            testCase def.Name
            <| fun () ->
                let execute =
                    tool.ExecuteTyped
                    |> Option.defaultWith (fun () -> failtest "a built-in tool carries its typed executor")

                match def.Parameters |> List.tryFind _.Required with
                | None ->
                    Expect.isTrue
                        (def.Parameters |> List.forall (fun p -> not p.Required))
                        "a tool with no required argument declares none"
                | Some required ->
                    let ctx = Microsoft.AspNetCore.Http.DefaultHttpContext()
                    ctx.RequestServices <- ServiceCollection().BuildServiceProvider()

                    let args =
                        match ToolArgs.parse "{}" with
                        | Ok args -> args
                        | Error e -> failtest e

                    let outcome = execute (ToolContext.ofRequest ctx) args |> Async.RunSynchronously

                    match outcome with
                    | ToolOutcome.Faulted(ToolFault.InvalidArguments(name, detail)) ->
                        Expect.equal name def.Name "the fault names the tool"
                        Expect.stringContains detail $"argument '{required.Name}'" "and the argument's path"
                    | other -> failtest $"a missing required argument is an argument fault, not {other}"
    ]

let tests =
    testList "Phase 508 rich AI tool parameter schemas" [
        builtInSchemaTests
        flatUnchangedTests
        rendererTests
        escapingTests
        malformedTests
        decodeTests
        layoutCensusTests
        offsetCensusTests
        periodCensusTests
    ]