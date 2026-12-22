// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Support.CompositionProfileDocument

open System
open System.IO
open System.Reflection
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Expecto
open FSharp.Reflection

// Readers over forge's composition profile (`spec/`): the artefacts, their JSON
// and markdown, the vectors, and the resolution of a surface-binding target to
// the type and member it names. The profile's own gate reads them in the
// Platform pack; a companion family's pack links this file to hold the part of
// the profile its own companion answers.

let specDir =
    lazy
        (let start = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)

         let rec up (dir: DirectoryInfo) =
             if isNull dir then
                 failwithf "no spec/registry.json above %s" start
             elif File.Exists(Path.Combine(dir.FullName, "spec", "registry.json")) then
                 Path.Combine(dir.FullName, "spec")
             else
                 up dir.Parent

         up (DirectoryInfo start))

let readJson (path: string) =
    JsonDocument.Parse(File.ReadAllText path).RootElement

let prop (name: string) (e: JsonElement) : JsonElement option =
    match e.ValueKind with
    | JsonValueKind.Object ->
        match e.TryGetProperty name with
        | true, v -> Some v
        | _ -> None
    | _ -> None

let str (name: string) (e: JsonElement) =
    prop name e
    |> Option.filter (fun v -> v.ValueKind = JsonValueKind.String)
    |> Option.map _.GetString()

let strings (e: JsonElement option) : string list =
    match e with
    | Some v when v.ValueKind = JsonValueKind.Array -> [ for x in v.EnumerateArray() -> x.GetString() ]
    | _ -> []

let members (e: JsonElement option) : (string * JsonElement) list =
    match e with
    | Some v when v.ValueKind = JsonValueKind.Object -> [ for p in v.EnumerateObject() -> p.Name, p.Value ]
    | _ -> []

let onlyIn (a: string seq) (b: string seq) =
    Set.difference (Set.ofSeq a) (Set.ofSeq b) |> Set.toList

let both what (left: string, a: string seq) (right: string, b: string seq) = [
    for x in onlyIn a b -> sprintf "%s: %s lists %s, %s does not" what left x right
    for x in onlyIn b a -> sprintf "%s: %s lists %s, %s does not" what right x left
]

/// The artefacts the checks read, loaded once.
type Profile = {
    Document: string
    Registry: JsonElement
    Manifest: JsonElement
    Binding: JsonElement
    Dir: string
}

let load () = {
    Document = File.ReadAllText(Path.Combine(specDir.Value, "composition-profile.md")).Replace("\r\n", "\n")
    Registry = readJson (Path.Combine(specDir.Value, "registry.json"))
    Manifest = readJson (Path.Combine(specDir.Value, "fixtures", "manifest.json"))
    Binding = readJson (Path.Combine(specDir.Value, "surface-binding.json"))
    Dir = specDir.Value
}

let tokensOf (p: Profile) (slot: string) =
    p.Registry |> prop "tokens" |> Option.bind (prop slot)

/// The text after `heading` up to the next heading of level 2 to 4.
let sectionOf (doc: string) (heading: string) : string option =
    let start = doc.IndexOf(heading, StringComparison.Ordinal)

    if start < 0 then
        None
    else
        let rest = doc.Substring(start + heading.Length)
        let next = Regex.Match(rest, @"\n#{2,4} ")
        Some(if next.Success then rest.Substring(0, next.Index) else rest)

/// The `name` of each object in a registry member list, in order.
let memberNames (e: JsonElement option) : string list =
    match e with
    | Some v when v.ValueKind = JsonValueKind.Array -> [
        for x in v.EnumerateArray() -> str "name" x |> Option.defaultValue "?"
      ]
    | _ -> []

let vectorEntries (p: Profile) =
    p.Manifest
    |> prop "vectors"
    |> Option.map _.EnumerateArray()
    |> Option.map List.ofSeq
    |> Option.defaultValue []

let positiveAtMost (digits: string) (max: int64) =
    Regex.IsMatch(digits, "^[1-9][0-9]*$")
    && digits.Length <= (string max).Length
    && Decimal.Parse digits <= decimal max

/// Whether `value` is admissible on a registered key held to `entry`'s grammar.
let admits (grammars: JsonElement option) (entry: JsonElement) (value: string) =
    let g name = grammars |> Option.bind (prop name)

    match str "grammar" entry with
    | Some "enum" -> strings (prop "values" entry) |> List.contains value
    | Some "retention" ->
        let r = g "retention"

        (r |> Option.bind (prop "literals") |> strings |> List.contains value)
        || (match r |> Option.bind (prop "parameterised") with
            | Some forms ->
                forms.EnumerateArray()
                |> Seq.exists (fun f ->
                    let prefix = str "prefix" f |> Option.defaultValue ""
                    let suffix = str "suffix" f |> Option.defaultValue ""

                    value.Length > prefix.Length + suffix.Length
                    && value.StartsWith(prefix, StringComparison.Ordinal)
                    && value.EndsWith(suffix, StringComparison.Ordinal)
                    && positiveAtMost
                        (value.Substring(prefix.Length, value.Length - prefix.Length - suffix.Length))
                        (f.GetProperty("max").GetInt64()))
            | None -> false)
    | Some "boolean" -> g "boolean" |> Option.bind (prop "literals") |> strings |> List.contains value
    | Some "origin" ->
        let o = g "origin"
        let m = Regex.Match(value, @"^([a-z]+)://([a-z0-9.-]+)(?::([0-9]+))?$")
        let schemes = o |> Option.bind (prop "schemes") |> strings

        if not m.Success || not (List.contains m.Groups[1].Value schemes) then
            false
        else
            let host = m.Groups[2].Value

            let labelOk (l: string) =
                Regex.IsMatch(l, "^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")

            let defaultPort =
                o
                |> Option.bind (prop "defaultPorts")
                |> Option.bind (prop m.Groups[1].Value)
                |> Option.map _.GetInt32()

            host.Length <= 253
            && host.Split('.') |> Array.forall labelOk
            && (not m.Groups[3].Success
                || (positiveAtMost m.Groups[3].Value 65535L
                    && Some(int m.Groups[3].Value) <> defaultPort))
    | _ -> false

let nodesOfKind (kind: string) (doc: JsonElement) : JsonElement list =
    let rec walk (n: JsonElement) = [
        if str "kind" n = Some kind then
            n

        match prop "children" n with
        | Some children when children.ValueKind = JsonValueKind.Array ->
            for child in children.EnumerateArray() do
                yield! walk child
        | _ -> ()
    ]

    walk doc

let vectorEnvironment (entry: JsonElement) : Map<string, string> option =
    prop "environment" entry
    |> Option.map (fun e -> members (Some e) |> List.map (fun (k, v) -> k, v.GetString()) |> Map.ofList)

let elements (name: string) (n: JsonElement) : JsonElement list =
    match prop name n with
    | Some a when a.ValueKind = JsonValueKind.Array -> List.ofSeq (a.EnumerateArray())
    | _ -> []

let readVector (p: Profile) (file: string) =
    readJson (Path.Combine(p.Dir, "fixtures", file))

let clrName (t: Type) = t.FullName.Replace('+', '.')

/// The type a binding names, or the module F# compiles beside it under the same name; the type itself
/// wins, so a union with a companion module resolves to the union.
let resolveType (assembly: string) (typeName: string) : Result<Type, string> =
    try
        let types = Assembly.Load(AssemblyName assembly).GetTypes()

        match
            types
            |> Array.tryFind (fun t -> clrName t = typeName)
            |> Option.orElse (types |> Array.tryFind (fun t -> clrName t = typeName + "Module"))
        with
        | Some t -> Ok t
        | None -> Error(sprintf "%s has no type %s" assembly typeName)
    with ex ->
        Error(sprintf "assembly %s does not load: %s" assembly ex.Message)

let resolveBoundTarget (what: string) (e: JsonElement) = [
    match str "assembly" e, str "type" e with
    | Some asm, Some typeName ->
        match resolveType asm typeName with
        | Error msg -> sprintf "%s: %s" what msg
        | Ok t ->
            match str "member" e with
            | Some m when
                t.GetMembers(BindingFlags.Public ||| BindingFlags.Static ||| BindingFlags.Instance)
                |> Array.exists (fun x -> x.Name = m)
                |> not
                ->
                sprintf "%s: %s has no public member %s" what typeName m
            | _ -> ()
    | _ -> sprintf "%s: the binding names no assembly or type" what
]

/// The assemblies a companion family ships and the profile binds a builder in.
/// The core pack references none of them, so each family's own pack resolves its
/// targets, through `companionTargetFindings`.
let companionAssemblies =
    set [ "ToolUp.FactStores.Postgres"; "ToolUp.KnowledgeStores.Postgres" ]

/// Whether a binding's target is one a companion family's own pack resolves.
let heldByCompanion (e: JsonElement) =
    str "assembly" e |> Option.exists companionAssemblies.Contains

let resolveTarget (what: string) (e: JsonElement) =
    if heldByCompanion e then [] else resolveBoundTarget what e

/// Every target of the surface binding that names `assembly`, with where it is.
let targetsIn (assembly: string) (p: Profile) : (string * JsonElement) list =
    let rec walk (path: string) (e: JsonElement) = [
        match e.ValueKind with
        | JsonValueKind.Object ->
            if str "assembly" e = Some assembly then
                path, e

            for child in e.EnumerateObject() do
                yield! walk (path + "." + child.Name) child.Value
        | JsonValueKind.Array ->
            for child in e.EnumerateArray() do
                yield! walk path child
        | _ -> ()
    ]

    walk "surface-binding" p.Binding

/// Each compose step a node kind's binding names is one the kind's §P3 section (`### <section> `<kind>``)
/// states it reduces to, and a step that says which profile version brought it names one no later than
/// the registry's.
let composeStepFindings (p: Profile) (kind: string) (section: string) (steps: JsonElement option) = [
    let text =
        sectionOf p.Document (sprintf "### %s `%s`" section kind)
        |> Option.defaultValue ""

    let registryVersion =
        str "profileVersion" p.Registry
        |> Option.map System.Version.Parse
        |> Option.defaultValue (System.Version())

    match steps with
    | Some steps when steps.ValueKind = JsonValueKind.Array ->
        for step in steps.EnumerateArray() do
            let typeName = str "type" step |> Option.defaultValue "?"
            let shortName = typeName.Substring(typeName.LastIndexOf '.' + 1)
            let name = sprintf "%s.%s" shortName (str "member" step |> Option.defaultValue "?")

            if not (text.Contains(sprintf "`%s`" name, StringComparison.Ordinal)) then
                sprintf "%s compose step %s: %s does not name it among what the kind reduces to" kind name section

            match str "since" step with
            | None -> ()
            | Some since ->
                let m = Regex.Match(since, @"^profile (\d+\.\d+);")

                if not m.Success then
                    sprintf "%s compose step %s: since names no profile version: %s" kind name since
                elif System.Version.Parse m.Groups[1].Value > registryVersion then
                    sprintf "%s compose step %s: since names a profile version past the registry's" kind name
    | _ -> ()
]

/// The environment profile's data, `spec/environment-profile.json`.
let environmentData (p: Profile) =
    readJson (Path.Combine(p.Dir, "environment-profile.json"))

let entries (name: string) (data: JsonElement) =
    prop name data
    |> Option.map (_.EnumerateArray() >> List.ofSeq)
    |> Option.defaultValue []

/// Whether a selector of §P9.1 is selected by a composition. A model-provider selection that declares a self-hosted
/// model selects none.
let selects (doc: JsonElement) (selector: string) =
    match selector.Split(':', 2) with
    | [| "slot"; token |] ->
        nodesOfKind "companionSelection" doc
        |> List.exists (fun n ->
            str "slot" n = Some token
            && not (
                token = "aiProvider"
                && elements "children" n
                   |> List.exists (fun c -> str "kind" c = Some "selfHostedModel")
            ))
    | [| "knob"; setting |] ->
        match setting.Split('=', 2) with
        | [| key; value |] ->
            nodesOfKind "configKnob" doc
            |> List.exists (fun n -> str "key" n = Some key && str "value" n = Some value)
        | _ -> false
    | _ -> false

let expectNone (findings: string list) =
    if not findings.IsEmpty then
        failtestf "%d disagreement(s):\n  %s" findings.Length (String.concat "\n  " findings)

let isKind (kind: string) (n: JsonElement) = str "kind" n = Some kind

/// The string elements of an array member, and whether every element is one.
let stringElements (name: string) (n: JsonElement) : string list * bool =
    let items = elements name n

    let texts =
        items
        |> List.filter (fun x -> x.ValueKind = JsonValueKind.String)
        |> List.map _.GetString()

    texts, texts.Length = items.Length

let sha256Hex (bytes: byte array) =
    Convert.ToHexString(SHA256.HashData bytes).ToLowerInvariant()

/// A trusted key's fingerprint, as §P3.28 states it: `sha256:` and the 64 lowercase hexadecimal digits of the digest.
let fingerprint = Regex(@"\Asha256:[0-9a-f]{64}\z")

/// The kinds of the demands a composition selects (§P9.1, §P9.3): each `demands` entry one of whose selectors it
/// selects.
let selectedDemands (data: JsonElement) (doc: JsonElement) : string list =
    entries "demands" data
    |> List.filter (fun d -> strings (prop "when" d) |> List.exists (selects doc))
    |> List.choose (str "kind")