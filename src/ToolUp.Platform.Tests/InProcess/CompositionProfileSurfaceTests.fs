module ToolUp.Platform.Tests.InProcess.CompositionProfileSurfaceTests

open System
open System.IO
open System.Reflection
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Expecto
open FSharp.Reflection
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Compose

// ─── forge's composition profile, held to its renderings and to forge ─
//
// `spec/` publishes forge's composition profile (`server-app-host`, a
// vocabulary profile of the App-composition wire specification,
// https://github.com/Fuaran-Build/fuaran-app-composition-specification):
// the document, its registry, its vectors, and `surface-binding.json`,
// which says what each registered token reduces to in forge. This pack is
// the profile's §P7 gate. Every check is a pure function returning the
// disagreements it found, so the self-test at the bottom can plant a
// mismatch and watch each one go red.
//
// What it holds together:
//   1. the fixtures and their recorded digests, and the profile version
//      across the document, the registry, the manifest and the binding;
//   2. the document's tables against the registry, in both directions,
//      each node kind's member table in the registry's order, and every
//      member's type and presence in §P3.0's closed grammar, which every
//      vector's members are held to;
//   3. the registered setting grammars against the vectors that must
//      admit, or refuse, a setting value, and the content a vector
//      declares against the files it carries under its contentRoot, and
//      a principal's user, a narrative's template, a subscription's
//      digest, a stored page, a knowledge collection, an answer gate, a
//      composition's declared forecasts, a unit an assistant opens from
//      anywhere and a narrative learning loop against the rules (and the
//      environment, and the templates, and forge's own declaration) that
//      refuse them;
//   4. §P8's facet declaration against the core's facet-family vectors for
//      this profile, pinned by digest in `spec/fixtures/core/`;
//   5. base-token ownership: the registry's root bases are distinct, and a
//      core vector refused because its root's vocabulary resolves nowhere
//      does not name one of them;
//   6. the registry against forge's reflected composable surface, through
//      the binding: every registered token reduces to something forge has,
//      and every reflected slot, setting and setting value is registered
//      or named as deliberately unregistered;
//   7. the environment profile (§P9) against its data, the data against
//      the configuration keys the host reads and the values it refuses at
//      start, its checks against the flags the host declares, and its
//      selectors against the vectors that do and do not select them.

let private specDir =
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

let private readJson (path: string) =
    JsonDocument.Parse(File.ReadAllText path).RootElement

let private prop (name: string) (e: JsonElement) : JsonElement option =
    match e.ValueKind with
    | JsonValueKind.Object ->
        match e.TryGetProperty name with
        | true, v -> Some v
        | _ -> None
    | _ -> None

let private str (name: string) (e: JsonElement) =
    prop name e
    |> Option.filter (fun v -> v.ValueKind = JsonValueKind.String)
    |> Option.map _.GetString()

let private strings (e: JsonElement option) : string list =
    match e with
    | Some v when v.ValueKind = JsonValueKind.Array -> [ for x in v.EnumerateArray() -> x.GetString() ]
    | _ -> []

let private members (e: JsonElement option) : (string * JsonElement) list =
    match e with
    | Some v when v.ValueKind = JsonValueKind.Object -> [ for p in v.EnumerateObject() -> p.Name, p.Value ]
    | _ -> []

let private sha256Hex (bytes: byte array) =
    Convert.ToHexString(SHA256.HashData bytes).ToLowerInvariant()

let private onlyIn (a: string seq) (b: string seq) =
    Set.difference (Set.ofSeq a) (Set.ofSeq b) |> Set.toList

let private both what (left: string, a: string seq) (right: string, b: string seq) = [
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

let private load () = {
    Document = File.ReadAllText(Path.Combine(specDir.Value, "composition-profile.md")).Replace("\r\n", "\n")
    Registry = readJson (Path.Combine(specDir.Value, "registry.json"))
    Manifest = readJson (Path.Combine(specDir.Value, "fixtures", "manifest.json"))
    Binding = readJson (Path.Combine(specDir.Value, "surface-binding.json"))
    Dir = specDir.Value
}

let private tokensOf (p: Profile) (slot: string) =
    p.Registry |> prop "tokens" |> Option.bind (prop slot)

// ── markdown readers ──────────────────────────────────────────────────

/// The text after `heading` up to the next heading of level 2 to 4.
let private sectionOf (doc: string) (heading: string) : string option =
    let start = doc.IndexOf(heading, StringComparison.Ordinal)

    if start < 0 then
        None
    else
        let rest = doc.Substring(start + heading.Length)
        let next = Regex.Match(rest, @"\n#{2,4} ")
        Some(if next.Success then rest.Substring(0, next.Index) else rest)

let private firstColumnTokens (section: string) = [
    for m in Regex.Matches(section, @"(?m)^\|\s*`([^`]+)`\s*\|") -> m.Groups[1].Value
]

/// The first-column tokens of the section's FIRST table only, in order.
let private firstTableTokens (section: string) =
    section.Split('\n')
    |> Array.skipWhile (fun l -> not (l.StartsWith "|"))
    |> Array.takeWhile _.StartsWith("|")
    |> String.concat "\n"
    |> firstColumnTokens

/// The `name` of each object in a registry member list, in order.
let private memberNames (e: JsonElement option) : string list =
    match e with
    | Some v when v.ValueKind = JsonValueKind.Array -> [
        for x in v.EnumerateArray() -> str "name" x |> Option.defaultValue "?"
      ]
    | _ -> []

// ── 1. fixtures, digests and versions ─────────────────────────────────

let private vectorEntries (p: Profile) =
    p.Manifest
    |> prop "vectors"
    |> Option.map _.EnumerateArray()
    |> Option.map List.ofSeq
    |> Option.defaultValue []

let private coreEntries (p: Profile) =
    p.Manifest
    |> prop "core"
    |> Option.bind (prop "vectors")
    |> Option.map (_.EnumerateArray() >> List.ofSeq)
    |> Option.defaultValue []

let fixtureFindings (p: Profile) : string list = [
    let fixtures = Path.Combine(p.Dir, "fixtures")
    let entries = vectorEntries p

    if entries.IsEmpty then
        "the manifest lists no profile vectors"

    let ids = entries |> List.choose (str "id")

    for id in ids |> List.countBy id |> List.filter (snd >> (<) 1) |> List.map fst do
        sprintf "vector id %s is listed twice" id

    for e in entries @ coreEntries p do
        let id = str "id" e |> Option.defaultValue "?"

        match str "file" e, str "sha256" e with
        | Some file, Some digest ->
            let path = Path.Combine(fixtures, file)

            if not (File.Exists path) then
                sprintf "%s: %s is missing" id file
            else
                let actual = sha256Hex (File.ReadAllBytes path)

                if actual <> digest then
                    sprintf "%s: %s hashes to %s, the manifest records %s" id file actual digest
        | _ -> sprintf "%s: the entry names no file or no digest" id

    for e in entries do
        let id = str "id" e |> Option.defaultValue "?"

        for key, expected in
            [
                "family", "profile-server-app-host"
                "profile", "server-app-host"
                "home", "server-app-host"
            ] do
            if str key e <> Some expected then
                sprintf "%s: %s is %A, not %s" id key (str key e) expected

    let listed = entries |> List.choose (str "file") |> Set.ofList

    for file in Directory.GetFiles(Path.Combine(fixtures, "profile-server-app-host"), "*.json") do
        let rel = "profile-server-app-host/" + Path.GetFileName file

        if not (listed.Contains rel) then
            sprintf "%s is in the fixture folder and the manifest does not list it" rel

    let commit = p.Manifest |> prop "core" |> Option.bind (str "commit")

    match commit with
    | Some c when Regex.IsMatch(c, "^[0-9a-f]{40}$") -> ()
    | other -> sprintf "the core pin names no full commit (%A)" other

    // The profile version, in every rendering.
    let header = Regex.Match(p.Document, @"\*\*Profile version ([0-9.]+)\.\*\*")

    let table =
        Regex.Match(p.Document, @"\|\s*Profile version\s*\|\s*([0-9][^|]*?)\s*\|")

    let renderings = [
        "the document's header", (if header.Success then Some header.Groups[1].Value else None)
        "the document's §P1 table", (if table.Success then Some table.Groups[1].Value else None)
        "the registry", str "profileVersion" p.Registry
        "the fixture manifest", str "profileVersion" p.Manifest
        "the surface binding", str "profileVersion" p.Binding
    ]

    match renderings |> List.choose snd |> List.distinct with
    | [ _ ] when renderings |> List.forall (snd >> Option.isSome) -> ()
    | _ -> sprintf "the profile version disagrees across its renderings: %A" renderings
]

// ── 2. the document against the registry ─────────────────────────────

/// The registry's shape for each object a forecasts node holds, by the name §P3.23 and the binding give it.
let private forecastShape =
    function
    | "declaration" -> "forecasts.declarations"
    | "rounding" -> "forecasts.declarations.rounding"
    | "format" -> "forecasts.declarations.format"
    | "calendar" -> "forecasts.calendar"
    | other -> other

let private tokenSections = [
    "§P2.1 `appRoot.base`", "appRoot.base"
    "§P2.2 `appRoot.layers` element", "appRoot.layers"
    "§P2.3 `companionSelection.slot`", "companionSelection.slot"
    "§P2.4 `moduleRef.view`", "moduleRef.view"
    "§P2.6 `moduleRef.factTables` grain element", "moduleRef.factTables.grain"
    "§P2.7 `pageRef.audience` and `knowledgeCollection.audience`", "pageRef.audience"
    "§P2.7 `pageRef.audience` and `knowledgeCollection.audience`", "knowledgeCollection.audience"
    "§P2.9 `groundedNarrative.surface`", "groundedNarrative.surface"
    "§P2.10 `aiFunding.policy`", "aiFunding.policy"
    "§P2.11 `pageRef.captures` value", "pageRef.captures"
    "§P2.12 `referenceData.columns` type", "referenceData.columns.type"
    "§P2.13 `moduleRef.entities` field `level`", "moduleRef.entities.fields.level"
    "§P2.14 `moduleRef.aiExposure`", "moduleRef.aiExposure"
    "§P2.15 `dataDelivery.mode`", "dataDelivery.mode"
    "§P2.16 `moduleRef.disclosurePolicies` `mode`", "moduleRef.disclosurePolicies.mode"
    "§P2.17 `moduleRef.disclosurePolicies` `permitSurfaces` (element)", "moduleRef.disclosurePolicies.permitSurfaces"
    "§P2.18 `reportTemplate.format` and `standingSubscription.format`", "reportTemplate.format"
    "§P2.18 `reportTemplate.format` and `standingSubscription.format`", "standingSubscription.format"
    "§P2.19 `reportTemplate.placeholders` `kind`", "reportTemplate.placeholders.kind"
    "§P2.20 `reportTemplate.placeholders` `columns` `kind`", "reportTemplate.placeholders.columns.kind"
    "§P2.21 `factBrowse.mount`", "factBrowse.mount"
    "§P2.22 `pageRef.content` and `layoutRef.content` `mode`", "pageRef.content.mode"
    "§P2.22 `pageRef.content` and `layoutRef.content` `mode`", "layoutRef.content.mode"
    "§P2.23 `clientShell.browserHistory`", "clientShell.browserHistory"
    "§P2.26 `clientShell.adminArea`", "clientShell.adminArea"
    "§P2.27 `knowledgeCollection.sources.kind`", "knowledgeCollection.sources.kind"
    "§P2.24 `datasetModel.measures.aggregate`", "datasetModel.measures.aggregate"
    "§P2.25 `datasetModel.views.parameters.type`", "datasetModel.views.parameters.type"
    "§P2.28 `answerGate.mode`", "answerGate.mode"
    "§P2.8.1 A column's `shape`", "moduleRef.factTables.definition.columns.shape"
    "§P2.8.2 A definition's `historyMode`", "moduleRef.factTables.definition.historyMode"
    "§P2.8.3 A disclosure's `class`", "moduleRef.factTables.definition.disclosure.class"
    "§P2.8.3 A disclosure's `class`", "moduleRef.entities.disclosure.class"
    "§P2.8.4 A definition's `requirement`", "moduleRef.factTables.definition.requirement"
    "§P2.8.5 A metric definition's `direction`", "moduleRef.metricDefinitions.direction"
    "§P2.8.6 A staleness object's `policy`", "moduleRef.metricDefinitions.staleness.policy"
    "§P2.8.7 A metric definition's `recomputePolicy`", "moduleRef.metricDefinitions.recomputePolicy"
    "§P2.8.8 A roll-up object's `kind`", "moduleRef.metricDefinitions.rollUp.kind"
    "§P2.29.1 A declaration's `method`", "forecasts.declarations.method"
    "§P2.29.2 A declaration's `period` and a calendar's `period`", "forecasts.declarations.period"
    "§P2.29.2 A declaration's `period` and a calendar's `period`", "forecasts.calendar.period"
    "§P2.29.3 A declaration's `errorMeasure`", "forecasts.declarations.errorMeasure"
    "§P2.29.4 A rounding object's `mode`", "forecasts.declarations.rounding.mode"
    "§P2.29.5 A format object's `kind`", "forecasts.declarations.format.kind"
    "§P2.29.6 A format object's `scale`", "forecasts.declarations.format.scale"
    "§P2.30 `declassificationRoutine.operation`", "declassificationRoutine.operation"
    "§P2.31 `declassificationRoutine.budget.epoch`", "declassificationRoutine.budget.epoch"
    "§P2.32 `declassificationRoutine.budget.withholdCharge`", "declassificationRoutine.budget.withholdCharge"
    "§P2.33 `modelledFacts.backend`", "modelledFacts.backend"
    "§P2.34 `groundedNarrative.pages.form`", "groundedNarrative.pages.form"
    "§P2.35 `signedStart.profile`", "signedStart.profile"
    "§P2.36 `signedStart.lowestLevel`", "signedStart.lowestLevel"
    "§P2.37 `selfHostedModel.abilities` element", "selfHostedModel.abilities"
]

let documentFindings (p: Profile) : string list = [
    let doc = p.Document

    // Every closed slot the registry declares has a section here, and the
    // other way round: a slot the list above forgot is a slot nobody checks.
    let registered =
        members (p.Registry |> prop "tokens")
        |> List.filter (fun (_, v) -> str "closure" v = Some "closed")
        |> List.map fst

    yield! both "closed slots" ("the registry", registered) ("this check", tokenSections |> List.map snd)

    for heading, slot in tokenSections do
        match sectionOf doc heading, tokensOf p slot with
        | None, _ -> sprintf "the document has no section %s, which the registry's %s renders" heading slot
        | _, None -> sprintf "the registry has no slot %s" slot
        | Some section, Some reg ->
            let inDoc = firstColumnTokens section
            let inReg = strings (prop "tokens" reg)

            if inDoc.IsEmpty then
                sprintf "%s: no token could be read out of %s, the table shape changed" slot heading

            if inReg.IsEmpty then
                sprintf "%s: the registry declares an empty closed vocabulary" slot

            yield! both slot ("the document", inDoc) ("the registry", inReg)

    // The cases that take an argument, marked REQUIRED in the document.
    for heading, slot in
        [
            "§P2.8.3 A disclosure's `class`", "moduleRef.factTables.definition.disclosure.class"
            "§P2.8.3 A disclosure's `class`", "moduleRef.entities.disclosure.class"
            "§P2.8.6 A staleness object's `policy`", "moduleRef.metricDefinitions.staleness.policy"
            "§P2.8.8 A roll-up object's `kind`", "moduleRef.metricDefinitions.rollUp.kind"
        ] do
        let section = sectionOf doc heading |> Option.defaultValue ""

        let inDoc = [
            for m in Regex.Matches(section, @"(?m)^\|\s*`([^`]+)`\s*\|[^|]*\|\s*REQUIRED\s*\|") -> m.Groups[1].Value
        ]

        if inDoc.IsEmpty then
            sprintf "%s: no argument-taking case could be read out of %s" slot heading

        yield!
            both
                (slot + " takes an argument")
                ("the document", inDoc)
                ("the registry", tokensOf p slot |> Option.bind (prop "takesArgument") |> strings)

    // Citation-bearing view tokens.
    let viewSection =
        sectionOf doc "### §P2.4 `moduleRef.view`" |> Option.defaultValue ""

    yield!
        both
            "citation-bearing"
            ("§P2.4",
             [
                 for m in Regex.Matches(viewSection, @"(?m)^\|\s*`([^`]+)`\s*\|\s*\*\*Yes\*\*\s*\|") ->
                     m.Groups[1].Value
             ])
            ("the registry", tokensOf p "moduleRef.view" |> Option.bind (prop "citationBearing") |> strings)

    // §P2.5 — the registered settings, their grammars and the grammars' definitions.
    let knob = tokensOf p "configKnob.key"
    let registeredKnobs = knob |> Option.bind (prop "registered") |> members
    let grammars = knob |> Option.bind (prop "valueGrammars")

    match sectionOf doc "### §P2.5 `configKnob.key` — **open**" with
    | None -> "the document has no §P2.5 section"
    | Some section ->
        let rows =
            Regex.Matches(section, @"(?m)^\|\s*`([^`]+)`\s*\|\s*`([^`]+)`\s*\|\s*(.+?)\s*\|\s*$")
            |> Seq.map (fun m -> m.Groups[1].Value, (m.Groups[2].Value, m.Groups[3].Value))
            |> Map.ofSeq

        if rows.IsEmpty then
            "configKnob.key: no registered key could be read out of §P2.5's table"

        yield! both "configKnob.key" ("§P2.5", rows.Keys) ("the registry", registeredKnobs |> List.map fst)

        for key, entry in registeredKnobs do
            match rows.TryFind key with
            | None -> ()
            | Some(grammar, cell) ->
                if str "grammar" entry <> Some grammar then
                    sprintf
                        "configKnob.key %s: §P2.5 holds it to %s, the registry to %A"
                        key
                        grammar
                        (str "grammar" entry)

                let cellValues = [ for m in Regex.Matches(cell, "`([^`]+)`") -> m.Groups[1].Value ]

                if grammar = "enum" then
                    yield!
                        both
                            ("configKnob.key " + key)
                            ("§P2.5", cellValues)
                            ("the registry", strings (prop "values" entry))
                elif not cellValues.IsEmpty then
                    sprintf "configKnob.key %s: §P2.5 lists values for a %s key, whose grammar defines them" key grammar

    let grammarHeadings = [
        for m in Regex.Matches(doc, @"(?m)^#### §P2\.5\.\d+ `([^`]+)`\s*$") -> m.Groups[1].Value
    ]

    yield! both "value grammars" ("§P2.5", grammarHeadings) ("the registry", members grammars |> List.map fst)

    let grammarSection name =
        let m = Regex.Match(doc, @"(?m)^#### §P2\.5\.\d+ `" + Regex.Escape name + "`\s*$")

        if m.Success then
            sectionOf doc m.Value |> Option.defaultValue ""
        else
            ""

    let retention = grammars |> Option.bind (prop "retention")

    let retentionRows = [
        for m in Regex.Matches(grammarSection "retention", @"(?m)^\|\s*`([^`]+)`\s*\|\s*([^|]*?)\s*\|") ->
            m.Groups[1].Value, m.Groups[2].Value
    ]

    if retentionRows.IsEmpty then
        "retention: no form could be read out of §P2.5.2"

    yield!
        both
            "retention literal forms"
            ("§P2.5.2",
             retentionRows
             |> List.filter (fun (f, _) -> not (f.Contains "<n>"))
             |> List.map fst)
            ("the registry", retention |> Option.bind (prop "literals") |> strings)

    yield!
        both
            "retention bounded forms"
            ("§P2.5.2",
             retentionRows
             |> List.filter (fun (f, _) -> f.Contains "<n>")
             |> List.map (fun (f, bound) -> sprintf "%s at most %s" f bound))
            ("the registry",
             retention
             |> Option.bind (prop "parameterised")
             |> Option.map (fun a -> [
                 for f in a.EnumerateArray() ->
                     sprintf
                         "%s<n>%s at most %d"
                         (str "prefix" f |> Option.defaultValue "")
                         (str "suffix" f |> Option.defaultValue "")
                         (f.GetProperty("max").GetInt64())
             ])
             |> Option.defaultValue [])

    yield!
        both
            "boolean literals"
            ("§P2.5.3", firstColumnTokens (grammarSection "boolean"))
            ("the registry",
             grammars
             |> Option.bind (prop "boolean")
             |> Option.bind (prop "literals")
             |> strings)

    let origin = grammars |> Option.bind (prop "origin")

    yield!
        both
            "origin schemes and default ports"
            ("§P2.5.4",
             [
                 for m in Regex.Matches(grammarSection "origin", @"(?m)^\|\s*`([^`]+)`\s*\|\s*([0-9]+)\s*\|") ->
                     m.Groups[1].Value + ":" + m.Groups[2].Value
             ])
            ("the registry",
             [
                 for s in origin |> Option.bind (prop "schemes") |> strings ->
                     let port =
                         origin
                         |> Option.bind (prop "defaultPorts")
                         |> Option.bind (prop s)
                         |> Option.map _.GetInt32()

                     sprintf "%s:%s" s (port |> Option.map string |> Option.defaultValue "?")
             ])

    // §P3 — the profile-only node kinds.
    let kinds = [
        for m in Regex.Matches(doc, @"(?m)^### §P3\.\d+ `([a-zA-Z]+)`") -> m.Groups[1].Value
    ]

    if kinds.IsEmpty then
        "no profile node kind could be read out of §P3"

    yield!
        both
            "profile-only node kinds"
            ("§P3", kinds)
            ("the registry", members (prop "nodeKinds" p.Registry) |> List.map fst)

    // Each kind's member table, in the registry's order: the order is the canonical encoding's.
    for m in Regex.Matches(doc, @"(?m)^### §P3\.\d+ `([a-zA-Z]+)`.*$") do
        let kind = m.Groups[1].Value

        let inDoc =
            sectionOf doc m.Value |> Option.map firstTableTokens |> Option.defaultValue []

        let inReg =
            p.Registry
            |> prop "nodeKinds"
            |> Option.bind (prop kind)
            |> Option.bind (prop "members")
            |> memberNames

        if inDoc <> inReg then
            sprintf "%s: §P3 lists the members %A, the registry %A" kind inDoc inReg

    // §P2.29.1 and §P3.23 — the fitted methods, a forecasts node's objects and its calendar's columns, each in
    // the registry's order.
    yield!
        both
            "fitted forecast methods"
            ("§P2.29.1",
             [
                 for m in
                     Regex.Matches(
                         sectionOf doc "#### §P2.29.1 A declaration's `method`" |> Option.defaultValue "",
                         @"(?m)^\|\s*`([^`]+)`\s*\|[^|]*\|\s*yes\s*\|"
                     ) -> m.Groups[1].Value
             ])
            ("the registry",
             tokensOf p "forecasts.declarations.method"
             |> Option.bind (prop "fitted")
             |> strings)

    let forecastKind = p.Registry |> prop "nodeKinds" |> Option.bind (prop "forecasts")

    let forecastObject name =
        p.Registry
        |> prop "shapes"
        |> Option.bind (prop (forecastShape name))
        |> memberNames

    match sectionOf doc "### §P3.23 `forecasts`" with
    | None -> ()
    | Some section ->
        let tables = [
            for m in Regex.Matches(section, @"(?m)(?:^\|.*(?:\n|$))+") -> firstColumnTokens m.Value
        ]

        let declaration = forecastObject "declaration"

        if declaration.IsEmpty || List.tryItem 1 tables <> Some declaration then
            sprintf
                "forecasts: §P3.23's declaration table lists %A, the registry %A"
                (List.tryItem 1 tables)
                declaration

        let flat = Regex.Replace(section, @"\s+", " ")

        for name in [ "rounding"; "format"; "calendar" ] do
            let written =
                forecastObject name
                |> List.map (sprintf "\"%s\"")
                |> String.concat ", "
                |> sprintf "`{ %s }`"

            if written = "`{  }`" || not (flat.Contains written) then
                sprintf "forecasts: §P3.23 does not write the %s object as the registry orders it, %s" name written

        let columns =
            match forecastKind |> Option.bind (prop "calendarColumns") with
            | Some a when a.ValueKind = JsonValueKind.Array -> [
                for c in a.EnumerateArray() ->
                    sprintf
                        "`%s` of type `%s`"
                        (str "name" c |> Option.defaultValue "?")
                        (str "type" c |> Option.defaultValue "?")
              ]
            | _ -> []

        if columns.IsEmpty || not (flat.Contains(String.concat ", " columns)) then
            sprintf "forecasts: §P3.23 does not give the calendar's columns as the registry orders them, %A" columns

        match forecastKind |> Option.bind (str "calendarEventColumnType") with
        | Some t when flat.Contains(sprintf "one column of type `%s` per event" t) -> ()
        | other -> sprintf "forecasts: §P3.23 does not type an event column as the registry does (%A)" other

    // §P3.18 — the content entry, its inline forms and its serve prefix.
    let declared = prop "declaredContent" p.Registry

    match sectionOf doc "### §P3.18 What declared content obliges" with
    | None -> "the document has no §P3.18 section, which the registry's declaredContent renders"
    | Some section ->
        for shape in [ "layoutRef.content"; "pageRef.content" ] do
            let entry = p.Registry |> prop "shapes" |> Option.bind (prop shape) |> memberNames

            if entry.IsEmpty || firstTableTokens section <> entry then
                sprintf
                    "declared content: §P3.18 lists the entry members %A, the registry's %s shape %A"
                    (firstTableTokens section)
                    shape
                    entry

        yield!
            both
                "inline forms"
                ("§P3.18",
                 [
                     for f in Regex.Matches(section, @"(?m)^\|\s*`(\.[a-z0-9]+)`\s*\|\s*`<([a-z]+)>`\s*\|") ->
                         f.Groups[1].Value + " " + f.Groups[2].Value
                 ])
                ("the registry",
                 declared
                 |> Option.bind (prop "inlineForms")
                 |> members
                 |> List.map (fun (ext, element) -> ext + " " + element.GetString()))

        match declared |> Option.bind (str "servePrefix") with
        | Some prefix when section.Contains(sprintf "The prefix `%s` is fixed" prefix) -> ()
        | other -> sprintf "§P3.18 does not fix the serve prefix the registry declares (%A)" other

    // Every refusal class the registry lists is stated in the document.
    for c in strings (prop "refusalClasses" p.Registry) do
        if not (doc.Contains("`" + c + "`")) then
            sprintf "the registry lists refusal class %s, which the document does not state" c

    // §P8 — the facet declaration, in the document, the registry and the manifest.
    let regFacets =
        members (prop "facets" p.Registry)
        |> List.map (fun (k, v) -> k, strings (Some v))

    let manifestFacets = members (prop "facetDeclaration" p.Manifest)

    match sectionOf doc "## §P8. Facet declaration" with
    | None -> "the document has no §P8 section"
    | Some section ->
        let rows = [
            for m in Regex.Matches(section, @"(?m)^\|\s*`([^`]+)`\s*\|\s*(.+?)\s*\|\s*$") ->
                m.Groups[1].Value, [ for v in Regex.Matches(m.Groups[2].Value, "`([^`]+)`") -> v.Groups[1].Value ]
        ]

        if rows.IsEmpty then
            "no honoured facet value could be read out of §P8"

        yield! both "facet axes" ("§P8", rows |> List.map fst) ("the registry", regFacets |> List.map fst)

        for axis, values in rows do
            match regFacets |> List.tryFind (fst >> (=) axis) with
            | Some(_, reg) -> yield! both ("facet axis " + axis) ("§P8", values) ("the registry", reg)
            | None -> ()

    for axis, entry in manifestFacets do
        let reg =
            regFacets
            |> List.tryFind (fst >> (=) axis)
            |> Option.map snd
            |> Option.defaultValue []

        yield!
            both ("facet axis " + axis) ("the fixture manifest", strings (prop "honoured" entry)) ("the registry", reg)

    for axis, reg in regFacets do
        if not (manifestFacets |> List.exists (fst >> (=) axis)) && not reg.IsEmpty then
            sprintf "facet axis %s: the registry honours values the fixture manifest declares nothing for" axis

    yield!
        both
            "facet families"
            ("the registry", strings (prop "facetFamilies" p.Registry))
            ("the fixture manifest", strings (prop "facetFamilies" p.Manifest))
]

// ── 3. the setting grammars against the vectors ──────────────────────

let private positiveAtMost (digits: string) (max: int64) =
    Regex.IsMatch(digits, "^[1-9][0-9]*$")
    && digits.Length <= (string max).Length
    && Decimal.Parse digits <= decimal max

/// Whether `value` is admissible on a registered key held to `entry`'s grammar.
let private admits (grammars: JsonElement option) (entry: JsonElement) (value: string) =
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

/// Every registered setting in `doc` whose value its grammar does not admit, with the grammar.
let private inadmissibleSettings (p: Profile) (doc: JsonElement) : (string * string) list =
    let knob = tokensOf p "configKnob.key"
    let registered = knob |> Option.bind (prop "registered") |> members |> Map.ofList
    let grammars = knob |> Option.bind (prop "valueGrammars")
    let found = ResizeArray()

    let rec walk (n: JsonElement) =
        match n.ValueKind with
        | JsonValueKind.Array -> n.EnumerateArray() |> Seq.iter walk
        | JsonValueKind.Object ->
            match str "kind" n, str "key" n with
            | Some "configKnob", Some key when registered.ContainsKey key ->
                let entry = registered[key]

                match str "value" n with
                | Some v when admits grammars entry v -> ()
                | _ -> found.Add(key, str "grammar" entry |> Option.defaultValue "?")
            | _ -> ()

            for p in n.EnumerateObject() do
                walk p.Value
        | _ -> ()

    walk doc
    List.ofSeq found

let grammarFindings (p: Profile) : string list = [
    let grammars =
        tokensOf p "configKnob.key"
        |> Option.bind (prop "valueGrammars")
        |> members
        |> List.map fst

    let mutable rejects = 0
    let refusedUnder = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let kind = str "kind" e
        let mustAdmit = kind = Some "round-trip" || kind = Some "accept"

        let mustRefuse =
            kind = Some "reject" && str "reject" e = Some "knob-value-unregistered"

        if mustAdmit || mustRefuse then
            let doc =
                readJson (Path.Combine(p.Dir, "fixtures", str "file" e |> Option.defaultValue ""))

            let bad = inadmissibleSettings p doc

            if mustAdmit && not bad.IsEmpty then
                sprintf "%s: a vector that must be accepted carries %A, which §P2.5's grammars do not admit" id bad

            if mustRefuse then
                rejects <- rejects + 1

                for _, g in bad do
                    refusedUnder.Add g |> ignore

                if bad.IsEmpty then
                    sprintf
                        "%s: refused as knob-value-unregistered, and every registered setting in it is admissible"
                        id

    if rejects = 0 then
        "no knob-value-unregistered vector was found, so the grammars went untested"

    for g in grammars do
        if not (refusedUnder.Contains g) then
            sprintf "no knob-value-unregistered vector refuses a value under the %s grammar" g
]

// ── 3a. declared content against the bytes its vectors carry ─────────

/// Every content entry a composition declares, as (node id, source, contentHash).
let private contentEntries (doc: JsonElement) : (string * string * string) list =
    let found = ResizeArray()

    let rec walk (n: JsonElement) =
        match n.ValueKind with
        | JsonValueKind.Array -> n.EnumerateArray() |> Seq.iter walk
        | JsonValueKind.Object ->
            match str "kind" n, prop "content" n with
            | Some("layoutRef" | "pageRef"), Some content when content.ValueKind = JsonValueKind.Array ->
                for entry in content.EnumerateArray() do
                    match str "source" entry, str "contentHash" entry with
                    | Some source, Some hash -> found.Add(str "id" n |> Option.defaultValue "?", source, hash)
                    | _ -> ()
            | _ -> ()

            for p in n.EnumerateObject() do
                walk p.Value
        | _ -> ()

    walk doc
    List.ofSeq found

/// The bytes at `source` under a vector's content root, or None when no file is there.
let readContent (root: string) (source: string) : byte array option =
    let path = Path.Combine(root, source.Replace('/', Path.DirectorySeparatorChar))

    if File.Exists path then
        Some(File.ReadAllBytes path)
    else
        None

/// A vector that carries its files (§P6) names a `contentRoot`; there, every declared hash is the
/// hash of the file it names, except in the content-hash-mismatch vectors, which must not be.
let contentFindings (p: Profile) (read: string -> string -> byte array option) : string list = [
    let fixtures = Path.Combine(p.Dir, "fixtures")
    let mutable carrying = 0
    let mutable mismatches = 0

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let isMismatch = str "reject" e = Some "content-hash-mismatch"

        let entries =
            contentEntries (readJson (Path.Combine(fixtures, str "file" e |> Option.defaultValue "")))

        let mustCarry =
            isMismatch || str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

        match str "contentRoot" e with
        | None when mustCarry && not entries.IsEmpty ->
            sprintf "%s: declares content and names no contentRoot its sources resolve against" id
        | None -> ()
        | Some root ->
            let rootDir = Path.Combine(fixtures, root)

            if not (Directory.Exists rootDir) then
                sprintf "%s: its contentRoot %s is not a directory" id root
            elif entries.IsEmpty then
                sprintf "%s: names a contentRoot and declares no content" id
            else
                carrying <- carrying + 1

                let unmatched =
                    entries
                    |> List.filter (fun (_, source, hash) ->
                        match read rootDir source with
                        | Some bytes -> "sha256:" + sha256Hex bytes <> hash
                        | None -> true)

                if isMismatch then
                    mismatches <- mismatches + 1

                    if unmatched.IsEmpty then
                        sprintf
                            "%s: refused as content-hash-mismatch, and every file it declares hashes to its contentHash"
                            id
                else
                    for node, source, _ in unmatched do
                        sprintf "%s: %s's %s is absent or does not hash to its contentHash under %s" id node source root

    if carrying = 0 then
        "no vector carries the files its content declares, so no contentHash was checked"

    if mismatches = 0 then
        "no content-hash-mismatch vector carries its files, so §P4.81 went untested"
]

// ── 3b. a principal's user, and the deployment a vector starts under ─

let private nodesOfKind (kind: string) (doc: JsonElement) : JsonElement list =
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

/// §P4.82, as (fault, principal id). The fault names which way the principal fails the rule.
let private principalUserFaults (doc: JsonElement) : (string * string) list = [
    for n in nodesOfKind "subscriptionPrincipal" doc do
        let id = str "id" n |> Option.defaultValue "?"

        match prop "userId" n, prop "userIdSetting" n with
        | Some _, Some _ -> "both", id
        | None, None -> "neither", id
        | None, Some setting when not (Regex.IsMatch(setting.GetString(), @"\A[A-Za-z_][A-Za-z0-9_]*\z")) ->
            "setting-name", id
        | _ -> ()
]

/// §P4.83, as (fault, principal id): what a start under `environment` refuses. Only a principal
/// some work names is read, and `principal` on a narrative is not one: its `runsAs` is.
let private principalStartFaults (doc: JsonElement) (environment: Map<string, string>) : (string * string) list =
    let named =
        Set.ofList [
            yield! nodesOfKind "groundedNarrative" doc |> List.choose (str "runsAs")
            yield! nodesOfKind "standingSubscription" doc |> List.choose (str "principal")
            yield! nodesOfKind "dataDelivery" doc |> List.choose (str "principal")
        ]

    [
        for n in nodesOfKind "subscriptionPrincipal" doc do
            let id = str "id" n |> Option.defaultValue "?"

            match str "userIdSetting" n with
            | Some setting when named.Contains id ->
                match environment.TryFind setting with
                | None -> "unsupplied", id
                | Some value when String.IsNullOrWhiteSpace value -> "blank", id
                | Some _ -> ()
            | _ -> ()
    ]

let private vectorEnvironment (entry: JsonElement) : Map<string, string> option =
    prop "environment" entry
    |> Option.map (fun e -> members (Some e) |> List.map (fun (k, v) -> k, v.GetString()) |> Map.ofList)

/// The two rules forge's gate can answer from a vector alone, with `read` supplying each vector's
/// composition. Each refused vector must fail its rule the way it is refused for, and every other
/// vector must pass both, so a vector accepted or refused for the wrong reason goes red here.
let principalFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let userFaults = Collections.Generic.HashSet<string>()
    let startFaults = Collections.Generic.HashSet<string>()
    let mutable settingAccepted = 0

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let faults = principalUserFaults doc
        let environment = vectorEnvironment e

        match str "reject" e with
        | Some "principal-user-malformed" ->
            for fault, _ in faults do
                userFaults.Add fault |> ignore

            if faults.IsEmpty then
                sprintf "%s: refused as principal-user-malformed, and every principal names one user" id
        | Some "principal-setting-unresolved" ->
            if not faults.IsEmpty then
                sprintf "%s: the start is what refuses it, and the composition already fails §P4.82: %A" id faults

            if str "detect" e <> Some "runtime" then
                sprintf "%s: §P4.83 is answered by a start, so it is detected at the runtime layer" id

            match environment with
            | None -> sprintf "%s: refused by a start and states no environment to start under" id
            | Some env ->
                let refused = principalStartFaults doc env

                for fault, _ in refused do
                    startFaults.Add fault |> ignore

                if refused.IsEmpty then
                    sprintf "%s: refused as principal-setting-unresolved, and work reads no setting without a user" id
        | _ ->
            if not faults.IsEmpty then
                sprintf "%s: §P4.82 refuses it, and the vector does not say so: %A" id faults

            let carriesSetting =
                nodesOfKind "subscriptionPrincipal" doc
                |> List.exists (prop "userIdSetting" >> Option.isSome)

            let mustStart = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            match environment with
            | Some env ->
                let refused = principalStartFaults doc env

                if not refused.IsEmpty then
                    sprintf "%s: its environment leaves a setting work reads without a user: %A" id refused

                if mustStart && carriesSetting then
                    settingAccepted <- settingAccepted + 1
            | None when mustStart && carriesSetting ->
                sprintf "%s: a principal names a setting and the vector states no environment" id
            | None -> ()

    for fault in [ "both"; "neither"; "setting-name" ] do
        if not (userFaults.Contains fault) then
            sprintf "no principal-user-malformed vector refuses %s, so that half of §P4.82 went untested" fault

    for fault in [ "unsupplied"; "blank" ] do
        if not (startFaults.Contains fault) then
            sprintf "no principal-setting-unresolved vector refuses %s, so that half of §P4.83 went untested" fault

    if settingAccepted = 0 then
        "no accepted vector names its user from a setting, so §P3.13's second form went untested"
]

// ── 3c. a narrative's template ───────────────────────────────────────

let private elements (name: string) (n: JsonElement) : JsonElement list =
    match prop name n with
    | Some a when a.ValueKind = JsonValueKind.Array -> List.ofSeq (a.EnumerateArray())
    | _ -> []

/// §P6: the template bodies a vector's manifest entry states its composed units publish, by reference.
let private vectorTemplates (entry: JsonElement) : Map<string, JsonElement> option =
    prop "templates" entry |> Option.map (fun t -> members (Some t) |> Map.ofList)

/// §P4.24's grammar for `template`, as (unit id, template id): two parts joined by exactly one `/`.
let private templateParts (reference: string) : (string * string) option =
    match reference.Split('/') with
    | [| unit; template |] when unit <> "" && Regex.IsMatch(template, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z") ->
        Some(unit, template)
    | _ -> None

/// A narrative's `template` when it is in §P4.24's grammar and names the narrative's own unit (§P4.96).
let private ownTemplate (n: JsonElement) : string option =
    match str "template" n, str "moduleId" n with
    | Some reference, Some unit when templateParts reference |> Option.exists (fst >> (=) unit) -> Some reference
    | _ -> None

/// The sections a narrative's run carries (§P3.4): its own, or, beside a template, the template's,
/// since a re-wording moves no section. Empty when the template has no body in `templates`.
let private plannedSections (templates: Map<string, JsonElement>) (n: JsonElement) : JsonElement list =
    match str "template" n with
    | None -> elements "sections" n
    | Some reference ->
        templates.TryFind reference
        |> Option.map (elements "sections")
        |> Option.defaultValue []

/// §P4.96, as the id of each narrative whose template, in §P4.24's grammar, names another unit.
let private templateForeignFaults (doc: JsonElement) : string list = [
    for n in nodesOfKind "groundedNarrative" doc do
        match str "template" n |> Option.bind templateParts, str "moduleId" n with
        | Some(unit, _), Some own when unit <> own -> str "id" n |> Option.defaultValue "?"
        | _ -> ()
]

/// §P4.97, as (fault, narrative id): a template of the narrative's own unit that the composed unit
/// version does not publish, or a re-wording of a section it does not declare or under another heading.
let private templateResolveFaults (templates: Map<string, JsonElement>) (doc: JsonElement) : (string * string) list = [
    for n in nodesOfKind "groundedNarrative" doc do
        let id = str "id" n |> Option.defaultValue "?"

        match ownTemplate n with
        | None -> ()
        | Some reference ->
            match templates.TryFind reference with
            | None -> "unpublished", id
            | Some body ->
                let headings =
                    elements "sections" body
                    |> List.choose (fun s -> Option.map2 (fun i h -> i, h) (str "id" s) (str "heading" s))
                    |> Map.ofList

                for s in elements "sections" n do
                    match str "id" s |> Option.bind headings.TryFind with
                    | None -> "section-undeclared", id
                    | Some heading when str "heading" s <> Some heading -> "heading-moved", id
                    | Some _ -> ()
]

/// §P4.24 on the plan a narrative runs, as (fault, narrative id): without a template, its own non-empty
/// prompt and at least one section; beside one, a reference in the grammar, a `sections` that is
/// absent or non-empty with no id twice, and an expansion with a non-empty prompt and at least one
/// section, none unnamed and none twice. A template §P4.96 or §P4.97 refuses expands to nothing here.
let private narrativePlanFaults (templates: Map<string, JsonElement>) (doc: JsonElement) : (string * string) list = [
    let twice (sections: JsonElement list) =
        let ids = sections |> List.map (str "id" >> Option.defaultValue "")
        List.distinct ids <> ids

    for n in nodesOfKind "groundedNarrative" doc do
        let id = str "id" n |> Option.defaultValue "?"
        let given = elements "sections" n

        match str "template" n with
        | None ->
            if str "prompt" n |> Option.forall ((=) "") then
                "prompt", id

            if given.IsEmpty then
                "sections", id
        | Some reference ->
            if (templateParts reference).IsNone then
                "template", id

            if (prop "sections" n).IsSome && given.IsEmpty then
                "sections-empty", id

            if twice given then
                "section-twice", id

            match ownTemplate n |> Option.bind templates.TryFind with
            | None -> ()
            | Some body ->
                if str "prompt" n |> Option.orElse (str "prompt" body) |> Option.forall ((=) "") then
                    "expanded-prompt", id

                let plan = plannedSections templates n

                if
                    plan.IsEmpty
                    || twice plan
                    || plan |> List.exists (str "id" >> Option.forall ((=) ""))
                then
                    "expanded-sections", id
]

/// The two template rules and §P4.24's template clauses, executed over every vector with `read`
/// supplying each composition and its manifest entry the template bodies. A vector refused under a
/// template rule must fail that rule and only it, a `narrative-malformed` vector fails neither
/// template rule, every other vector passes all three, and the accepted vectors must carry both a
/// narrative wholly its template's and one re-wording its template, so a vector accepted or refused
/// for the wrong reason goes red.
let narrativeTemplateFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let rules = [ "narrative-template-foreign-module"; "narrative-template-unresolved" ]
    let mutable whole = false
    let mutable reworded = false
    let refused = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")

        let templated =
            nodesOfKind "groundedNarrative" doc
            |> List.filter (prop "template" >> Option.isSome)

        if not templated.IsEmpty && (vectorTemplates e).IsNone then
            sprintf "%s: a narrative names a template and the vector states no templates" id

        let templates = vectorTemplates e |> Option.defaultValue Map.empty
        let foreign = templateForeignFaults doc
        let unresolved = templateResolveFaults templates doc
        let plan = narrativePlanFaults templates doc

        let faults = [
            "narrative-template-foreign-module", sprintf "%A" foreign, foreign.IsEmpty
            "narrative-template-unresolved", sprintf "%A" unresolved, unresolved.IsEmpty
            "narrative-malformed", sprintf "%A" plan, plan.IsEmpty
        ]

        match str "reject" e with
        | Some rule when List.contains rule rules ->
            refused.Add rule |> ignore

            for r, detail, meets in faults do
                if r = rule && meets then
                    sprintf "%s: refused as %s, and it meets that rule" id rule
                elif r <> rule && not meets then
                    sprintf "%s: refused as %s, and it also fails %s: %s" id rule r detail
        | Some "narrative-malformed" ->
            if not plan.IsEmpty then
                refused.Add "narrative-malformed" |> ignore

            for r, detail, meets in faults do
                if r <> "narrative-malformed" && not meets then
                    sprintf "%s: refused as narrative-malformed, and it also fails %s: %s" id r detail
        | _ ->
            for r, detail, meets in faults do
                if not meets then
                    sprintf "%s: %s refuses it, and the vector does not say so: %s" id r detail

            if str "kind" e = Some "round-trip" || str "kind" e = Some "accept" then
                for n in templated do
                    let prompt = (prop "prompt" n).IsSome
                    let sections = (prop "sections" n).IsSome

                    if not prompt && not sections then
                        whole <- true

                    if prompt && sections then
                        reworded <- true

    for rule in rules do
        if not (refused.Contains rule) then
            sprintf "no vector is refused as %s, so that rule went untested" rule

    if not (refused.Contains "narrative-malformed") then
        "no narrative-malformed vector fails §P4.24's template clauses, so they went untested"

    if not whole then
        "no accepted vector carries a narrative wholly its template's, so §P3.4's expansion went untested"

    if not reworded then
        "no accepted vector re-words a template's prompt and a section, so §P3.4's re-wording went untested"
]

// ── 3d. a subscription's digest ──────────────────────────────────────

/// §P4.89, as (fault, subscription id). The fault names which way the digest fails the rule.
let private digestShapeFaults (doc: JsonElement) : (string * string) list = [
    for n in nodesOfKind "standingSubscription" doc do
        match prop "digest" n with
        | None -> ()
        | Some digest ->
            let id = str "id" n |> Option.defaultValue "?"
            let sections = strings (prop "sections" digest)

            if sections.IsEmpty then
                "no-section", id

            if List.length (List.distinct sections) <> List.length sections then
                "section-twice", id

            match str "maxCharacters" digest with
            | Some cap when Regex.IsMatch(cap, @"\A[1-9][0-9]{0,5}\z") && Int32.Parse cap <= 100000 -> ()
            | _ -> "cap", id

            match prop "further" digest with
            | None -> ()
            | Some further ->
                let entries = [ for f in further.EnumerateArray() -> f ]
                let producers = entries |> List.choose (str "producer")

                if entries.IsEmpty then
                    "further-empty", id

                if List.length (List.distinct producers) <> List.length producers then
                    "further-twice", id

                if
                    entries
                    |> List.exists (fun f -> str "subjectPrefix" f |> Option.exists String.IsNullOrWhiteSpace)
                then
                    "prefix-blank", id
]

/// §P4.90, as (subscription id, section): each section a digest names that the narrative its producer
/// names does not declare: its own sections, or its template's (§P3.4). A subscription whose producer
/// or narrative is undeclared is §P4.46's.
let private digestSectionFaults (templates: Map<string, JsonElement>) (doc: JsonElement) : (string * string) list =
    let narrativeOf =
        nodesOfKind "reportProducer" doc
        |> List.choose (fun n -> Option.map2 (fun id narrative -> id, narrative) (str "id" n) (str "narrative" n))
        |> Map.ofList

    let declared =
        nodesOfKind "groundedNarrative" doc
        |> List.choose (fun n ->
            str "id" n
            |> Option.map (fun id -> id, plannedSections templates n |> List.choose (str "id")))
        |> Map.ofList

    [
        for n in nodesOfKind "standingSubscription" doc do
            match
                prop "digest" n,
                str "producer" n
                |> Option.bind narrativeOf.TryFind
                |> Option.bind declared.TryFind
            with
            | Some digest, Some sections ->
                for section in strings (prop "sections" digest) do
                    if not (List.contains section sections) then
                        str "id" n |> Option.defaultValue "?", section
            | _ -> ()
    ]

/// The two digest rules, executed over every vector with `read` supplying each composition. A refused
/// vector must fail its rule, every other vector must pass both, and an accepted vector must carry a
/// digest, so a vector accepted or refused for the wrong reason goes red here.
let digestFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let mutable carried = 0
    let refused = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let shape = digestShapeFaults doc

        let sections =
            digestSectionFaults (vectorTemplates e |> Option.defaultValue Map.empty) doc

        match str "reject" e with
        | Some "digest-malformed" ->
            refused.Add "digest-malformed" |> ignore

            if shape.IsEmpty then
                sprintf "%s: refused as digest-malformed, and every digest is well formed" id

            if not sections.IsEmpty then
                sprintf "%s: refused as digest-malformed, and it also fails §P4.90: %A" id sections
        | Some "digest-section-undeclared" ->
            refused.Add "digest-section-undeclared" |> ignore

            if sections.IsEmpty then
                sprintf "%s: refused as digest-section-undeclared, and every section it names is declared" id

            if not shape.IsEmpty then
                sprintf "%s: refused as digest-section-undeclared, and it also fails §P4.89: %A" id shape
        | _ ->
            if not shape.IsEmpty then
                sprintf "%s: §P4.89 refuses it, and the vector does not say so: %A" id shape

            if not sections.IsEmpty then
                sprintf "%s: §P4.90 refuses it, and the vector does not say so: %A" id sections

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            if
                accepted
                && nodesOfKind "standingSubscription" doc
                   |> List.exists (prop "digest" >> Option.isSome)
            then
                carried <- carried + 1

    for rule in [ "digest-malformed"; "digest-section-undeclared" ] do
        if not (refused.Contains rule) then
            sprintf "no vector is refused as %s, so that rule went untested" rule

    if carried = 0 then
        "no accepted vector carries a digest, so §P3.14's digest went untested"
]

// ── 3e. a stored page ────────────────────────────────────────────────

/// One segment of a stored page's id: a key the page store accepts.
let private pageSegment (segment: string) =
    Regex.IsMatch(segment, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z")
    && not (Regex.IsMatch(segment, @"\A(?i:con|prn|aux|nul|com[1-9]|lpt[1-9])\z"))

let private pageIdFits (pageId: string) =
    match pageId.Split '/' with
    | [| modulePart; pagePart |] -> pageSegment modulePart && pageSegment pagePart
    | _ -> false

/// §P4.92, as (fault, stored page id or page id). The fault names which way the page fails the rule.
let private storedPageShapeFaults (doc: JsonElement) : (string * string) list = [
    let pages = nodesOfKind "storedPage" doc

    for n in pages do
        let id = str "id" n |> Option.defaultValue "?"

        if not (str "pageId" n |> Option.exists pageIdFits) then
            "page-id", id

        if
            not (
                str "seed" n
                |> Option.exists (fun seed ->
                    Regex.IsMatch(seed, @"\A[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)+\z"))
            )
        then
            "seed", id

        if
            not (
                str "signingKeySetting" n
                |> Option.exists (fun setting -> Regex.IsMatch(setting, @"\A[A-Za-z_][A-Za-z0-9_]*\z"))
            )
        then
            "setting", id

    for pageId, count in pages |> List.choose (str "pageId") |> List.countBy (fun x -> x) do
        if count > 1 then
            "page-twice", pageId
]

/// Whether the composition's `FactStore` setting composes the fact tier (§P2.5).
let private factTierComposed (doc: JsonElement) : bool =
    nodesOfKind "configKnob" doc
    |> List.exists (fun k -> str "key" k = Some "FactStore" && str "value" k = Some "EnabledFactStore")

/// §P4.91, as the id of each stored page a composition with no fact tier carries.
let private storedPageTierFaults (doc: JsonElement) : string list =
    if factTierComposed doc then
        []
    else
        nodesOfKind "storedPage" doc |> List.map (str "id" >> Option.defaultValue "?")

/// §P4.100, as (fault, stored page id): what a start under `environment` refuses.
let private storedPageStartFaults (doc: JsonElement) (environment: Map<string, string>) : (string * string) list = [
    for n in nodesOfKind "storedPage" doc do
        let id = str "id" n |> Option.defaultValue "?"

        match str "signingKeySetting" n |> Option.map environment.TryFind with
        | Some None -> "unsupplied", id
        | Some(Some value) when String.IsNullOrWhiteSpace value -> "blank", id
        | _ -> ()
]

/// The three stored-page rules, executed over every vector with `read` supplying each composition and
/// its manifest entry the environment a start reads. A refused vector must fail its rule and only its
/// rule, every other vector must pass all three, an accepted vector must carry a stored page and the
/// environment that starts it, and the registry must list each class, so a vector accepted or refused
/// for the wrong reason goes red.
let storedPageFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let mutable carried = 0
    let refused = Collections.Generic.HashSet<string>()
    let startFaults = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let shape = storedPageShapeFaults doc
        let tier = storedPageTierFaults doc
        let start = vectorEnvironment e |> Option.map (storedPageStartFaults doc)

        match str "reject" e with
        | Some "stored-page-key-unsupplied" ->
            refused.Add "stored-page-key-unsupplied" |> ignore

            if not (shape.IsEmpty && tier.IsEmpty) then
                sprintf
                    "%s: the start is what refuses it, and the composition already fails §P4.91 or §P4.92: %A"
                    id
                    (tier, shape)

            if str "detect" e <> Some "runtime" then
                sprintf "%s: §P4.100 is answered by a start, so it is detected at the runtime layer" id

            match start with
            | None -> sprintf "%s: refused by a start and states no environment to start under" id
            | Some faults ->
                for fault, _ in faults do
                    startFaults.Add fault |> ignore

                if faults.IsEmpty then
                    sprintf "%s: refused as stored-page-key-unsupplied, and every stored page's key is supplied" id
        | Some "stored-page-malformed" ->
            refused.Add "stored-page-malformed" |> ignore

            if shape.IsEmpty then
                sprintf "%s: refused as stored-page-malformed, and every stored page is well formed" id

            if not tier.IsEmpty then
                sprintf "%s: refused as stored-page-malformed, and it also fails §P4.91: %A" id tier
        | Some "stored-page-without-tier" ->
            refused.Add "stored-page-without-tier" |> ignore

            if tier.IsEmpty then
                sprintf "%s: refused as stored-page-without-tier, and it stores no page without a fact tier" id

            if not shape.IsEmpty then
                sprintf "%s: refused as stored-page-without-tier, and it also fails §P4.92: %A" id shape
        | _ ->
            if not shape.IsEmpty then
                sprintf "%s: §P4.92 refuses it, and the vector does not say so: %A" id shape

            if not tier.IsEmpty then
                sprintf "%s: §P4.91 refuses it, and the vector does not say so: %A" id tier

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"
            let stores = not (nodesOfKind "storedPage" doc).IsEmpty

            match start with
            | Some faults when not faults.IsEmpty ->
                sprintf "%s: §P4.100 refuses its start, and the vector does not say so: %A" id faults
            | None when accepted && stores -> sprintf "%s: it stores a page and states no environment to start under" id
            | _ -> ()

            if accepted && stores then
                carried <- carried + 1

    let registered = strings (prop "refusalClasses" p.Registry)

    for rule in
        [
            "stored-page-malformed"
            "stored-page-without-tier"
            "stored-page-key-unsupplied"
        ] do
        if not (refused.Contains rule) then
            sprintf "no vector is refused as %s, so that rule went untested" rule

        if not (List.contains rule registered) then
            sprintf "the registry does not list %s, which the document refuses a stored page under" rule

    for fault in [ "unsupplied"; "blank" ] do
        if not (startFaults.Contains fault) then
            sprintf
                "no stored-page-key-unsupplied vector refuses a key left %s, so that half of §P4.100 went untested"
                fault

    if carried = 0 then
        "no accepted vector stores a page, so §P3.20 went untested"
]

// ── 3f. a knowledge collection ───────────────────────────────────────

/// §P4.31's NAME: non-empty, with no white space, control character, `,` or `:`.
let private isName (s: string) =
    s <> ""
    && not (
        s
        |> Seq.exists (fun c -> Char.IsWhiteSpace c || Char.IsControl c || c = ',' || c = ':')
    )

/// §P4.32's relative path: `/`-separated segments, none empty, `.` or `..`, and no `\`, `:` or control character.
let private isRelativePath (s: string) =
    s <> ""
    && not (s |> Seq.exists (fun c -> c = '\\' || c = ':' || Char.IsControl c))
    && s.Split('/')
       |> Array.forall (fun segment -> segment <> "" && segment <> "." && segment <> "..")

let private stringArray (name: string) (n: JsonElement) : string list option =
    match prop name n with
    | Some a when a.ValueKind = JsonValueKind.Array ->
        Some [
            for x in a.EnumerateArray() ->
                if x.ValueKind = JsonValueKind.String then
                    x.GetString()
                else
                    ""
        ]
    | _ -> None

/// The audience members each §P2.7 token takes.
let private audienceMembers = [
    "public", []
    "authenticated", []
    "scope", [ "roles" ]
    "client", [ "relationship" ]
    "publication", [ "readers"; "publishingScope" ]
]

/// §P4.94, as (fault, collection id). An audience or source kind outside its vocabulary is
/// `token-unregistered`, not this rule's, so its members are not judged here.
let private collectionShapeFaults (doc: JsonElement) : (string * string) list = [
    for n in nodesOfKind "knowledgeCollection" doc do
        let id = str "id" n |> Option.defaultValue "?"

        if not (Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9-]{0,31}\z")) then
            "id", id

        for text in [ "displayName"; "description" ] do
            if str text n |> Option.forall String.IsNullOrWhiteSpace then
                text, id

        if (elements "sources" n).IsEmpty then
            "sources", id

        for source in elements "sources" n do
            match str "kind" source with
            | Some "files" ->
                if (prop "container" source).IsSome then
                    "files-container", id

                let files = elements "files" source

                if files.IsEmpty then
                    "files-empty", id

                for file in files do
                    if not (str "source" file |> Option.exists isRelativePath) then
                        "file-path", id

                    if
                        not (
                            str "contentHash" file
                            |> Option.exists (fun hash -> Regex.IsMatch(hash, @"\Asha256:[0-9a-f]{64}\z"))
                        )
                    then
                        "file-hash", id

                let paths = files |> List.choose (str "source")

                if List.length (List.distinct paths) < List.length paths then
                    "file-twice", id
            | Some "uploads" ->
                if (prop "files" source).IsSome then
                    "uploads-files", id

                if not (str "container" source |> Option.exists isName) then
                    "container", id
            | _ -> ()

        match
            str "audience" n
            |> Option.bind (fun a -> audienceMembers |> List.tryFind (fst >> (=) a))
        with
        | None -> ()
        | Some(audience, takes) ->
            for _, members in audienceMembers do
                for m in members do
                    if (prop m n).IsSome <> List.contains m takes then
                        "audience-member", id

            if
                audience = "scope"
                && not (stringArray "roles" n |> Option.exists (List.isEmpty >> not))
            then
                "roles", id

            if audience = "client" && not (str "relationship" n |> Option.exists isName) then
                "relationship", id

            if audience = "publication" then
                if not (str "publishingScope" n |> Option.exists isName) then
                    "publishing-scope", id

                match stringArray "readers" n with
                | Some(_ :: _ as readers) when List.forall isName readers && List.distinct readers = readers -> ()
                | _ -> "readers", id

        match prop "citedTo" n with
        | None -> ()
        | Some cited ->
            if str "audience" n <> Some "authenticated" then
                "cited-to-audience", id

            if elements "sources" n |> List.exists (fun s -> str "kind" s = Some "uploads") then
                "cited-to-uploads", id

            let named = elements "citedTo" n

            if cited.ValueKind <> JsonValueKind.Array || named.IsEmpty then
                "cited-to-empty", id

            let pairs = named |> List.map (fun e -> str "publishingScope" e, str "reader" e)

            if
                pairs
                |> List.exists (fun (s, r) -> not (Option.exists isName s && Option.exists isName r))
            then
                "cited-to-name", id

            if List.distinct pairs <> pairs then
                "cited-to-twice", id
]

/// §P4.93, as the id of each collection a composition without the knowledge-base layer carries.
let private collectionLayerFaults (doc: JsonElement) : string list =
    if stringArray "layers" doc |> Option.exists (List.contains "knowledgeBase") then
        []
    else
        nodesOfKind "knowledgeCollection" doc
        |> List.map (str "id" >> Option.defaultValue "?")

/// §P4.95, as the id of the collection declaring each upload source after the first.
let private collectionUploadFaults (doc: JsonElement) : string list =
    match
        nodesOfKind "knowledgeCollection" doc
        |> List.collect (fun n ->
            elements "sources" n
            |> List.filter (fun source -> str "kind" source = Some "uploads")
            |> List.map (fun _ -> str "id" n |> Option.defaultValue "?"))
    with
    | []
    | [ _ ] -> []
    | _ :: later -> later

/// The three knowledge-collection rules, executed over every vector with `read` supplying each
/// composition. A refused vector must fail its rule and only its rule, every other vector must pass
/// all three, and an accepted vector must declare both a files and an upload collection, so a vector
/// accepted or refused for the wrong reason goes red.
let knowledgeCollectionFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let rules = [
        "knowledge-collection-without-layer"
        "knowledge-collection-malformed"
        "knowledge-collection-upload-duplicate"
    ]

    let mutable carried = false
    let mutable cited = false
    let refused = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")

        let faults = [
            "knowledge-collection-without-layer",
            sprintf "%A" (collectionLayerFaults doc),
            (collectionLayerFaults doc).IsEmpty
            "knowledge-collection-malformed",
            sprintf "%A" (collectionShapeFaults doc),
            (collectionShapeFaults doc).IsEmpty
            "knowledge-collection-upload-duplicate",
            sprintf "%A" (collectionUploadFaults doc),
            (collectionUploadFaults doc).IsEmpty
        ]

        match str "reject" e with
        | Some rule when List.contains rule rules ->
            refused.Add rule |> ignore

            for r, detail, meets in faults do
                if r = rule && meets then
                    sprintf "%s: refused as %s, and it meets that rule" id rule
                elif r <> rule && not meets then
                    sprintf "%s: refused as %s, and it also fails %s: %s" id rule r detail
        | _ ->
            for r, detail, meets in faults do
                if not meets then
                    sprintf "%s: %s refuses it, and the vector does not say so: %s" id r detail

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            let kinds =
                nodesOfKind "knowledgeCollection" doc
                |> List.collect (elements "sources")
                |> List.choose (str "kind")

            if accepted && List.contains "files" kinds && List.contains "uploads" kinds then
                carried <- true

            if
                accepted
                && nodesOfKind "knowledgeCollection" doc
                   |> List.exists (prop "citedTo" >> Option.isSome)
            then
                cited <- true

    for rule in rules do
        if not (refused.Contains rule) then
            sprintf "no vector is refused as %s, so that rule went untested" rule

    if not carried then
        "no accepted vector declares both a files and an upload collection, so §P3.21 went untested"

    if not cited then
        "no accepted vector carries a collection's citedTo, so §P3.21's publication readers went untested"
]

// ── 3g. a narrative's knowledge ──────────────────────────────────────

/// §P4.24's grammar for `knowledgeReads`, as (fault, narrative id): present, it is an array of
/// non-empty strings, at least one, none twice.
let private knowledgeReadsShapeFaults (doc: JsonElement) : (string * string) list = [
    for n in nodesOfKind "groundedNarrative" doc do
        let id = str "id" n |> Option.defaultValue "?"

        match prop "knowledgeReads" n with
        | None -> ()
        | Some _ ->
            match stringArray "knowledgeReads" n with
            | None -> "not-array", id
            | Some [] -> "empty", id
            | Some reads ->
                if reads |> List.exists ((=) "") then
                    "blank", id

                if List.distinct reads <> reads then
                    "twice", id
]

/// The reads §P4.98 and §P4.99 judge: each narrative whose `knowledgeReads` is in §P4.24's grammar,
/// with its entries.
let private knowledgeReads (doc: JsonElement) : (JsonElement * string list) list =
    let malformed = knowledgeReadsShapeFaults doc |> List.map snd |> Set.ofList

    nodesOfKind "groundedNarrative" doc
    |> List.choose (fun n ->
        match str "id" n, stringArray "knowledgeReads" n with
        | Some id, Some reads when not (malformed.Contains id) -> Some(n, reads)
        | _ -> None)

/// The declared collections a narrative may read and cite, by id: every one, with a `files` source or an
/// `uploads` one.
let private citableCollections (doc: JsonElement) : Map<string, JsonElement> =
    nodesOfKind "knowledgeCollection" doc
    |> List.choose (fun c -> str "id" c |> Option.map (fun id -> id, c))
    |> Map.ofList

/// The ids of the declared collections with an `uploads` source.
let private uploadCollections (doc: JsonElement) : Set<string> =
    nodesOfKind "knowledgeCollection" doc
    |> List.filter (fun c -> elements "sources" c |> List.exists (fun s -> str "kind" s = Some "uploads"))
    |> List.choose (str "id")
    |> Set.ofList

/// §P4.98, as (narrative id, entry): each read that names no declared collection.
let private knowledgeUndeclaredFaults (doc: JsonElement) : (string * string) list = [
    let citable = citableCollections doc

    for n, reads in knowledgeReads doc do
        for entry in reads do
            if not (citable.ContainsKey entry) then
                str "id" n |> Option.defaultValue "?", entry
]

/// The pages a narrative serves, as (page id, form, capture) in the order written: its `page`, served `latest`, or
/// `dated` by its `pageCapture`, then each entry of its `pages` (§P3.4). Both forms are read, so a narrative carrying
/// both is held to every page it names.
let private servedPages (n: JsonElement) : (string * string * string option) list = [
    match str "page" n with
    | Some page ->
        match str "pageCapture" n with
        | Some capture -> page, "dated", Some capture
        | None -> page, "latest", None
    | None -> ()

    for entry in elements "pages" n do
        match str "page" entry with
        | Some page -> page, str "form" entry |> Option.defaultValue "?", str "capture" entry
        | None -> ()
]

/// The publication readers an `authenticated` collection with no `uploads` source names in its `citedTo`, as
/// (publishing scope, reader) pairs; none for any other collection.
let private citedTo (collection: JsonElement) : Set<string * string> =
    if
        str "audience" collection = Some "authenticated"
        && not (
            elements "sources" collection
            |> List.exists (fun s -> str "kind" s = Some "uploads")
        )
    then
        elements "citedTo" collection
        |> List.choose (fun e -> Option.map2 (fun s r -> s, r) (str "publishingScope" e) (str "reader" e))
        |> Set.ofList
    else
        Set.empty

/// Whether a passage of `collection` may be cited on `page`: never on a `public` one, and on a `publication`
/// one only when the collection names every reader of the page for the page's publishing scope, exactly as
/// written. A page of any other audience keeps the passage among the deployment's identified users.
let private citableOn (collection: JsonElement) (page: JsonElement) : bool =
    match str "audience" page with
    | Some "public" -> false
    | Some "publication" ->
        match str "publishingScope" page, stringArray "readers" page with
        | Some scope, Some(_ :: _ as readers) ->
            let named = citedTo collection
            readers |> List.forall (fun reader -> named.Contains(scope, reader))
        | _ -> false
    | _ -> true

/// §P4.99, as (narrative id, entry): each read §P4.98 admits whose collection's audience does not
/// admit every reader the narrative reaches.
let private knowledgeForbiddenFaults (doc: JsonElement) : (string * string) list = [
    let citable = citableCollections doc

    let pages =
        nodesOfKind "pageRef" doc
        |> List.choose (fun p -> str "id" p |> Option.map (fun id -> id, p))
        |> Map.ofList

    let narrativeOf =
        nodesOfKind "reportProducer" doc
        |> List.choose (fun r -> Option.map2 (fun id n -> id, n) (str "id" r) (str "narrative" r))
        |> Map.ofList

    // The narratives a subscription's digest carries out by email: its producer's and each further one's.
    let emailed =
        nodesOfKind "standingSubscription" doc
        |> List.filter (prop "digest" >> Option.isSome)
        |> List.collect (fun s -> [
            yield! str "producer" s |> Option.toList

            for f in prop "digest" s |> Option.map (elements "further") |> Option.defaultValue [] do
                yield! str "producer" f |> Option.toList
        ])
        |> List.choose narrativeOf.TryFind
        |> Set.ofList

    let inside =
        set [
            "retrieval"
            "toolResult"
            "narrativePublication"
            "browse"
            "teamPublication"
        ]

    for n, reads in knowledgeReads doc do
        let id = str "id" n |> Option.defaultValue "?"

        let identifiedOnly (collection: JsonElement) =
            str "surface" n |> Option.exists inside.Contains
            && (servedPages n
                |> List.forall (fun (page, _, _) -> pages.TryFind page |> Option.forall (citableOn collection)))
            && not (emailed.Contains id)

        for entry in reads do
            match citable.TryFind entry with
            | None -> ()
            | Some collection ->
                match str "audience" collection with
                | None
                | Some "public" -> ()
                | Some "authenticated" when identifiedOnly collection -> ()
                | Some _ -> id, entry
]

/// The two knowledge rules and §P4.24's `knowledgeReads` clause, executed over every vector. A vector
/// refused under a knowledge rule must fail that rule and only it, a `narrative-malformed` vector fails
/// neither knowledge rule, every other vector passes all three, and the accepted vectors must carry a
/// narrative reading an `authenticated` collection inside the deployment, one reading a `public`
/// collection at a surface that leaves it, one reading none beside one that reads, one reading an
/// `uploads` collection, and one reading an `authenticated` collection on a `publication` page, so a vector
/// accepted or refused for the wrong reason goes red.
let narrativeKnowledgeFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let rules = [ "narrative-knowledge-undeclared"; "narrative-knowledge-forbidden" ]
    let mutable inside = false
    let mutable outside = false
    let mutable none = false
    let mutable uploads = false
    let mutable published = false
    let refused = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let undeclared = knowledgeUndeclaredFaults doc
        let forbidden = knowledgeForbiddenFaults doc
        let shape = knowledgeReadsShapeFaults doc

        let faults = [
            "narrative-knowledge-undeclared", sprintf "%A" undeclared, undeclared.IsEmpty
            "narrative-knowledge-forbidden", sprintf "%A" forbidden, forbidden.IsEmpty
            "narrative-malformed", sprintf "%A" shape, shape.IsEmpty
        ]

        match str "reject" e with
        | Some rule when List.contains rule rules ->
            refused.Add rule |> ignore

            for r, detail, meets in faults do
                if r = rule && meets then
                    sprintf "%s: refused as %s, and it meets that rule" id rule
                elif r <> rule && not meets then
                    sprintf "%s: refused as %s, and it also fails %s: %s" id rule r detail
        | Some "narrative-malformed" ->
            if not shape.IsEmpty then
                refused.Add "narrative-malformed" |> ignore

            for r, detail, meets in faults do
                if r <> "narrative-malformed" && not meets then
                    sprintf "%s: refused as narrative-malformed, and it also fails %s: %s" id r detail
        | _ ->
            for r, detail, meets in faults do
                if not meets then
                    sprintf "%s: %s refuses it, and the vector does not say so: %s" id r detail

            if str "kind" e = Some "round-trip" || str "kind" e = Some "accept" then
                let citable = citableCollections doc

                let audiences (reads: string list) =
                    reads |> List.choose (citable.TryFind >> Option.bind (str "audience"))

                for n, reads in knowledgeReads doc do
                    if List.contains "authenticated" (audiences reads) then
                        inside <- true

                    if
                        List.contains "public" (audiences reads)
                        && str "surface" n |> Option.exists (fun s -> s = "export" || s = "email")
                    then
                        outside <- true

                    if reads |> List.exists (uploadCollections doc).Contains then
                        uploads <- true

                    let publicationPages =
                        nodesOfKind "pageRef" doc
                        |> List.filter (fun page -> str "audience" page = Some "publication")
                        |> List.choose (str "id")
                        |> Set.ofList

                    if
                        List.contains "authenticated" (audiences reads)
                        && servedPages n
                           |> List.exists (fun (page, _, _) -> publicationPages.Contains page)
                    then
                        published <- true

                if
                    not (knowledgeReads doc).IsEmpty
                    && nodesOfKind "groundedNarrative" doc
                       |> List.exists (prop "knowledgeReads" >> Option.isNone)
                then
                    none <- true

    for rule in rules do
        if not (refused.Contains rule) then
            sprintf "no vector is refused as %s, so that rule went untested" rule

    if not (refused.Contains "narrative-malformed") then
        "no narrative-malformed vector fails §P4.24's knowledgeReads clause, so it went untested"

    if not inside then
        "no accepted narrative reads an authenticated collection inside the deployment, so §P4.99 went untested"

    if not outside then
        "no accepted narrative reads a public collection at a surface that leaves the deployment, so §P4.99 went untested"

    if not none then
        "no accepted vector carries a narrative reading no knowledge beside one that reads it, so §P3.4 went untested"

    if not uploads then
        "no accepted narrative reads an uploads collection, so §P4.98 went untested"

    if not published then
        "no accepted narrative reads an authenticated collection on a publication page, so §P4.99's named readers went untested"
]

// ── 3h. a narrative's address ────────────────────────────────────────

/// The names of a route's `{name}` captures, in order.
let private routeCaptures (route: string) : string list =
    route.Split '/'
    |> Array.choose (fun segment ->
        if segment.Length > 2 && segment.StartsWith "{" && segment.EndsWith "}" then
            Some(segment.Substring(1, segment.Length - 2))
        else
            None)
    |> List.ofArray

/// The classes §P4.23 refuses under, each with the faults it names. A narrative's pages fail the rule in one of these
/// ways: a latest page at a captured route, a capture its page's route lacks, a capture beside no page, a page two
/// narratives (or one narrative twice) name, two pages of one form, a dated or permalink page selected by no capture, or
/// the set beside the single-page member.
let private narrativePageClasses = [
    "narrative-page-invalid", [ "captured-route"; "capture-undeclared"; "page-twice" ]
    "narrative-page-form-twice", [ "form-twice" ]
    "narrative-page-capture-absent", [ "capture-absent" ]
    "narrative-pages-beside-page", [ "pages-beside-page" ]
]

/// §P4.23, as (class, fault, narrative or page id), over every page a narrative serves in either form (§P3.4).
let private narrativePageFaults (doc: JsonElement) : (string * string * string) list = [
    let routes =
        nodesOfKind "pageRef" doc
        |> List.choose (fun p -> Option.map2 (fun id route -> id, route) (str "id" p) (str "route" p))
        |> Map.ofList

    let narratives = nodesOfKind "groundedNarrative" doc

    for n in narratives do
        let id = str "id" n |> Option.defaultValue "?"

        if (prop "page" n).IsNone && (prop "pageCapture" n).IsSome then
            "narrative-page-invalid", "capture-without-page", id

        if (prop "page" n).IsSome && (prop "pages" n).IsSome then
            "narrative-pages-beside-page", "pages-beside-page", id

        for page, form, capture in servedPages n do
            match form, capture with
            | ("dated" | "permalink"), None -> "narrative-page-capture-absent", "capture-absent", id
            | _ ->
                match routes.TryFind page, capture with
                | Some route, None when not (routeCaptures route).IsEmpty ->
                    "narrative-page-invalid", "captured-route", id
                | Some route, Some name when not (List.contains name (routeCaptures route)) ->
                    "narrative-page-invalid", "capture-undeclared", id
                | _ -> ()

        for _, count in
            elements "pages" n
            |> List.choose (str "form")
            |> List.countBy (fun form -> form) do
            if count > 1 then
                "narrative-page-form-twice", "form-twice", id

    for page, count in
        narratives
        |> List.collect servedPages
        |> List.map (fun (page, _, _) -> page)
        |> List.countBy (fun page -> page) do
        if count > 1 then
            "narrative-page-invalid", "page-twice", page
]

/// §P4.24's clause for `address`, `pageCapture` and a dated page, as (fault, narrative id).
let private addressShapeFaults (doc: JsonElement) : (string * string) list = [
    for n in nodesOfKind "groundedNarrative" doc do
        let id = str "id" n |> Option.defaultValue "?"

        match prop "address" n with
        | Some _ when
            not (
                str "address" n
                |> Option.exists (fun address ->
                    Regex.IsMatch(address, @"\A[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)+\z"))
            )
            ->
            "address", id
        | _ -> ()

        match prop "pageCapture" n with
        | Some _ when (prop "address" n).IsNone -> "capture-without-address", id
        | Some _ when str "pageCapture" n |> Option.forall ((=) "") -> "capture-blank", id
        | _ -> ()

        if
            (prop "address" n).IsNone
            && elements "pages" n |> List.exists (fun e -> str "form" e = Some "dated")
        then
            "dated-without-address", id
]

/// §P4.23 and §P4.24's address clause, executed over every vector. A vector refused under one of §P4.23's classes must
/// fail §P4.23 under that class only and not the clause, a `narrative-malformed` vector must not fail §P4.23, and every
/// other vector passes both; each fault §P4.23 names must be exhibited by a vector refused under its class, the clause's
/// dated-page fault by a `narrative-malformed` vector, and the accepted vectors must carry a narrative selecting its
/// page's narrative by a capture, one published under an address with no page, and one serving a latest, a dated and a
/// permalink page over one run, so a vector accepted or refused for the wrong reason goes red.
let narrativeAddressFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let classes = narrativePageClasses |> List.map fst
    let registered = strings (prop "refusalClasses" p.Registry)

    for c in classes do
        if not (List.contains c registered) then
            sprintf "%s: §P4.23 refuses under it, and the registry does not list it" c

    let mutable captured = false
    let mutable unpaged = false
    let mutable everyForm = false
    let exhibited = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let page = narrativePageFaults doc
        let shape = addressShapeFaults doc

        match str "reject" e with
        | Some refusal when List.contains refusal classes ->
            if page |> List.exists (fun (c, _, _) -> c = refusal) |> not then
                sprintf "%s: refused as %s, and it meets that rule" id refusal

            for c, fault, at in page do
                if c = refusal then
                    exhibited.Add fault |> ignore
                else
                    sprintf "%s: refused as %s, and it also fails %s (%s at %s)" id refusal c fault at

            if not shape.IsEmpty then
                sprintf "%s: refused as %s, and it also fails narrative-malformed: %A" id refusal shape
        | Some "narrative-malformed" ->
            for fault, _ in shape do
                exhibited.Add fault |> ignore

            if not page.IsEmpty then
                sprintf "%s: refused as narrative-malformed, and it also fails §P4.23: %A" id page
        | _ ->
            if not page.IsEmpty then
                sprintf "%s: §P4.23 refuses it, and the vector does not say so: %A" id page

            if not shape.IsEmpty then
                sprintf "%s: narrative-malformed refuses it, and the vector does not say so: %A" id shape

            if str "kind" e = Some "round-trip" || str "kind" e = Some "accept" then
                for n in nodesOfKind "groundedNarrative" doc do
                    if (prop "pageCapture" n).IsSome then
                        captured <- true

                    if (prop "address" n).IsSome && servedPages n |> List.isEmpty then
                        unpaged <- true

                    let forms = elements "pages" n |> List.choose (str "form") |> Set.ofList

                    if forms = set [ "latest"; "dated"; "permalink" ] then
                        everyForm <- true

    for c, faults in narrativePageClasses do
        for fault in faults do
            if not (exhibited.Contains fault) then
                sprintf "no %s vector exhibits the fault %s, so that clause of §P4.23 went untested" c fault

    for fault in [ "address"; "capture-without-address"; "dated-without-address" ] do
        if not (exhibited.Contains fault) then
            sprintf "no narrative-malformed vector exhibits §P4.24's %s fault, so that clause went untested" fault

    if not captured then
        "no accepted narrative selects its page's narrative by a capture, so §P3.4's pageCapture went untested"

    if not unpaged then
        "no accepted narrative is published under an address beside no page, so §P3.4's address went untested"

    if not everyForm then
        "no accepted narrative serves a latest, a dated and a permalink page over one run, so §P3.4's pages went untested"
]

/// The forms the surface binding gives a narrative's pages that select by a capture, each with the case of forge's
/// capture union it reduces to (§P3.4).
let private pageForms (binding: JsonElement) : (string * string) list =
    prop "groundedNarrative" binding
    |> Option.bind (prop "pages")
    |> Option.bind (prop "forms")
    |> members
    |> List.map (fun (form, case) ->
        form,
        (if case.ValueKind = JsonValueKind.String then
             case.GetString()
         else
             "?"))

/// What a composition's narratives reduce to on forge's declared pages (§P3.4), as (narrative id, page id, capture):
/// one per page each narrative serves, in either form, with the capture its `ServedNarrative` selects the narrative by.
/// The capture is made from the case the surface binding gives the page's form and the entry's capture name, and is
/// `None` for a form the binding gives no case, the latest.
let reduceNarrativePages
    (binding: JsonElement)
    (doc: JsonElement)
    : (string * string * ToolUp.PublicRendering.NarrativeCapture option) list =
    let forms = pageForms binding |> Map.ofList

    let cases =
        FSharpType.GetUnionCases typeof<ToolUp.PublicRendering.NarrativeCapture>
        |> Array.map (fun c -> c.Name, c)
        |> Map.ofArray

    [
        for n in nodesOfKind "groundedNarrative" doc do
            for page, form, capture in servedPages n do
                let served =
                    match forms.TryFind form |> Option.bind cases.TryFind, capture with
                    | Some case, Some name ->
                        Some(FSharpValue.MakeUnion(case, [| box name |]) :?> ToolUp.PublicRendering.NarrativeCapture)
                    | _ -> None

                str "id" n |> Option.defaultValue "?", page, served
    ]

// ── 3i. an answer gate ───────────────────────────────────────────────

/// Whether the composition's layers carry model inference: `ai`, or `rag`, which subsumes it (§P4.2).
let private modelInferenceComposed (doc: JsonElement) : bool =
    stringArray "layers" doc
    |> Option.exists (List.exists (fun layer -> layer = "ai" || layer = "rag"))

/// Whether a gate's mode is a registered one that verifies: every registered mode but `off` (§P2.28).
let private verifies (modes: string list) (gate: JsonElement) =
    str "mode" gate
    |> Option.exists (fun mode -> mode <> "off" && List.contains mode modes)

/// §P2.28, as the id of each answer gate whose mode is outside the registry's vocabulary. A gate with no
/// mode, or one that is not a string, is the core's to refuse, so it is not judged here.
let private answerGateModeFaults (modes: string list) (doc: JsonElement) : string list = [
    for n in nodesOfKind "answerGate" doc do
        match str "mode" n with
        | Some mode when not (List.contains mode modes) -> str "id" n |> Option.defaultValue "?"
        | _ -> ()
]

/// §P4.101, as the id of each answer gate a composition with no model-inference layer carries.
let private answerGateAiFaults (doc: JsonElement) : string list =
    if modelInferenceComposed doc then
        []
    else
        nodesOfKind "answerGate" doc |> List.map (str "id" >> Option.defaultValue "?")

/// §P4.102, as the id of each gate that verifies in a composition with no fact tier. A gate §P4.101
/// refuses is not judged here.
let private answerGateTierFaults (modes: string list) (doc: JsonElement) : string list =
    if factTierComposed doc || not (modelInferenceComposed doc) then
        []
    else
        nodesOfKind "answerGate" doc
        |> List.filter (verifies modes)
        |> List.map (str "id" >> Option.defaultValue "?")

/// The answer gate's mode vocabulary and its two rules, executed over every vector with `read` supplying
/// each composition. A vector refused under one of them must fail it and neither other, every other vector
/// must pass all three, an accepted vector must carry a gate that verifies, and the registry must list each
/// class, so a vector accepted or refused for the wrong reason goes red.
let answerGateFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let modes = tokensOf p "answerGate.mode" |> Option.bind (prop "tokens") |> strings
    let rules = [ "answer-gate-without-ai"; "answer-gate-without-tier" ]
    let mutable verifying = 0
    let refused = Collections.Generic.HashSet<string>()

    if modes.IsEmpty then
        "the registry declares no answerGate.mode vocabulary"

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let gates = nodesOfKind "answerGate" doc

        let failed =
            [
                "token-unregistered", answerGateModeFaults modes doc
                "answer-gate-without-ai", answerGateAiFaults doc
                "answer-gate-without-tier", answerGateTierFaults modes doc
            ]
            |> List.filter (snd >> List.isEmpty >> not)
            |> List.map fst

        match str "reject" e with
        | Some rule when List.contains rule rules || rule = "token-unregistered" && not gates.IsEmpty ->
            refused.Add rule |> ignore

            if gates.IsEmpty then
                sprintf "%s: refused as %s, and it carries no answer gate" id rule
            elif not (List.contains rule failed) then
                sprintf "%s: refused as %s, and its answer gate meets that rule" id rule

            for other in failed |> List.filter ((<>) rule) do
                sprintf "%s: refused as %s, and its answer gate also fails %s" id rule other
        | _ ->
            for rule in failed do
                sprintf "%s: its answer gate is refused as %s, and the vector does not say so" id rule

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            if accepted && gates |> List.exists (verifies modes) then
                verifying <- verifying + 1

    let registered = strings (prop "refusalClasses" p.Registry)

    for rule in "token-unregistered" :: rules do
        if not (refused.Contains rule) then
            sprintf "no answer-gate vector is refused as %s, so that rule went untested" rule

    for rule in rules do
        if not (List.contains rule registered) then
            sprintf "the registry does not list %s, which the document refuses an answer gate under" rule

    if verifying = 0 then
        "no accepted vector carries an answer gate that verifies, so §P3.22 went untested"
]

// ── 3i'. modelled facts ──────────────────────────────────────────────

/// Whether a `modelledFacts` node gives the assistant its tools: `assistantTools` written `"true"` (§P3.27).
let private givesTools (n: JsonElement) = str "assistantTools" n = Some "true"

/// §P2.33, as the id of each `modelledFacts` node whose backend is outside the registry's vocabulary. An
/// absent backend is the default, and one that is not a string is the core's to refuse.
let private modelledBackendFaults (backends: string list) (doc: JsonElement) : string list = [
    for n in nodesOfKind "modelledFacts" doc do
        match str "backend" n with
        | Some backend when not (List.contains backend backends) -> str "id" n |> Option.defaultValue "?"
        | _ -> ()
]

/// §P4.120, as the id of each node giving tools in a composition with no model-inference layer.
let private modelledToolsAiFaults (doc: JsonElement) : string list =
    if modelInferenceComposed doc then
        []
    else
        nodesOfKind "modelledFacts" doc
        |> List.filter givesTools
        |> List.map (str "id" >> Option.defaultValue "?")

/// §P4.121, as the id of each node giving tools in a composition with no fact tier. A node §P4.120
/// refuses is not judged here.
let private modelledToolsTierFaults (doc: JsonElement) : string list =
    if factTierComposed doc || not (modelInferenceComposed doc) then
        []
    else
        nodesOfKind "modelledFacts" doc
        |> List.filter givesTools
        |> List.map (str "id" >> Option.defaultValue "?")

/// The modelled-facts backend vocabulary and the tools' two rules, executed over every vector with `read`
/// supplying each composition. A vector refused under one of them must fail it and neither other, every other
/// vector must pass all three, an accepted vector must carry a node that gives tools, and the registry must
/// list each class, so a vector accepted or refused for the wrong reason goes red.
let modelledFactsFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let backends =
        tokensOf p "modelledFacts.backend" |> Option.bind (prop "tokens") |> strings

    let rules = [ "modelled-fact-tools-without-ai"; "modelled-fact-tools-without-tier" ]
    let mutable giving = 0
    let refused = Collections.Generic.HashSet<string>()

    if backends.IsEmpty then
        "the registry declares no modelledFacts.backend vocabulary"

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let nodes = nodesOfKind "modelledFacts" doc

        let failed =
            [
                "token-unregistered", modelledBackendFaults backends doc
                "modelled-fact-tools-without-ai", modelledToolsAiFaults doc
                "modelled-fact-tools-without-tier", modelledToolsTierFaults doc
            ]
            |> List.filter (snd >> List.isEmpty >> not)
            |> List.map fst

        match str "reject" e with
        | Some rule when List.contains rule rules || rule = "token-unregistered" && not nodes.IsEmpty ->
            refused.Add rule |> ignore

            if nodes.IsEmpty then
                sprintf "%s: refused as %s, and it carries no modelledFacts" id rule
            elif not (List.contains rule failed) then
                sprintf "%s: refused as %s, and its modelledFacts meets that rule" id rule

            for other in failed |> List.filter ((<>) rule) do
                sprintf "%s: refused as %s, and its modelledFacts also fails %s" id rule other
        | _ ->
            for rule in failed do
                sprintf "%s: its modelledFacts is refused as %s, and the vector does not say so" id rule

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            if accepted && nodes |> List.exists givesTools then
                giving <- giving + 1

    let registered = strings (prop "refusalClasses" p.Registry)

    for rule in "token-unregistered" :: rules do
        if not (refused.Contains rule) then
            sprintf "no modelled-facts vector is refused as %s, so that rule went untested" rule

    for rule in rules do
        if not (List.contains rule registered) then
            sprintf "the registry does not list %s, which the document refuses a modelledFacts under" rule

    if giving = 0 then
        "no accepted vector carries a modelledFacts that gives its tools, so §P3.27 went untested"
]

// ── 3i''. the signer of grounding certificates ───────────────────────

/// The `artefactSigner` selections a composition makes where §P4.1 admits a selection, under the root's
/// `serverConfig`. A selection anywhere else is `containment-invalid`, and neither rule below judges it.
let private signerSelections (doc: JsonElement) : JsonElement list = [
    for config in elements "children" doc do
        if str "kind" config = Some "serverConfig" then
            for selection in elements "children" config do
                if
                    str "kind" selection = Some "companionSelection"
                    && str "slot" selection = Some "artefactSigner"
                then
                    selection
]

/// §P4.124, as the id of each signer a composition with no fact tier selects.
let private signerTierFaults (doc: JsonElement) : string list =
    if factTierComposed doc then
        []
    else
        signerSelections doc |> List.map (str "id" >> Option.defaultValue "?")

/// §P4.125, as the id of each signer past the first that a composition over a fact tier selects. Signers §P4.124
/// refuses are not judged here.
let private signerDuplicateFaults (doc: JsonElement) : string list =
    match signerSelections doc with
    | _ :: rest when factTierComposed doc -> rest |> List.map (str "id" >> Option.defaultValue "?")
    | _ -> []

/// The signer's token and its two rules, executed over every vector with `read` supplying each composition. A vector
/// refused under one rule must fail it and not the other, every other vector must pass both, an accepted vector must
/// select one signer, and the registry must list the token and each class, so a vector accepted or refused for the
/// wrong reason goes red.
let artefactSignerFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let rules = [ "artefact-signer-without-tier"; "artefact-signer-duplicate" ]
    let mutable signing = 0
    let refused = Collections.Generic.HashSet<string>()

    let slots =
        tokensOf p "companionSelection.slot" |> Option.bind (prop "tokens") |> strings

    if not (List.contains "artefactSigner" slots) then
        "the registry does not register the artefactSigner slot, which §P4.124 and §P4.125 judge"

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let signers = signerSelections doc

        let failed =
            [
                "artefact-signer-without-tier", signerTierFaults doc
                "artefact-signer-duplicate", signerDuplicateFaults doc
            ]
            |> List.filter (snd >> List.isEmpty >> not)
            |> List.map fst

        match str "reject" e with
        | Some rule when List.contains rule rules ->
            refused.Add rule |> ignore

            if signers.IsEmpty then
                sprintf "%s: refused as %s, and it selects no signer" id rule
            elif not (List.contains rule failed) then
                sprintf "%s: refused as %s, and its signers meet that rule" id rule

            for other in failed |> List.filter ((<>) rule) do
                sprintf "%s: refused as %s, and its signers also fail %s" id rule other
        | _ ->
            for rule in failed do
                sprintf "%s: its signers are refused as %s, and the vector does not say so" id rule

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            if accepted && signers.Length = 1 then
                signing <- signing + 1

    let registered = strings (prop "refusalClasses" p.Registry)

    for rule in rules do
        if not (refused.Contains rule) then
            sprintf "no signer vector is refused as %s, so that rule went untested" rule

        if not (List.contains rule registered) then
            sprintf "the registry does not list %s, which the document refuses a signer under" rule

    if signing = 0 then
        "no accepted vector selects a signer, so §P2.3's artefactSigner went untested"
]

// ── 3i'''. a signed start ─────────────────────────────────────────────

/// A trusted key's fingerprint, as §P3.28 states it: `sha256:` and the 64 lowercase hexadecimal digits of the digest.
let private fingerprint = Regex(@"\Asha256:[0-9a-f]{64}\z")

/// §P4.126, as the id of each `signedStart` that carries no `trustedKeys`.
let private startKeyAbsentFaults (doc: JsonElement) : string list = [
    for n in nodesOfKind "signedStart" doc do
        if (prop "trustedKeys" n).IsNone then
            str "id" n |> Option.defaultValue "?"
]

/// §P4.127, as the id of each `signedStart` whose `trustedKeys` is carried and is not one or two distinct fingerprints.
/// A node §P4.126 refuses is not judged here.
let private startKeyMalformedFaults (doc: JsonElement) : string list = [
    for n in nodesOfKind "signedStart" doc do
        match prop "trustedKeys" n with
        | None -> ()
        | Some keys ->
            let items = elements "trustedKeys" n

            let prints =
                items
                |> List.filter (fun k -> k.ValueKind = JsonValueKind.String)
                |> List.map _.GetString()

            if
                keys.ValueKind <> JsonValueKind.Array
                || items.IsEmpty
                || items.Length > 2
                || prints.Length <> items.Length
                || not (List.forall (fun (k: string) -> fingerprint.IsMatch k) prints)
                || List.distinct prints <> prints
            then
                str "id" n |> Option.defaultValue "?"
]

/// §P2.35 and §P2.36, as the member of each `signedStart` that names a token outside its vocabulary.
let private startTokenFaults (p: Profile) (doc: JsonElement) : string list = [
    for n in nodesOfKind "signedStart" doc do
        for name in [ "profile"; "lowestLevel" ] do
            let registered =
                tokensOf p ("signedStart." + name) |> Option.bind (prop "tokens") |> strings

            match str name n with
            | Some token when not (List.contains token registered) -> "signedStart." + name
            | _ -> ()
]

/// §P4.1's at-most-one, as the id of each `signedStart` past the first a composition carries.
let private startTwiceFaults (doc: JsonElement) : string list =
    match nodesOfKind "signedStart" doc with
    | _ :: rest -> rest |> List.map (str "id" >> Option.defaultValue "?")
    | [] -> []

/// A signed start's vocabularies, its two rules and its at-most-one, executed over every vector with `read` supplying
/// each composition. A vector refused under one must fail it and no other, every other vector must pass all four, an
/// accepted vector must declare a signed start stating every member and trusting two keys, every class must be refused
/// by a vector, and the registry must list each class, so a vector accepted or refused for the wrong reason goes red.
let signedStartFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let rules = [ "signed-start-key-absent"; "signed-start-key-malformed" ]
    let judged = "token-unregistered" :: "containment-invalid" :: rules
    let mutable declaring = 0
    let refused = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let nodes = nodesOfKind "signedStart" doc

        let failed =
            [
                "token-unregistered", startTokenFaults p doc
                "containment-invalid", startTwiceFaults doc
                "signed-start-key-absent", startKeyAbsentFaults doc
                "signed-start-key-malformed", startKeyMalformedFaults doc
            ]
            |> List.filter (snd >> List.isEmpty >> not)
            |> List.map fst

        match str "reject" e with
        | Some rule when List.contains rule rules || List.contains rule judged && not nodes.IsEmpty ->
            refused.Add rule |> ignore

            if nodes.IsEmpty then
                sprintf "%s: refused as %s, and it declares no signed start" id rule
            elif not (List.contains rule failed) then
                sprintf "%s: refused as %s, and its signed start meets that rule" id rule

            for other in failed |> List.filter ((<>) rule) do
                sprintf "%s: refused as %s, and its signed start also fails %s" id rule other
        | _ ->
            for rule in failed do
                sprintf "%s: its signed start is refused as %s, and the vector does not say so" id rule

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            if
                accepted
                && nodes
                   |> List.exists (fun n ->
                       [ "profile"; "lowestLevel" ] |> List.forall (fun m -> (str m n).IsSome)
                       && (elements "trustedKeys" n).Length = 2)
            then
                declaring <- declaring + 1

    let registered = strings (prop "refusalClasses" p.Registry)

    for rule in judged do
        if not (refused.Contains rule) then
            sprintf "no signed-start vector is refused as %s, so that rule went untested" rule

    for rule in rules do
        if not (List.contains rule registered) then
            sprintf "the registry does not list %s, which the document refuses a signed start under" rule

    if declaring = 0 then
        "no accepted vector declares a signed start stating every member over two keys, so §P3.28 went untested"
]

// ── 3j. a schedule's time zone ───────────────────────────────────────

/// The node kinds whose schedule may name a zone (§P4.103).
let private zonedKinds = [ "standingSubscription"; "dataDelivery"; "groundedNarrative" ]

/// Where a node's `timeZone` stands, as the class that refuses it standing there (§P4.24, §P4.57), or
/// `None` where it stands beside a schedule: on a subscription, a pull, or a narrative with a cadence.
let private zonePlacementFault (kind: string) (n: JsonElement) : string option =
    match kind with
    | "groundedNarrative" when (prop "cadence" n).IsNone -> Some "narrative-malformed"
    | "dataDelivery" when str "mode" n <> Some "scheduledPull" -> Some "delivery-member-unfit"
    | _ -> None

/// Each node carrying a `timeZone`, as (kind, node, its zone when it is a string). A zone that is not a
/// string is the core's to refuse, so it is not judged here.
let private zonedNodes (doc: JsonElement) = [
    for kind in zonedKinds do
        for n in nodesOfKind kind doc do
            if (prop "timeZone" n).IsSome then
                kind, n, str "timeZone" n
]

/// §P4.103, as the kind of each node whose zone stands beside a schedule and is not one this host
/// resolves as an IANA zone: the profile's rule, answered by forge's own resolver.
let private zoneUnknownFaults (doc: JsonElement) : string list = [
    for kind, n, zone in zonedNodes doc do
        match zone with
        | Some zone when (zonePlacementFault kind n).IsNone ->
            if Result.isError (ToolUp.Platform.Jobs.CronExpression.tryScheduleZone zone) then
                kind
        | _ -> ()
]

/// §P4.24's and §P4.57's zone clauses, as the class refusing each zone that stands beside no schedule.
let private zonePlacementFaults (doc: JsonElement) : string list = [
    for kind, n, _ in zonedNodes doc do
        yield! Option.toList (zonePlacementFault kind n)
]

/// §P4.103 and the zone clauses of §P4.24 and §P4.57, executed over every vector with `read` supplying each
/// composition. A `schedule-zone-unknown` vector must fail that rule and no zone clause; a vector refused
/// under a zone clause must fail it and not §P4.103; every other vector's zones pass all three. Every
/// kind must carry a known zone in an accepted vector and an unknown one in a refused vector, each clause
/// must be refused by a vector, and the registry must list the class, so a vector accepted or refused for
/// the wrong reason goes red.
let scheduleZoneFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let rule = "schedule-zone-unknown"
    let clauses = [ "narrative-malformed"; "delivery-member-unfit" ]
    let accepted = Collections.Generic.HashSet<string>()
    let refusedKinds = Collections.Generic.HashSet<string>()
    let refusedClauses = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let unknown = zoneUnknownFaults doc
        let placed = zonePlacementFaults doc |> List.distinct

        match str "reject" e with
        | Some r when r = rule ->
            if unknown.IsEmpty then
                sprintf "%s: refused as %s, and every zone it names is known" id rule

            for clause in placed do
                sprintf "%s: refused as %s, and a zone of it also fails %s" id rule clause

            for kind in unknown do
                refusedKinds.Add kind |> ignore
        | Some r when List.contains r clauses ->
            if List.contains r placed then
                refusedClauses.Add r |> ignore

            if not unknown.IsEmpty then
                sprintf "%s: refused as %s, and a zone of it also fails %s" id r rule

            for clause in placed |> List.filter ((<>) r) do
                sprintf "%s: refused as %s, and a zone of it also fails %s" id r clause
        | _ ->
            if not unknown.IsEmpty then
                sprintf "%s: %s refuses a zone of it, and the vector does not say so" id rule

            for clause in placed do
                sprintf "%s: %s refuses a zone of it, and the vector does not say so" id clause

            if str "kind" e = Some "round-trip" || str "kind" e = Some "accept" then
                for kind, n, zone in zonedNodes doc do
                    if zone.IsSome && (zonePlacementFault kind n).IsNone then
                        accepted.Add kind |> ignore

    for kind in zonedKinds do
        if not (accepted.Contains kind) then
            sprintf "no accepted vector carries a %s naming a zone, so §P4.103 went untested for it" kind

        if not (refusedKinds.Contains kind) then
            sprintf "no %s vector names a %s's unknown zone, so §P4.103 went untested for it" rule kind

    for clause in clauses do
        if not (refusedClauses.Contains clause) then
            sprintf "no %s vector places a zone where it fails that rule, so its zone clause went untested" clause

    if not (List.contains rule (strings (prop "refusalClasses" p.Registry))) then
        sprintf "the registry does not list %s, which the document refuses a zone under" rule
]

// ── 3k. a subscription's audience ────────────────────────────────────

/// The classes a subscription's addressing is refused under (§P4.48, §P4.104, §P4.105, §P4.122).
let private addressingRules = [
    "subscription-recipients-empty"
    "subscription-addressed-twice"
    "subscription-audience-undeclared"
    "subscription-operational-recipients-unfit"
    "subscription-operational-recipients-twice"
]

/// A reader a publication names, and an audience a subscription names: non-empty, and carrying no white
/// space, no control character, no `,` and no `:` (§P4.31).
let private readerName (name: string) =
    name <> ""
    && name
       |> Seq.forall (fun c -> not (Char.IsWhiteSpace c || Char.IsControl c || c = ',' || c = ':'))

/// §P4.48, §P4.104, §P4.105 and §P4.122, as the class refusing each subscription's addressing. Presence decides
/// §P4.48, and a subscription it refuses for carrying both members is not also judged by the others. Operational
/// recipients given both ways beside an audience are §P4.122's, and not also §P4.105's.
let private addressingFaults (doc: JsonElement) : string list =
    let readers =
        nodesOfKind "pageRef" doc
        |> List.filter (fun n -> str "audience" n = Some "publication")
        |> List.collect (prop "readers" >> strings)
        |> Set.ofList

    [
        for n in nodesOfKind "standingSubscription" doc do
            let recipients = prop "recipients" n
            let audience = prop "audience" n
            let operational = prop "operationalRecipients" n
            let setting = prop "operationalRecipientsSetting" n

            match recipients, audience with
            | Some _, Some _ -> "subscription-addressed-twice"
            | None, None -> "subscription-recipients-empty"
            | Some _, None ->
                if strings recipients |> List.forall String.IsNullOrWhiteSpace then
                    "subscription-recipients-empty"
            | None, Some _ ->
                match str "audience" n with
                | Some name when readerName name && readers.Contains name -> ()
                | _ -> "subscription-audience-undeclared"

            match recipients, audience, operational, setting with
            | Some _, Some _, _, _
            | _, _, None, None -> ()
            | _, Some _, Some _, Some _ -> "subscription-operational-recipients-twice"
            | _, audience, Some _, _ ->
                let named = strings operational

                if
                    audience.IsNone
                    || named.IsEmpty
                    || named |> List.exists String.IsNullOrWhiteSpace
                    || List.length (List.distinct named) <> List.length named
                then
                    "subscription-operational-recipients-unfit"
            | _, audience, None, Some _ ->
                match str "operationalRecipientsSetting" n with
                | Some name when audience.IsSome && Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]*\z") -> ()
                | _ -> "subscription-operational-recipients-unfit"
    ]

/// §P4.48, §P4.104, §P4.105 and §P4.122, executed over every vector with `read` supplying each composition. A
/// vector refused under one of the five classes must fail that rule and no other; every other vector's
/// subscriptions must pass all of them. Each class must be refused by a vector and listed by the registry, and an
/// accepted vector must address a subscription to an audience with an operational recipient given each way, the
/// setting supplied by the vector's environment, so a vector accepted or refused for the wrong reason goes red.
let audienceFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let refused = Collections.Generic.HashSet<string>()
    let mutable addressed = 0
    let mutable configured = 0

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let failed = addressingFaults doc |> List.distinct

        match str "reject" e with
        | Some rule when List.contains rule addressingRules ->
            refused.Add rule |> ignore

            if not (List.contains rule failed) then
                sprintf "%s: refused as %s, and its subscriptions meet that rule" id rule

            for other in failed |> List.filter ((<>) rule) do
                sprintf "%s: refused as %s, and a subscription of it also fails %s" id rule other
        | _ ->
            for rule in failed do
                sprintf "%s: %s refuses a subscription of it, and the vector does not say so" id rule

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            if
                accepted
                && nodesOfKind "standingSubscription" doc
                   |> List.exists (fun n -> (prop "audience" n).IsSome && (prop "operationalRecipients" n).IsSome)
            then
                addressed <- addressed + 1

            if accepted then
                for setting in
                    nodesOfKind "standingSubscription" doc
                    |> List.choose (str "operationalRecipientsSetting") do
                    match vectorEnvironment e |> Option.bind (Map.tryFind setting) with
                    | Some value when value.Split(',') |> Array.exists (String.IsNullOrWhiteSpace >> not) ->
                        configured <- configured + 1
                    | _ ->
                        sprintf
                            "%s: a subscription names its operational recipients by %s, and the vector's environment supplies none"
                            id
                            setting

    let registered = strings (prop "refusalClasses" p.Registry)

    for rule in addressingRules do
        if not (refused.Contains rule) then
            sprintf "no vector is refused as %s, so that rule went untested" rule

        if not (List.contains rule registered) then
            sprintf "the registry does not list %s, which the document refuses a subscription's addressing under" rule

    if addressed = 0 then
        "no accepted vector addresses a subscription to an audience with an operational recipient, so §P3.14's audience went untested"

    if configured = 0 then
        "no accepted vector names a subscription's operational recipients by a setting, so §P3.14's setting form went untested"
]

// ── 3k2. a subscription's page ───────────────────────────────────────

/// §P4.123, as (subscription id, fault): each subscription naming a page its producer's narrative does not serve as its
/// latest or by permalink. `undeclared` is a page that narrative does not serve at all; `dated` one it serves dated. A
/// subscription whose producer, or that producer's narrative, is undeclared is §P4.46's and is not judged here.
let private subscriptionPageFaults (doc: JsonElement) : (string * string) list = [
    let byId kind =
        nodesOfKind kind doc
        |> List.choose (fun n -> str "id" n |> Option.map (fun id -> id, n))
        |> Map.ofList

    let producers = byId "reportProducer"
    let narratives = byId "groundedNarrative"

    for n in nodesOfKind "standingSubscription" doc do
        match str "page" n with
        | None -> ()
        | Some page ->
            let narrative =
                str "producer" n
                |> Option.bind producers.TryFind
                |> Option.bind (str "narrative")
                |> Option.bind narratives.TryFind

            match narrative with
            | None -> ()
            | Some narrative ->
                let id = str "id" n |> Option.defaultValue "?"

                match servedPages narrative |> List.tryFind (fun (served, _, _) -> served = page) with
                | Some(_, ("latest" | "permalink"), _) -> ()
                | Some _ -> id, "dated"
                | None -> id, "undeclared"
]

/// §P4.123, executed over every vector with `read` supplying each composition. A vector refused as
/// `subscription-page-undeclared` must fail it and every other vector's subscriptions must meet it; the rejects must
/// exhibit both faults, an accepted vector must link a subscription by permalink and one at a latest page, and the
/// registry must list the class, so a vector accepted or refused for the wrong reason goes red.
let subscriptionPageFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let rule = "subscription-page-undeclared"
    let exhibited = Collections.Generic.HashSet<string>()
    let linked = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let faults = subscriptionPageFaults doc

        match str "reject" e with
        | Some r when r = rule ->
            if faults.IsEmpty then
                sprintf "%s: refused as %s, and its subscriptions name only pages their narratives serve" id rule

            for _, fault in faults do
                exhibited.Add fault |> ignore
        | _ ->
            for subscription, fault in faults do
                sprintf "%s: %s refuses subscription %s (%s), and the vector does not say so" id rule subscription fault

            if str "kind" e = Some "round-trip" || str "kind" e = Some "accept" then
                let producers =
                    nodesOfKind "reportProducer" doc
                    |> List.choose (fun n -> Option.map2 (fun i v -> i, v) (str "id" n) (str "narrative" n))
                    |> Map.ofList

                let narratives =
                    nodesOfKind "groundedNarrative" doc
                    |> List.choose (fun n -> str "id" n |> Option.map (fun i -> i, n))
                    |> Map.ofList

                for n in nodesOfKind "standingSubscription" doc do
                    match
                        str "page" n,
                        str "producer" n
                        |> Option.bind producers.TryFind
                        |> Option.bind narratives.TryFind
                    with
                    | Some page, Some narrative ->
                        for served, form, _ in servedPages narrative do
                            if served = page then
                                linked.Add form |> ignore
                    | _ -> ()

    for fault in [ "undeclared"; "dated" ] do
        if not (exhibited.Contains fault) then
            sprintf
                "no %s vector names a page its producer's narrative serves %s, so that clause went untested"
                rule
                fault

    for form in [ "permalink"; "latest" ] do
        if not (linked.Contains form) then
            sprintf "no accepted vector links a subscription to a %s page, so §P3.14's page went untested for it" form

    if not (List.contains rule (strings (prop "refusalClasses" p.Registry))) then
        sprintf "the registry does not list %s, which the document refuses a subscription's page under" rule
]

// ── 3l. a composition's declared forecasts ───────────────────────────

/// The classes a `forecasts` node is refused under (§P4.106 to §P4.109).
let private forecastRules = [
    "forecast-metric-undeclared"
    "forecast-calendar-unresolved"
    "forecast-name-duplicate"
    "forecast-malformed"
]

/// §P3.23's count string: a whole number with no sign and no leading zero, no larger than an int.
let private countString (s: string option) : int option =
    match s with
    | Some s when Regex.IsMatch(s, @"^(0|[1-9][0-9]*)$") ->
        match Int32.TryParse(s, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
        | true, n -> Some n
        | _ -> None
    | _ -> None

/// §P3.23's decimal string: ASCII digits, then optionally `.` and ASCII digits.
let private decimalString (s: string option) : decimal option =
    match s with
    | Some s when Regex.IsMatch(s, @"^[0-9]+(\.[0-9]+)?$") ->
        match
            Decimal.TryParse(
                s,
                Globalization.NumberStyles.AllowDecimalPoint,
                Globalization.CultureInfo.InvariantCulture
            )
        with
        | true, d -> Some d
        | _ -> None
    | _ -> None

/// A forecast's name and an event's: one or more ASCII letters, digits, `-` and `_`.
let private isForecastName (s: string) =
    s <> ""
    && s |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '-' || c = '_')

/// Each token a `forecasts` node carries, with the slot registering it (§P2.29).
let private forecastTokens (node: JsonElement) : (string * string) list = [
    for d in elements "declarations" node do
        for slot, value in
            [
                "forecasts.declarations.method", str "method" d
                "forecasts.declarations.period", str "period" d
                "forecasts.declarations.errorMeasure", str "errorMeasure" d
                "forecasts.declarations.rounding.mode", prop "rounding" d |> Option.bind (str "mode")
                "forecasts.declarations.format.kind", prop "format" d |> Option.bind (str "kind")
                "forecasts.declarations.format.scale", prop "format" d |> Option.bind (str "scale")
            ] do
            match value with
            | Some token -> slot, token
            | None -> ()

    match prop "calendar" node |> Option.bind (str "period") with
    | Some token -> "forecasts.calendar.period", token
    | None -> ()
]

/// The metric of every column of every fact table's definition the composition declares (§P4.106).
let private tableMetrics (doc: JsonElement) : Set<string> =
    set [
        for m in nodesOfKind "moduleRef" doc do
            for table in elements "factTables" m do
                for column in
                    prop "definition" table
                    |> Option.map (elements "columns")
                    |> Option.defaultValue [] do
                    match str "metric" column with
                    | Some metric -> metric
                    | None -> ()
    ]

/// The event columns of the dataset a node's calendar names, when §P4.107 admits it as a calendar's: the
/// registry's fixed columns in order, then only event columns of the registry's type with a name.
let private calendarEvents (p: Profile) (doc: JsonElement) (node: JsonElement) : string list option =
    let kind = p.Registry |> prop "nodeKinds" |> Option.bind (prop "forecasts")

    let fixedColumns = [
        for c in kind |> Option.map (elements "calendarColumns") |> Option.defaultValue [] -> str "name" c, str "type" c
    ]

    let eventType = kind |> Option.bind (str "calendarEventColumnType")

    match prop "calendar" node |> Option.bind (str "dataset") with
    | None -> None
    | Some dataset ->
        nodesOfKind "referenceData" doc
        |> List.tryFind (fun r -> str "id" r = Some dataset)
        |> Option.bind (fun r ->
            let columns = [ for c in elements "columns" r -> str "name" c, str "type" c ]

            match List.splitAt (min fixedColumns.Length columns.Length) columns with
            | head, events when
                not fixedColumns.IsEmpty
                && eventType.IsSome
                && head = fixedColumns
                && events
                   |> List.forall (fun (name, t) -> t = eventType && name |> Option.exists isForecastName)
                ->
                Some(events |> List.choose fst)
            | _ -> None)

/// The case of a token's union the surface binding reduces it to, made with `args`; none when the binding
/// names no case for the token or the case takes other arguments.
let private forecastCase<'T> (p: Profile) (binding: string) (token: string) (args: obj array) : 'T option =
    p.Binding
    |> prop "forecasts"
    |> Option.bind (prop "tokens")
    |> Option.bind (prop binding)
    |> Option.bind (prop "tokens")
    |> Option.bind (str token)
    |> Option.bind (fun case -> FSharpType.GetUnionCases typeof<'T> |> Array.tryFind (fun c -> c.Name = case))
    |> Option.filter (fun c -> c.GetFields().Length = args.Length)
    |> Option.map (fun c -> FSharpValue.MakeUnion(c, args) :?> 'T)

/// A declaration object reduced, as §P3.23 states, to the `ForecastDeclaration` forge holds; none when a
/// member is missing or outside its grammar, which is the composition's own refusal and not forge's.
let private reduceDeclaration (p: Profile) (d: JsonElement) : ToolUp.Facts.ForecastDeclaration option =
    let format =
        prop "format" d
        |> Option.bind (fun f ->
            match str "kind" f with
            | Some "currency" ->
                str "code" f
                |> Option.bind (fun code ->
                    forecastCase<ToolUp.Facts.CalculationFormat> p "formatKind" "currency" [| box code |])
            | Some "scaled" ->
                str "scale" f
                |> Option.bind (fun s -> forecastCase<ToolUp.Facts.CalculationScale> p "scale" s [||])
                |> Option.bind (fun scale ->
                    forecastCase<ToolUp.Facts.CalculationFormat> p "formatKind" "scaled" [| box scale |])
            | Some kind -> forecastCase<ToolUp.Facts.CalculationFormat> p "formatKind" kind [||]
            | None -> None)

    let rounding = prop "rounding" d

    match
        str "name" d,
        countString (str "version" d),
        str "method" d
        |> Option.bind (fun m -> forecastCase<ToolUp.Facts.ForecastMethod> p "method" m [||]),
        stringArray "metrics" d,
        str "period" d
        |> Option.bind (fun t -> forecastCase<ToolUp.Facts.ForecastPeriod> p "period" t [||]),
        countString (str "minimumHistory" d),
        countString (str "maximumHorizon" d),
        decimalString (str "maximumHorizonFraction" d),
        str "errorMeasure" d
        |> Option.bind (fun t -> forecastCase<ToolUp.Facts.ForecastErrorMeasure> p "errorMeasure" t [||]),
        str "label" d,
        rounding |> Option.bind (str "places" >> countString),
        rounding
        |> Option.bind (str "mode")
        |> Option.bind (fun t -> forecastCase<ToolUp.Facts.CalculationRoundingMode> p "roundingMode" t [||]),
        format
    with
    | Some name,
      Some version,
      Some method,
      Some metrics,
      Some period,
      Some minimum,
      Some horizon,
      Some fraction,
      Some measure,
      Some label,
      Some places,
      Some mode,
      Some format ->
        Some {
            ToolUp.Facts.ForecastDeclaration.Name = name
            Version = version
            Method = method
            Metrics = metrics
            Period = period
            MinimumHistory = minimum
            MaximumHorizon = horizon
            MaximumHorizonFraction = fraction
            StructuralBreaks = stringArray "structuralBreaks" d |> Option.defaultValue []
            ErrorMeasure = measure
            Label = label
            Rounding = {
                ToolUp.Facts.CalculationRounding.Places = places
                Mode = mode
            }
            Format = format
            Events = stringArray "events" d |> Option.defaultValue []
            IntervalLevel = decimalString (str "intervalLevel" d)
        }
    | _ -> None

/// §P4.109's clauses the composition's grammar decides before anything reaches forge: presence, the count
/// and decimal strings, the arrays that are never empty, `keepAsFacts`, and a format's argument member.
let private forecastShapeFaults (node: JsonElement) : string list = [
    let declarations = elements "declarations" node

    if declarations.IsEmpty then
        "it declares no forecast"

    match str "keepAsFacts" node with
    | Some "true" -> ()
    | Some other -> sprintf "keepAsFacts is %s, and it is written only as true" other
    | None when (prop "keepAsFacts" node).IsSome -> "keepAsFacts is not a string"
    | None -> ()

    for d in declarations do
        let name = str "name" d |> Option.defaultValue "?"

        if not (str "name" d |> Option.exists isForecastName) then
            sprintf "a declaration's name %A is not one" (str "name" d)

        for memberName in [ "method"; "period"; "errorMeasure"; "label" ] do
            if (str memberName d).IsNone then
                sprintf "%s carries no %s" name memberName

        for memberName in [ "version"; "minimumHistory"; "maximumHorizon" ] do
            if (countString (str memberName d)).IsNone then
                sprintf "%s: %s is not a count string" name memberName

        for memberName, required in [ "maximumHorizonFraction", true; "intervalLevel", false ] do
            match prop memberName d with
            | None when not required -> ()
            | _ when (decimalString (str memberName d)).IsSome -> ()
            | _ -> sprintf "%s: %s is not a decimal string" name memberName

        match stringArray "metrics" d with
        | Some(_ :: _) -> ()
        | _ -> sprintf "%s names no metric" name

        for memberName in [ "structuralBreaks"; "events" ] do
            match prop memberName d, stringArray memberName d with
            | None, _ -> ()
            | Some _, Some(_ :: _) -> ()
            | Some _, _ -> sprintf "%s: %s is present and empty" name memberName

        match stringArray "events" d with
        | Some events when List.length (List.distinct events) <> List.length events ->
            sprintf "%s names an event twice" name
        | _ -> ()

        match prop "rounding" d with
        | Some r when (countString (str "places" r)).IsSome && (str "mode" r).IsSome -> ()
        | _ -> sprintf "%s: its rounding is not { places, mode }" name

        match prop "format" d with
        | None -> sprintf "%s carries no format" name
        | Some f ->
            let kind = str "kind" f

            if (prop "code" f).IsSome <> (kind = Some "currency") then
                sprintf "%s: its format carries code, and is not currency, or is currency and carries none" name

            if (prop "scale" f).IsSome <> (kind = Some "scaled") then
                sprintf "%s: its format carries scale, and is not scaled, or is scaled and carries none" name

            match str "code" f with
            | Some code when not (code.Length = 3 && code |> Seq.forall Char.IsAsciiLetter) ->
                sprintf "%s: its currency %s is not three ASCII letters" name code
            | _ -> ()

    match prop "calendar" node with
    | Some c when (countString (str "cycleLength" c)).IsNone -> "its calendar's cycleLength is not a count string"
    | _ -> ()
]

/// One period of a grain's own form, which stands in for the calendar's rows: they are the dataset's
/// bytes, which no vector carries, and a fault in one is a `runtime` refusal (§P4.109).
let private standInPeriod (grain: ToolUp.Facts.ForecastPeriod) =
    match grain with
    | ToolUp.Facts.ForecastPeriod.Day -> "2026-01-05"
    | ToolUp.Facts.ForecastPeriod.IsoWeek -> "2026-W02"
    | ToolUp.Facts.ForecastPeriod.Month -> "2026-01"
    | ToolUp.Facts.ForecastPeriod.Quarter -> "2026-Q1"
    | ToolUp.Facts.ForecastPeriod.Year -> "2026"

/// What forge's own declaration refuses of a node's reduction (§P4.109): `NarrativeForecasts.declareWithCalendar`
/// over the calendar §P4.107 admits, else `NarrativeForecasts.declare`. A declaration that does not reduce,
/// a name after its first, and a fitted declaration with no admitted calendar are another rule's, so none of
/// them is declared here.
let private forecastDeclareRefusals (p: Profile) (doc: JsonElement) (node: JsonElement) : string list =
    let fitted =
        tokensOf p "forecasts.declarations.method"
        |> Option.bind (prop "fitted")
        |> strings

    let calendar =
        match prop "calendar" node, calendarEvents p doc node with
        | Some c, Some events ->
            match
                str "period" c
                |> Option.bind (fun t -> forecastCase<ToolUp.Facts.ForecastPeriod> p "calendarPeriod" t [||]),
                countString (str "cycleLength" c)
            with
            | Some period, Some cycle ->
                let features: ToolUp.Facts.ForecastCalendarFeatures = {
                    Period = period
                    CycleLength = cycle
                    Events = events
                    Periods = [
                        {
                            ToolUp.Facts.ForecastCalendarPeriod.Period = standInPeriod period
                            PeriodIndex = 1
                            LongCycle = false
                            Events = []
                        }
                    ]
                }

                Some features
            | _ -> None
        | _ -> None

    let declarations =
        elements "declarations" node
        |> List.filter (fun d ->
            calendar.IsSome
            || not (str "method" d |> Option.exists (fun m -> List.contains m fitted)))
        |> List.choose (reduceDeclaration p)
        |> List.distinctBy _.Name

    let result =
        match calendar with
        | Some c -> ToolUp.Facts.NarrativeForecasts.declareWithCalendar c declarations
        | None -> ToolUp.Facts.NarrativeForecasts.declare declarations

    match result with
    | Ok _ -> []
    | Error refusals -> refusals

/// §P2.29 and §P4.106 to §P4.109, as the class refusing each fault of a composition's `forecasts` nodes.
let private forecastFaults (p: Profile) (doc: JsonElement) : (string * string) list = [
    let fitted =
        tokensOf p "forecasts.declarations.method"
        |> Option.bind (prop "fitted")
        |> strings

    let metrics = tableMetrics doc

    for node in nodesOfKind "forecasts" doc do
        let nodeId = str "id" node |> Option.defaultValue "?"
        let declarations = elements "declarations" node

        for slot, token in forecastTokens node do
            if not (tokensOf p slot |> Option.bind (prop "tokens") |> strings |> List.contains token) then
                "token-unregistered", sprintf "%s: %s is not a registered %s" nodeId token slot

        for d in declarations do
            let undeclared =
                stringArray "metrics" d
                |> Option.defaultValue []
                |> List.filter (fun m -> not (String.IsNullOrWhiteSpace m || metrics.Contains m))

            if not undeclared.IsEmpty then
                "forecast-metric-undeclared", sprintf "%s: no declared table carries %A" nodeId undeclared

            if
                (prop "calendar" node).IsNone
                && str "method" d |> Option.exists (fun m -> List.contains m fitted)
            then
                "forecast-calendar-unresolved", sprintf "%s: %A is fitted, beside no calendar" nodeId (str "name" d)

        if (prop "calendar" node).IsSome && (calendarEvents p doc node).IsNone then
            "forecast-calendar-unresolved", sprintf "%s: its calendar names no dataset that is a calendar's" nodeId

        for name, count in declarations |> List.choose (str "name") |> List.countBy id do
            if count > 1 then
                "forecast-name-duplicate", sprintf "%s: %s is declared %d times" nodeId name count

        for fault in forecastShapeFaults node do
            "forecast-malformed", sprintf "%s: %s" nodeId fault

        for refusal in forecastDeclareRefusals p doc node do
            "forecast-malformed", sprintf "%s: forge refuses it: %s" nodeId refusal
]

/// §P2.29 and §P4.106 to §P4.109, executed over every vector with `read` supplying each composition, forge's
/// own declaration deciding what it refuses. A vector refused under one of the classes must fail it and no
/// other; every other vector's forecasts must pass all of them, and an accepted vector carrying forecasts
/// composes the fact tier. Each class must be refused by a vector and listed by the registry, and the accepted
/// vectors must carry a plain declaration, a fitted one over a calendar and a kept forecast, so a vector
/// accepted or refused for the wrong reason goes red.
let forecastFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let fitted =
        tokensOf p "forecasts.declarations.method"
        |> Option.bind (prop "fitted")
        |> strings

    let refused = Collections.Generic.HashSet<string>()
    let carried = Collections.Generic.HashSet<string>()

    if fitted.IsEmpty then
        "the registry names no fitted forecast method"

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let nodes = nodesOfKind "forecasts" doc
        let faults = forecastFaults p doc
        let failed = faults |> List.map fst |> List.distinct

        match str "reject" e with
        | Some rule when
            List.contains rule forecastRules
            || rule = "token-unregistered" && not nodes.IsEmpty
            ->
            refused.Add rule |> ignore

            if not (List.contains rule failed) then
                sprintf "%s: refused as %s, and its forecasts meet that rule" id rule

            for cls, detail in faults do
                if cls <> rule then
                    sprintf "%s: refused as %s, and its forecasts also fail %s (%s)" id rule cls detail
        | _ ->
            for cls, detail in faults do
                sprintf "%s: %s refuses its forecasts (%s), and the vector does not say so" id cls detail

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            if accepted && not nodes.IsEmpty then
                if not (factTierComposed doc) then
                    sprintf "%s: it carries forecasts and composes no fact tier, which §P4.106 and §P4.7 refuse" id

                for node in nodes do
                    if str "keepAsFacts" node = Some "true" then
                        carried.Add "a kept forecast" |> ignore

                    for d in elements "declarations" node do
                        match str "method" d with
                        | Some m when List.contains m fitted ->
                            if (prop "calendar" node).IsSome then
                                carried.Add "a fitted declaration over a calendar" |> ignore
                        | Some _ -> carried.Add "a plain declaration" |> ignore
                        | None -> ()

    let registered = strings (prop "refusalClasses" p.Registry)

    for rule in "token-unregistered" :: forecastRules do
        if not (refused.Contains rule) then
            sprintf "no forecasts vector is refused as %s, so that rule went untested" rule

    for rule in forecastRules do
        if not (List.contains rule registered) then
            sprintf "the registry does not list %s, which the document refuses a forecasts node under" rule

    for what in
        [
            "a plain declaration"
            "a fitted declaration over a calendar"
            "a kept forecast"
        ] do
        if not (carried.Contains what) then
            sprintf "no accepted vector carries %s, so §P3.23 went untested for it" what
]

// ── 3l. a unit opened from anywhere ──────────────────────────────────

/// §P4.74's `navigation` clause, as the id of each `uiControl` whose `navigation` is not an array, is empty, or holds
/// an entry that is blank, not a string, or repeated.
let private navigationShapeFaults (doc: JsonElement) : string list = [
    for n in nodesOfKind "uiControl" doc do
        match prop "navigation" n with
        | None -> ()
        | Some _ ->
            match stringArray "navigation" n with
            | Some entries when
                not entries.IsEmpty
                && entries |> List.forall ((<>) "")
                && List.length (List.distinct entries) = entries.Length
                ->
                ()
            | _ -> str "id" n |> Option.defaultValue "?"
]

/// §P4.110, as each `navigation` entry naming no unit entry of the same node whose `pages` is `"true"`. A blank or
/// repeated entry is §P4.74's, not judged here.
let private navigationGrantFaults (doc: JsonElement) : string list = [
    for n in nodesOfKind "uiControl" doc do
        let entries = stringArray "navigation" n |> Option.defaultValue []

        let granted =
            elements "allow" n
            |> List.filter (fun e -> str "pages" e = Some "true")
            |> List.choose (str "module")

        for entry in entries |> List.countBy id |> List.filter (snd >> (=) 1) |> List.map fst do
            if entry <> "" && not (List.contains entry granted) then
                sprintf "%s/%s" (str "id" n |> Option.defaultValue "?") entry
]

/// §P4.110 and §P4.74's `navigation` clause, executed over every vector with `read` supplying each composition. A
/// vector refused under §P4.110, or refused as `ui-control-allow-malformed` while carrying a `navigation`, must fail
/// that rule and not the other; every other vector must pass both; an accepted vector must open a unit from
/// anywhere; and the registry must list the class.
let navigationFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let rule = "ui-control-navigation-ungranted"
    let shape = "ui-control-allow-malformed"
    let mutable opened = 0
    let refused = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")

        let navigating =
            nodesOfKind "uiControl" doc
            |> List.exists (fun n -> (prop "navigation" n).IsSome)

        let failed =
            [ shape, navigationShapeFaults doc; rule, navigationGrantFaults doc ]
            |> List.filter (snd >> List.isEmpty >> not)
            |> List.map fst

        match str "reject" e with
        | Some r when r = rule || r = shape && navigating ->
            refused.Add r |> ignore

            if not navigating then
                sprintf "%s: refused as %s, and it carries no navigation" id r
            elif not (List.contains r failed) then
                sprintf "%s: refused as %s, and its navigation meets that rule" id r

            for other in failed |> List.filter ((<>) r) do
                sprintf "%s: refused as %s, and its navigation also fails %s" id r other
        | _ ->
            for r in failed do
                sprintf "%s: its navigation is refused as %s, and the vector does not say so" id r

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            if accepted && navigating then
                opened <- opened + 1

    for r in [ rule; shape ] do
        if not (refused.Contains r) then
            sprintf "no navigation vector is refused as %s, so that rule went untested" r

    if not (List.contains rule (strings (prop "refusalClasses" p.Registry))) then
        sprintf "the registry does not list %s, which the document refuses a navigation entry under" rule

    if opened = 0 then
        "no accepted vector opens a unit from anywhere, so §P3.17's navigation went untested"
]

// ── 3m. a narrative learning loop ────────────────────────────────────

/// §P4.112's longest window: the runs forge keeps of each narrative, `NarrativeLearningPolicy.defaults.MaxRunsKept`,
/// which the surface check holds this to.
let private learningWindowMax = 50

/// What a node's absent `window` and `threshold` mean (§P3.24), which the surface check holds to forge's defaults.
let private learningDefaults = 5, 3

/// §P4.111, as the id of each learning node in a composition declaring no grounded narrative.
let private learningNarrativeFaults (doc: JsonElement) : string list =
    if nodesOfKind "groundedNarrative" doc |> List.isEmpty then
        nodesOfKind "narrativeLearning" doc
        |> List.map (str "id" >> Option.defaultValue "?")
    else
        []

/// §P4.112, as the id of each learning node whose window or threshold is outside its range. A node §P4.111 refuses
/// is not judged here.
let private learningShapeFaults (doc: JsonElement) : string list = [
    if not (List.isEmpty (nodesOfKind "groundedNarrative" doc)) then
        for n in nodesOfKind "narrativeLearning" doc do
            let read name fallback =
                match prop name n with
                | None -> Some fallback
                | Some _ -> countString (str name n) |> Option.filter ((<=) 1)

            match read "window" (fst learningDefaults), read "threshold" (snd learningDefaults) with
            | Some window, Some threshold when window <= learningWindowMax && threshold <= window -> ()
            | _ -> str "id" n |> Option.defaultValue "?"
]

/// §P4.111 and §P4.112, executed over every vector with `read` supplying each composition, as the answer gate's
/// rules are: a vector refused under one must fail it and not the other, every other vector must pass both, an
/// accepted vector must carry a learning loop, and the registry must list each class.
let narrativeLearningFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let rules = [ "narrative-learning-without-narrative"; "narrative-learning-malformed" ]
    let mutable learning = 0
    let refused = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let nodes = nodesOfKind "narrativeLearning" doc

        let failed =
            List.zip rules [ learningNarrativeFaults doc; learningShapeFaults doc ]
            |> List.filter (snd >> List.isEmpty >> not)
            |> List.map fst

        match str "reject" e with
        | Some rule when List.contains rule rules ->
            refused.Add rule |> ignore

            if nodes.IsEmpty then
                sprintf "%s: refused as %s, and it carries no learning loop" id rule
            elif not (List.contains rule failed) then
                sprintf "%s: refused as %s, and its learning loop meets that rule" id rule

            for other in failed |> List.filter ((<>) rule) do
                sprintf "%s: refused as %s, and its learning loop also fails %s" id rule other
        | _ ->
            for rule in failed do
                sprintf "%s: its learning loop is refused as %s, and the vector does not say so" id rule

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            if accepted && not nodes.IsEmpty then
                learning <- learning + 1

    let registered = strings (prop "refusalClasses" p.Registry)

    for rule in rules do
        if not (refused.Contains rule) then
            sprintf "no learning-loop vector is refused as %s, so that rule went untested" rule

        if not (List.contains rule registered) then
            sprintf "the registry does not list %s, which the document refuses a learning loop under" rule

    if learning = 0 then
        "no accepted vector carries a learning loop, so §P3.24 went untested"
]

// ── 3p. a declassification routine ───────────────────────────────────

/// The five rules of a declassification routine (§P4.115–§P4.119), in the order the document states them.
let private routineRules = [
    "declassification-routine-duplicate"
    "declassification-routine-rationale-blank"
    "declassification-routine-malformed"
    "declassification-routine-scope-undeclared"
    "declassification-routine-ceiling-invalid"
]

/// The closed slots a routine's members range over: its operation (§P2.30) and its budget's epoch and withhold charge
/// (§P2.31, §P2.32), each with the member of the routine, or of its budget, that carries it.
let private routineSlots = [
    "declassificationRoutine.operation", "operation"
    "declassificationRoutine.budget.epoch", "epoch"
    "declassificationRoutine.budget.withholdCharge", "withholdCharge"
]

/// A routine's budget, when it carries one as an object.
let private budgetOf (routine: JsonElement) =
    prop "budget" routine
    |> Option.filter (fun b -> b.ValueKind = JsonValueKind.Object)

/// §P2.30–§P2.32 and §P4.115–§P4.119 over one composition, with `tokens` naming each slot's vocabulary: each rule a
/// routine fails, with the ids of the nodes that fail it. A member the grammar refuses (absent, or not a string) is the
/// grammar's, and is not judged here, save the budget's ceiling, whose every fault is §P4.119's.
let private routineFaults (tokens: string -> string list) (doc: JsonElement) : (string * string list) list =
    let routines = nodesOfKind "declassificationRoutine" doc
    let idOf = str "id" >> Option.defaultValue "?"
    let operations = tokens "declassificationRoutine.operation"

    let outside (routine: JsonElement) =
        routineSlots
        |> List.exists (fun (slot, name) ->
            let holder =
                if name = "operation" then
                    Some routine
                else
                    budgetOf routine

            holder
            |> Option.bind (str name)
            |> Option.exists (fun token -> not (List.contains token (tokens slot))))

    let declaredScopes =
        nodesOfKind "moduleRef" doc
        |> List.collect (elements "disclosurePolicies")
        |> List.choose (str "contributorScope")
        |> Set.ofList

    let lists n =
        [ "acceptingScopes"; "versions" ]
        |> List.choose (fun name -> stringArray name n)

    let registered =
        routines
        |> List.filter (str "operation" >> Option.exists (fun o -> List.contains o operations))

    [
        "token-unregistered", routines |> List.filter outside |> List.map idOf
        "declassification-routine-duplicate",
        registered
        |> List.groupBy (str "operation")
        |> List.filter (snd >> List.length >> (<) 1)
        |> List.collect (snd >> List.map idOf)
        "declassification-routine-rationale-blank",
        routines
        |> List.filter (str "rationale" >> Option.exists String.IsNullOrWhiteSpace)
        |> List.map idOf
        "declassification-routine-malformed",
        routines
        |> List.filter (fun n ->
            lists n
            |> List.exists (fun entries ->
                List.isEmpty entries
                || entries |> List.exists String.IsNullOrWhiteSpace
                || List.length (List.distinct entries) <> List.length entries))
        |> List.map idOf
        "declassification-routine-scope-undeclared",
        routines
        |> List.filter (fun n ->
            stringArray "acceptingScopes" n
            |> Option.defaultValue []
            |> List.exists (fun s -> not (String.IsNullOrWhiteSpace s || declaredScopes.Contains s)))
        |> List.map idOf
        "declassification-routine-ceiling-invalid",
        routines
        |> List.filter (fun n ->
            budgetOf n
            |> Option.exists (str "countedCrossings" >> countString >> Option.forall (fun c -> c < 1)))
        |> List.map idOf
    ]
    |> List.filter (snd >> List.isEmpty >> not)

/// The three vocabularies and the five rules, executed over every vector with `read` supplying each composition, as
/// the answer gate's are: a vector refused under one must fail it and no other, every other vector must pass them all,
/// an accepted vector must carry a routine naming both a party and a version and one declaring a budget with its
/// epoch, and the registry must list each class.
let declassificationRoutineFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let tokens slot =
        tokensOf p slot |> Option.bind (prop "tokens") |> strings

    let mutable carried = 0
    let mutable budgeted = 0
    let refused = Collections.Generic.HashSet<string>()

    for slot, _ in routineSlots do
        if (tokens slot).IsEmpty then
            sprintf "the registry declares no %s vocabulary" slot

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let routines = nodesOfKind "declassificationRoutine" doc
        let failed = routineFaults tokens doc |> List.map fst

        match str "reject" e with
        | Some rule when
            List.contains rule routineRules
            || rule = "token-unregistered" && not routines.IsEmpty
            ->
            refused.Add rule |> ignore

            if routines.IsEmpty then
                sprintf "%s: refused as %s, and it carries no declassification routine" id rule
            elif not (List.contains rule failed) then
                sprintf "%s: refused as %s, and its routines meet that rule" id rule

            for other in failed |> List.filter ((<>) rule) do
                sprintf "%s: refused as %s, and its routines also fail %s" id rule other
        | _ ->
            for rule in failed do
                sprintf "%s: its routines are refused as %s, and the vector does not say so" id rule

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            if
                accepted
                && routines
                   |> List.exists (fun n -> (prop "acceptingScopes" n).IsSome && (prop "versions" n).IsSome)
            then
                carried <- carried + 1

            if
                accepted
                && routines
                   |> List.exists (budgetOf >> Option.exists (prop "epoch" >> Option.isSome))
            then
                budgeted <- budgeted + 1

    let registered = strings (prop "refusalClasses" p.Registry)

    for rule in "token-unregistered" :: routineRules do
        if not (refused.Contains rule) then
            sprintf "no declassification-routine vector is refused as %s, so that rule went untested" rule

    for rule in routineRules do
        if not (List.contains rule registered) then
            sprintf "the registry does not list %s, which the document refuses a routine under" rule

    if carried = 0 then
        "no accepted vector carries a routine naming a party and a version, so §P3.26 went untested"

    if budgeted = 0 then
        "no accepted vector carries a routine declaring a budget with its epoch, so a routine's budget went untested"
]

// ── 3m. a tolerance trigger's derived figure ─────────────────────────

/// §P4.24's derived-figure clauses (8.2) over one composition: each trigger naming a `denominator` or a `level`, held
/// to the fact table, hierarchy and metric definitions the composition declares. Each fault is a kind and a sentence.
let private toleranceFigureFaults (doc: JsonElement) : (string * string) list = [
    let modules = nodesOfKind "moduleRef" doc

    let byId (items: JsonElement list) =
        items
        |> List.choose (fun item -> str "id" item |> Option.map (fun id -> id, item))
        |> Map.ofList

    let tables = modules |> List.collect (elements "factTables") |> byId

    let hierarchies =
        modules
        |> List.collect (elements "subjectDefinitions")
        |> byId
        |> Map.map (fun _ h -> strings (prop "levels" h))

    let additive =
        modules
        |> List.collect (elements "metricDefinitions")
        |> List.filter (fun m -> prop "rollUp" m |> Option.bind (str "kind") = Some "additive")
        |> List.choose (str "id")
        |> Set.ofList

    for n in nodesOfKind "groundedNarrative" doc do
        for t in elements "triggers" n do
            let at =
                sprintf
                    "%s: the trigger on %s"
                    (str "id" n |> Option.defaultValue "?")
                    (str "table" t |> Option.defaultValue "?")

            let metric = str "metric" t
            let denominator = str "denominator" t

            match str "table" t |> Option.bind tables.TryFind with
            | None -> ()
            | Some table ->
                let definition = prop "definition" table

                match denominator with
                | Some d when Some d = metric -> "itself", sprintf "%s divides its metric by itself" at
                | Some d when not (List.contains d (strings (prop "metrics" table))) ->
                    "denominator", sprintf "%s divides by %s, which its table does not carry" at d
                | Some d when
                    definition
                    |> Option.exists (
                        elements "columns"
                        >> List.exists (fun c -> str "metric" c = Some d && str "shape" c <> Some "scalar")
                    )
                    ->
                    "denominator", sprintf "%s divides by %s, which its table does not carry as a scalar" at d
                | _ -> ()

                match str "level" t with
                | None -> ()
                | Some level ->
                    let levels =
                        definition
                        |> Option.bind (str "hierarchy")
                        |> Option.bind hierarchies.TryFind
                        |> Option.defaultValue []

                    let own =
                        definition
                        |> Option.bind (str "level")
                        |> Option.bind (fun own -> List.tryFindIndex ((=) own) levels)

                    match List.tryFindIndex ((=) level) levels, own with
                    | None, _ -> "level", sprintf "%s sums to %s, which its hierarchy does not have" at level
                    | Some kept, Some own when kept >= own ->
                        "above", sprintf "%s sums to %s, which is not above its table's own level" at level
                    | _ ->
                        for summed in Option.toList metric @ Option.toList denominator do
                            if not (additive.Contains summed) then
                                "additive", sprintf "%s sums %s, which is not declared additive" at summed
]

/// §P4.24's derived-figure clauses, executed over every vector. Only a `narrative-malformed` vector may fail them,
/// every kind of fault is exhibited by one, and the accepted vectors carry a roll-up, a ratio summed to a level and
/// a ratio cell by cell, so a vector accepted or refused for the wrong reason goes red.
let toleranceFigureFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let exhibited = Collections.Generic.HashSet<string>()
    let carried = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let faults = toleranceFigureFaults doc

        match str "reject" e with
        | Some "narrative-malformed" ->
            for kind, _ in faults do
                exhibited.Add kind |> ignore
        | Some rule ->
            for _, fault in faults do
                sprintf "%s: refused as %s, and it also fails §P4.24: %s" id rule fault
        | None ->
            for _, fault in faults do
                sprintf "%s: §P4.24 refuses it, and the vector does not say so: %s" id fault

            if str "kind" e = Some "round-trip" || str "kind" e = Some "accept" then
                for t in nodesOfKind "groundedNarrative" doc |> List.collect (elements "triggers") do
                    match str "denominator" t, str "level" t with
                    | None, Some _ -> carried.Add "a roll-up" |> ignore
                    | Some _, Some _ -> carried.Add "a ratio summed to a level" |> ignore
                    | Some _, None -> carried.Add "a ratio cell by cell" |> ignore
                    | None, None -> ()

    for kind in [ "itself"; "denominator"; "level"; "above"; "additive" ] do
        if not (exhibited.Contains kind) then
            sprintf "no narrative-malformed vector commits a %s fault in a derived figure, so it went untested" kind

    for figure in [ "a roll-up"; "a ratio summed to a level"; "a ratio cell by cell" ] do
        if not (carried.Contains figure) then
            sprintf "no accepted vector's trigger asks about %s, so §P3.4's derived figure went untested" figure
]

// ── 3n. the member grammar ───────────────────────────────────────────

/// §P3.0's forms, closed here as well as in the registry's `memberGrammar`, so a form added to the registry alone is a
/// finding rather than a widening of the grammar.
let private grammarTypes = [
    "string"
    "booleanString"
    "countString"
    "decimalString"
    "citation"
    "token"
    "array"
    "map"
    "shape"
]

let private grammarScalars =
    set [ "string"; "booleanString"; "countString"; "decimalString"; "citation" ]

let private grammarPresences = [ "required"; "optional"; "oneOf"; "when" ]
let private grammarConditions = [ "present"; "member"; "all" ]
let private grammarFaults = [ "absent"; "unfit"; "value" ]

/// The faults a document can commit against the grammar, each of which some refused vector must exhibit. `only` (a
/// registered token a member does not take) is not among them: the profile names no class for it.
let private violableForms = [
    "wrong-scalar"
    "out-of-bounds"
    "token-outside"
    "empty"
    "missing"
    "unfit"
    "one-of"
]

let private keysOf (e: JsonElement) =
    if e.ValueKind = JsonValueKind.Object then
        [ for x in e.EnumerateObject() -> x.Name ]
    else
        []

let private shapesOf (p: Profile) (name: string) =
    p.Registry |> prop "shapes" |> Option.bind (prop name)

/// Every member list the registry gives, each node kind's and each shape's, named as a shape path names its owner.
let private memberLists (p: Profile) : (string * JsonElement list) list = [
    for kind, spec in members (prop "nodeKinds" p.Registry) -> kind, elements "members" spec
    for shape, list in members (prop "shapes" p.Registry) ->
        shape,
        (if list.ValueKind = JsonValueKind.Array then
             List.ofSeq (list.EnumerateArray())
         else
             [])
]

let private tokensIn (p: Profile) (vocabulary: string) =
    tokensOf p vocabulary |> Option.bind (prop "tokens") |> strings

/// What is wrong with `t` as a §P3.0 type of the member `owner`.`name`.
let rec private typeFormFaults (p: Profile) (owner: string) (name: string) (t: JsonElement) : string list = [
    let at = sprintf "%s.%s" owner name

    let notAForm () =
        sprintf "%s: its type %s is not a form §P3.0 admits" at (t.GetRawText())

    let boundsOf (bounds: JsonElement) (allowed: string list) (valid: JsonElement -> bool) = [
        if bounds.ValueKind <> JsonValueKind.Object then
            notAForm ()
        else
            for key in keysOf bounds do
                if not (List.contains key allowed) || not (valid (bounds.GetProperty key)) then
                    sprintf "%s: its bound %s is not one §P3.0 admits" at key
    ]

    match t.ValueKind with
    | JsonValueKind.String when grammarScalars.Contains(t.GetString()) -> ()
    | JsonValueKind.Object ->
        match keysOf t with
        | [ "countString" ] ->
            yield!
                boundsOf (t.GetProperty "countString") [ "min"; "max" ] (fun b ->
                    b.ValueKind = JsonValueKind.Number && fst (b.TryGetInt32()) && b.GetInt32() >= 0)
        | [ "decimalString" ] ->
            yield!
                boundsOf (t.GetProperty "decimalString") [ "above"; "atMost"; "below" ] (fun b ->
                    b.ValueKind = JsonValueKind.String
                    && Option.isSome (decimalString (Some(b.GetString()))))
        | "token" :: rest when rest = [] || rest = [ "only" ] ->
            let vocabulary = str "token" t |> Option.defaultValue ""
            let registered = tokensIn p vocabulary

            if registered.IsEmpty then
                sprintf "%s: its token names %s, which the registry's tokens do not hold" at vocabulary

            for only in strings (prop "only" t) do
                if not (List.contains only registered) then
                    sprintf "%s: it takes only %s, which %s does not register" at only vocabulary
        | collection :: rest when
            (collection = "array" || collection = "map")
            && (rest = [] || rest = [ "nonEmpty" ])
            ->
            match prop "nonEmpty" t with
            | Some b when b.ValueKind <> JsonValueKind.True -> sprintf "%s: nonEmpty is written only as true" at
            | _ -> ()

            yield! typeFormFaults p owner name (t.GetProperty collection)
        | [ "shape" ] ->
            let shape = str "shape" t |> Option.defaultValue ""

            if shapesOf p shape |> Option.isNone then
                sprintf "%s: it holds the shape %s, which the registry's shapes do not hold" at shape
            elif shape <> at then
                sprintf "%s: it holds the shape %s, which is not named by its path" at shape
        | _ -> notAForm ()
    | _ -> notAForm ()
]

/// The vocabulary a member of `siblings` ranges over, when its type is a token or a boolean string.
let private valuesOf (p: Profile) (siblings: JsonElement list) (name: string) : string list option =
    siblings
    |> List.tryFind (fun m -> str "name" m = Some name)
    |> Option.bind (prop "type")
    |> Option.bind (fun t ->
        if t.ValueKind = JsonValueKind.String && t.GetString() = "booleanString" then
            Some [ "true"; "false" ]
        else
            str "token" t |> Option.map (tokensIn p))

let rec private conditionFormFaults (p: Profile) (at: string) (siblings: JsonElement list) (c: JsonElement) = [
    let named = siblings |> List.choose (str "name")

    let sibling (key: string) = [
        match str key c with
        | Some m when List.contains m named -> ()
        | other -> sprintf "%s: its condition names %A, which is not a member beside it" at other
    ]

    match keysOf c with
    | [ "present" ] -> yield! sibling "present"
    | [ "member"; "in" ] ->
        yield! sibling "member"
        let values = strings (prop "in" c)

        if values.IsEmpty then
            sprintf "%s: its condition lists no value" at

        match str "member" c |> Option.bind (valuesOf p siblings) with
        | Some admitted ->
            for v in values do
                if not (List.contains v admitted) then
                    sprintf "%s: its condition reads %s, which its member never holds" at v
        | None -> ()
    | [ "all" ] ->
        let all = elements "all" c

        if all.Length < 2 then
            sprintf "%s: an all condition joins fewer than two" at

        for x in all do
            yield! conditionFormFaults p at siblings x
    | _ -> sprintf "%s: its condition %s is not a form §P3.0 admits" at (c.GetRawText())
]

let rec private presenceFormFaults
    (p: Profile)
    (at: string)
    (self: string)
    (siblings: JsonElement list)
    (inWhen: bool)
    (pr: JsonElement)
    : string list =
    [
        let notAForm () =
            sprintf "%s: its presence %s is not a form §P3.0 admits" at (pr.GetRawText())

        match pr.ValueKind with
        | JsonValueKind.String ->
            match pr.GetString() with
            | "required"
            | "optional" -> ()
            | "absent" when inWhen -> ()
            | _ -> notAForm ()
        | JsonValueKind.Object ->
            match keysOf pr with
            | [ "optional" ] ->
                let q = pr.GetProperty "optional"

                if q.ValueKind <> JsonValueKind.Object || keysOf q |> List.isEmpty then
                    notAForm ()

                for key in keysOf q do
                    match key, str key q with
                    | "default", Some _ -> ()
                    | "rule", Some rule when
                        Regex.IsMatch(rule, @"^P4\.[0-9]+$")
                        && p.Document.Contains(sprintf "### §%s " rule)
                        ->
                        ()
                    | "rule", rule -> sprintf "%s: its rule %A is not a §P4 section of the document" at rule
                    | _ -> notAForm ()
            | [ "oneOf" ] ->
                let group = strings (prop "oneOf" pr)
                let named = siblings |> List.choose (str "name")

                if group.Length < 2 || not (List.contains self group) then
                    notAForm ()

                for m in group do
                    if not (List.contains m named) then
                        sprintf "%s: its oneOf names %s, which is not a member beside it" at m
            | [ "when"; "then"; "else" ] ->
                yield! conditionFormFaults p at siblings (pr.GetProperty "when")
                yield! presenceFormFaults p at self siblings true (pr.GetProperty "then")
                yield! presenceFormFaults p at self siblings true (pr.GetProperty "else")
            | _ -> notAForm ()
        | _ -> notAForm ()
    ]

let private refusedAsFaults (p: Profile) (at: string) (r: JsonElement) = [
    let registered = strings (prop "refusalClasses" p.Registry)

    let named (c: JsonElement) = [
        if
            c.ValueKind <> JsonValueKind.String
            || not (List.contains (c.GetString()) registered)
        then
            sprintf "%s: refusedAs names %s, which is not a refusal class the registry lists" at (c.GetRawText())
    ]

    match r.ValueKind with
    | JsonValueKind.String -> yield! named r
    | JsonValueKind.Object when not (keysOf r |> List.isEmpty) ->
        for key in keysOf r do
            if List.contains key grammarFaults then
                yield! named (r.GetProperty key)
            else
                sprintf "%s: refusedAs names the fault %s, which §P3.0 does not" at key
    | _ -> sprintf "%s: refusedAs %s is not a form §P3.0 admits" at (r.GetRawText())
]

/// The registry against §P3.0: every member of every kind and shape in the grammar, every shape held by a member, and
/// the forms the registry's `memberGrammar` and the document's §P3.0 enumerate are this check's.
let memberGrammarFormFindings (p: Profile) : string list = [
    let lists = memberLists p

    if lists.IsEmpty then
        "the registry gives no member list"

    for owner, list in lists do
        let names = list |> List.choose (str "name")

        for name in names |> List.countBy id |> List.filter (snd >> (<) 1) |> List.map fst do
            sprintf "%s: the member %s is listed twice" owner name

        for m in list do
            let name = str "name" m |> Option.defaultValue "?"
            let at = sprintf "%s.%s" owner name

            match keysOf m with
            | [ "name"; "type"; "presence" ]
            | [ "name"; "type"; "presence"; "refusedAs" ] ->
                yield! typeFormFaults p owner name (m.GetProperty "type")
                yield! presenceFormFaults p at name list false (m.GetProperty "presence")

                match prop "refusedAs" m with
                | Some r -> yield! refusedAsFaults p at r
                | None -> ()
            | keys -> sprintf "%s: its members are %A, not name, type, presence and an optional refusedAs" at keys

    for kind, spec in members (prop "nodeKinds" p.Registry) do
        match prop "refusedAs" spec with
        | Some r -> yield! refusedAsFaults p kind r
        | None -> ()

    // Every shape is held by a member, so none is a form nothing reads.
    let held =
        lists
        |> List.collect (fun (owner, list) -> list |> List.choose (str "name") |> List.map (sprintf "%s.%s" owner))
        |> Set.ofList

    for shape, _ in members (prop "shapes" p.Registry) do
        if not (held.Contains shape) then
            sprintf "the shape %s is held by no member" shape

    // The forms, as the registry and the document enumerate them.
    let grammar = prop "memberGrammar" p.Registry

    let section =
        sectionOf p.Document "### §P3.0 The member grammar" |> Option.defaultValue ""

    let tables = [
        for t in Regex.Matches(section, @"(?m)(?:^\|.*(?:\n|$))+") -> firstColumnTokens t.Value
    ]

    for i, (what, forms) in
        List.indexed [
            "types", grammarTypes
            "presence", grammarPresences
            "conditions", grammarConditions
        ] do
        yield!
            both
                ("§P3.0 " + what)
                ("this check", forms)
                ("the registry's memberGrammar", grammar |> Option.bind (prop what) |> members |> List.map fst)

        yield!
            both
                ("§P3.0 " + what)
                ("this check", forms)
                ("the document", List.tryItem i tables |> Option.defaultValue [])

    yield!
        both
            "§P3.0 faults"
            ("this check", grammarFaults)
            ("the registry's memberGrammar", grammar |> Option.bind (prop "faults") |> members |> List.map fst)
]

/// A fault a composition commits against the grammar: its form, where, and the class §P3.0 refuses it under.
type private MemberFault = {
    Form: string
    Path: string
    Class: string option
}

let private classFor (refused: JsonElement option) (fault: string) =
    match refused with
    | Some r when r.ValueKind = JsonValueKind.String -> Some(r.GetString())
    | Some r -> str fault r
    | None -> None

let rec private conditionHolds (c: JsonElement) (node: JsonElement) =
    match keysOf c with
    | [ "present" ] -> str "present" c |> Option.bind (fun m -> prop m node) |> Option.isSome
    | [ "member"; "in" ] ->
        match str "member" c |> Option.bind (fun m -> str m node) with
        | Some v -> List.contains v (strings (prop "in" c))
        | None -> false
    | _ -> elements "all" c |> List.forall (fun x -> conditionHolds x node)

let rec private conditionNames (c: JsonElement) : string list = [
    yield! Option.toList (str "present" c)
    yield! Option.toList (str "member" c)

    for x in elements "all" c do
        yield! conditionNames x
]

let rec private presenceNames (pr: JsonElement) : string list = [
    match prop "when" pr with
    | Some c ->
        yield! conditionNames c
        yield! presenceNames (pr.GetProperty "then")
        yield! presenceNames (pr.GetProperty "else")
    | None -> ()
]

/// The presence `pr` selects for `node`: required, optional or absent, or the group a oneOf names.
let rec private presenceIn (pr: JsonElement) (node: JsonElement) : Choice<string, string list> =
    match pr.ValueKind with
    | JsonValueKind.String -> Choice1Of2(pr.GetString())
    | _ ->
        match prop "oneOf" pr, prop "when" pr with
        | Some group, _ -> Choice2Of2(strings (Some group))
        | None, Some c -> presenceIn (pr.GetProperty(if conditionHolds c node then "then" else "else")) node
        | None, None -> Choice1Of2 "optional"

/// The faults `v` commits against the type `t`, at `path`, refused under `refused`.
let rec private valueFaults
    (p: Profile)
    (t: JsonElement)
    (v: JsonElement)
    (path: string)
    (refused: JsonElement option)
    : MemberFault list =
    [
        let fault form kind = {
            Form = form
            Path = path
            Class = classFor refused kind
        }

        let text =
            if v.ValueKind = JsonValueKind.String then
                Some(v.GetString())
            else
                None

        match t.ValueKind with
        | JsonValueKind.String ->
            let fits =
                match t.GetString() with
                | "string" -> text.IsSome
                | "booleanString" -> text = Some "true" || text = Some "false"
                | "countString" -> countString text |> Option.isSome
                | "decimalString" -> decimalString text |> Option.isSome
                | _ -> v.ValueKind = JsonValueKind.Object

            if not fits then
                fault "wrong-scalar" "value"
        | _ ->
            match keysOf t with
            | "countString" :: _ ->
                match countString text with
                | None -> fault "wrong-scalar" "value"
                | Some n ->
                    let b = t.GetProperty "countString"
                    let bound key = prop key b |> Option.map _.GetInt32()

                    if
                        (bound "min" |> Option.exists (fun m -> n < m))
                        || (bound "max" |> Option.exists (fun m -> n > m))
                    then
                        fault "out-of-bounds" "value"
            | "decimalString" :: _ ->
                match decimalString text with
                | None -> fault "wrong-scalar" "value"
                | Some d ->
                    let b = t.GetProperty "decimalString"
                    let bound key = decimalString (str key b)

                    if
                        (bound "above" |> Option.exists (fun a -> d <= a))
                        || (bound "atMost" |> Option.exists (fun a -> d > a))
                        || (bound "below" |> Option.exists (fun a -> d >= a))
                    then
                        fault "out-of-bounds" "value"
            | "token" :: _ ->
                match text with
                | None -> fault "wrong-scalar" "value"
                | Some token when not (List.contains token (tokensIn p (str "token" t |> Option.defaultValue ""))) -> {
                    Form = "token-outside"
                    Path = path
                    Class = Some "token-unregistered"
                  }
                | Some token when
                    prop "only" t
                    |> Option.exists (fun o -> not (List.contains token (strings (Some o))))
                    ->
                    fault "only" "value"
                | Some _ -> ()
            | collection :: _ when collection = "array" || collection = "map" ->
                let kind =
                    if collection = "array" then
                        JsonValueKind.Array
                    else
                        JsonValueKind.Object

                if v.ValueKind <> kind then
                    fault "wrong-scalar" "value"
                else
                    let items = [
                        if kind = JsonValueKind.Array then
                            for i, x in Seq.indexed (v.EnumerateArray()) -> sprintf "%s[%d]" path i, x
                        else
                            for x in v.EnumerateObject() -> sprintf "%s.%s" path x.Name, x.Value
                    ]

                    if items.IsEmpty && prop "nonEmpty" t |> Option.isSome then
                        fault "empty" "value"

                    for at, x in items do
                        yield! valueFaults p (t.GetProperty collection) x at refused
            | _ ->
                match shapesOf p (str "shape" t |> Option.defaultValue "") with
                | Some shape when v.ValueKind = JsonValueKind.Object ->
                    yield! objectFaults p (List.ofSeq (shape.EnumerateArray())) v path Set.empty refused
                | _ -> fault "wrong-scalar" "value"
    ]

/// The faults `node` commits against the member list `list`: an unknown member (which a reader ignores), each member's
/// value, and each member's presence, a presence conditioned on a member whose token is unregistered not judged.
and private objectFaults
    (p: Profile)
    (list: JsonElement list)
    (node: JsonElement)
    (path: string)
    (core: Set<string>)
    (inherited: JsonElement option)
    : MemberFault list =
    [
        let names = list |> List.choose (str "name")

        for name in keysOf node do
            if not (List.contains name names) && not (core.Contains name) then
                {
                    Form = "unknown"
                    Path = sprintf "%s.%s" path name
                    Class = None
                }

        let refusedOf (m: JsonElement) =
            match prop "refusedAs" m with
            | Some r -> Some r
            | None -> inherited

        let values = [
            for m in list do
                let name = str "name" m |> Option.defaultValue "?"

                match prop name node with
                | Some v -> name, valueFaults p (m.GetProperty "type") v (sprintf "%s.%s" path name) (refusedOf m)
                | None -> ()
        ]

        for _, faults in values do
            yield! faults

        let unregistered =
            values
            |> List.filter (snd >> List.exists (fun f -> f.Form = "token-outside"))
            |> List.map fst
            |> Set.ofList

        for m in list do
            let name = str "name" m |> Option.defaultValue "?"
            let presence = m.GetProperty "presence"
            let at = sprintf "%s.%s" path name
            let here = prop name node |> Option.isSome

            if not (presenceNames presence |> List.exists unregistered.Contains) then
                match presenceIn presence node with
                | Choice2Of2 group when List.tryHead group = Some name ->
                    match group |> List.filter (fun g -> prop g node |> Option.isSome) with
                    | [ _ ] -> ()
                    | [] -> {
                        Form = "one-of"
                        Path = at
                        Class = classFor (refusedOf m) "absent"
                      }
                    | _ -> {
                        Form = "one-of"
                        Path = at
                        Class = classFor (refusedOf m) "unfit"
                      }
                | Choice1Of2 "required" when not here -> {
                    Form = "missing"
                    Path = at
                    Class = classFor (refusedOf m) "absent"
                  }
                | Choice1Of2 "absent" when here -> {
                    Form = "unfit"
                    Path = at
                    Class = classFor (refusedOf m) "unfit"
                  }
                | _ -> ()
    ]

/// Every node of a profile-only kind in `doc`, held to its kind's member list.
let private memberFaults (p: Profile) (doc: JsonElement) : MemberFault list =
    let kinds = members (prop "nodeKinds" p.Registry) |> Map.ofList

    let rec walk (n: JsonElement) = [
        match str "kind" n |> Option.bind kinds.TryFind with
        | Some spec ->
            yield!
                objectFaults
                    p
                    (elements "members" spec)
                    n
                    (sprintf "%s %s" (str "kind" n |> Option.defaultValue "?") (str "id" n |> Option.defaultValue "?"))
                    (set [ "kind"; "id"; "children" ])
                    (prop "refusedAs" spec)
        | None -> ()

        for c in elements "children" n do
            yield! walk c
    ]

    walk doc

/// §P3.0 over every vector: an accepted vector commits no fault, and a round-trip one carries no unknown member; every
/// fault in a refused vector is refused under the class the vector names; and each form a document can violate has a
/// refused vector exhibiting it.
let memberGrammarFindings (p: Profile) (read: string -> JsonElement) : string list = [
    yield! memberGrammarFormFindings p
    let exhibited = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let faults = memberFaults p (read (str "file" e |> Option.defaultValue ""))

        match str "reject" e with
        | Some refusal ->
            for f in faults |> List.filter (fun f -> f.Form <> "unknown") do
                if f.Class = Some refusal then
                    exhibited.Add f.Form |> ignore
                else
                    sprintf
                        "%s: refused as %s, and its %s fault at %s is refused as %s"
                        id
                        refusal
                        f.Form
                        f.Path
                        (f.Class |> Option.defaultValue "no class the profile names")
        | None ->
            for f in faults do
                match f.Form with
                | "unknown" when str "kind" e <> Some "round-trip" -> ()
                | "unknown" -> sprintf "%s: %s is a member its kind does not list, which a round trip drops" id f.Path
                | form -> sprintf "%s: accepted, and it commits a %s fault at %s" id form f.Path

    for form in violableForms do
        if not (exhibited.Contains form) then
            sprintf "no vector is refused for a %s fault, so that form of §P3.0 went untested" form
]

let private readVector (p: Profile) (file: string) =
    readJson (Path.Combine(p.Dir, "fixtures", file))

// ── 3o. delegate facts ───────────────────────────────────────────────

/// What a composition's `delegateFacts` node reduces to (§P3.25): the value of `FactsComposeOptions.DelegateFacts`,
/// the `table` of each element of its `tables` in order, and the empty list, the field's default, when the composition
/// carries none.
let reduceDelegateFacts (doc: JsonElement) : string list =
    nodesOfKind "delegateFacts" doc
    |> List.collect (elements "tables")
    |> List.choose (str "table")

/// Whether an element of a `delegateFacts` node's `tables` is not a delegated-table object carrying a `table`, which
/// §P3.0 refuses under the kind's class (§P3.25).
let private notADelegatedTable (element: JsonElement) =
    element.ValueKind <> JsonValueKind.Object || (str "table" element).IsNone

/// The ids of the fact tables a composition's units declare, in order.
let private declaredTableIds (doc: JsonElement) : string list =
    nodesOfKind "moduleRef" doc
    |> List.collect (elements "factTables")
    |> List.choose (str "id")

/// §P4.113, as each `table` naming one no unit declares. A blank `table` is §P4.114's.
let private delegateUndeclaredFaults (doc: JsonElement) : string list =
    let declared = Set.ofList (declaredTableIds doc)

    reduceDelegateFacts doc
    |> List.filter (fun table -> not (String.IsNullOrWhiteSpace table || declared.Contains table))

/// §P4.114, as the id of each node whose list is empty, holds a blank `table` or names a table twice, or holds an
/// element that is not a delegated-table object, which §P3.0 refuses under the same class.
let private delegateMalformedFaults (doc: JsonElement) : string list = [
    for n in nodesOfKind "delegateFacts" doc do
        let items = elements "tables" n
        let tables = items |> List.choose (str "table")

        if
            items.IsEmpty
            || List.exists notADelegatedTable items
            || List.exists String.IsNullOrWhiteSpace tables
            || List.distinct tables <> tables
        then
            str "id" n |> Option.defaultValue "?"
]

/// §P4.113 and §P4.114, executed over every vector with `read` supplying each composition: a vector refused under one
/// must fail it and not the other, every other vector must pass both, an accepted vector must hold one declared table
/// as delegate facts beside one it does not, a refused vector must hold an element that is not a delegated-table
/// object, and the registry must list each class.
let delegateFactsFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let rules = [ "delegate-facts-table-undeclared"; "delegate-facts-malformed" ]
    let mutable delegating = 0
    let mutable notObjects = 0
    let refused = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let nodes = nodesOfKind "delegateFacts" doc

        let failed =
            List.zip rules [ delegateUndeclaredFaults doc; delegateMalformedFaults doc ]
            |> List.filter (snd >> List.isEmpty >> not)
            |> List.map fst

        match str "reject" e with
        | Some rule when List.contains rule rules ->
            refused.Add rule |> ignore

            if nodes |> List.collect (elements "tables") |> List.exists notADelegatedTable then
                notObjects <- notObjects + 1

            if nodes.IsEmpty then
                sprintf "%s: refused as %s, and it carries no delegateFacts" id rule
            elif not (List.contains rule failed) then
                sprintf "%s: refused as %s, and its delegateFacts meets that rule" id rule

            for other in failed |> List.filter ((<>) rule) do
                sprintf "%s: refused as %s, and its delegateFacts also fails %s" id rule other
        | _ ->
            for rule in failed do
                sprintf "%s: its delegateFacts is refused as %s, and the vector does not say so" id rule

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"

            let heldAsFacts = declaredTableIds doc |> List.except (reduceDelegateFacts doc)

            if accepted && not nodes.IsEmpty && not heldAsFacts.IsEmpty then
                delegating <- delegating + 1

    let registered = strings (prop "refusalClasses" p.Registry)

    for rule in rules do
        if not (refused.Contains rule) then
            sprintf "no delegate-facts vector is refused as %s, so that rule went untested" rule

        if not (List.contains rule registered) then
            sprintf "the registry does not list %s, which the document refuses a delegateFacts under" rule

    if delegating = 0 then
        "no accepted vector holds one declared table as delegate facts beside one it does not, so §P3.25 went untested"

    if notObjects = 0 then
        "no refused vector holds an element that is not a delegated-table object, so §P3.25's element went untested"
]

/// The union case of `'T` a profile token names: the case of the same name, its first letter capitalised, as forge
/// spells every fact-table vocabulary (§P2.6, §P2.8).
let private tokenCase<'T> (token: string) (args: obj array) : 'T =
    let case =
        FSharpType.GetUnionCases typeof<'T>
        |> Array.find (fun c -> c.Name = string (Char.ToUpperInvariant token[0]) + token.Substring 1)

    FSharpValue.MakeUnion(case, args) :?> 'T

/// The fact tables and subject hierarchies a composition's units declare, as forge's own declarations: one server
/// module per `moduleRef`, each fact table its `definition` (core §5.4), each token read as the case it names.
let private declaringModules (doc: JsonElement) : ServerModule list = [
    let text name (e: JsonElement) = str name e |> Option.defaultValue ""
    let number name (e: JsonElement) = (prop name e).Value.GetInt64()

    let disclosure (d: JsonElement) =
        tokenCase<Grounding.FactTableDisclosure> (text "class" d) (str "policy" d |> Option.map box |> Option.toArray)

    for m in nodesOfKind "moduleRef" doc do
        let tables = [
            for table in elements "factTables" m do
                let d = (prop "definition" table).Value

                let columns = [
                    for c in elements "columns" d do
                        let column: Grounding.FactTableColumn = {
                            Metric = text "metric" c
                            Shape = tokenCase (text "shape" c) [||]
                            Disclosure = prop "disclosure" c |> Option.map disclosure
                        }

                        column
                ]

                let definition: Grounding.FactTableDefinition = {
                    Id = text "id" table
                    SchemaVersion = int (number "schemaVersion" d)
                    Hierarchy = text "hierarchy" d
                    Level = text "level" d
                    Columns = columns
                    PeriodGrain = tokenCase (text "periodGrain" d) [||]
                    ProducingOperation = text "producingOperation" d
                    RefreshCadence = TimeSpan.FromSeconds(float (number "refreshCadenceSeconds" d))
                    HistoryMode = tokenCase (text "historyMode" d) [||]
                    Disclosure = disclosure (prop "disclosure" d).Value
                    Requirement = tokenCase (text "requirement" d) [||]
                }

                definition
        ]

        let subjects = [
            for s in elements "subjectDefinitions" m do
                let subject: Fuaran.Facts.SubjectDefinition = {
                    Id = text "id" s
                    Name = text "name" s
                    Levels = strings (prop "levels" s)
                    Calendar = str "calendar" s
                }

                subject
        ]

        ServerModule.create (text "id" m)
        |> ServerModule.declareSubjects subjects
        |> ServerModule.declareFactTables tables
]

/// The application a composition's fact tier reduces to, with `DelegateFacts` set to `delegated`: its units'
/// declarations over an enabled fact store, composed by the fact tier's one compose step.
let private factTierApp (doc: JsonElement) (delegated: string list) : ServerApp =
    {
        ServerApp.empty with
            Config = {
                ServerConfig.defaults with
                    Stores = {
                        ServerConfig.defaults.Stores with
                            FactStore = FeatureMode.Enabled
                    }
            }
    }
    |> ServerApp.addModules (declaringModules doc)
    |> ToolUp.Facts.FactsCompose.withOptions {
        ToolUp.Facts.FactsComposeOptions.defaults with
            DelegateFacts = delegated
    }

/// What an application registers over a composed fact store, by service type in registration order. The store is
/// registered and never resolved, so only the decoration the application composes is compared.
let private factTierRegistrations (app: ServerApp) : string list =
    let services =
        Microsoft.Extensions.DependencyInjection.ServiceCollection()
        :> Microsoft.Extensions.DependencyInjection.IServiceCollection

    services.Add(
        Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<ToolUp.Facts.IFactStore>(
            Func<IServiceProvider, ToolUp.Facts.IFactStore>(fun _ -> failwith "registered, never resolved")
        )
    )

    match ServerApp.serviceConfig app with
    | Some configure -> configure services |> ignore
    | None -> ()

    [ for d in services -> d.ServiceType.FullName ]

// ── 4. §P8 certified against the core's facet-family vectors ─────────

let facetFindings (p: Profile) : string list = [
    let core = prop "core" p.Manifest

    let axes =
        core
        |> Option.bind (prop "facetAxes")
        |> members
        |> List.map (fun (k, v) -> k, strings (Some v))

    let withoutDiscriminator =
        core
        |> Option.bind (prop "facetValuesWithoutDiscriminator")
        |> Option.map (fun a -> [
            for e in a.EnumerateArray() ->
                sprintf "%s/%s" (e.GetProperty("axis").GetString()) (e.GetProperty("value").GetString())
        ])
        |> Option.defaultValue []

    let declaration = members (prop "facetDeclaration" p.Manifest)
    let declaredFamilies = strings (prop "facetFamilies" p.Manifest)

    if axes.IsEmpty then
        "the core pin carries no facet axes"

    // §11.4 — every axis is declared, with its note; every value is in its axis's vocabulary.
    for axis, vocabulary in axes do
        match declaration |> List.tryFind (fst >> (=) axis) with
        | None -> sprintf "the declaration says nothing on axis %s; §11.4 requires every axis" axis
        | Some(_, entry) ->
            if (str "note" entry |> Option.defaultValue "").Trim() = "" then
                sprintf "axis %s: the declaration carries no note" axis

            for v in strings (prop "honoured" entry) do
                if not (List.contains v vocabulary) then
                    sprintf "axis %s honours %s, which is not in the axis's vocabulary" axis v

                if List.contains (axis + "/" + v) withoutDiscriminator then
                    sprintf "axis %s honours %s, for which the core states no discriminator" axis v

    for axis, _ in declaration do
        if not (axes |> List.exists (fst >> (=) axis)) then
            sprintf "the declaration names axis %s, which the core does not register" axis

    // The pinned facet-family vectors for this profile and what each demonstrates.
    let facetVectors =
        coreEntries p
        |> List.filter (fun e -> str "profile" e = Some "server-app-host")
        |> List.map (fun e ->
            let doc =
                readJson (Path.Combine(p.Dir, "fixtures", str "file" e |> Option.defaultValue ""))

            let demonstrates =
                doc
                |> prop "demonstrates"
                |> Option.map (fun a -> [
                    for d in a.EnumerateArray() ->
                        d.GetProperty("axis").GetString(), d.GetProperty("value").GetString()
                ])
                |> Option.defaultValue []

            str "id" e |> Option.defaultValue "?", str "family" e |> Option.defaultValue "?", demonstrates)

    if facetVectors.IsEmpty then
        "no core facet-family vector for this profile is pinned"

    for id, family, _ in facetVectors do
        if not (List.contains family declaredFamilies) then
            sprintf "%s: its family %s is not one this profile is in scope of" id family

    for family in declaredFamilies do
        if not (facetVectors |> List.exists (fun (_, f, _) -> f = family)) then
            sprintf "facet family %s: no pinned core vector for this profile" family

    // §11.3, both directions: every honoured value is demonstrated, and
    // every demonstration is of a value the declaration honours.
    let honoured =
        declaration
        |> List.collect (fun (axis, entry) -> strings (prop "honoured" entry) |> List.map (fun v -> axis, v))

    for axis, value in honoured do
        if not (facetVectors |> List.exists (fun (_, _, ds) -> List.contains (axis, value) ds)) then
            sprintf
                "facet-undemonstrated: %s=%s is declared and no pinned core vector demonstrates it (§11.3)"
                axis
                value

    for id, _, ds in facetVectors do
        for axis, value in ds do
            if not (List.contains (axis, value) honoured) then
                sprintf "%s demonstrates %s=%s, which the declaration does not honour" id axis value
]

// ── 5. base-token ownership ───────────────────────────────────────────

let baseFindings (p: Profile) : string list = [
    let bases = tokensOf p "appRoot.base" |> Option.bind (prop "tokens") |> strings

    if bases.IsEmpty then
        "the registry registers no appRoot.base token, so no root belongs to this profile"

    for b in bases |> List.countBy id |> List.filter (snd >> (<) 1) |> List.map fst do
        sprintf "appRoot.base token %s is registered twice" b

    let unresolved =
        coreEntries p
        |> List.filter (fun e -> str "reject" e = Some "vocabulary-unresolved")

    if unresolved.IsEmpty then
        "no vocabulary-unresolved core vector is pinned, so base ownership went untested"

    for e in unresolved do
        let doc =
            readJson (Path.Combine(p.Dir, "fixtures", str "file" e |> Option.defaultValue ""))

        match str "base" doc with
        | Some b when List.contains b bases ->
            sprintf
                "%s: its root's base %s is registered here, so the vocabulary resolves and the vector falsifies nothing"
                (str "id" e |> Option.defaultValue "?")
                b
        | _ -> ()
]

// ── 6. the registry against forge's composable surface ───────────────

/// What forge reflects, separated from the reflection so the self-test can plant a change.
type Surface = {
    Slots: string list
    Knobs: (string * string list) list
    ConfigFields: (string * Type) list
    ClientFields: (string * Type) list
}

let reflectedSurface () : Surface = {
    Slots = ComposableSurface.slots () |> List.map _.Interface
    Knobs = ComposableSurface.configKnobs () |> List.map (fun k -> k.Name, k.Values)
    ConfigFields =
        // Through the concern records, under the flat names the
        // profile's settings carry.
        let rec fields (record: Type) = [
            for f in FSharpType.GetRecordFields record do
                if ComposableSurface.isConcernRecord f.PropertyType then
                    yield! fields f.PropertyType
                else
                    yield f.Name, f.PropertyType
        ]

        fields typeof<ServerConfig>
    // A client field by its path from `ClientConfig`: a concern record's
    // fields are `Concern.Field` (the configuration is nested by concern).
    ClientFields =
        let rec fields (prefix: string) (record: Type) = [
            for f in FSharpType.GetRecordFields record do
                yield prefix + f.Name, f.PropertyType

                if
                    FSharpType.IsRecord f.PropertyType
                    && f.PropertyType.Namespace = "ToolUp.Platform"
                then
                    yield! fields (prefix + f.Name + ".") f.PropertyType
        ]

        fields "" typeof<ClientConfig>
}

/// The values a setting's field admits: the knob tokens for a `FeatureMode`
/// field (the spelling the profile registers and the manifest seals), else
/// the union's case names.
let private casesOf (field: string) (t: Type) : string list =
    if t = typeof<FeatureMode> then
        FeatureModeKnob.values field
    else
        FSharpType.GetUnionCases t |> Array.map _.Name |> List.ofArray

let private clrName (t: Type) = t.FullName.Replace('+', '.')

/// The type a binding names, or the module F# compiles beside it under the same name; the type itself
/// wins, so a union with a companion module resolves to the union.
let private resolveType (assembly: string) (typeName: string) : Result<Type, string> =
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

let private resolveTarget (what: string) (e: JsonElement) = [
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

/// The companion interfaces a slot binds that forge declares outside the server tier, each admitted by the assembly
/// that declares it and its own name, never by its assembly: the signer is a service the fact tier resolves, not a
/// field of `ServerApp`, and no other interface of its assembly is a slot.
let private admittedCompanionInterfaces = [
    "ToolUp.ArtefactSigning", "IArtefactSigner"
    "ToolUp.KnowledgeBase.Server", "IKnowledgeCatalogStore"
]

/// Whether `assembly` declares a public interface named `name`.
let private declaresInterface (assembly: string, name: string) : bool =
    try
        Assembly.Load(AssemblyName assembly).GetTypes()
        |> Array.exists (fun t -> t.IsInterface && (t.IsPublic || t.IsNestedPublic) && t.Name = name)
    with _ ->
        false

let private companionInterfaces =
    lazy
        // The server tier is the umbrella and the parts it references.
        let serverTier =
            typeof<ServerApp>.Assembly
            :: (typeof<ServerApp>.Assembly.GetReferencedAssemblies()
                |> Array.filter (fun n -> n.Name.StartsWith "ToolUp.Platform.Server.")
                |> Array.map Assembly.Load
                |> List.ofArray)

        let admitted =
            admittedCompanionInterfaces |> List.filter declaresInterface |> List.map snd

        (typeof<ServerConfig>.Assembly :: serverTier
         |> List.collect (fun a -> a.GetTypes() |> List.ofArray)
         |> List.filter (fun t -> t.IsInterface && t.IsPublic || t.IsInterface && t.IsNestedPublic)
         |> List.map _.Name
         |> List.append admitted
         |> Set.ofList)

/// The public static method a role of a binding names, where its type resolves and declares one of that name.
let private roleMethod (role: JsonElement) : MethodInfo option =
    match resolveType (str "assembly" role |> Option.defaultValue "?") (str "type" role |> Option.defaultValue "?") with
    | Ok owner ->
        owner.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
        |> Array.tryFind (fun m -> Some m.Name = str "member" role)
    | Error _ -> None

/// A signed start's key member: forge binds it, to a fingerprint of one key that answers a string and a verifier
/// built from a list of the keys that fingerprint reads, so the reduction can admit a key by its fingerprint and
/// verify under the admitted keys only.
let private trustedKeyFindings (path: string) (target: JsonElement) = [
    if str "unbound" target |> Option.isSome then
        sprintf "%s: named unbound, though forge binds it" path

    match prop "verifier" target, prop "fingerprint" target with
    | Some verifier, Some fingerprint ->
        yield! resolveTarget (path + ".verifier") verifier
        yield! resolveTarget (path + ".fingerprint") fingerprint

        match roleMethod verifier, roleMethod fingerprint with
        | Some create, Some fp ->
            match fp.GetParameters() with
            | [| key |] when fp.ReturnType = typeof<string> ->
                let keys = typedefof<list<_>>.MakeGenericType key.ParameterType

                match create.GetParameters() with
                | [| anchors |] when anchors.ParameterType = keys && create.ReturnType.Name = "IArtefactVerifier" -> ()
                | _ ->
                    sprintf
                        "%s.verifier: %s.%s does not build an IArtefactVerifier from a list of %s"
                        path
                        create.DeclaringType.Name
                        create.Name
                        key.ParameterType.Name
            | _ ->
                sprintf "%s.fingerprint: %s.%s does not answer a string for one key" path fp.DeclaringType.Name fp.Name
        | _ -> ()
    | _ -> sprintf "%s: the binding names no verifier and fingerprint the reduction admits keys by" path
]

/// Whether a step the binding names is a public static builder of its type whose first argument is `t`.
let private stepTakesFirst (step: JsonElement) (t: Type) : bool =
    match resolveType (str "assembly" step |> Option.defaultValue "?") (str "type" step |> Option.defaultValue "?") with
    | Ok owner ->
        owner.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
        |> Array.exists (fun m ->
            Some m.Name = str "member" step
            && (match m.GetParameters() with
                | [||] -> false
                | ps -> ps[0].ParameterType = t))
    | Error _ -> false

/// Each compose step a node kind's binding names is one the kind's §P3 section (`### <section> `<kind>``)
/// states it reduces to, and a step that says which profile version brought it names one no later than
/// the registry's.
let private composeStepFindings (p: Profile) (kind: string) (section: string) (steps: JsonElement option) = [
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

let surfaceFindings (p: Profile) (surface: Surface) : string list = [
    let b = p.Binding

    let registryTokens slot =
        tokensOf p slot |> Option.bind (prop "tokens") |> strings

    // Bases and layers: the registry's tokens are exactly the binding's, and each reduces to a forge type.
    for slot, key in [ "appRoot.base", "bases"; "appRoot.layers", "layers" ] do
        let bound = members (prop key b)
        yield! both slot ("the registry", registryTokens slot) ("the surface binding", bound |> List.map fst)

        for token, target in bound do
            yield! resolveTarget (sprintf "%s %s" slot token) target

    // Slots, registry -> forge: each registered seam names a forge companion interface.
    let slots = members (prop "slots" b) |> List.map (fun (k, v) -> k, v.GetString())

    yield!
        both
            "companionSelection.slot"
            ("the registry", registryTokens "companionSelection.slot")
            ("the surface binding", slots |> List.map fst)

    for token, iface in slots do
        if not (companionInterfaces.Value.Contains iface) then
            sprintf "companionSelection.slot %s binds %s, which is not a forge companion interface" token iface

    for assembly, name in admittedCompanionInterfaces do
        if not (declaresInterface (assembly, name)) then
            sprintf
                "%s declares no public interface %s, which the surface check admits as a companion interface"
                assembly
                name

    // Slots, forge -> registry: every reflected slot is registered or named as unregistered.
    let unregisteredSlots = members (prop "unregisteredSlots" b)

    for iface, reason in unregisteredSlots do
        if slots |> List.exists (snd >> (=) iface) then
            sprintf "%s is both bound to a registered token and named unregistered" iface

        if (reason.GetString() |> Option.ofObj |> Option.defaultValue "").Trim() = "" then
            sprintf "%s is named unregistered with no reason" iface

    yield!
        both
            "composable slots"
            ("forge's reflected surface", surface.Slots)
            ("the profile (registered or named unregistered)",
             (slots |> List.map snd |> List.filter (fun i -> List.contains i surface.Slots))
             @ (unregisteredSlots |> List.map fst))

    // Settings, registry -> forge.
    let settings = members (prop "settings" b)

    let registeredKnobs =
        tokensOf p "configKnob.key" |> Option.bind (prop "registered") |> members

    yield!
        both
            "configKnob.key"
            ("the registry", registeredKnobs |> List.map fst)
            ("the surface binding", settings |> List.map fst)

    let fieldType name =
        surface.ConfigFields |> List.tryFind (fst >> (=) name) |> Option.map snd

    let caseKnobs = ResizeArray<string>()

    for key, s in settings do
        let registeredValues =
            registeredKnobs
            |> List.tryFind (fst >> (=) key)
            |> Option.map (snd >> prop "values" >> strings)
            |> Option.defaultValue []

        match str "kind" s with
        | Some "cases" ->
            let field = str "field" s |> Option.defaultValue key

            match fieldType field with
            | None -> sprintf "setting %s: ServerConfig has no field %s" key field
            | Some t when not (FSharpType.IsUnion t) -> sprintf "setting %s: ServerConfig.%s is not a union" key field
            | Some t ->
                caseKnobs.Add field
                let cases = casesOf field t
                let unregisteredValues = members (prop "unregisteredValues" s) |> List.map fst

                for v in registeredValues do
                    if not (List.contains v cases) then
                        sprintf "setting %s: the profile registers %s, which ServerConfig.%s does not have" key v field

                yield!
                    both
                        ("setting " + key + " values")
                        ("ServerConfig." + field, cases)
                        ("the profile (registered or named unregistered)", registeredValues @ unregisteredValues)

                match surface.Knobs |> List.tryFind (fst >> (=) field) with
                | Some(_, reflected) when reflected <> cases ->
                    sprintf
                        "setting %s: the composable surface reflects %A, the field's cases are %A"
                        key
                        reflected
                        cases
                | _ -> ()
        | Some "spelled" ->
            let field = str "field" s |> Option.defaultValue key

            if (fieldType field).IsNone then
                sprintf "setting %s: ServerConfig has no field %s" key field
        | Some "builder" -> yield! resolveTarget ("setting " + key) s
        | other -> sprintf "setting %s: the binding's kind %A is not cases, spelled or builder" key other

        if
            str "kind" s <> Some "cases"
            && (str "reason" s |> Option.defaultValue "").Trim() = ""
        then
            sprintf "setting %s: a %A binding states no reason" key (str "kind" s)

    // Settings, forge -> registry: every reflected setting is registered or named unregistered.
    let unregisteredKnobs =
        prop "unregisteredSettings" b |> Option.bind (prop "keys") |> strings

    for k in unregisteredKnobs do
        if caseKnobs.Contains k then
            sprintf "setting %s is both registered and named unregistered" k

    yield!
        both
            "composable settings"
            ("forge's reflected surface", surface.Knobs |> List.map fst)
            ("the profile (registered or named unregistered)",
             (List.ofSeq caseKnobs
              |> List.filter (fun k -> surface.Knobs |> List.exists (fst >> (=) k)))
             @ unregisteredKnobs)

    // Declared content: each registered mode reduces to something forge has, under the registry's prefix.
    let declared = prop "declaredContent" b
    let modes = declared |> Option.bind (prop "modes") |> members

    for slot in [ "pageRef.content.mode"; "layoutRef.content.mode" ] do
        yield! both slot ("the registry", registryTokens slot) ("the surface binding", modes |> List.map fst)

    let prefixOf e =
        prop "declaredContent" e |> Option.bind (str "servePrefix")

    if prefixOf b <> prefixOf p.Registry then
        sprintf
            "declared content: the surface binding serves under %A, the registry fixes %A"
            (prefixOf b)
            (prefixOf p.Registry)

    for mode, target in modes do
        match str "field" target with
        | Some field ->
            for f in field :: Option.toList (str "behaviourField" target) do
                if (fieldType f).IsNone then
                    sprintf "declared content %s: ServerConfig has no field %s" mode f
        | None -> yield! resolveTarget ("declared content " + mode) target

        if (str "reducesTo" target |> Option.defaultValue "").Trim() = "" then
            sprintf "declared content %s: the binding states nothing it reduces to" mode

    match declared |> Option.bind (prop "contentPolicy") with
    | Some policy -> yield! resolveTarget "declared content's content-policy admission" policy
    | None -> "declared content: the surface binding names no route by which an inline element is admitted"

    // The tolerance triggers: the member reduces to a builder that resolves.
    match prop "groundedNarrative" b |> Option.bind (prop "triggers") with
    | Some target -> yield! resolveTarget "groundedNarrative.triggers" target
    | None -> "groundedNarrative.triggers: the surface binding names no builder"

    // A narrative's template: its re-wordings reduce to a builder that resolves.
    match prop "groundedNarrative" b |> Option.bind (prop "template") with
    | Some target ->
        if (str "reducesTo" target |> Option.defaultValue "").Trim() = "" then
            "groundedNarrative.template: the binding states nothing it reduces to"

        yield! resolveTarget "groundedNarrative.template" target
    | None -> "groundedNarrative.template: the surface binding names no builder"

    // A narrative's knowledge reads: they reduce to a builder that resolves.
    match prop "groundedNarrative" b |> Option.bind (prop "knowledgeReads") with
    | Some target ->
        if (str "reducesTo" target |> Option.defaultValue "").Trim() = "" then
            "groundedNarrative.knowledgeReads: the binding states nothing it reduces to"

        yield! resolveTarget "groundedNarrative.knowledgeReads" target
    | None -> "groundedNarrative.knowledgeReads: the surface binding names no builder"

    // A narrative's address and the capture that selects it, a page's id, a subscription's and a pull's zone, and a
    // subscription's audience and operational recipients, given either way: each reduces to a member that resolves.
    for path in
        [
            "groundedNarrative.address"
            "groundedNarrative.pageCapture"
            "groundedNarrative.pages"
            "pageRef.id"
            "standingSubscription.timeZone"
            "dataDelivery.timeZone"
            "standingSubscription.audience"
            "standingSubscription.operationalRecipients"
            "standingSubscription.operationalRecipientsSetting"
            "standingSubscription.page"
        ] do
        let node, name =
            match path.Split '.' with
            | [| node; name |] -> node, name
            | _ -> path, path

        match prop node b |> Option.bind (prop name) with
        | Some target ->
            if (str "reducesTo" target |> Option.defaultValue "").Trim() = "" then
                sprintf "%s: the binding states nothing it reduces to" path

            if (str "member" target).IsNone then
                sprintf "%s: the binding names no member" path

            yield! resolveTarget path target
        | None -> sprintf "%s: the surface binding names nothing it reduces to" path

    // A narrative's pages: every form the registry registers is bound, the uncaptured one to no capture and every other
    // to a case of the capture union its served narrative selects by, and every case of that union is a form's.
    let pages = prop "groundedNarrative" b |> Option.bind (prop "pages")
    let forms = pageForms b

    yield!
        both
            "groundedNarrative.pages forms"
            ("the registry", registryTokens "groundedNarrative.pages.form")
            ("the surface binding",
             (forms |> List.map fst)
             @ (pages |> Option.bind (str "uncaptured") |> Option.toList))

    match pages |> Option.bind (prop "capture") with
    | None -> "groundedNarrative.pages: the binding names no union its forms reduce to"
    | Some capture ->
        match
            resolveType
                (str "assembly" capture |> Option.defaultValue "?")
                (str "type" capture |> Option.defaultValue "?")
        with
        | Error msg -> sprintf "groundedNarrative.pages: %s" msg
        | Ok t when not (FSharpType.IsUnion t) -> sprintf "groundedNarrative.pages: %s is not a union" t.FullName
        | Ok t ->
            yield!
                both
                    "groundedNarrative.pages captures"
                    (t.FullName, FSharpType.GetUnionCases t |> Array.map _.Name |> List.ofArray)
                    ("the surface binding", forms |> List.map snd)

    // Browser history and the Administration area: each token reduces to a case of the client's field, and every
    // case is a token or the absent member.
    for name in [ "browserHistory"; "adminArea" ] do
        let path = "clientShell." + name
        let bound = prop "clientShell" b |> Option.bind (prop name)

        let boundTokens =
            bound
            |> Option.bind (prop "tokens")
            |> members
            |> List.map (fun (k, v) -> k, v.GetString())

        yield! both path ("the registry", registryTokens path) ("the surface binding", boundTokens |> List.map fst)

        let field = bound |> Option.bind (str "field") |> Option.defaultValue "?"

        match surface.ClientFields |> List.tryFind (fst >> (=) field) with
        | None -> sprintf "%s: ClientConfig has no field %s" path field
        | Some(_, t) when not (FSharpType.IsUnion t) -> sprintf "%s: ClientConfig.%s is not a union" path field
        | Some(_, t) ->
            yield!
                both
                    (path + " values")
                    ("ClientConfig." + field, FSharpType.GetUnionCases t |> Array.map _.Name |> List.ofArray)
                    ("the profile (bound or the absent member)",
                     (boundTokens |> List.map snd)
                     @ Option.toList (bound |> Option.bind (str "absent")))

    // A stored page: every registered member is bound, to a target that resolves or with the reason forge
    // holds none, and every compose step and route it reduces to resolves.
    let page = prop "storedPage" b
    let boundMembers = page |> Option.bind (prop "members") |> members

    yield!
        both
            "storedPage members"
            ("the registry",
             p.Registry
             |> prop "nodeKinds"
             |> Option.bind (prop "storedPage")
             |> Option.bind (prop "members")
             |> memberNames)
            ("the surface binding", boundMembers |> List.map fst)

    for name, target in boundMembers do
        if (str "reducesTo" target |> Option.defaultValue "").Trim() = "" then
            sprintf "storedPage.%s: the binding states nothing it reduces to" name

        match str "unbound" target with
        | Some reason when reason.Trim() <> "" -> ()
        | Some _ -> sprintf "storedPage.%s: named unbound with no reason" name
        | None -> yield! resolveTarget ("storedPage." + name) target

    for key in [ "compose"; "routes" ] do
        match page |> Option.bind (prop key) with
        | Some steps when steps.ValueKind = JsonValueKind.Array && steps.GetArrayLength() > 0 ->
            for step in steps.EnumerateArray() do
                yield! resolveTarget (sprintf "storedPage %s step" key) step
        | _ -> sprintf "storedPage: the surface binding names no %s step" key

    yield! composeStepFindings p "storedPage" "§P3.20" (page |> Option.bind (prop "compose"))

    // A knowledge collection: every registered member is bound to a target that resolves, and so is
    // every compose and retrieval step.
    let collection = prop "knowledgeCollection" b
    let collectionMembers = collection |> Option.bind (prop "members") |> members

    yield!
        both
            "knowledgeCollection members"
            ("the registry",
             p.Registry
             |> prop "nodeKinds"
             |> Option.bind (prop "knowledgeCollection")
             |> Option.bind (prop "members")
             |> memberNames)
            ("the surface binding", collectionMembers |> List.map fst)

    for name, target in collectionMembers do
        if (str "reducesTo" target |> Option.defaultValue "").Trim() = "" then
            sprintf "knowledgeCollection.%s: the binding states nothing it reduces to" name

        yield! resolveTarget ("knowledgeCollection." + name) target

    for key in [ "compose"; "retrieval" ] do
        match collection |> Option.bind (prop key) with
        | Some steps when steps.ValueKind = JsonValueKind.Array && steps.GetArrayLength() > 0 ->
            for step in steps.EnumerateArray() do
                yield! resolveTarget (sprintf "knowledgeCollection %s step" key) step
        | _ -> sprintf "knowledgeCollection: the surface binding names no %s step" key

    // The answer gate: each mode token reduces to a case of the union the compose step takes, every case
    // is a token or the case a composition with no gate means, which is off's, and the step resolves,
    // is one §P3.22 names, and takes that union.
    let gate = prop "answerGate" b

    yield!
        both
            "answerGate members"
            ("the registry",
             p.Registry
             |> prop "nodeKinds"
             |> Option.bind (prop "answerGate")
             |> Option.bind (prop "members")
             |> memberNames)
            ("the surface binding", gate |> Option.bind (prop "members") |> members |> List.map fst)

    let gateSteps = gate |> Option.bind (prop "compose")

    let gateStepList =
        match gateSteps with
        | Some steps when steps.ValueKind = JsonValueKind.Array -> List.ofSeq (steps.EnumerateArray())
        | _ -> []

    if gateStepList.IsEmpty then
        "answerGate: the surface binding names no compose step"

    for step in gateStepList do
        yield! resolveTarget "answerGate compose step" step

    yield! composeStepFindings p "answerGate" "§P3.22" gateSteps

    match gate |> Option.bind (prop "members") |> Option.bind (prop "mode") with
    | None -> "answerGate.mode: the surface binding binds nothing"
    | Some mode ->
        if (str "reducesTo" mode |> Option.defaultValue "").Trim() = "" then
            "answerGate.mode: the binding states nothing it reduces to"

        let boundTokens =
            prop "tokens" mode |> members |> List.map (fun (k, v) -> k, v.GetString())

        yield!
            both
                "answerGate.mode"
                ("the registry", registryTokens "answerGate.mode")
                ("the surface binding", boundTokens |> List.map fst)

        let absent = str "absent" mode

        if
            absent.IsNone
            || absent <> (boundTokens |> List.tryFind (fst >> (=) "off") |> Option.map snd)
        then
            sprintf "answerGate.mode: no gate means off, and the absent case %A is not the case off reduces to" absent

        match
            resolveType (str "assembly" mode |> Option.defaultValue "?") (str "type" mode |> Option.defaultValue "?")
        with
        | Error msg -> sprintf "answerGate.mode: %s" msg
        | Ok t when not (FSharpType.IsUnion t) -> sprintf "answerGate.mode: %s is not a union" t.FullName
        | Ok t ->
            yield!
                both
                    "answerGate.mode values"
                    (t.Name, FSharpType.GetUnionCases t |> Array.map _.Name |> List.ofArray)
                    ("the profile (bound or the absent member)", (boundTokens |> List.map snd) @ Option.toList absent)

            for step in gateStepList do
                if not (stepTakesFirst step t) then
                    sprintf "answerGate compose step %A: it is not a builder taking %s first" (str "member" step) t.Name

    // A signed start: every registered member is bound, each token member to a union whose every case is a token or
    // the case its absence means, the key member to a fingerprint over a key and a verifier built from a list of those
    // keys; the fixed policy and the unsealed-start question resolve to what they name; and the compose step resolves,
    // is one §P3.28 names, and takes the options the token members set.
    let start = prop "signedStart" b
    let startMembers = start |> Option.bind (prop "members") |> members

    yield!
        both
            "signedStart members"
            ("the registry",
             p.Registry
             |> prop "nodeKinds"
             |> Option.bind (prop "signedStart")
             |> Option.bind (prop "members")
             |> memberNames)
            ("the surface binding", startMembers |> List.map fst)

    let startDefaults =
        p.Registry
        |> prop "nodeKinds"
        |> Option.bind (prop "signedStart")
        |> Option.bind (prop "members")
        |> Option.map (fun ms -> [
            for m in ms.EnumerateArray() do
                match
                    str "name" m,
                    prop "presence" m
                    |> Option.bind (prop "optional")
                    |> Option.bind (str "default")
                with
                | Some name, Some d -> name, d
                | _ -> ()
        ])
        |> Option.defaultValue []

    for name, target in startMembers do
        let path = "signedStart." + name

        if (str "reducesTo" target |> Option.defaultValue "").Trim() = "" then
            sprintf "%s: the binding states nothing it reduces to" path

        match str "unbound" target, prop "tokens" target with
        | _ when name = "trustedKeys" -> yield! trustedKeyFindings path target
        | Some reason, _ when reason.Trim() <> "" -> ()
        | Some _, _ -> sprintf "%s: named unbound with no reason" path
        | None, None -> yield! resolveTarget path target
        | None, Some tokens ->
            let bound = Some tokens |> members |> List.map (fun (k, v) -> k, v.GetString())

            yield! both path ("the registry", registryTokens path) ("the surface binding", bound |> List.map fst)

            let absent = str "absent" target

            match List.tryFind (fst >> (=) name) startDefaults with
            | Some(_, d) when absent <> (bound |> List.tryFind (fst >> (=) d) |> Option.map snd) ->
                sprintf
                    "%s: an absent member means %s, and the absent case %A is not the case %s reduces to"
                    path
                    d
                    absent
                    d
            | None -> sprintf "%s: the registry states no default for an absent member" path
            | _ -> ()

            match
                resolveType
                    (str "assembly" target |> Option.defaultValue "?")
                    (str "type" target |> Option.defaultValue "?")
            with
            | Error msg -> sprintf "%s: %s" path msg
            | Ok t when not (FSharpType.IsUnion t) -> sprintf "%s: %s is not a union" path t.FullName
            | Ok t ->
                yield!
                    both
                        (path + " values")
                        (t.Name, FSharpType.GetUnionCases t |> Array.map _.Name |> List.ofArray)
                        ("the profile (bound or the absent member)", (bound |> List.map snd) @ Option.toList absent)

    match start |> Option.bind (prop "policy") with
    | None -> "signedStart.policy: the surface binding names no policy a declared start runs under"
    | Some policy ->
        match
            resolveType
                (str "assembly" policy |> Option.defaultValue "?")
                (str "type" policy |> Option.defaultValue "?")
        with
        | Error msg -> sprintf "signedStart.policy: %s" msg
        | Ok t when not (FSharpType.IsUnion t) -> sprintf "signedStart.policy: %s is not a union" t.FullName
        | Ok t ->
            let case = str "case" policy |> Option.defaultValue "?"

            if not (FSharpType.GetUnionCases t |> Array.exists (fun c -> c.Name = case)) then
                sprintf "signedStart.policy: %s has no case %s" t.Name case

    match start |> Option.bind (prop "unsealedStart") with
    | None -> "signedStart.unsealedStart: the surface binding names no question a run with no record asks"
    | Some question ->
        yield! resolveTarget "signedStart.unsealedStart" question

        match str "setting" question with
        | Some setting when ConfigKeys.keys |> List.exists (fun k -> k.EnvVar = setting) -> ()
        | other -> sprintf "signedStart.unsealedStart: %A is not a setting forge's registry declares" other

    let startSteps = start |> Option.bind (prop "compose")

    let startStepList =
        match startSteps with
        | Some steps when steps.ValueKind = JsonValueKind.Array -> List.ofSeq (steps.EnumerateArray())
        | _ -> []

    if startStepList.IsEmpty then
        "signedStart: the surface binding names no compose step"

    for step in startStepList do
        yield! resolveTarget "signedStart compose step" step

        if not (stepTakesFirst step typeof<ToolUp.Platform.Compose.BootVerificationOptions>) then
            sprintf
                "signedStart compose step %A: it is not a check taking BootVerificationOptions first"
                (str "member" step)

    yield! composeStepFindings p "signedStart" "§P3.28" startSteps

    // Declared forecasts: every registered member, object member and calendar column is bound, every field of
    // the records they reduce to is bound, every token reduces to a case of its union and every case is a token
    // or named unregistered, and the builders and the compose step resolve and are ones §P3.23 names.
    let forecasts = prop "forecasts" b
    let forecastKind = p.Registry |> prop "nodeKinds" |> Option.bind (prop "forecasts")
    let forecastMembers = forecasts |> Option.bind (prop "members") |> members

    yield!
        both
            "forecasts members"
            ("the registry", forecastKind |> Option.bind (prop "members") |> memberNames)
            ("the surface binding", forecastMembers |> List.map fst)

    for name, target in forecastMembers do
        if (str "reducesTo" target |> Option.defaultValue "").Trim() = "" then
            sprintf "forecasts.%s: the binding states nothing it reduces to" name

        yield! resolveTarget ("forecasts." + name) target

    let objectNames name =
        p.Registry
        |> prop "shapes"
        |> Option.bind (prop (forecastShape name))
        |> memberNames

    for key, registered, fieldsKey in
        [
            "declaration", objectNames "declaration", "fields"
            "rounding", objectNames "rounding", "fields"
            "calendar", objectNames "calendar", "fields"
            "calendarRow", forecastKind |> Option.bind (prop "calendarColumns") |> memberNames, "columns"
        ] do
        let what = "forecasts " + key
        let entry = forecasts |> Option.bind (prop key)

        let bound =
            entry
            |> Option.bind (prop fieldsKey)
            |> members
            |> List.map (fun (k, v) -> k, v.GetString())

        let fromDataset =
            entry |> Option.bind (prop "fromDataset") |> members |> List.map fst

        if registered.IsEmpty then
            sprintf "%s: the registry declares no member" what

        yield! both what ("the registry", registered) ("the surface binding", bound |> List.map fst)

        match entry with
        | None -> sprintf "%s: the surface binding binds nothing" what
        | Some target ->
            match
                resolveType
                    (str "assembly" target |> Option.defaultValue "?")
                    (str "type" target |> Option.defaultValue "?")
            with
            | Error msg -> sprintf "%s: %s" what msg
            | Ok t when not (FSharpType.IsRecord t) -> sprintf "%s: %s is not a record" what t.FullName
            | Ok t ->
                yield!
                    both
                        (what + " fields")
                        (t.Name, FSharpType.GetRecordFields t |> Array.map _.Name |> List.ofArray)
                        ("the surface binding", (bound |> List.map snd) @ fromDataset)

    let tokenBindings = forecasts |> Option.bind (prop "tokens") |> members

    yield!
        both
            "forecast token slots"
            ("the registry",
             members (prop "tokens" p.Registry)
             |> List.map fst
             |> List.filter _.StartsWith("forecasts."))
            ("the surface binding", tokenBindings |> List.choose (snd >> str "slot"))

    for key, binding in tokenBindings do
        let what = "forecasts token " + key

        let boundTokens =
            prop "tokens" binding |> members |> List.map (fun (k, v) -> k, v.GetString())

        let unregistered = prop "unregistered" binding |> members

        yield!
            both
                what
                ("the registry", registryTokens (str "slot" binding |> Option.defaultValue "?"))
                ("the surface binding", boundTokens |> List.map fst)

        for case, reason in unregistered do
            if (reason.GetString() |> Option.ofObj |> Option.defaultValue "").Trim() = "" then
                sprintf "%s: %s is named unregistered with no reason" what case

        match
            resolveType
                (str "assembly" binding |> Option.defaultValue "?")
                (str "type" binding |> Option.defaultValue "?")
        with
        | Error msg -> sprintf "%s: %s" what msg
        | Ok t when not (FSharpType.IsUnion t) -> sprintf "%s: %s is not a union" what t.FullName
        | Ok t ->
            yield!
                both
                    (what + " values")
                    (t.Name, FSharpType.GetUnionCases t |> Array.map _.Name |> List.ofArray)
                    ("the profile (bound or named unregistered)",
                     (boundTokens |> List.map snd) @ (unregistered |> List.map fst))

    let forecastText =
        sectionOf p.Document "### §P3.23 `forecasts`" |> Option.defaultValue ""

    let builders =
        match forecasts |> Option.bind (prop "builders") with
        | Some steps when steps.ValueKind = JsonValueKind.Array -> List.ofSeq (steps.EnumerateArray())
        | _ -> []

    if builders.IsEmpty then
        "forecasts: the surface binding names no builder"

    for builder in builders do
        yield! resolveTarget "forecasts builder" builder

        let typeName = str "type" builder |> Option.defaultValue "?"
        let shortName = typeName.Substring(typeName.LastIndexOf '.' + 1)

        let name =
            sprintf
                "%s.%s"
                (if shortName.EndsWith "Module" then
                     shortName.Substring(0, shortName.Length - "Module".Length)
                 else
                     shortName)
                (str "member" builder |> Option.defaultValue "?")

        if not (forecastText.Contains(sprintf "`%s`" name, StringComparison.Ordinal)) then
            sprintf "forecasts builder %s: §P3.23 does not name it among what the kind reduces to" name

    let forecastSteps = forecasts |> Option.bind (prop "compose")

    match forecastSteps with
    | Some steps when steps.ValueKind = JsonValueKind.Array && steps.GetArrayLength() > 0 ->
        for step in steps.EnumerateArray() do
            yield! resolveTarget "forecasts compose step" step
    | _ -> "forecasts: the surface binding names no compose step"

    yield! composeStepFindings p "forecasts" "§P3.23" forecastSteps

    // A unit opened from anywhere: `navigation` is bound, every seam it names resolves, is given the active module
    // under the parameter the binding names, and is one §P3.17 names, and so is the client seam it cannot resolve.
    let uiControlSection =
        sectionOf p.Document "### §P3.17 `uiControl`" |> Option.defaultValue ""

    match
        prop "uiControl" b
        |> Option.bind (prop "members")
        |> Option.bind (prop "navigation")
    with
    | None -> "uiControl.navigation: the surface binding binds nothing"
    | Some navigation ->
        if (str "reducesTo" navigation |> Option.defaultValue "").Trim() = "" then
            "uiControl.navigation: the binding states nothing it reduces to"

        let seams =
            match prop "seams" navigation with
            | Some a when a.ValueKind = JsonValueKind.Array -> List.ofSeq (a.EnumerateArray())
            | _ -> []

        if seams.IsEmpty then
            "uiControl.navigation: the surface binding names no seam"

        for seam in seams do
            yield! resolveTarget "uiControl.navigation seam" seam
            let typeName = str "type" seam |> Option.defaultValue "?"

            let name =
                sprintf
                    "%s.%s"
                    (typeName.Substring(typeName.LastIndexOf '.' + 1))
                    (str "member" seam |> Option.defaultValue "?")

            if not (uiControlSection.Contains(sprintf "`%s`" name, StringComparison.Ordinal)) then
                sprintf "uiControl.navigation seam %s: §P3.17 does not name it" name

            match resolveType (str "assembly" seam |> Option.defaultValue "?") typeName with
            | Error _ -> ()
            | Ok t ->
                let given =
                    t.GetMethods()
                    |> Array.filter (fun m -> Some m.Name = str "member" seam)
                    |> Array.exists (fun m ->
                        m.GetParameters()
                        |> Array.exists (fun ps ->
                            Some ps.Name = str "activeModule" seam
                            && ps.ParameterType = typeof<string option>))

                if not given then
                    sprintf
                        "uiControl.navigation seam %s: it is not given the active module as %A"
                        name
                        (str "activeModule" seam)

        match prop "clientSeam" navigation |> Option.bind (str "name") with
        | Some name when uiControlSection.Contains(sprintf "`%s`" name, StringComparison.Ordinal) -> ()
        | other -> sprintf "uiControl.navigation: §P3.17 does not name the client seam %A" other

    // A narrative learning loop: every registered member is bound to a field of the policy, every field of the policy
    // is a member's or named unregistered, an absent member means the defaults' value, which the registry states, the
    // window's bound is the runs forge keeps, and the compose step resolves, is one §P3.24 names, and takes the policy.
    let learningBinding = prop "narrativeLearning" b
    let learningMembers = learningBinding |> Option.bind (prop "members") |> members

    yield!
        both
            "narrativeLearning members"
            ("the registry",
             p.Registry
             |> prop "nodeKinds"
             |> Option.bind (prop "narrativeLearning")
             |> Option.bind (prop "members")
             |> memberNames)
            ("the surface binding", learningMembers |> List.map fst)

    for name, m in learningMembers do
        yield! resolveTarget (sprintf "narrativeLearning.%s" name) m

        if (str "reducesTo" m |> Option.defaultValue "").Trim() = "" then
            sprintf "narrativeLearning.%s: the binding states nothing it reduces to" name

    let policyType =
        learningMembers
        |> List.tryHead
        |> Option.map (fun (_, m) ->
            resolveType (str "assembly" m |> Option.defaultValue "?") (str "type" m |> Option.defaultValue "?"))

    match policyType with
    | None -> "narrativeLearning: the surface binding binds no member to the policy"
    | Some(Error msg) -> sprintf "narrativeLearning: %s" msg
    | Some(Ok policy) ->
        yield!
            both
                "NarrativeLearningPolicy fields"
                (policy.Name, FSharpType.GetRecordFields policy |> Array.map _.Name |> List.ofArray)
                ("the profile (bound or named unregistered)",
                 (learningMembers |> List.choose (snd >> str "member"))
                 @ (learningBinding
                    |> Option.bind (prop "unregisteredFields")
                    |> members
                    |> List.map fst))

        let defaults =
            match learningBinding |> Option.bind (prop "defaults") with
            | Some d ->
                match
                    resolveType (str "assembly" d |> Option.defaultValue "?") (str "type" d |> Option.defaultValue "?")
                with
                | Ok holder ->
                    holder.GetProperty(
                        str "member" d |> Option.defaultValue "?",
                        BindingFlags.Public ||| BindingFlags.Static
                    )
                    |> Option.ofObj
                    |> Option.map (fun property -> property.GetValue null)
                    |> Option.filter (fun v -> not (isNull v) && v.GetType() = policy)
                | Error _ -> None
            | None -> None

        // A field's value in forge's defaults; `None` for a name the policy has no field of.
        let field (name: string) =
            match defaults, Option.ofObj (policy.GetProperty name) with
            | Some d, Some property -> Some(property.GetValue d :?> int)
            | _ -> None

        match defaults with
        | None -> "narrativeLearning: the binding's defaults are not a NarrativeLearningPolicy forge holds"
        | Some _ ->
            let registryMember name =
                p.Registry
                |> prop "nodeKinds"
                |> Option.bind (prop "narrativeLearning")
                |> Option.bind (prop "members")
                |> Option.map (_.EnumerateArray() >> List.ofSeq)
                |> Option.defaultValue []
                |> List.tryFind (fun m -> str "name" m = Some name)

            let registryDefault name =
                registryMember name
                |> Option.bind (prop "presence")
                |> Option.bind (prop "optional")
                |> Option.bind (str "default")

            for name, absent in [ "window", fst learningDefaults; "threshold", snd learningDefaults ] do
                let bound =
                    learningMembers
                    |> List.tryFind (fst >> (=) name)
                    |> Option.bind (snd >> str "member")
                    |> Option.bind field

                if bound <> Some absent then
                    sprintf
                        "narrativeLearning.%s: an absent member means %d, forge's defaults hold %A"
                        name
                        absent
                        bound

                if registryDefault name <> Some(string absent) then
                    sprintf "narrativeLearning.%s: the registry does not say an absent member means %d" name absent

            if field "MaxRunsKept" <> Some learningWindowMax then
                sprintf
                    "narrativeLearning.window: its bound is %d, and forge keeps %A runs of each narrative"
                    learningWindowMax
                    (field "MaxRunsKept")

            let windowMax =
                registryMember "window"
                |> Option.bind (prop "type")
                |> Option.bind (prop "countString")
                |> Option.bind (prop "max")
                |> Option.filter (fun m -> m.ValueKind = JsonValueKind.Number)
                |> Option.map _.GetInt32()

            if windowMax <> Some learningWindowMax then
                sprintf "narrativeLearning.window: the registry does not bound it at %d" learningWindowMax

        let learningSteps = learningBinding |> Option.bind (prop "compose")

        let learningStepList =
            match learningSteps with
            | Some steps when steps.ValueKind = JsonValueKind.Array -> List.ofSeq (steps.EnumerateArray())
            | _ -> []

        if learningStepList.IsEmpty then
            "narrativeLearning: the surface binding names no compose step"

        for step in learningStepList do
            yield! resolveTarget "narrativeLearning compose step" step

            if not (stepTakesFirst step policy) then
                sprintf
                    "narrativeLearning compose step %A: it is not a builder taking %s first"
                    (str "member" step)
                    policy.Name

        yield! composeStepFindings p "narrativeLearning" "§P3.24" learningSteps

    // Delegate facts: the registered member is bound to a field of the facts options holding the list of table ids it
    // lists, and the compose step resolves, is one §P3.25 names, and takes those options.
    let delegateBinding = prop "delegateFacts" b
    let delegateMembers = delegateBinding |> Option.bind (prop "members") |> members

    yield!
        both
            "delegateFacts members"
            ("the registry",
             p.Registry
             |> prop "nodeKinds"
             |> Option.bind (prop "delegateFacts")
             |> Option.bind (prop "members")
             |> memberNames)
            ("the surface binding", delegateMembers |> List.map fst)

    for name, m in delegateMembers do
        yield! resolveTarget (sprintf "delegateFacts.%s" name) m

        if (str "reducesTo" m |> Option.defaultValue "").Trim() = "" then
            sprintf "delegateFacts.%s: the binding states nothing it reduces to" name

    match delegateMembers |> List.tryFind (fst >> (=) "tables") |> Option.map snd with
    | None -> "delegateFacts.tables: the surface binding binds nothing"
    | Some tables ->
        match
            resolveType
                (str "assembly" tables |> Option.defaultValue "?")
                (str "type" tables |> Option.defaultValue "?")
        with
        | Error msg -> sprintf "delegateFacts.tables: %s" msg
        | Ok options ->
            match Option.ofObj (options.GetProperty(str "member" tables |> Option.defaultValue "?")) with
            | Some field when field.PropertyType <> typeof<string list> ->
                sprintf
                    "delegateFacts.tables: %s.%s holds %s, not the table ids the member lists"
                    options.Name
                    field.Name
                    field.PropertyType.Name
            | _ -> ()

            let delegateSteps = delegateBinding |> Option.bind (prop "compose")

            let delegateStepList =
                match delegateSteps with
                | Some steps when steps.ValueKind = JsonValueKind.Array -> List.ofSeq (steps.EnumerateArray())
                | _ -> []

            if delegateStepList.IsEmpty then
                "delegateFacts: the surface binding names no compose step"

            for step in delegateStepList do
                yield! resolveTarget "delegateFacts compose step" step

                if not (stepTakesFirst step options) then
                    sprintf
                        "delegateFacts compose step %A: it is not a builder taking %s first"
                        (str "member" step)
                        options.Name

            yield! composeStepFindings p "delegateFacts" "§P3.25" delegateSteps

    // Modelled facts: every registered member is bound, each backend token to a builder that composes its store and
    // the absent backend to a token, the tools to a builder taking the application, and the compose step resolves, is
    // one §P3.27 names, and takes the application.
    let modelledBinding = prop "modelledFacts" b
    let modelledMembers = modelledBinding |> Option.bind (prop "members") |> members

    let returnsApp (e: JsonElement) =
        match resolveType (str "assembly" e |> Option.defaultValue "?") (str "type" e |> Option.defaultValue "?") with
        | Ok owner ->
            owner.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
            |> Array.exists (fun m -> Some m.Name = str "member" e && m.ReturnType = typeof<ServerApp>)
        | Error _ -> false

    yield!
        both
            "modelledFacts members"
            ("the registry",
             p.Registry
             |> prop "nodeKinds"
             |> Option.bind (prop "modelledFacts")
             |> Option.bind (prop "members")
             |> memberNames)
            ("the surface binding", modelledMembers |> List.map fst)

    for name, m in modelledMembers do
        if (str "reducesTo" m |> Option.defaultValue "").Trim() = "" then
            sprintf "modelledFacts.%s: the binding states nothing it reduces to" name

    match modelledMembers |> List.tryFind (fst >> (=) "backend") |> Option.map snd with
    | None -> "modelledFacts.backend: the surface binding binds nothing"
    | Some backend ->
        let registered =
            tokensOf p "modelledFacts.backend" |> Option.bind (prop "tokens") |> strings

        let bound = backend |> prop "tokens" |> members

        yield!
            both "modelledFacts.backend tokens" ("the registry", registered) ("the surface binding", List.map fst bound)

        match str "absent" backend with
        | Some absent when List.contains absent registered -> ()
        | absent -> sprintf "modelledFacts.backend: the absent backend %A is not a registered token" absent

        for token, builder in bound do
            yield! resolveTarget (sprintf "modelledFacts.backend %s" token) builder

            if not (returnsApp builder) then
                sprintf
                    "modelledFacts.backend %s: %A is not a builder returning the application"
                    token
                    (str "member" builder)

    match modelledMembers |> List.tryFind (fst >> (=) "assistantTools") |> Option.map snd with
    | None -> "modelledFacts.assistantTools: the surface binding binds nothing"
    | Some tools ->
        yield! resolveTarget "modelledFacts.assistantTools" tools

        if not (stepTakesFirst tools typeof<ServerApp>) then
            sprintf "modelledFacts.assistantTools %A: it is not a builder taking ServerApp first" (str "member" tools)

    let modelledSteps = modelledBinding |> Option.bind (prop "compose")

    let modelledStepList =
        match modelledSteps with
        | Some steps when steps.ValueKind = JsonValueKind.Array -> List.ofSeq (steps.EnumerateArray())
        | _ -> []

    if modelledStepList.IsEmpty then
        "modelledFacts: the surface binding names no compose step"

    for step in modelledStepList do
        yield! resolveTarget "modelledFacts compose step" step

        if not (stepTakesFirst step typeof<ServerApp>) then
            sprintf "modelledFacts compose step %A: it is not a builder taking ServerApp first" (str "member" step)

    yield! composeStepFindings p "modelledFacts" "§P3.27" modelledSteps

    // A declassification routine: every registered member is bound to a field of the routine and every field is a
    // member's, each operation token is bound to the member of forge's code that holds its operation id and that member
    // holds the id the binding states, every id named unregistered is one forge holds and carries a reason, and the
    // builders resolve.
    let routineBinding = prop "declassificationRoutine" b
    let routineMembers = routineBinding |> Option.bind (prop "members") |> members

    yield!
        both
            "declassificationRoutine members"
            ("the registry",
             p.Registry
             |> prop "nodeKinds"
             |> Option.bind (prop "declassificationRoutine")
             |> Option.bind (prop "members")
             |> memberNames)
            ("the surface binding", routineMembers |> List.map fst)

    for name, m in routineMembers do
        yield! resolveTarget (sprintf "declassificationRoutine.%s" name) m

        if (str "reducesTo" m |> Option.defaultValue "").Trim() = "" then
            sprintf "declassificationRoutine.%s: the binding states nothing it reduces to" name

    match
        routineMembers
        |> List.tryHead
        |> Option.map (fun (_, m) ->
            resolveType (str "assembly" m |> Option.defaultValue "?") (str "type" m |> Option.defaultValue "?"))
    with
    | None -> "declassificationRoutine: the surface binding binds no member to the routine"
    | Some(Error msg) -> sprintf "declassificationRoutine: %s" msg
    | Some(Ok routine) ->
        yield!
            both
                "DeclassificationRoutine fields"
                (routine.Name, FSharpType.GetRecordFields routine |> Array.map _.Name |> List.ofArray)
                ("the profile's members",
                 routineMembers
                 |> List.filter (snd >> str "type" >> (=) (Some(clrName routine)))
                 |> List.choose (snd >> str "member"))

    // The operation id the member a binding names holds: a literal, or a value a module binds.
    let heldOperationId (target: JsonElement) : Result<string, string> =
        match
            resolveType
                (str "assembly" target |> Option.defaultValue "?")
                (str "type" target |> Option.defaultValue "?")
        with
        | Error msg -> Error msg
        | Ok t ->
            let name = str "member" target |> Option.defaultValue "?"
            let flags = BindingFlags.Public ||| BindingFlags.Static

            let value =
                match Option.ofObj (t.GetField(name, flags)), Option.ofObj (t.GetProperty(name, flags)) with
                | Some f, _ when f.IsLiteral -> Some(f.GetRawConstantValue())
                | Some f, _ -> Some(f.GetValue null)
                | None, Some property -> Some(property.GetValue null)
                | None, None -> None

            match value with
            | Some(:? string as id) -> Ok id
            | Some _ -> Error(sprintf "%s.%s does not hold a string" t.Name name)
            | None -> Error(sprintf "%s has no public static member %s" t.Name name)

    let operations = routineBinding |> Option.bind (prop "operations")
    let boundOperations = operations |> Option.bind (prop "tokens") |> members

    yield!
        both
            "declassificationRoutine.operation"
            ("the registry", registryTokens "declassificationRoutine.operation")
            ("the surface binding", boundOperations |> List.map fst)

    for token, target in boundOperations do
        match heldOperationId target, str "operationId" target with
        | Error msg, _ -> sprintf "declassificationRoutine.operation %s: %s" token msg
        | Ok _, None -> sprintf "declassificationRoutine.operation %s: the binding states no operation id" token
        | Ok held, Some stated when held <> stated ->
            sprintf
                "declassificationRoutine.operation %s: the binding states %s, and forge's %s holds %s"
                token
                stated
                (str "member" target |> Option.defaultValue "?")
                held
        | Ok _, Some _ -> ()

    for operationId, target in operations |> Option.bind (prop "unregistered") |> members do
        match heldOperationId target with
        | Error msg -> sprintf "unregistered operation %s: %s" operationId msg
        | Ok held when held <> operationId ->
            sprintf
                "unregistered operation %s: forge's %s holds %s"
                operationId
                (str "member" target |> Option.defaultValue "?")
                held
        | Ok _ -> ()

        if (str "reason" target |> Option.defaultValue "").Trim() = "" then
            sprintf "unregistered operation %s: it is named with no reason" operationId

        if
            boundOperations
            |> List.exists (snd >> str "operationId" >> (=) (Some operationId))
        then
            sprintf "operation %s is both bound to a registered token and named unregistered" operationId

    match routineBinding |> Option.bind (prop "builders") with
    | Some builders when builders.ValueKind = JsonValueKind.Array && builders.GetArrayLength() > 0 ->
        for builder in builders.EnumerateArray() do
            yield! resolveTarget "declassificationRoutine builder" builder
    | _ -> "declassificationRoutine: the surface binding names no builder"

    // A routine's budget: every member of its shape is bound to a field of forge's budget, and every field is a member's,
    // the routine's or named unregistered with a reason; the ceiling builds a case of the charge, and every other case
    // is named unregistered; each epoch and withhold-charge token is bound to a case of its field's union, and every
    // case is a token's; and the builders resolve.
    let budgetBinding = routineBinding |> Option.bind (prop "budget")
    let budgetMembers = budgetBinding |> Option.bind (prop "members") |> members

    yield!
        both
            "declassificationRoutine.budget members"
            ("the registry",
             p.Registry
             |> prop "shapes"
             |> Option.bind (prop "declassificationRoutine.budget")
             |> memberNames)
            ("the surface binding", budgetMembers |> List.map fst)

    for name, m in budgetMembers do
        yield! resolveTarget (sprintf "declassificationRoutine.budget.%s" name) m

        if (str "reducesTo" m |> Option.defaultValue "").Trim() = "" then
            sprintf "declassificationRoutine.budget.%s: the binding states nothing it reduces to" name

    let reasoned key =
        budgetBinding
        |> Option.bind (prop key)
        |> members
        |> List.map (fun (name, reason) ->
            if reason.ValueKind <> JsonValueKind.String || reason.GetString().Trim() = "" then
                Choice2Of2(sprintf "declassificationRoutine.budget %s %s: it is named with no reason" key name)
            else
                Choice1Of2 name)

    let named key =
        reasoned key
        |> List.choose (function
            | Choice1Of2 name -> Some name
            | Choice2Of2 _ -> None)

    for key in [ "routineFields"; "unregisteredFields"; "unregisteredCases" ] do
        for fault in reasoned key do
            match fault with
            | Choice2Of2 message -> message
            | Choice1Of2 _ -> ()

    match
        budgetMembers
        |> List.tryHead
        |> Option.map (fun (_, m) ->
            resolveType (str "assembly" m |> Option.defaultValue "?") (str "type" m |> Option.defaultValue "?"))
    with
    | None -> "declassificationRoutine.budget: the surface binding binds no member to the budget"
    | Some(Error msg) -> sprintf "declassificationRoutine.budget: %s" msg
    | Some(Ok budget) ->
        let fields = FSharpType.GetRecordFields budget

        yield!
            both
                "DeclassificationBudget fields"
                (budget.Name, fields |> Array.map _.Name |> List.ofArray)
                ("the profile's budget members, the routine's fields and those named unregistered",
                 (budgetMembers |> List.choose (snd >> str "member"))
                 @ named "routineFields"
                 @ named "unregisteredFields")

        let fieldType (m: JsonElement) =
            str "member" m
            |> Option.bind (fun name -> fields |> Array.tryFind (fun f -> f.Name = name))
            |> Option.map _.PropertyType
            |> Option.filter FSharpType.IsUnion

        let casesOf (t: Type) =
            FSharpType.GetUnionCases t |> Array.map _.Name |> List.ofArray

        // The charge: the member names the case it builds, which holds the ceiling alone, and every other case is
        // named unregistered.
        for name, m in budgetMembers |> List.filter (snd >> str "case" >> Option.isSome) do
            match fieldType m with
            | None -> sprintf "declassificationRoutine.budget.%s: %s holds no union" name budget.Name
            | Some union ->
                let case = str "case" m |> Option.defaultValue "?"

                match FSharpType.GetUnionCases union |> Array.tryFind (fun c -> c.Name = case) with
                | None -> sprintf "declassificationRoutine.budget.%s: %s has no case %s" name union.Name case
                | Some c when c.GetFields() |> Array.map _.PropertyType <> [| typeof<int> |] ->
                    sprintf
                        "declassificationRoutine.budget.%s: %s.%s does not hold the one count the member states"
                        name
                        union.Name
                        case
                | Some _ -> ()

                yield!
                    both
                        (sprintf "declassificationRoutine.budget.%s cases" name)
                        (union.Name, casesOf union)
                        ("the surface binding", case :: named "unregisteredCases")

        // The epoch and the withhold charge: each token is bound to a case of its field's union, and every case is a
        // token's.
        for name, m in budgetMembers |> List.filter (snd >> prop "tokens" >> Option.isSome) do
            let slot = "declassificationRoutine.budget." + name
            let bound = prop "tokens" m |> members

            yield! both slot ("the registry", registryTokens slot) ("the surface binding", bound |> List.map fst)

            match fieldType m with
            | None -> sprintf "%s: %s holds no union" slot budget.Name
            | Some union ->
                yield!
                    both
                        (sprintf "%s cases" slot)
                        (union.Name, casesOf union)
                        ("the surface binding's tokens",
                         bound
                         |> List.choose (fun (_, case) ->
                             if case.ValueKind = JsonValueKind.String then
                                 Some(case.GetString())
                             else
                                 None))

        for slot, _ in routineSlots |> List.filter (fst >> (<>) "declassificationRoutine.operation") do
            if
                budgetMembers
                |> List.exists (fun (name, m) ->
                    "declassificationRoutine.budget." + name = slot && (prop "tokens" m).IsSome)
                |> not
            then
                sprintf "%s: the surface binding binds no token of it" slot

    match budgetBinding |> Option.bind (prop "builders") with
    | Some builders when builders.ValueKind = JsonValueKind.Array && builders.GetArrayLength() > 0 ->
        for builder in builders.EnumerateArray() do
            yield! resolveTarget "declassificationRoutine.budget builder" builder
    | _ -> "declassificationRoutine.budget: the surface binding names no builder"
]

// ── 7. the environment profile (§P9) ─────────────────────────────────

/// The environment profile's data, `spec/environment-profile.json`.
let private environmentData (p: Profile) =
    readJson (Path.Combine(p.Dir, "environment-profile.json"))

let private entries (name: string) (data: JsonElement) =
    prop name data
    |> Option.map (_.EnumerateArray() >> List.ofSeq)
    |> Option.defaultValue []

/// The rows of the first table under `heading`, each split into its cells, the header and rule rows dropped.
let private tableRowsUnder (doc: string) (heading: string) : string list list =
    match sectionOf doc heading with
    | None -> []
    | Some section ->
        section.Split('\n')
        |> Array.skipWhile (fun l -> not (l.StartsWith "|"))
        |> Array.takeWhile _.StartsWith("|")
        |> Array.skip 2
        |> Array.map (fun row ->
            Regex.Split(row.Trim().Trim('|'), @"(?<!\\)\|")
            |> Array.map (fun c -> c.Trim().Replace("\\|", "|"))
            |> List.ofArray)
        |> List.ofArray

/// Every backticked token in a table cell, in order.
let private ticked (cell: string) = [ for m in Regex.Matches(cell, "`([^`]+)`") -> m.Groups[1].Value ]

/// The keys a running host reads: every registered key but the build and test tooling's.
let private hostKeys () =
    ConfigKeys.keys
    |> List.filter (fun k -> k.Category <> ConfigKeys.ToolingCategory)

/// One token as a pattern admitting it in any letter case: the form §P9.2 states a rule in.
let private anyCase (token: string) =
    token
    |> Seq.map (fun c ->
        if Char.IsLetter c then
            sprintf "[%c%c]" (Char.ToUpperInvariant c) (Char.ToLowerInvariant c)
        elif "\\.^$*+?()[]{}|".Contains c then
            "\\" + string c
        else
            string c)
    |> String.concat ""

let private rulePattern (setting: JsonElement) =
    prop "rule" setting |> Option.bind (str "pattern")

/// The check a setting's rule names, when its rule is one (environment §E5).
let private ruleCheck (setting: JsonElement) =
    prop "rule" setting |> Option.bind (str "check")

let private secretSlot (setting: JsonElement) =
    prop "secret" setting |> Option.bind (str "slot")

/// A setting whose name a composition member gives (environment §E10.5), which no key of the host is.
let private isNamed (setting: JsonElement) = (str "namedBy" setting).IsSome

/// The settings the host reads under names of its own, in the data's order.
let private hostSettings (data: JsonElement) =
    entries "settings" data |> List.filter (isNamed >> not)

/// Every letter-case spelling of a token: the values a condition (environment §E4.8) lists to admit a value the host
/// compares in any letter case, since a condition compares code point for code point.
let private caseSpellings (token: string) : string list =
    token
    |> Seq.fold
        (fun spellings c ->
            let forms =
                if Char.IsLetter c then
                    [ string (Char.ToLowerInvariant c); string (Char.ToUpperInvariant c) ]
                else
                    [ string c ]

            [
                for s in spellings do
                    for f in forms -> s + f
            ])
        [ "" ]

/// A condition member of an entry (environment §E4.8): the setting it names and the values it lists.
let private condition (memberName: string) (e: JsonElement) =
    prop memberName e
    |> Option.map (fun c -> str "setting" c |> Option.defaultValue "?", strings (prop "values" c))

/// The data's header against the profile, and §P9's tables against the data.
let environmentDocumentFindings (p: Profile) (data: JsonElement) : string list = [
    for key, expected in
        [
            "kind", "environmentProfile"
            "formatVersion", "0.2"
            "profile", "server-app-host"
        ] do
        if str key data <> Some expected then
            sprintf "the environment profile's %s is %A, not %s" key (str key data) expected

    if str "profileVersion" data <> str "profileVersion" p.Registry then
        sprintf
            "the environment profile states version %A, the registry %A"
            (str "profileVersion" data)
            (str "profileVersion" p.Registry)

    let settings = hostSettings data

    let rows =
        tableRowsUnder p.Document "### §P9.2 Settings"
        |> List.choose (fun cells ->
            match cells with
            | [ name; slot; rule; form ] -> Some(ticked name |> List.tryHead, slot, rule, form)
            | _ -> None)

    if rows.IsEmpty then
        "§P9.2 holds no settings table"

    if List.map (fun (n, _, _, _) -> n) rows <> List.map (str "name") settings then
        "§P9.2's settings table and the data's settings are not the same names in the same order"

    for (name, slot, rule, form), setting in
        List.zip (List.truncate settings.Length rows) (List.truncate rows.Length settings) do
        let name = defaultArg name "?"

        // A rule cell lists a token set, or names the check that judges the value (`judged by `<check>``).
        let judgedBy, tokens =
            if rule.StartsWith "judged by " then
                ticked rule |> List.tryHead, []
            else
                None, ticked rule

        if judgedBy <> ruleCheck setting then
            sprintf "%s: §P9.2's rule is judged by %A, the data's by %A" name judgedBy (ruleCheck setting)

        if str "form" setting <> Some form then
            sprintf "%s: §P9.2's form differs from the data's" name

        if (ticked slot |> List.tryHead) <> secretSlot setting then
            sprintf "%s: §P9.2 gives the secret slot %s, the data %A" name slot (secretSlot setting)

        let expected =
            if tokens.IsEmpty then
                None
            else
                Some(tokens |> List.map anyCase |> String.concat "|")

        if rulePattern setting <> expected then
            sprintf "%s: §P9.2's rule %A is not the data's %A" name tokens (rulePattern setting)

    // Demands: selectors, the condition a setting's value adds, and kind. The settings that carry each are the data's
    // own `carriedBy`; each names a setting the host reads under its own name.
    let demands = entries "demands" data
    let demandRows = tableRowsUnder p.Document "### §P9.3 Dependencies"
    let names = settings |> List.choose (str "name") |> Set.ofList

    let selectorsOf (d: JsonElement) = strings (prop "when" d)

    if demandRows.Length <> demands.Length then
        sprintf "§P9.3 lists %d dependencies, the data %d demands" demandRows.Length demands.Length

    for row, d in List.zip (List.truncate demands.Length demandRows) (List.truncate demandRows.Length demands) do
        match row with
        | [ selector; appliesWhen; kind ] ->
            if ticked selector <> selectorsOf d then
                sprintf "§P9.3 %s: the data's demand is selected by %A" selector (selectorsOf d)

            // A condition cell names the setting and the one token whose every letter-case spelling the data lists.
            let stated =
                match ticked appliesWhen with
                | [ setting; token ] -> Some(setting, Set.ofList (caseSpellings token))
                | _ -> None

            if
                stated
                <> (condition "appliesWhen" d |> Option.map (fun (s, vs) -> s, Set.ofList vs))
            then
                sprintf "§P9.3 %s: applies when %s, the data's %A" selector appliesWhen (condition "appliesWhen" d)

            if ticked kind |> List.tryHead <> str "kind" d then
                sprintf "§P9.3 %s: kind %s, the data's %A" selector kind (str "kind" d)

            for carrier in strings (prop "carriedBy" d) do
                if not (names.Contains carrier) then
                    sprintf "§P9.3 %s: %s carries it, and is no setting the host reads" selector carrier
        | _ -> sprintf "§P9.3: a row of %d cells" row.Length

    // Checks: id, argument vector, print format and exit codes.
    let checks = entries "checks" data
    let checkRows = tableRowsUnder p.Document "### §P9.4 The host's checks"

    if checkRows.Length <> checks.Length then
        sprintf "§P9.4 lists %d checks, the data %d" checkRows.Length checks.Length

    for row, c in List.zip (List.truncate checks.Length checkRows) (List.truncate checkRows.Length checks) do
        match row with
        | [ id; args; format; exits ] ->
            let id = ticked id |> List.tryHead |> Option.defaultValue "?"

            if Some id <> str "id" c then
                sprintf "§P9.4 %s: the data's check in its place is %A" id (str "id" c)

            if ticked args <> strings (prop "args" c) then
                sprintf "§P9.4 %s: arguments %s, the data's %A" id args (strings (prop "args" c))

            // A JSON check's cell names where its document starts as well (environment §E7.1).
            let printed =
                [ "format"; "start" ]
                |> List.choose (fun m -> prop "prints" c |> Option.bind (str m))

            if ticked format <> printed then
                sprintf "§P9.4 %s: prints %s, the data's %A" id format printed

            let stated = [
                for x in entries "exits" c ->
                    sprintf "%d %s" (x.GetProperty("code").GetInt32()) (str "means" x |> Option.defaultValue "?")
            ]

            if exits.Split(", ") |> List.ofArray <> stated then
                sprintf "§P9.4 %s: exit codes %s, the data's %A" id exits stated
        | _ -> sprintf "§P9.4: a row of %d cells" row.Length

    // Start refusals: each code §P9.4 states, and none a check names, which would keep that check's meaning instead
    // (environment §E7.4).
    let refusals =
        entries "startRefusals" data |> List.map _.GetProperty("code").GetInt32()

    let named =
        checks
        |> List.collect (entries "exits")
        |> List.map _.GetProperty("code").GetInt32()
        |> Set.ofList

    let checksSection =
        sectionOf p.Document "### §P9.4 The host's checks" |> Option.defaultValue ""

    if refusals <> [ ConfigResolver.StartRefusalExitCode ] then
        sprintf
            "the data states the start refusals %A, and a refused start ends the process with %d"
            refusals
            ConfigResolver.StartRefusalExitCode

    for code in refusals do
        if not (checksSection.Contains(sprintf "`%d`" code)) then
            sprintf "§P9.4 does not state the start refusal %d" code

        if named.Contains code then
            sprintf "the start refusal %d is an exit code a check names" code

    // Postures: the configuration profiles the host ships, and what each requires.
    let postureRows = tableRowsUnder p.Document "### §P9.6 Postures"

    let stated =
        postureRows
        |> List.choose (fun cells ->
            match cells with
            | name :: _ :: requires :: _ -> ticked name |> List.tryHead |> Option.map (fun n -> n, ticked requires)
            | _ -> None)

    let shipped = [ for prof in ConfigKeys.builtInProfiles -> prof.Name, prof.Requires ]

    if stated <> shipped then
        sprintf "§P9.6 states the configuration profiles %A, the host ships %A" stated shipped
]

/// The data's settings against the host's registry of configuration keys.
let environmentSettingFindings (data: JsonElement) (keys: ConfigKeys.ConfigKey list) : string list = [
    let settings = hostSettings data
    let stated = settings |> List.choose (str "name")

    for name in stated |> List.countBy id |> List.filter (snd >> (<) 1) |> List.map fst do
        sprintf "the environment profile states %s twice" name

    yield! both "setting" ("the environment profile", stated) ("the host's keys", keys |> List.map _.EnvVar)

    let byName = keys |> List.map (fun k -> k.EnvVar, k) |> Map.ofList

    for setting in settings do
        let name = str "name" setting |> Option.defaultValue "?"

        match byName.TryFind name with
        | None -> ()
        | Some k ->
            if str "form" setting <> Some k.Description then
                sprintf "%s: the data's form is not the key's description" name

            if (secretSlot setting).IsSome <> k.IsSecret then
                sprintf "%s: the data says secret %b, the registry %b" name (secretSlot setting).IsSome k.IsSecret

            match ConfigKeys.ConfigKey.ruleTokens k, rulePattern setting with
            | Some _, None ->
                sprintf "%s: the host refuses a value outside its tokens, and the data states no rule" name
            | None, Some _ -> sprintf "%s: the data states a rule for a value the host does not refuse" name
            | _ -> ()
]

/// A value no token set of the host admits.
[<Literal>]
let private UnrecognisedValue = "not-a-recognised-value"

/// Each rule against the host: the rule admits every token the host accepts and refuses a value the host refuses at
/// start. `hostRefuses name value` answers whether the host refuses to start with `name` set to `value`.
let environmentRuleFindings
    (data: JsonElement)
    (keys: ConfigKeys.ConfigKey list)
    (hostRefuses: string -> string -> bool)
    : string list =
    [
        let byName = keys |> List.map (fun k -> k.EnvVar, k) |> Map.ofList

        for setting in entries "settings" data do
            let name = str "name" setting |> Option.defaultValue "?"

            match rulePattern setting, byName.TryFind name |> Option.bind ConfigKeys.ConfigKey.ruleTokens with
            | Some pattern, Some tokens ->
                let admits (value: string) =
                    Regex.IsMatch(value, "^(?:" + pattern + ")$", RegexOptions.CultureInvariant)

                for token in tokens do
                    for spelling in [ token; token.ToUpperInvariant() ] do
                        if not (admits spelling) then
                            sprintf "%s: the rule refuses %s, which the host accepts" name spelling

                        if hostRefuses name spelling then
                            sprintf "%s: the host refuses %s, which the rule admits" name spelling

                if admits UnrecognisedValue then
                    sprintf "%s: the rule admits %s" name UnrecognisedValue

                if not (hostRefuses name UnrecognisedValue) then
                    sprintf "%s: the host starts with %s, which the rule refuses" name UnrecognisedValue
            | _ -> ()
    ]

/// The host's start-up flags: every literal `StartupModes` declares whose value is a flag.
let private declaredFlags () : Set<string> =
    typeof<StartupModes.StartupMode>.DeclaringType.GetFields(BindingFlags.Public ||| BindingFlags.Static)
    |> Array.filter (fun f -> f.IsLiteral && f.FieldType = typeof<string>)
    |> Array.map (fun f -> f.GetRawConstantValue() :?> string)
    |> Array.filter _.StartsWith("--")
    |> Set.ofArray

/// Each check's argument vector against the host: every flag is one `StartupModes` declares, the first selects a
/// start-up mode, and every other argument is the value of the flag before it.
let environmentCheckFindings (data: JsonElement) (flags: Set<string>) : string list = [
    for c in entries "checks" data do
        let id = str "id" c |> Option.defaultValue "?"
        let args = strings (prop "args" c)

        match args with
        | [] -> sprintf "%s: no arguments" id
        | first :: _ ->
            if StartupModes.detect ("app" :: args) = StartupModes.NormalBoot then
                sprintf "%s: %A selects no start-up mode, so the host would start rather than answer" id args

            if not (first.StartsWith "--") then
                sprintf "%s: the first argument %s is not a flag" id first

            for previous, arg in List.pairwise ("" :: args) do
                if arg.StartsWith "--" then
                    if not (flags.Contains arg) then
                        sprintf "%s: %s is no flag the host declares" id arg
                elif previous <> StartupModes.DescribeSectionFlag then
                    sprintf "%s: %s follows %s, which takes no value" id arg previous

        // Where the document starts, and what the check needs, are what the host does with those arguments: a
        // check whose answer the host prints as one document prints it whole, and only the health mode asks a
        // running host.
        let prints = prop "prints" c
        let format = prints |> Option.bind (str "format")
        let start = prints |> Option.bind (str "start") |> Option.defaultValue "whole"
        let whole = ConfigResolver.DocumentOutput.documentRequested ("app" :: args)

        match format with
        | Some "json" when not whole -> sprintf "%s: prints json, but the host does not print it as the whole output" id
        | Some "json" when start <> "whole" ->
            sprintf "%s: the host prints its document whole, the data states %s" id start
        | Some "text" when whole -> sprintf "%s: prints text, but the host prints one document for %A" id args
        | _ -> ()

        let running = StartupModes.detect ("app" :: args) = StartupModes.Health

        match str "needs" c with
        | Some "running" when not running -> sprintf "%s: needs a running host, but %A asks none" id args
        | Some "settings" when running -> sprintf "%s: %A asks a running host, the data states settings" id args
        | _ -> ()

        let codes = entries "exits" c |> List.map _.GetProperty("code").GetInt32()

        if not (List.contains 0 codes) then
            sprintf "%s: no exit code 0" id
]

/// Whether a selector of §P9.1 is selected by a composition. A model-provider selection that declares a self-hosted
/// model selects none.
let private selects (doc: JsonElement) (selector: string) =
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

/// The selectors against the vectors: every selector is a form of §P9.1 naming a registered slot or setting, the
/// every-demand vector selects each of them and the no-demand vector none.
let environmentSelectorFindings (p: Profile) (data: JsonElement) : string list = [
    let slots =
        strings (tokensOf p "companionSelection.slot" |> Option.bind (prop "tokens"))
        |> Set.ofList

    let knobs =
        tokensOf p "configKnob.key"
        |> Option.bind (prop "registered")
        |> members
        |> List.map (fun (key, entry) -> key, strings (prop "values" entry))
        |> Map.ofList

    let selectors =
        [ "settings"; "demands" ]
        |> List.collect (fun member' -> entries member' data |> List.collect (fun e -> strings (prop "when" e)))
        |> List.distinct

    for selector in selectors do
        match selector.Split(':', 2) with
        | [| "slot"; token |] when slots.Contains token -> ()
        | [| "knob"; setting |] ->
            match setting.Split('=', 2) with
            | [| key; value |] when knobs.TryFind key |> Option.exists (List.contains value) -> ()
            | _ -> sprintf "selector %s names no registered setting and value (§P2.5)" selector
        | _ -> sprintf "selector %s is no form §P9.1 defines, over a registered token" selector

    let every =
        readJson (Path.Combine(p.Dir, "fixtures", "profile-server-app-host", "environment-every-demand.json"))

    let none =
        readJson (Path.Combine(p.Dir, "fixtures", "profile-server-app-host", "environment-no-demand.json"))

    for selector in selectors do
        if not (selects every selector) then
            sprintf "environment-every-demand does not select %s" selector

        if selects none selector then
            sprintf "environment-no-demand selects %s" selector

    if selectors.IsEmpty then
        "the environment profile names no selector"
]

/// The settings the data judges by a check against the keys the host judges by where it runs: the same keys, each
/// judged by the check that runs `--validate-config` alone, and none stated required everywhere, since whether one is
/// required is not a fact of the key alone; and no setting stated by posture.
let environmentPostureFindings (data: JsonElement) (judged: Set<string>) : string list = [
    let settings = entries "settings" data

    let stated =
        settings |> List.filter (ruleCheck >> Option.isSome) |> List.choose (str "name")

    yield!
        both
            "setting judged where the host runs"
            ("the environment profile", stated)
            ("the host's keys", Set.toList judged)

    let validateConfig =
        entries "checks" data
        |> List.filter (fun c -> strings (prop "args" c) = [ StartupModes.ValidateConfigFlag ])
        |> List.choose (str "id")

    for setting in settings do
        match ruleCheck setting with
        | None -> ()
        | Some check ->
            let name = str "name" setting |> Option.defaultValue "?"

            if not (List.contains check validateConfig) then
                sprintf
                    "%s: its rule names the check %s, which is not %s alone"
                    name
                    check
                    StartupModes.ValidateConfigFlag

            match prop "required" setting with
            | Some r when r.ValueKind = JsonValueKind.False -> ()
            | _ -> sprintf "%s: it is judged where the host runs, and the data does not state it optional" name

    // A posture's value is one value (environment §E4.5), held to a set setting as a rule is. The host ships two
    // configuration profiles serving production and admits a profile its consumer registers in any posture, so no
    // single value serves one, and the data states none (§P9.6).
    for setting in settings do
        if (prop "byPosture" setting).IsSome then
            sprintf
                "%s: the data states it by posture, and the host admits more than one value serving a posture"
                (str "name" setting |> Option.defaultValue "?")
]

/// The settings a composition names (§P9.5) against the data and the registry: §P9.5's table and the data's `namedBy`
/// settings are the same rows, secret and required alike; each names a string member of a registered node kind; and
/// every registered member that names a setting (`keyEnv`, or a name ending in `Setting`) is one of them.
let environmentNamedFindings (p: Profile) (data: JsonElement) : string list = [
    let named = entries "settings" data |> List.filter isNamed

    let rows =
        tableRowsUnder p.Document "### §P9.5 Settings a composition names"
        |> List.choose (fun cells ->
            match cells with
            | [ memberCell; id; secret; required ] ->
                Some(
                    ticked memberCell |> List.tryHead,
                    ticked id |> List.tryHead,
                    secret.StartsWith "yes",
                    required.StartsWith "yes"
                )
            | _ -> None)

    let isRequired s =
        match prop "required" s with
        | Some r -> r.ValueKind = JsonValueKind.True
        | None -> true

    let stated = [
        for s in named -> str "namedBy" s, str "name" s, (secretSlot s).IsSome, isRequired s
    ]

    if rows <> stated then
        sprintf "§P9.5 states the settings a composition names as %A, the data as %A" rows stated

    let stringMembers = [
        for kind, spec in members (prop "nodeKinds" p.Registry) do
            for m in elements "members" spec do
                if str "type" m = Some "string" then
                    sprintf "%s.%s" kind (str "name" m |> Option.defaultValue "?")
    ]

    let namingMembers =
        stringMembers
        |> List.filter (fun m -> m.EndsWith ".keyEnv" || m.EndsWith "Setting")

    yield!
        both
            "member naming a setting"
            ("the environment profile", named |> List.choose (str "namedBy"))
            ("the registry", namingMembers)

    for s in named do
        let name = str "name" s |> Option.defaultValue "?"

        if not (List.contains (str "namedBy" s |> Option.defaultValue "") stringMembers) then
            sprintf "%s: named by %A, which is no string member of a registered node kind" name (str "namedBy" s)

        match secretSlot s with
        | Some slot when slot <> name ->
            sprintf "%s: its secret slot is %s, not its own id (environment §E10.5)" name slot
        | _ -> ()

        match prop "required" s with
        | Some r when r.ValueKind = JsonValueKind.True ->
            sprintf "%s: the data states required as true, which the format reads from its absence" name
        | Some _ when (str "whenUnset" s).IsNone ->
            sprintf "%s: the data states it optional and does not say what the host does without it" name
        | _ -> ()

        for m in [ "provenance"; "actor" ] do
            if str m s <> Some "operator" then
                sprintf "%s: its %s is %A, not operator" name m (str m s)
]

/// What a start answers with the variables `pairs` set and every other as the process holds it: each reader the host
/// resolves its settings with at start, the refusal message of each that refuses.
type StartAnswers = (string * string) list -> string list

/// A value a free-form setting accepts, given to a setting a refusal names to see whether setting it clears the refusal.
[<Literal>]
let private PlaceholderValue = "https://placeholder.example.test"

/// The registered keys a message names, other than `except`.
let private keysNamed (keys: ConfigKeys.ConfigKey list) (except: string) (message: string) =
    keys
    |> List.map _.EnvVar
    |> List.filter (fun k -> k <> except && Regex.IsMatch(message, @"\b" + Regex.Escape k + @"\b"))

/// The data's conditional requiredness against the host (environment §E4.8): every condition the data states is one
/// the host enforces, refusing to start without the setting for each value the condition lists and not without it
/// otherwise; and every requirement the host enforces on a value of a closed setting is a condition the data states.
/// A requirement is found by setting each token of each closed setting alone, reading what the start refuses, and
/// keeping each other key the refusal names whose own value clears it.
let environmentConditionFindings (data: JsonElement) (keys: ConfigKeys.ConfigKey list) (answers: StartAnswers) = [
    let settings = hostSettings data

    let stated =
        settings
        |> List.choose (fun s ->
            condition "requiredWhen" s
            |> Option.map (fun c -> str "name" s |> Option.defaultValue "?", c))

    let mentions (name: string) =
        List.exists (fun (m: string) -> m.Contains name)

    for name, (on, values) in stated do
        for value in values do
            if not (answers [ on, value; name, null ] |> mentions name) then
                sprintf "%s: the data requires it when %s is %s, and the host starts without it" name on value

        if answers [ on, null; name, null ] |> mentions name then
            sprintf "%s: the host refuses to start without it with %s unset, which its condition does not state" name on

    let found = [
        for k in keys do
            match ConfigKeys.ConfigKey.ruleTokens k with
            | None -> ()
            | Some tokens ->
                for token in tokens do
                    for spelling in [ token; token.ToUpperInvariant() ] do
                        for required in answers [ k.EnvVar, spelling ] |> List.collect (keysNamed keys k.EnvVar) do
                            if
                                not (answers [ k.EnvVar, spelling; required, PlaceholderValue ] |> mentions required)
                            then
                                required, k.EnvVar, token
    ]

    for required, on, token in List.distinct found do
        match List.tryFind (fst >> (=) required) stated with
        | Some(_, (s, values)) when s = on && Set.isSubset (Set.ofList (caseSpellings token)) (Set.ofList values) -> ()
        | other ->
            sprintf
                "%s: the host refuses to start without it when %s is %s in any letter case, and the data states %A"
                required
                on
                token
                (other |> Option.map snd)
]

/// The demands a setting's value decides against the host: the shared lock's backend a shipped configuration profile
/// selects demands a cache whenever the lock is set to it, in any letter case, carried by the lock's setting and the
/// settings that profile requires; and no other demand states a condition.
let environmentDemandConditionFindings (data: JsonElement) : string list = [
    let lockKey = ConfigKeys.Names.distributedLock

    let shared = [
        for prof in ConfigKeys.builtInProfiles do
            for key, value in prof.Values do
                if
                    key = lockKey
                    && not (List.contains (value.ToLowerInvariant()) [ "inprocess"; "in-process" ])
                then
                    value, prof.Requires
    ]

    let conditioned =
        entries "demands" data
        |> List.choose (fun d -> condition "appliesWhen" d |> Option.map (fun c -> c, d))

    for value, requires in List.distinct shared do
        let expected = Set.ofList (caseSpellings value)

        match
            conditioned
            |> List.tryFind (fun ((s, vs), _) -> s = lockKey && Set.ofList vs = expected)
        with
        | None -> sprintf "no demand applies when %s is %s in any letter case" lockKey value
        | Some(_, d) ->
            if str "kind" d <> Some "cache" then
                sprintf "the demand when %s is %s is of kind %A, not cache" lockKey value (str "kind" d)

            for carrier in lockKey :: requires do
                if not (List.contains carrier (strings (prop "carriedBy" d))) then
                    sprintf "the demand when %s is %s is not carried by %s" lockKey value carrier

    for (s, vs), _ in conditioned do
        if
            not (
                s = lockKey
                && List.exists (fun (v, _) -> Set.ofList vs = Set.ofList (caseSpellings v)) shared
            )
        then
            sprintf "a demand applies when %s is one of %A, which no shipped configuration profile selects" s vs
]

/// What the grounding-certificate signer guard answers for a host: `posture` the reasons it is not a local loopback
/// run (none for one), `key` the setting's value, `signer` the key id of the signer composed, if one is.
type SignerVerdict = string list -> string option -> string option -> ConfigValidation.ValidationResult

/// The guard the fact tier registers, over a collection holding a signer that reports `signer`.
let private signerVerdict: SignerVerdict =
    fun posture key signer ->
        let services = Microsoft.Extensions.DependencyInjection.ServiceCollection()

        for keyId in Option.toList signer do
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<
                ToolUp.ArtefactSigning.IArtefactSigner
             >(
                services,
                { new ToolUp.ArtefactSigning.IArtefactSigner with
                    member _.Sign _ = failwith "the guard never signs"

                    member _.VerifyKey() =
                        failwith "the guard never reads the public key"

                    member _.KeyId() = keyId
                }
            )
            |> ignore

        let guard =
            ToolUp.Facts.GroundingCertificateSignerGuard((fun () -> posture), (fun () -> key), services)
            :> ConfigValidation.IConfigValidator

        guard.Validate() |> Async.RunSynchronously

/// The guard against the rule the environment profile states for the signing key: outside a local loopback run a
/// host that signs with a composed signer refuses to start with the key unset or blank, and in any run one whose key
/// is not its signer's; a local loopback run keeps its development signer with the key unset, and a host composing no
/// signer needs no key.
let signingKeyFindings (verdict: SignerVerdict) : string list = [
    let key = ConfigKeys.Names.groundingCertificateSigningKey
    let deployed = [ "DOTNET_RUNNING_IN_CONTAINER=true (the process runs in a container)" ]

    let refused what (answer: ConfigValidation.ValidationResult) =
        match answer with
        | ConfigValidation.ValidationResult.Error message when message.Contains key -> None
        | other -> Some(sprintf "%s: answered %A, not a refusal naming %s" what other key)

    let admitted what (answer: ConfigValidation.ValidationResult) =
        match answer with
        | ConfigValidation.ValidationResult.Ok -> None
        | other -> Some(sprintf "%s: answered %A, not ok" what other)

    for finding in
        [
            refused "a deployed host that signs, with the key unset" (verdict deployed None (Some "k1"))
            refused "a deployed host that signs, with the key blank" (verdict deployed (Some "  ") (Some "k1"))
            refused "a local run naming a key its signer does not sign with" (verdict [] (Some "k2") (Some "k1"))
            refused
                "a deployed host naming a key its signer does not sign with"
                (verdict deployed (Some "k2") (Some "k1"))
            admitted "a local loopback run that signs, with the key unset" (verdict [] None (Some "k1"))
            admitted "a deployed host naming the key its signer signs with" (verdict deployed (Some "k1") (Some "k1"))
            admitted "a deployed host composing no signer" (verdict deployed None None)
        ] do
        match finding with
        | Some f -> f
        | None -> ()
]

/// The guards named `name` that turning the fact tier on, twice, over `app` registers, over a collection holding a
/// signer.
let private composedGuards (name: string) (app: ServerApp) : ConfigValidation.IConfigValidator list =
    let tier = {
        ToolUp.Facts.FactsComposeOptions.defaults with
            EnableStore = true
    }

    let composed =
        app
        |> ToolUp.Facts.FactsCompose.withOptions tier
        |> ToolUp.Facts.FactsCompose.withOptions tier

    let services =
        Microsoft.Extensions.DependencyInjection.ServiceCollection()
        :> Microsoft.Extensions.DependencyInjection.IServiceCollection

    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<
        ToolUp.ArtefactSigning.IArtefactSigner
     >(
        services,
        { new ToolUp.ArtefactSigning.IArtefactSigner with
            member _.Sign _ = failwith "the guard never signs"

            member _.VerifyKey() =
                failwith "the guard never reads the public key"

            member _.KeyId() = "composed-key"
        }
    )
    |> ignore

    ToolUp.Platform.Tests.Support.TestSubstrate.applyServiceConfig composed services
    |> Seq.filter (fun d ->
        d.ServiceType = typeof<ConfigValidation.IConfigValidator>
        && not d.IsKeyedService)
    |> Seq.choose (fun d ->
        match d.ImplementationInstance with
        | :? ConfigValidation.IConfigValidator as v when v.Name = name -> Some v
        | _ -> None)
    |> List.ofSeq

// ── the suite ─────────────────────────────────────────────────────────

/// What `read` refuses with the variables `pairs` set, each restored after: the refusal's message, or `None`.
let private refusalWith (pairs: (string * string) list) (read: unit -> string option) : string option =
    let priors =
        pairs |> List.map (fun (n, _) -> n, Environment.GetEnvironmentVariable n)

    try
        for n, v in pairs do
            Environment.SetEnvironmentVariable(n, v)

        try
            read ()
        with ex ->
            Some ex.Message
    finally
        for n, v in priors do
            Environment.SetEnvironmentVariable(n, v)

/// The server configuration, as the host resolves it at start.
let private readServerConfig () =
    ServerConfig.fromEnv ToolUp.Platform.Testing.Logger.silent ServerConfigOverrides.empty
    |> ignore

    None

/// The auth provider, as the host resolves it at start, with the OIDC provider stubbed.
let private readAuthProvider () =
    let oidcStub: ToolUp.Platform.Scope.AuthProvider.OidcAuthBuilder =
        fun _ _ -> HeaderAuthProvider.HeaderAuthProvider() :> ToolUp.Platform.Auth.IAuthProvider

    ToolUp.Platform.Scope.AuthProvider.fromEnv ToolUp.Platform.Testing.Logger.silent oidcStub
    |> ignore

    None

/// The preflight validators that refuse a start on a combination of settings, as `--validate-config` runs them.
let private readCombinationValidators () =
    let validator =
        ToolUp.Platform.Scope.OidcConfigCompletenessValidator.OidcConfigCompletenessValidator()
        :> ConfigValidation.IConfigValidator

    match validator.Validate() |> Async.RunSynchronously with
    | ConfigValidation.ValidationResult.Error message -> Some message
    | _ -> None

/// The settings a companion reads and the server configuration does not, which the host refuses through the start's
/// rule admission alone.
let private admittedOnly =
    set [
        ConfigKeys.Names.factStoreSignIn
        ConfigKeys.Names.factStoreSchema
        ConfigKeys.Names.knowledgeStoreSchema
        ConfigKeys.Names.knowledgeStoreEmbeddingStorage
    ]

/// Whether the host refuses to start with `name` set to `value`. Three readers resolve the host's settings at start: the
/// server configuration, read with every other variable as the process holds it; the auth provider, read in an
/// authenticated deployment (`TOOLUP_AUTH_MODE=oidc` with an issuer), where the OIDC settings are read; and the start's
/// admission of each setting against its rule (`ConfigResolver.admitRules`, which every start runs before a reader),
/// read for `name` alone, which is how a host refuses a setting a companion reads and the server configuration does
/// not. The admission is read only for those settings (`admittedOnly`), so every other setting's rule is held to the
/// reader that consumes it. A refusal is one that names the setting.
let private hostRefuses (name: string) (value: string) : bool =
    let authenticated = [
        ConfigKeys.Names.authMode, "oidc"
        ConfigKeys.Names.oidcIssuer, "https://issuer.example.test"
    ]

    let names = Option.exists (fun (m: string) -> m.Contains name)

    let readAdmission () =
        ConfigResolver.ruleViolations ()
        |> List.tryFind (fun (setting, _) -> setting = name)
        |> Option.map snd

    names (refusalWith [ name, value ] readServerConfig)
    || names (refusalWith (authenticated @ [ name, value ]) readAuthProvider)
    || (admittedOnly.Contains name && names (refusalWith [ name, value ] readAdmission))

/// What a start answers with `pairs` set: the server configuration, the auth provider and the combination validators,
/// each read with every other variable as the process holds it.
let private hostStartAnswers: StartAnswers =
    fun pairs ->
        [ readServerConfig; readAuthProvider; readCombinationValidators ]
        |> List.choose (refusalWith pairs)

let private expectNone (findings: string list) =
    if not findings.IsEmpty then
        failtestf "%d disagreement(s):\n  %s" findings.Length (String.concat "\n  " findings)

// ── 3z. a latest page's list ─────────────────────────────────────────

/// The classes §P4.128 refuses a `recent` under that the member's grammar does not judge.
let private narrativeRecentRules = [ "narrative-page-recent-unlinked"; "narrative-page-recent-audience" ]

/// The classes §P4.128 names for the faults the member's grammar judges: its fitness beside a form, and its value.
let private narrativeRecentGrammarRules = [ "narrative-page-recent-unfit"; "narrative-page-recent-invalid" ]

/// A page's audience as §P4.128 compares it: its `audience` and each member that qualifies it, as written.
let private audienceAsWritten (page: JsonElement) : string list =
    [ "audience"; "roles"; "relationship"; "readers"; "publishingScope" ]
    |> List.map (fun name -> prop name page |> Option.map (fun v -> v.GetRawText()) |> Option.defaultValue "")

/// The page a narrative's latest list leads to (§P4.128): its `dated` page where that page's route carries no capture
/// but the entry's, else its `permalink` page where that one's does, else none.
let private recentLead (pages: Map<string, JsonElement>) (n: JsonElement) : JsonElement option =
    let qualifying form =
        elements "pages" n
        |> List.tryPick (fun e ->
            match str "form" e, str "page" e |> Option.bind pages.TryFind, str "capture" e with
            | Some f, Some page, Some capture when
                f = form && (str "route" page |> Option.map routeCaptures) = Some [ capture ]
                ->
                Some page
            | _ -> None)

    qualifying "dated" |> Option.orElse (qualifying "permalink")

/// §P4.128's two rules beyond the grammar, as (class, narrative id), over every `latest` entry carrying `recent`. A
/// narrative §P4.23 refuses is not judged here.
let private narrativeRecentFaults (doc: JsonElement) : (string * string) list = [
    let pages =
        nodesOfKind "pageRef" doc
        |> List.choose (fun p -> str "id" p |> Option.map (fun id -> id, p))
        |> Map.ofList

    let refusedByPageRule =
        narrativePageFaults doc |> List.map (fun (_, _, at) -> at) |> Set.ofList

    for n in nodesOfKind "groundedNarrative" doc do
        let id = str "id" n |> Option.defaultValue "?"

        if not (refusedByPageRule.Contains id) then
            for e in elements "pages" n do
                if str "form" e = Some "latest" && (prop "recent" e).IsSome then
                    match recentLead pages n, str "page" e |> Option.bind pages.TryFind with
                    | None, _ -> "narrative-page-recent-unlinked", id
                    | Some lead, Some page when audienceAsWritten lead <> audienceAsWritten page ->
                        "narrative-page-recent-audience", id
                    | _ -> ()
]

/// §P4.128 over every vector, beside §P3.0's grammar, which judges the member's fitness and value. The registry refuses
/// the grammar's two faults under the rule's classes and bounds the count by forge's ceiling; a vector refused under one
/// of the rule's two other classes fails it under that class only, and every other vector passes it; each class is
/// exhibited by a vector refused under it, the grammar's by a vector the grammar refuses under it; and an accepted
/// vector lists, so a vector accepted or refused for the wrong reason goes red.
let narrativeRecentFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let registered = strings (prop "refusalClasses" p.Registry)

    for rule in narrativeRecentRules @ narrativeRecentGrammarRules do
        if not (List.contains rule registered) then
            sprintf "the registry does not list %s, which the document refuses a latest page's list under" rule

    let recent =
        prop "shapes" p.Registry
        |> Option.map (elements "groundedNarrative.pages")
        |> Option.defaultValue []
        |> List.tryFind (fun m -> str "name" m = Some "recent")

    match recent |> Option.bind (prop "refusedAs") with
    | Some refused when
        str "unfit" refused = Some "narrative-page-recent-unfit"
        && str "value" refused = Some "narrative-page-recent-invalid"
        ->
        ()
    | other -> sprintf "the registry's recent does not refuse its unfit and value faults as §P4.128 does: %A" other

    let ceiling = ToolUp.PublicRendering.NarrativeListing.Ceiling

    match recent |> Option.bind (prop "type") |> Option.bind (prop "countString") with
    | Some b when
        (prop "min" b |> Option.map (fun v -> v.GetInt32())) = Some 1
        && (prop "max" b |> Option.map (fun v -> v.GetInt32())) = Some ceiling
        ->
        ()
    | other -> sprintf "the registry's recent is not a count from 1 to forge's ceiling of %d: %A" ceiling other

    let exhibited = Collections.Generic.HashSet<string>()
    let mutable listed = false

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let faults = narrativeRecentFaults doc

        match str "reject" e with
        | Some refusal when List.contains refusal narrativeRecentRules ->
            if faults |> List.exists (fst >> (=) refusal) |> not then
                sprintf "%s: refused as %s, and it meets that rule" id refusal

            for c, at in faults do
                if c = refusal then
                    exhibited.Add c |> ignore
                else
                    sprintf "%s: refused as %s, and it also fails %s at %s" id refusal c at
        | refusal ->
            if not faults.IsEmpty then
                sprintf "%s: §P4.128 refuses it, and the vector does not say so: %A" id faults

            match refusal with
            | Some r when List.contains r narrativeRecentGrammarRules ->
                if memberFaults p doc |> List.exists (fun f -> f.Class = Some r) then
                    exhibited.Add r |> ignore
                else
                    sprintf "%s: refused as %s, and the member grammar finds no fault of that class" id r
            | None when str "kind" e = Some "round-trip" || str "kind" e = Some "accept" ->
                for n in nodesOfKind "groundedNarrative" doc do
                    if elements "pages" n |> List.exists (fun entry -> (prop "recent" entry).IsSome) then
                        listed <- true
            | _ -> ()

    for rule in narrativeRecentRules @ narrativeRecentGrammarRules do
        if not (exhibited.Contains rule) then
            sprintf "no vector is refused as %s, so that clause of §P4.128 went untested" rule

    if not listed then
        "no accepted narrative lists its run's narratives, so §P3.4's recent went untested"
]

/// What a composition's latest lists reduce to on forge's declared pages (§P3.4), as (narrative id, page id, bound):
/// one per page each narrative serves, with the `Bound` of the `NarrativeListing` its `ServedNarrative` carries, or
/// `None` where the entry carries no `recent` and the page's `Listing` is `None`.
let reduceNarrativeRecent (doc: JsonElement) : (string * string * int option) list = [
    for n in nodesOfKind "groundedNarrative" doc do
        for page, _, _ in servedPages n do
            let bound =
                elements "pages" n
                |> List.tryFind (fun e -> str "page" e = Some page)
                |> Option.bind (str "recent")
                |> fun recent -> countString recent

            str "id" n |> Option.defaultValue "?", page, bound
]

/// The surface binding of a latest page's list: `recent` reduces to a member of `ServedNarrative` that is an option of
/// the listing its `bound` names, and its `bound` and `ceiling` resolve.
let narrativeRecentBindingFindings (binding: JsonElement) : string list = [
    let path = "groundedNarrative.pages.recent"

    match
        prop "groundedNarrative" binding
        |> Option.bind (prop "pages")
        |> Option.bind (prop "recent")
    with
    | None -> sprintf "%s: the surface binding names nothing it reduces to" path
    | Some target ->
        if (str "reducesTo" target |> Option.defaultValue "").Trim() = "" then
            sprintf "%s: the binding states nothing it reduces to" path

        yield! resolveTarget path target

        for role in [ "bound"; "ceiling" ] do
            match prop role target with
            | Some r when (str "member" r).IsSome -> yield! resolveTarget (path + "." + role) r
            | _ -> sprintf "%s: the binding names no %s" path role

        let resolved (e: JsonElement) =
            resolveType (str "assembly" e |> Option.defaultValue "?") (str "type" e |> Option.defaultValue "?")

        match resolved target, prop "bound" target |> Option.map resolved, str "member" target with
        | Ok served, Some(Ok listing), Some name ->
            let field = served.GetProperty name

            if
                isNull field
                || field.PropertyType <> typedefof<option<_>>.MakeGenericType listing
            then
                sprintf "%s: %s.%s is not an option of %s" path served.FullName name listing.FullName
        | _ -> ()
]

// ── 3z'. a model the deployment hosts itself ─────────────────────────

/// The classes §P4.129 to §P4.136 refuse a composition under, each answered by the composition alone.
let private selfHostedRules = [
    "self-hosted-model-misplaced"
    "self-hosted-model-duplicate"
    "self-hosted-model-address-invalid"
    "self-hosted-model-name-invalid"
    "self-hosted-model-weights-malformed"
    "self-hosted-model-malformed"
    "self-hosted-model-beside-provider"
    "self-hosted-model-funded"
]

/// The class §P4.137 refuses a start under, answered by a start in a deployment.
let private selfHostedStartRule = "self-hosted-model-address-unresolved"

let private isKind (kind: string) (n: JsonElement) = str "kind" n = Some kind

/// The model-provider selections under the root's `serverConfig`, the only place §P4.1 admits a selection.
let private providerSelections (doc: JsonElement) : JsonElement list =
    elements "children" doc
    |> List.filter (isKind "serverConfig")
    |> List.collect (elements "children")
    |> List.filter (fun n -> isKind "companionSelection" n && str "slot" n = Some "aiProvider")

/// The declarations §P4.129 admits: each `selfHostedModel` that is the child of a model-provider selection.
let private placedModels (doc: JsonElement) : JsonElement list =
    providerSelections doc
    |> List.collect (elements "children" >> List.filter (isKind "selfHostedModel"))

let private idOf (n: JsonElement) = str "id" n |> Option.defaultValue "?"

/// The string elements of an array member, and whether every element is one.
let private stringElements (name: string) (n: JsonElement) : string list * bool =
    let items = elements name n

    let texts =
        items
        |> List.filter (fun x -> x.ValueKind = JsonValueKind.String)
        |> List.map _.GetString()

    texts, texts.Length = items.Length

/// The refusals `SelfHostedSettings.validate` gives the address alone, over a model it admits.
let private addressRefusals (address: string) : SelfHostedProvider.SelfHostedSettingError list =
    match
        SelfHostedProvider.SelfHostedSettings.validate (SelfHostedProvider.SelfHostedSettings.create address "probe")
    with
    | Ok _ -> []
    | Error errors -> errors

/// The refusals `SelfHostedSettings.validate` gives the model name alone, beside an address it admits.
let private modelRefusals (model: string) : SelfHostedProvider.SelfHostedSettingError list =
    match
        SelfHostedProvider.SelfHostedSettings.validate (
            SelfHostedProvider.SelfHostedSettings.create "https://models.example.test" model
        )
    with
    | Ok _ -> []
    | Error errors -> errors

/// A setting's name in §P4.26's grammar.
let private settingName = Regex(@"\A[A-Za-z_][A-Za-z0-9_]*\z")

/// §P4.129, as the id of each `selfHostedModel` that is not the child of a model-provider selection.
let private selfHostedMisplacedFaults (doc: JsonElement) : string list =
    let placed = placedModels doc |> List.map idOf |> Set.ofList

    nodesOfKind "selfHostedModel" doc
    |> List.map idOf
    |> List.filter (placed.Contains >> not)

/// §P4.130, as the ids of the declarations when a composition places more than one.
let private selfHostedDuplicateFaults (doc: JsonElement) : string list =
    match placedModels doc with
    | _ :: _ :: _ as all -> all |> List.map idOf
    | _ -> []

/// §P4.131, as the id of each placed declaration carrying both or neither of `address` and `addressSetting`, an address
/// the provider refuses, or a setting's name outside the grammar.
let private selfHostedAddressFaults (doc: JsonElement) : string list = [
    for n in placedModels doc do
        match prop "address" n, prop "addressSetting" n with
        | Some address, None when address.ValueKind = JsonValueKind.String ->
            if not (addressRefusals (address.GetString())).IsEmpty then
                idOf n
        | None, Some setting when setting.ValueKind = JsonValueKind.String ->
            if not (settingName.IsMatch(setting.GetString())) then
                idOf n
        | _ -> idOf n
]

/// §P4.132, as the id of each placed declaration whose `model` is absent or a name the provider refuses.
let private selfHostedNameFaults (doc: JsonElement) : string list = [
    for n in placedModels doc do
        match prop "model" n with
        | Some model when
            model.ValueKind = JsonValueKind.String
            && (modelRefusals (model.GetString())).IsEmpty
            ->
            ()
        | _ -> idOf n
]

/// §P4.133, as the id of each placed declaration whose `weights` is absent or not a digest. A digest is written as a
/// signed start's fingerprint is, `sha256:` and 64 lowercase hexadecimal digits.
let private selfHostedWeightsFaults (doc: JsonElement) : string list = [
    for n in placedModels doc do
        match str "weights" n with
        | Some weights when fingerprint.IsMatch weights -> ()
        | _ -> idOf n
]

/// §P4.134, as the id of each placed declaration whose `keySecret` the provider refuses as blank, or whose `abilities`
/// is not a list naming at least one ability and none twice.
let private selfHostedMalformedFaults (doc: JsonElement) : string list = [
    for n in placedModels doc do
        let blankKey =
            match prop "keySecret" n with
            | Some key when key.ValueKind = JsonValueKind.String ->
                let settings = {
                    SelfHostedProvider.SelfHostedSettings.create "https://models.example.test" "probe" with
                        KeySecret = Some(key.GetString())
                }

                match SelfHostedProvider.SelfHostedSettings.validate settings with
                | Error errors -> List.contains SelfHostedProvider.SelfHostedSettingError.KeySecretBlank errors
                | Ok _ -> false
            | Some _ -> true
            | None -> false

        let badAbilities =
            match prop "abilities" n with
            | None -> false
            | Some a when a.ValueKind <> JsonValueKind.Array -> true
            | Some _ ->
                let names, allStrings = stringElements "abilities" n
                names.IsEmpty || not allStrings || List.distinct names <> names

        if blankKey || badAbilities then
            idOf n
]

/// §P4.135, as the id of each model-provider selection declaring no self-hosted model in a composition that places
/// exactly one declaration.
let private selfHostedBesideFaults (doc: JsonElement) : string list =
    match placedModels doc with
    | [ _ ] ->
        providerSelections doc
        |> List.filter (elements "children" >> List.exists (isKind "selfHostedModel") >> not)
        |> List.map idOf
    | _ -> []

/// §P4.136, as the id of each model-provider selection that declares a self-hosted model and carries a funding.
let private selfHostedFundedFaults (doc: JsonElement) : string list =
    providerSelections doc
    |> List.filter (fun s ->
        let children = elements "children" s

        List.exists (isKind "selfHostedModel") children
        && List.exists (isKind "aiFunding") children)
    |> List.map idOf

/// §P2.37, as the id of each declaration naming an ability outside the vocabulary.
let private selfHostedTokenFaults (p: Profile) (doc: JsonElement) : string list =
    let registered =
        tokensOf p "selfHostedModel.abilities" |> Option.bind (prop "tokens") |> strings

    nodesOfKind "selfHostedModel" doc
    |> List.filter (
        stringElements "abilities"
        >> fst
        >> List.exists (fun a -> not (List.contains a registered))
    )
    |> List.map idOf

/// §P4.137, as the id of each placed declaration whose address setting gives a start under `environment` no address
/// the provider admits: unset, blank, or refused.
let private selfHostedStartFaults (doc: JsonElement) (environment: Map<string, string>) : string list = [
    for n in placedModels doc do
        match str "addressSetting" n with
        | Some setting ->
            match environment.TryFind setting with
            | Some value when (addressRefusals value).IsEmpty -> ()
            | _ -> idOf n
        | None -> ()
]

/// Each composition rule of the kind, by its class, as the faults a composition commits against it. A misplaced
/// declaration is §P4.129's alone, so no other rule reads one.
let private selfHostedFaults (doc: JsonElement) : (string * string list) list =
    List.zip selfHostedRules [
        selfHostedMisplacedFaults doc
        selfHostedDuplicateFaults doc
        selfHostedAddressFaults doc
        selfHostedNameFaults doc
        selfHostedWeightsFaults doc
        selfHostedMalformedFaults doc
        selfHostedBesideFaults doc
        selfHostedFundedFaults doc
    ]

/// §P4.129 to §P4.137 and §P2.37, executed over every vector with `read` supplying each composition. A vector refused
/// under one must fail it and no other, a vector refused at start must be valid as a composition and refused by the
/// start its environment gives, every other vector must pass all of them and start, an accepted vector must declare a
/// fixed address stating every member and another its address by a setting, every class must be refused by a vector,
/// and the registry must list each class.
let selfHostedModelFindings (p: Profile) (read: string -> JsonElement) : string list = [
    let judged = "token-unregistered" :: selfHostedRules
    let mutable whole = 0
    let mutable fromSetting = 0
    let refused = Collections.Generic.HashSet<string>()

    for e in vectorEntries p do
        let id = str "id" e |> Option.defaultValue "?"
        let doc = read (str "file" e |> Option.defaultValue "")
        let nodes = nodesOfKind "selfHostedModel" doc
        let environment = vectorEnvironment e

        let failed =
            ("token-unregistered", selfHostedTokenFaults p doc) :: selfHostedFaults doc
            |> List.filter (snd >> List.isEmpty >> not)
            |> List.map fst

        let startFaults =
            environment |> Option.map (selfHostedStartFaults doc) |> Option.defaultValue []

        match str "reject" e with
        | Some rule when rule = selfHostedStartRule ->
            refused.Add rule |> ignore

            if not failed.IsEmpty then
                sprintf "%s: the start is what refuses it, and the composition already fails %A" id failed

            if str "detect" e <> Some "runtime" then
                sprintf "%s: §P4.137 is answered by a start, so it is detected at the runtime layer" id

            match environment with
            | None -> sprintf "%s: refused by a start and states no environment to start under" id
            | Some _ when startFaults.IsEmpty -> sprintf "%s: refused as %s, and its start gives an address" id rule
            | Some _ -> ()
        | Some rule when
            List.contains rule selfHostedRules
            || rule = "token-unregistered" && not nodes.IsEmpty
            ->
            refused.Add rule |> ignore

            if nodes.IsEmpty then
                sprintf "%s: refused as %s, and it declares no self-hosted model" id rule
            elif not (List.contains rule failed) then
                sprintf "%s: refused as %s, and its declaration meets that rule" id rule

            for other in failed |> List.filter ((<>) rule) do
                sprintf "%s: refused as %s, and its declaration also fails %s" id rule other
        | _ ->
            for rule in failed do
                sprintf "%s: its declaration is refused as %s, and the vector does not say so" id rule

            let accepted = str "kind" e = Some "round-trip" || str "kind" e = Some "accept"
            let named = nodes |> List.exists (prop "addressSetting" >> Option.isSome)

            match environment with
            | Some _ when not startFaults.IsEmpty ->
                sprintf "%s: its environment gives %A no address a host admits" id startFaults
            | None when accepted && named ->
                sprintf "%s: a declaration names its address setting and the vector states no environment" id
            | _ -> ()

            if accepted && failed.IsEmpty && startFaults.IsEmpty then
                if
                    nodes
                    |> List.exists (fun n ->
                        [ "address"; "model"; "weights"; "keySecret"; "abilities" ]
                        |> List.forall (fun m -> (prop m n).IsSome))
                then
                    whole <- whole + 1

                if named then
                    fromSetting <- fromSetting + 1

    let registered = strings (prop "refusalClasses" p.Registry)

    for rule in judged @ [ selfHostedStartRule ] do
        if not (refused.Contains rule) then
            sprintf "no self-hosted-model vector is refused as %s, so that rule went untested" rule

    for rule in selfHostedRules @ [ selfHostedStartRule ] do
        if not (List.contains rule registered) then
            sprintf "the registry does not list %s, which the document refuses a self-hosted model under" rule

    if whole = 0 then
        "no accepted vector declares a self-hosted model at a fixed address stating every member, so §P3.29 went untested"

    if fromSetting = 0 then
        "no accepted vector names its address setting, so §P3.29's second form went untested"
]

/// The ability record a declaration's `abilities` reduces to through the binding: each field the binding maps a named
/// ability to is on, and every other field off.
let private reduceAbilities (binding: JsonElement) (n: JsonElement) : SelfHostedProvider.SelfHostedAbilities =
    let named = stringElements "abilities" n |> fst |> Set.ofList

    let on =
        binding
        |> prop "selfHostedModel"
        |> Option.bind (prop "members")
        |> Option.bind (prop "abilities")
        |> Option.bind (prop "tokens")
        |> members
        |> List.filter (fun (token, _) -> named.Contains token)
        |> List.map (fun (_, field) -> field.GetString())
        |> Set.ofList

    let t = typeof<SelfHostedProvider.SelfHostedAbilities>

    FSharpValue.MakeRecord(t, [| for f in FSharpType.GetRecordFields t -> box (on.Contains f.Name) |])
    :?> SelfHostedProvider.SelfHostedAbilities

/// What a placed declaration reduces to on forge (§P3.29): the provider's settings, its address read from `environment`
/// when the declaration names its setting.
let reduceSelfHostedModel
    (binding: JsonElement)
    (environment: Map<string, string>)
    (n: JsonElement)
    : SelfHostedProvider.SelfHostedSettings =
    let address =
        match str "address" n, str "addressSetting" n with
        | Some address, _ -> address
        | None, Some setting -> environment.TryFind setting |> Option.defaultValue ""
        | None, None -> ""

    {
        SelfHostedProvider.SelfHostedSettings.create address (str "model" n |> Option.defaultValue "") with
            KeySecret = str "keySecret" n
            Abilities = reduceAbilities binding n
    }

/// The binding of the kind against the registry and forge: every registered member is bound or named unbound with a
/// reason; each bound member names a field of the settings forge builds; each ability token reduces to a boolean field of
/// the ability record and every such field is a token, the absent member naming the record's empty value; the check and
/// the refusals resolve, every refusal case maps to a class of the kind and every class a start or the settings answer
/// is one; and the compose steps resolve and are the ones §P3.29 names.
let selfHostedBindingFindings (p: Profile) : string list = [
    let b = p.Binding |> prop "selfHostedModel"
    let bound = b |> Option.bind (prop "members") |> members

    yield!
        both
            "selfHostedModel members"
            ("the registry",
             p.Registry
             |> prop "nodeKinds"
             |> Option.bind (prop "selfHostedModel")
             |> Option.bind (prop "members")
             |> memberNames)
            ("the surface binding", bound |> List.map fst)

    let assembly (e: JsonElement) =
        str "assembly" e |> Option.defaultValue "?"

    let typeName (e: JsonElement) = str "type" e |> Option.defaultValue "?"

    for name, target in bound do
        let path = "selfHostedModel." + name

        if (str "reducesTo" target |> Option.defaultValue "").Trim() = "" then
            sprintf "%s: the binding states nothing it reduces to" path

        match str "unbound" target, prop "tokens" target with
        | Some reason, _ when reason.Trim() <> "" -> ()
        | Some _, _ -> sprintf "%s: named unbound with no reason" path
        | None, None -> yield! resolveTarget path target
        | None, Some tokens ->
            let pairs = Some tokens |> members |> List.map (fun (k, v) -> k, v.GetString())

            yield!
                both
                    path
                    ("the registry", tokensOf p "selfHostedModel.abilities" |> Option.bind (prop "tokens") |> strings)
                    ("the surface binding", pairs |> List.map fst)

            match resolveType (assembly target) (typeName target) with
            | Error msg -> sprintf "%s: %s" path msg
            | Ok t when not (FSharpType.IsRecord t) -> sprintf "%s: %s is not a record" path t.FullName
            | Ok t ->
                let flags =
                    FSharpType.GetRecordFields t
                    |> Array.filter (fun f -> f.PropertyType = typeof<bool>)
                    |> Array.map _.Name
                    |> List.ofArray

                if flags.Length <> (FSharpType.GetRecordFields t).Length then
                    sprintf "%s: %s holds a field that is not a stated ability" path t.Name

                yield! both (path + " values") (t.Name, flags) ("the surface binding", pairs |> List.map snd)

                match str "absent" target with
                | None -> sprintf "%s: the binding names no value an absent member reduces to" path
                | Some absent ->
                    match resolveType (assembly target) (typeName target + "Module") with
                    | Error msg -> sprintf "%s.absent: %s" path msg
                    | Ok m when Array.isEmpty (m.GetMember absent) ->
                        sprintf "%s.absent: %s has no %s" path m.Name absent
                    | Ok _ -> ()

    match b |> Option.bind (prop "validate") with
    | None -> "selfHostedModel.validate: the binding names no check the settings are held to"
    | Some check -> yield! resolveTarget "selfHostedModel.validate" check

    match b |> Option.bind (prop "refusals") with
    | None -> "selfHostedModel.refusals: the binding names no refusal a start names"
    | Some refusals ->
        let cases =
            prop "cases" refusals |> members |> List.map (fun (k, v) -> k, v.GetString())

        match resolveType (assembly refusals) (typeName refusals) with
        | Error msg -> sprintf "selfHostedModel.refusals: %s" msg
        | Ok t when not (FSharpType.IsUnion t) -> sprintf "selfHostedModel.refusals: %s is not a union" t.FullName
        | Ok t ->
            yield!
                both
                    "selfHostedModel.refusals"
                    (t.Name, FSharpType.GetUnionCases t |> Array.map _.Name |> List.ofArray)
                    ("the surface binding", cases |> List.map fst)

        for case, rule in cases do
            if not (List.contains rule (selfHostedRules @ [ selfHostedStartRule ])) then
                sprintf "selfHostedModel.refusals: %s maps to %s, which is no class of the kind" case rule

        for rule in
            [
                "self-hosted-model-address-invalid"
                "self-hosted-model-name-invalid"
                "self-hosted-model-malformed"
                selfHostedStartRule
            ] do
            if not (cases |> List.exists (snd >> (=) rule)) then
                sprintf "selfHostedModel.refusals: no refusal of the provider is refused as %s" rule

        match str "describe" refusals with
        | None -> "selfHostedModel.refusals: the binding names no description of a refusal"
        | Some describe ->
            match resolveType (assembly refusals) describe with
            | Error msg -> sprintf "selfHostedModel.refusals: %s" msg
            | Ok m when isNull (m.GetMethod "describe") -> sprintf "selfHostedModel.refusals: %s has no describe" m.Name
            | Ok _ -> ()

    let steps = b |> Option.bind (prop "compose")

    let stepList =
        match steps with
        | Some s when s.ValueKind = JsonValueKind.Array -> List.ofSeq (s.EnumerateArray())
        | _ -> []

    if stepList.IsEmpty then
        "selfHostedModel: the surface binding names no compose step"

    for step in stepList do
        yield! resolveTarget "selfHostedModel compose step" step

    yield! composeStepFindings p "selfHostedModel" "§P3.29" steps
]

/// The kinds of the demands a composition selects (§P9.1, §P9.3): each `demands` entry one of whose selectors it
/// selects.
let private selectedDemands (data: JsonElement) (doc: JsonElement) : string list =
    entries "demands" data
    |> List.filter (fun d -> strings (prop "when" d) |> List.exists (selects doc))
    |> List.choose (str "kind")

/// The selector against the declaration, in both directions: the self-hosted vector demands every demand its vendor
/// twin demands but the inference service, and selects every selector but `slot:aiProvider`; the same composition with
/// its declaration removed, the vendor twin, and a vector placing a vendor selection beside a declaration each demand
/// the inference service; and a contract resolved for the self-hosted vector declares its address setting.
let selfHostedEnvironmentFindings (p: Profile) (data: JsonElement) (read: string -> JsonElement) : string list = [
    let vector name =
        read ("profile-server-app-host/" + name + ".json")

    let own = vector "environment-self-hosted-model"
    let every = vector "environment-every-demand"

    let withoutDeclaration =
        JsonDocument
            .Parse(Regex.Replace(own.GetRawText(), "\\{\"kind\":\"selfHostedModel\".*?\"children\":\\[\\]\\}", ""))
            .RootElement

    if (nodesOfKind "selfHostedModel" own).IsEmpty then
        "environment-self-hosted-model declares no self-hosted model"

    if not (nodesOfKind "selfHostedModel" withoutDeclaration).IsEmpty then
        "environment-self-hosted-model's declaration could not be removed"

    let selectors =
        entries "demands" data
        |> List.collect (fun d -> strings (prop "when" d))
        |> List.distinct

    for selector in selectors do
        match selector = "slot:aiProvider", selects own selector with
        | true, true ->
            "environment-self-hosted-model selects slot:aiProvider, so it reads as demanding an outside inference service"
        | false, false ->
            sprintf "environment-self-hosted-model does not select %s, which its vendor twin selects" selector
        | _ -> ()

    if List.contains "inferenceService" (selectedDemands data own) then
        "environment-self-hosted-model demands an inference service"

    let expected = selectedDemands data every |> List.filter ((<>) "inferenceService")

    if selectedDemands data own <> expected then
        sprintf
            "environment-self-hosted-model demands %A, its vendor twin less the inference service %A"
            (selectedDemands data own)
            expected

    for what, doc in
        [
            "environment-every-demand", every
            "environment-self-hosted-model with its declaration removed", withoutDeclaration
            "reject-self-hosted-model-beside-provider", vector "reject-self-hosted-model-beside-provider"
        ] do
        if not (List.contains "inferenceService" (selectedDemands data doc)) then
            sprintf "%s composes a provider a third party runs and demands no inference service" what

    let named =
        entries "settings" data
        |> List.filter (fun s -> str "namedBy" s = Some "selfHostedModel.addressSetting")

    match named with
    | [ setting ] when (prop "secret" setting).IsNone && (prop "required" setting).IsNone -> ()
    | _ -> "the data declares no required, non-secret setting a self-hosted model's addressSetting names"

    if
        nodesOfKind "selfHostedModel" own
        |> List.forall (prop "addressSetting" >> Option.isNone)
    then
        "environment-self-hosted-model names no address setting, so a contract for it declares none"
]

let tests =
    testList "Composition profile — spec/ against its renderings and forge's surface" [
        test "the fixtures hold their recorded digests and the profile version agrees everywhere" {
            expectNone (fixtureFindings (load ()))
        }

        test "the document's tables and the registry say the same things" { expectNone (documentFindings (load ())) }

        test "§P9's tables and the environment profile's data say the same things" {
            let p = load ()
            expectNone (environmentDocumentFindings p (environmentData p))
        }

        test "the environment profile states every key the host reads, and no other, as the registry declares it" {
            expectNone (environmentSettingFindings (environmentData (load ())) (hostKeys ()))
        }

        test "every rule in the environment profile is one the host enforces at start" {
            expectNone (environmentRuleFindings (environmentData (load ())) (hostKeys ()) hostRefuses)
        }

        test "every check in the environment profile names flags the host declares" {
            expectNone (environmentCheckFindings (environmentData (load ())) (declaredFlags ()))
        }

        test "every selector in the environment profile is selected by the every-demand vector and by no other" {
            let p = load ()
            expectNone (environmentSelectorFindings p (environmentData p))
        }

        test "every setting the environment profile judges by a check is a key the host judges where it runs" {
            expectNone (environmentPostureFindings (environmentData (load ())) ConfigKeys.judgedByPosture)
        }

        test "every condition requiring a setting in the environment profile is one the host enforces, and no other" {
            expectNone (environmentConditionFindings (environmentData (load ())) (hostKeys ()) hostStartAnswers)
        }

        test "the shared lock's backend demands a cache, carried by the settings that reach it" {
            expectNone (environmentDemandConditionFindings (environmentData (load ())))
        }

        test "the settings a composition names are §P9.5's, each a string member of a registered node kind" {
            let p = load ()
            expectNone (environmentNamedFindings p (environmentData p))
        }

        test "the grounding-certificate signing key is judged as the environment profile's rule states" {
            expectNone (signingKeyFindings signerVerdict)
        }

        test "the fact tier registers the signer guard once, and it judges the host it composes" {
            let multiInstance = {
                ServerConfig.defaults with
                    MultiInstance = {
                        ServerConfig.defaults.MultiInstance with
                            ReplicaCount = 2
                    }
            }

            match
                composedGuards "grounding-certificate-signer" (ServerApp.empty |> ServerApp.withConfig multiInstance)
            with
            | [ guard ] ->
                match guard.Validate() |> Async.RunSynchronously with
                | ConfigValidation.ValidationResult.Error message ->
                    Expect.stringContains message "ReplicaCount = 2" "names why the host is not a local loopback run"
                | other -> failtestf "a two-replica host that signs with the key unset answered %A" other
            | guards -> failtestf "expected one grounding-certificate-signer guard, found %d" guards.Length
        }

        test "a tolerance trigger's derived figure names what its table declares, above its level, summing what adds" {
            let p = load ()
            expectNone (toleranceFigureFindings p (readVector p))
        }

        test "the setting grammars admit every accepted vector and refuse every knob-value-unregistered one" {
            expectNone (grammarFindings (load ()))
        }

        test "the content a vector declares is the bytes it carries, except where §P4.81 refuses it" {
            expectNone (contentFindings (load ()) readContent)
        }

        test "a principal names one user, and a start refuses a setting that gives it none" {
            let p = load ()
            expectNone (principalFindings p (readVector p))
        }

        test "a narrative's template is its own unit's, resolves, and expands to a well-formed narrative" {
            let p = load ()
            expectNone (narrativeTemplateFindings p (readVector p))
        }

        test "a digest is well formed and names only sections its narrative declares" {
            let p = load ()
            expectNone (digestFindings p (readVector p))
        }

        test "a stored page is well formed, stands over a fact tier and starts only with its signing key supplied" {
            let p = load ()
            expectNone (storedPageFindings p (readVector p))
        }

        test "a knowledge collection stands over the knowledge base, is well formed and declares one upload container" {
            let p = load ()
            expectNone (knowledgeCollectionFindings p (readVector p))
        }

        test "a narrative reads only declared knowledge that its readers may see" {
            let p = load ()
            expectNone (narrativeKnowledgeFindings p (readVector p))
        }

        test "a narrative's page is selected by a capture it has, beside an address in the grammar" {
            let p = load ()
            expectNone (narrativeAddressFindings p (readVector p))
        }

        test "a narrative's pages reduce to the capture each form selects by, and the single-page form as before" {
            let p = load ()

            let reduce vector =
                reduceNarrativePages p.Binding (readVector p (sprintf "profile-server-app-host/%s.json" vector))

            Expect.equal
                (reduce "grounded-narrative-pages")
                [
                    "daily-insights", "insights-latest", None
                    "daily-insights", "insights-day", Some(ToolUp.PublicRendering.NarrativeCapture.ByAddress "date")
                    "daily-insights", "insights-permalink", Some(ToolUp.PublicRendering.NarrativeCapture.ById "id")
                    "board-briefing", "board", None
                ]
                "a latest page serves the run's newest narrative, a dated one selects by address, a permalink by stored id"

            Expect.equal
                (reduce "grounded-narrative-addressed")
                [
                    "daily-insights", "reports", Some(ToolUp.PublicRendering.NarrativeCapture.ByAddress "date")
                ]
                "a narrative in the single-page form reduces as its page and pageCapture did before the set"
        }

        test "an answer gate names a registered mode, over model inference, and verifies only over a fact tier" {
            let p = load ()
            expectNone (answerGateFindings p (readVector p))
        }
        test
            "a modelled-facts node names a registered backend, and gives its tools over model inference and a fact tier" {
            let p = load ()
            expectNone (modelledFactsFindings p (readVector p))
        }

        test "a signer of grounding certificates is selected over a fact tier, once" {
            let p = load ()
            expectNone (artefactSignerFindings p (readVector p))
        }

        test
            "a signed start names its profile and level from their vocabularies, and trusts one or two keys by fingerprint" {
            let p = load ()
            expectNone (signedStartFindings p (readVector p))
        }

        test "a schedule's zone is one the time-zone database names, standing beside a schedule" {
            let p = load ()
            expectNone (scheduleZoneFindings p (readVector p))
        }

        test
            "a subscription names its recipients or a publication's audience, and tells only an audience's failures apart" {
            let p = load ()
            expectNone (audienceFindings p (readVector p))
        }

        test "a subscription names only a page its producer's narrative serves as its latest or by permalink" {
            let p = load ()
            expectNone (subscriptionPageFindings p (readVector p))
        }

        test "a forecast names a declared table's metric, a fitted one a declared calendar, and forge declares them all" {
            let p = load ()
            expectNone (forecastFindings p (readVector p))
        }

        test "a unit opened from anywhere is one the allowlist grants pages, in a well-formed list" {
            let p = load ()
            expectNone (navigationFindings p (readVector p))
        }

        test "a narrative learning loop stands beside a narrative, with a window and threshold a host can run" {
            let p = load ()
            expectNone (narrativeLearningFindings p (readVector p))
        }

        test "a delegated table is one a unit declares, in a list a host can hold" {
            let p = load ()
            expectNone (delegateFactsFindings p (readVector p))
        }

        test "a declared delegated table composes what the coded option composes, and an undeclared one is refused" {
            let p = load ()
            let accepted = readVector p "profile-server-app-host/delegate-facts.json"
            let declared = reduceDelegateFacts accepted
            Expect.equal declared [ "daily-trade" ] "the node reduces to the one table it lists"

            let viaDocument = factTierApp accepted declared
            let viaCode = factTierApp accepted [ "daily-trade" ]

            let undelegated =
                factTierApp accepted (reduceDelegateFacts (JsonDocument.Parse("{}").RootElement))

            Expect.equal viaDocument.FactTableBindings viaCode.FactTableBindings "the same tables are bound"

            Expect.equal
                viaDocument.FactTableBindings
                [
                    Grounding.BindFactTable("daily-trade", ToolUp.Facts.DelegateFact.Destination)
                ]
                "the delegated table, and not the default one, is bound to the delegate destination"

            Expect.equal
                (factTierRegistrations viaDocument)
                (factTierRegistrations viaCode)
                "the same store and writer are registered"

            Expect.contains
                (factTierRegistrations viaDocument)
                typeof<ToolUp.Facts.IDelegatedFactWalks>.FullName
                "the composed store is the delegated one"

            Expect.isEmpty undelegated.FactTableBindings "a composition with no node binds no table"

            Expect.isFalse
                (List.contains typeof<ToolUp.Facts.IDelegatedFactWalks>.FullName (factTierRegistrations undelegated))
                "and decorates nothing"

            let undeclaredBindings (app: ServerApp) =
                FactTablePreflight.defects (ServerApp.factTableComposition app)
                |> List.filter (fun d -> d.RuleCode = FactTablePreflight.UndeclaredBindingRule)
                |> List.map _.Message

            Expect.isEmpty (undeclaredBindings viaDocument) "every delegated table is declared"

            let refused =
                readVector p "profile-server-app-host/reject-delegate-facts-table-undeclared.json"

            match undeclaredBindings (factTierApp refused (reduceDelegateFacts refused)) with
            | [ message ] ->
                Expect.stringContains message "daily-cost" "the start is refused naming the undeclared table"
            | other -> failtestf "expected one undeclared-binding defect, got %A" other
        }

        test
            "a declassification routine names a registered operation once, says why, and is accepted by declared parties" {
            let p = load ()
            expectNone (declassificationRoutineFindings p (readVector p))
        }

        test "every registry member is in §P3.0's grammar, and every vector's members are held to it" {
            let p = load ()
            expectNone (memberGrammarFindings p (readVector p))
        }

        test "§P8's facet declaration is certified against the core's facet-family vectors" {
            expectNone (facetFindings (load ()))
        }

        test "the registry's root bases are its own, and no vocabulary-unresolved vector names one" {
            expectNone (baseFindings (load ()))
        }

        test "the registry and forge's composable surface agree, through the surface binding" {
            expectNone (surfaceFindings (load ()) (reflectedSurface ()))
        }

        test "each check goes red on a planted mismatch" {
            let p = load ()
            let surface = reflectedSurface ()

            let withBinding (edit: string -> string) =
                let path = Path.Combine(p.Dir, "surface-binding.json")

                {
                    p with
                        Binding = JsonDocument.Parse(edit (File.ReadAllText path)).RootElement
                }

            // One vector's composition, edited as text in each place `edits` names, through `check`; every edit
            // must land or the plant proves nothing.
            let vectorsWith (check: Profile -> (string -> JsonElement) -> string list) edits =
                check p (fun file ->
                    edits
                    |> List.filter (fun (vector: string, _, _) -> file.EndsWith("/" + vector + ".json"))
                    |> List.fold
                        (fun (text: string) (vector, from: string, into: string) ->
                            Expect.stringContains text from (sprintf "the plant must land in %s" vector)
                            text.Replace(from, into))
                        ((readVector p file).GetRawText())
                    |> fun text -> JsonDocument.Parse(text).RootElement)

            let vectorWith check (vector: string) edits =
                vectorsWith check [ for from, into in edits -> vector, from, into ]

            let edited check vector (from: string) (into: string) = vectorWith check vector [ from, into ]
            let principalWith = edited principalFindings
            let digestWith = edited digestFindings
            let storedPageWith = edited storedPageFindings
            let collectionWith = edited knowledgeCollectionFindings
            let templateWith = edited narrativeTemplateFindings
            let knowledgeWith = vectorWith narrativeKnowledgeFindings
            let addressWith = vectorWith narrativeAddressFindings
            let gateWith = edited answerGateFindings
            let modelledWith = edited modelledFactsFindings
            let signerWith = edited artefactSignerFindings
            let startWith = edited signedStartFindings
            let zoneWith = edited scheduleZoneFindings
            let addresseeWith = edited audienceFindings
            let subscriptionPageWith = edited subscriptionPageFindings
            let forecastWith = edited forecastFindings
            let navigationWith = edited navigationFindings
            let learningWith = edited narrativeLearningFindings
            let delegateWith = edited delegateFactsFindings
            let routineWith = edited declassificationRoutineFindings
            let grammarWith = edited memberGrammarFindings

            // The registry, edited as text; every edit must land or the plant proves nothing.
            let registryWith (from: string) (into: string) =
                let text = p.Registry.GetRawText()
                Expect.stringContains text from "the plant must land in the registry"

                {
                    p with
                        Registry = JsonDocument.Parse(text.Replace(from, into)).RootElement
                }

            // One vector's environment, edited as the manifest's text, through the rules a start answers.
            let environmentWith check (from: string) (into: string) =
                let manifest =
                    File.ReadAllText(Path.Combine(p.Dir, "fixtures", "manifest.json")).Replace("\r\n", "\n")

                Expect.stringContains manifest from "the plant must land in the manifest"

                check
                    {
                        p with
                            Manifest = JsonDocument.Parse(manifest.Replace(from, into)).RootElement
                    }
                    (readVector p)

            let environment = environmentData p

            let knowledgeVector = "grounded-narrative-knowledge"

            let dailyInsights =
                "{\"kind\":\"groundedNarrative\",\"displayName\":\"Daily insights\""

            let planted = [
                // the member grammar: a member put back to prose, a form only one rendering knows, a fault refused
                // under another class, and a vector outside the grammar or no longer exhibiting a fault.
                "a member's type put back to prose",
                memberGrammarFindings
                    (registryWith
                        "\"type\": { \"array\": { \"shape\": \"clientShell.home\" }, \"nonEmpty\": true }"
                        "\"type\": \"array of home entry objects\"")
                    (readVector p)
                "a member's presence put back to prose",
                memberGrammarFindings
                    (registryWith
                        "{ \"name\": \"fastPath\", \"type\": \"booleanString\", \"presence\": \"required\" }"
                        "{ \"name\": \"fastPath\", \"type\": \"booleanString\", \"presence\": \"required; a boolean\" }")
                    (readVector p)
                "a form the registry's memberGrammar lists and this check does not",
                memberGrammarFormFindings (registryWith "\"map\": \"{ map: type" "\"plantedMap\": \"{ map: type")
                "a form the document's §P3.0 lists and this check does not",
                memberGrammarFormFindings {
                    p with
                        Document = p.Document.Replace("| `map` | `{ \"map\"", "| `plantedMap` | `{ \"map\"")
                }
                "a refusedAs naming no registered class",
                memberGrammarFormFindings (
                    registryWith "\"refusedAs\": \"home-entry-malformed\"" "\"refusedAs\": \"planted-class\""
                )
                "a presence deferring to a rule the document does not have",
                memberGrammarFormFindings (registryWith "\"rule\": \"P4.107\"" "\"rule\": \"P4.999\"")
                "a shape no member holds",
                memberGrammarFormFindings (registryWith "\"standingSubscription.parameters\": [" "\"plantedShape\": [")
                "a kind's faults refused under another class than its vectors say",
                memberGrammarFindings
                    (registryWith "\"refusedAs\": \"ai-funding-malformed\"" "\"refusedAs\": \"theme-malformed\"")
                    (readVector p)
                "an accepted window written as a word",
                grammarWith "narrative-learning" "\"window\":\"8\"" "\"window\":\"eight\""
                "an unknown member in a round-trip vector",
                grammarWith "narrative-learning" "\"threshold\":\"4\"" "\"threshold\":\"4\",\"planted\":\"4\""
                "the wrong-scalar vectors' values brought back within their types",
                vectorsWith memberGrammarFindings [
                    "reject-narrative-learning-window-not-count", "\"window\":\"eight\"", "\"window\":\"8\""
                    "reject-delegate-facts-element-malformed", "\"daily-margin\",{", "{"
                ]
                // a forecasts vector refused, or accepted, for the wrong reason.
                "an accepted forecast of a metric no declared table carries",
                forecastWith "forecasts" "\"metrics\":[\"units\"]" "\"metrics\":[\"footfall\"]"
                "the accepted forecasts' calendar dropped",
                forecastWith
                    "forecasts"
                    ",\"calendar\":{\"period\":\"isoWeek\",\"cycleLength\":\"52\",\"dataset\":\"retail-weeks\"}"
                    ""
                "an accepted forecast named twice",
                forecastWith "forecasts" "\"name\":\"revenue-events\"" "\"name\":\"units-trend\""
                "an accepted seasonal forecast whose history is no larger than its design",
                forecastWith "forecasts" "\"minimumHistory\":\"104\"" "\"minimumHistory\":\"40\""
                "an accepted forecast whose label forge refuses",
                forecastWith "forecasts" "\"label\":\"Forecast\"" "\"label\":\"Forecast 2\""
                "an accepted currency format with no code", forecastWith "forecasts" ",\"code\":\"GBP\"" ""
                "an accepted forecast method the profile does not register",
                forecastWith "forecasts" "\"linearTrend\"" "\"modelLine\""
                "an accepted forecast kept as facts written false",
                forecastWith "forecasts" "\"keepAsFacts\":\"true\"" "\"keepAsFacts\":\"false\""
                "the accepted forecasts without a fact tier",
                forecastWith "forecasts" "\"EnabledFactStore\"" "\"NoFactStore\""
                "the accepted forecasts' event the calendar has no column for",
                forecastWith
                    "forecasts"
                    "{\"name\":\"holiday\",\"type\":\"integer\"}"
                    "{\"name\":\"bank\",\"type\":\"integer\"}"
                "the metric-undeclared vector's metric declared",
                forecastWith "reject-forecast-metric-undeclared" "\"footfall\"" "\"revenue\""
                "the calendar-unresolved vector given a calendar",
                forecastWith
                    "reject-forecast-calendar-unresolved"
                    "\"id\":\"forecasts\""
                    "\"calendar\":{\"period\":\"isoWeek\",\"cycleLength\":\"52\",\"dataset\":\"retail-weeks\"},\"id\":\"forecasts\""
                "the calendar-unresolved dataset vector's dataset made a calendar's",
                forecastWith "reject-forecast-calendar-unresolved-dataset" "\"name\":\"week\"" "\"name\":\"period\""
                "the duplicate vector's names made distinct",
                forecastWith
                    "reject-forecast-name-duplicate"
                    "\"name\":\"units-trend\",\"version\":\"2\""
                    "\"name\":\"units-weekly\",\"version\":\"2\""
                "the unknown-method vector given a registered method",
                forecastWith "reject-forecast-unknown-method" "\"modelLine\"" "\"linearTrend\""
                "a forecast class dropped from the registry",
                forecastFindings
                    {
                        p with
                            Registry =
                                JsonDocument
                                    .Parse(
                                        p.Registry
                                            .GetRawText()
                                            .Replace("\"forecast-name-duplicate\"", "\"planted-class\"")
                                    )
                                    .RootElement
                    }
                    (readVector p)
                // the forecasts node in the document and the registry, apart.
                "a forecasts node the registry does not carry",
                documentFindings {
                    p with
                        Document = p.Document.Replace("### §P3.23 `forecasts`", "### §P3.23 `plantedForecasts`")
                }
                "a declaration member the document's table does not carry",
                documentFindings {
                    p with
                        Document =
                            p.Document.Replace(
                                "| `intervalLevel` | decimal string | OPTIONAL, strictly between 0 and 1; absent for `linearTrend` and when the forecast states no interval (§P4.109) |\n",
                                ""
                            )
                }
                "a rounding object written out of the registry's order",
                documentFindings {
                    p with
                        Document = p.Document.Replace("`{ \"places\", \"mode\" }`", "`{ \"mode\", \"places\" }`")
                }
                "a fitted method the document says reads no calendar",
                documentFindings {
                    p with
                        Document =
                            p.Document.Replace(
                                "It may state a prediction interval. | yes |",
                                "It may state a prediction interval. | no |"
                            )
                }
                // a forecasts member, object, token or step reduces to nothing forge has.
                "a declaration member bound to no field",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"intervalLevel\": \"IntervalLevel\"", "\"intervalLevel\": \"PlantedLevel\"")))
                    surface
                "a forecast method's case nobody registered or declined",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"ModelLine\": \"Never declared", "\"PlantedLine\": \"Never declared")))
                    surface
                "a forecast token slot the registry does not have",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace(
                            "\"slot\": \"forecasts.declarations.errorMeasure\"",
                            "\"slot\": \"forecasts.declarations.plantedMeasure\""
                        )))
                    surface
                "a forecasts builder that is not there",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"declareWithCalendar\"", "\"plantedDeclare\"")))
                    surface
                "a modelled-facts tools builder that is not there",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"member\": \"withModelledFactTools\"", "\"member\": \"withPlantedTools\"")))
                    surface
                "a modelled-facts backend bound to a builder that is not there",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace(
                            "\"member\": \"withPostgresModelledFactStoreSignIn\"",
                            "\"member\": \"withPlantedModelledFactStore\""
                        )))
                    surface
                "a modelled-facts backend token the registry does not carry",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"postgres\": { \"assembly\"", "\"sqlite\": { \"assembly\"")))
                    surface
                "a modelled-facts compose step brought by a later profile",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"since\": \"profile 8.7;", "\"since\": \"profile 99.0;")))
                    surface
                "a forecasts compose step brought by a later profile",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"since\": \"profile 7.18;", "\"since\": \"profile 99.0;")))
                    surface
                // a zone vector refused, or accepted, for the wrong reason.
                "an accepted subscription naming a zone the database does not",
                zoneWith "zoned-subscription" "\"Europe/London\"" "\"Europe/Londres\""
                "an accepted narrative naming its zone by a Windows display name",
                zoneWith "zoned-narrative" "\"Europe/London\"" "\"GMT Standard Time\""
                "the accepted pull's zone dropped, so no accepted pull names one",
                zoneWith "zoned-delivery" ",\"timeZone\":\"America/New_York\"" ""
                "the unknown-zone subscription vector given a known zone",
                zoneWith "reject-schedule-zone-unknown-subscription" "\"Europe/Londres\"" "\"Europe/London\""
                "the unknown-zone pull vector given a known zone",
                zoneWith "reject-schedule-zone-unknown-delivery" "\"America/Gotham\"" "\"America/Chicago\""
                "the unknown-zone narrative vector whose zone also stands beside no cadence",
                zoneWith "reject-schedule-zone-unknown-narrative" "\"cadence\":\"0 7 * * 1\"," ""
                "the zone-without-cadence vector's zone dropped",
                zoneWith "reject-narrative-zone-without-cadence" ",\"timeZone\":\"Europe/London\"" ""
                "the zone-unfit vector's watch turned into a pull",
                zoneWith "reject-delivery-zone-unfit" "\"mode\":\"watched\"" "\"mode\":\"scheduledPull\""
                "the zone class dropped from the registry",
                scheduleZoneFindings
                    {
                        p with
                            Registry =
                                JsonDocument
                                    .Parse(
                                        p.Registry
                                            .GetRawText()
                                            .Replace("\"schedule-zone-unknown\"", "\"planted-class\"")
                                    )
                                    .RootElement
                    }
                    (readVector p)
                // the zone member in the registry and not the document.
                "a subscription's zone the document's table does not carry",
                documentFindings {
                    p with
                        Document =
                            p.Document.Replace(
                                "| `timeZone` | string | OPTIONAL (7.16); absent when the schedule is read in UTC |\n",
                                ""
                            )
                }
                // a zone reduces to nothing forge has.
                "a subscription's zone bound to no member",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"TimeZone\"", "\"member\": \"PlantedZone\"")))
                    surface
                "a pull's zone bound to no member",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"timeZone\"", "\"member\": \"plantedZone\"")))
                    surface
                // a subscription's addressing refused, or accepted, for the wrong reason.
                "the accepted audience subscription addressed to a role no publication names",
                addresseeWith "audience-subscription" "\"audience\":\"board\"" "\"audience\":\"directors\""
                "the accepted audience subscription's operational recipient dropped, so none is declared",
                addresseeWith "audience-subscription" ",\"operationalRecipients\":[\"u-ops\"]" ""
                "an accepted subscription whose only recipient is blank",
                addresseeWith "standing-subscription" "\"recipients\":[\"u-reader\"]" "\"recipients\":[\" \"]"
                "the addressed-twice vector's recipients dropped",
                addresseeWith "reject-subscription-addressed-twice" "\"recipients\":[\"u-reader\"]," ""
                "the recipients-absent vector given an audience",
                addresseeWith
                    "reject-subscription-recipients-absent"
                    "\"principal\":\"reporter\","
                    "\"principal\":\"reporter\",\"audience\":\"board\","
                "the undeclared-audience vector's role published",
                addresseeWith
                    "reject-subscription-audience-undeclared"
                    "\"readers\":[\"board\"]"
                    "\"readers\":[\"board\",\"directors\"]"
                "the empty operational-recipients vector given one",
                addresseeWith
                    "reject-subscription-operational-recipients-unfit"
                    "\"operationalRecipients\":[]"
                    "\"operationalRecipients\":[\"u-ops\"]"
                "the operational-recipients-beside-recipients vector whose recipients are also empty",
                addresseeWith
                    "reject-subscription-operational-recipients-unfit-recipients"
                    "\"recipients\":[\"u-reader\"]"
                    "\"recipients\":[]"
                "the accepted setting-form subscription's setting given beside its list too",
                addresseeWith
                    "audience-subscription-operational-setting"
                    "\"operationalRecipientsSetting\""
                    "\"operationalRecipients\":[\"u-ops\"],\"operationalRecipientsSetting\""
                "the accepted setting-form subscription's setting given a name no environment can hold",
                addresseeWith
                    "audience-subscription-operational-setting"
                    "\"BOARD_BRIEF_OPERATORS\""
                    "\"board brief operators\""
                "the accepted setting-form subscription's setting unsupplied",
                audienceFindings
                    {
                        p with
                            Manifest =
                                JsonDocument
                                    .Parse(
                                        p.Manifest
                                            .GetRawText()
                                            .Replace(
                                                "\"BOARD_BRIEF_OPERATORS\": \"u-ops, u-ops-deputy\"",
                                                "\"BOARD_BRIEF_OPERATORS\": \" , \""
                                            )
                                    )
                                    .RootElement
                    }
                    (readVector p)
                "the twice vector's list dropped",
                addresseeWith
                    "reject-subscription-operational-recipients-twice"
                    "\"operationalRecipients\":[\"u-ops\"],"
                    ""
                "the setting-beside-recipients vector given an audience in place of its recipients",
                addresseeWith
                    "reject-subscription-operational-recipients-unfit-setting"
                    "\"recipients\":[\"u-reader\"]"
                    "\"audience\":\"board\""
                "the accepted permalink subscription's page moved to the dated page",
                subscriptionPageWith
                    "subscription-page"
                    "\"page\":\"insights-permalink\",\"id\":\"daily-insights-mail\""
                    "\"page\":\"insights-day\",\"id\":\"daily-insights-mail\""
                "the accepted latest subscription's page moved to another narrative's",
                subscriptionPageWith
                    "subscription-page"
                    "\"page\":\"insights-latest\",\"id\":\"daily-insights-evening\""
                    "\"page\":\"board\",\"id\":\"daily-insights-evening\""
                "the undeclared-page vector's page moved to the permalink page",
                subscriptionPageWith
                    "reject-subscription-page-undeclared"
                    "\"page\":\"board\",\"id\":\"daily-insights-mail\""
                    "\"page\":\"insights-permalink\",\"id\":\"daily-insights-mail\""
                "the dated-page vector's page moved to the latest page",
                subscriptionPageWith
                    "reject-subscription-page-undeclared-dated"
                    "\"page\":\"insights-day\",\"id\":\"daily-insights-mail\""
                    "\"page\":\"insights-latest\",\"id\":\"daily-insights-mail\""
                "the page class dropped from the registry",
                subscriptionPageFindings
                    {
                        p with
                            Registry =
                                JsonDocument
                                    .Parse(
                                        p.Registry
                                            .GetRawText()
                                            .Replace("\"subscription-page-undeclared\"", "\"planted-class\"")
                                    )
                                    .RootElement
                    }
                    (readVector p)
                "an addressing class dropped from the registry",
                audienceFindings
                    {
                        p with
                            Registry =
                                JsonDocument
                                    .Parse(
                                        p.Registry
                                            .GetRawText()
                                            .Replace("\"subscription-audience-undeclared\"", "\"planted-class\"")
                                    )
                                    .RootElement
                    }
                    (readVector p)
                // the audience member in the registry and not the document.
                "a subscription's audience the document's table does not carry",
                documentFindings {
                    p with
                        Document =
                            p.Document.Replace(
                                "| `audience` | string | OPTIONAL (7.17); absent when the subscription names its recipients |\n",
                                ""
                            )
                }
                // the addressing reduces to nothing forge has.
                "a subscription's audience bound to no member",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace(
                            "\"ToolUp.Reporting.StandingReportSubscription\",\n      \"member\": \"Audience\"",
                            "\"ToolUp.Reporting.StandingReportSubscription\",\n      \"member\": \"PlantedAudience\""
                        )))
                    surface
                "a subscription's operational recipients bound to no member",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"member\": \"OperationalRecipientUserIds\"", "\"member\": \"PlantedOperational\"")))
                    surface
                // an answer-gate vector refused, or accepted, for the wrong reason.
                "the accepted answer gate without model inference",
                gateWith "answer-gate" "\"layers\":[\"ai\"]" "\"layers\":[]"
                "the accepted answer gate without a fact tier",
                gateWith "answer-gate" "\"EnabledFactStore\"" "\"NoFactStore\""
                "an accepted answer gate in a mode the profile does not register",
                gateWith "answer-gate" "\"mode\":\"strict\"" "\"mode\":\"Strict\""
                "the accepted answer gate turned off, so no accepted gate verifies",
                gateWith "answer-gate" "\"mode\":\"strict\"" "\"mode\":\"off\""
                "the unknown-mode vector given a registered mode",
                gateWith "reject-answer-gate-unknown-mode" "\"mode\":\"enforce\"" "\"mode\":\"annotate\""
                "the without-ai vector given the rag layer",
                gateWith "reject-answer-gate-without-ai" "\"layers\":[]" "\"layers\":[\"rag\"]"
                "the without-tier vector's gate turned off",
                gateWith "reject-answer-gate-without-tier" "\"mode\":\"annotate\"" "\"mode\":\"off\""
                "the without-tier vector also without model inference",
                gateWith "reject-answer-gate-without-tier" "\"layers\":[\"ai\"]" "\"layers\":[]"
                "the accepted modelled-facts node without model inference",
                modelledWith "modelled-facts" "\"layers\":[\"ai\"]" "\"layers\":[]"
                "the accepted modelled-facts node without a fact tier",
                modelledWith "modelled-facts" "\"EnabledFactStore\"" "\"NoFactStore\""
                "an accepted modelled-facts node on a backend the profile does not register",
                modelledWith "modelled-facts" "\"backend\":\"postgres\"" "\"backend\":\"Postgres\""
                "the accepted modelled-facts node without its tools, so no accepted node gives them",
                modelledWith "modelled-facts" "\"assistantTools\":\"true\"" "\"assistantTools\":\"false\""
                "the unknown-backend vector given a registered backend",
                modelledWith "reject-modelled-facts-unknown-backend" "\"backend\":\"sqlite\"" "\"backend\":\"blob\""
                "the without-ai vector's node given the rag layer",
                modelledWith "reject-modelled-fact-tools-without-ai" "\"layers\":[]" "\"layers\":[\"rag\"]"
                "the without-tier vector's node keeping its store alone",
                modelledWith
                    "reject-modelled-fact-tools-without-tier"
                    "\"assistantTools\":\"true\""
                    "\"assistantTools\":\"false\""
                "the without-tier vector also without model inference",
                modelledWith "reject-modelled-fact-tools-without-tier" "\"layers\":[\"ai\"]" "\"layers\":[]"
                "a modelled-facts class dropped from the registry",
                modelledFactsFindings
                    (registryWith "\"modelled-fact-tools-without-tier\"" "\"planted-class\"")
                    (readVector p)
                "the accepted signer without a fact tier",
                signerWith "artefact-signer" "\"EnabledFactStore\"" "\"NoFactStore\""
                "the accepted signer selected twice",
                signerWith
                    "artefact-signer"
                    "\"id\":\"signer\",\"children\":[]}"
                    "\"id\":\"signer\",\"children\":[]},{\"kind\":\"companionSelection\",\"slot\":\"artefactSigner\",\"impl\":\"InProcess\",\"id\":\"signer-second\",\"children\":[]}"
                "the without-tier vector given a fact tier",
                signerWith "reject-artefact-signer-without-tier" "\"NoFactStore\"" "\"EnabledFactStore\""
                // a selection in a unit is containment's to refuse, and neither signer rule sees it.
                "the without-tier vector's signer moved into a unit",
                vectorWith artefactSignerFindings "reject-artefact-signer-without-tier" [
                    "{\"kind\":\"companionSelection\",\"slot\":\"artefactSigner\",\"impl\":\"InProcess\",\"id\":\"signer\",\"children\":[]},",
                    ""
                    "\"id\":\"trade\",\"children\":[]",
                    "\"id\":\"trade\",\"children\":[{\"kind\":\"companionSelection\",\"slot\":\"artefactSigner\",\"impl\":\"InProcess\",\"id\":\"signer\",\"children\":[]}]"
                ]
                "the duplicate vector's second signer dropped",
                signerWith
                    "reject-artefact-signer-duplicate"
                    ",{\"kind\":\"companionSelection\",\"slot\":\"artefactSigner\",\"impl\":\"AwsKms\",\"id\":\"signer-kms\",\"children\":[]}"
                    ""
                "the duplicate vector also without a fact tier",
                signerWith "reject-artefact-signer-duplicate" "\"EnabledFactStore\"" "\"NoFactStore\""
                "a signer class dropped from the registry",
                artefactSignerFindings (registryWith "\"artefact-signer-duplicate\"" "\"planted-class\"") (readVector p)
                "the signer's token dropped from the registry",
                artefactSignerFindings (registryWith "\"artefactSigner\"" "\"plantedSigner\"") (readVector p)
                "the accepted signed start trusting a key written in uppercase",
                startWith "signed-start" "\"sha256:2838" "\"SHA256:2838"
                "the accepted signed start trusting one key twice",
                startWith
                    "signed-start"
                    "\"sha256:03b2e4202ab91df80ef5024b99f9fc0fc6f0f1bf0afa32c4fab79dda90a94e4e\"]"
                    "\"sha256:283896296abfee75d246c3f27b8628d5b48dda736b3b902efe49825d3de7f486\"]"
                "the accepted signed start trusting a third key",
                startWith
                    "signed-start"
                    "\"sha256:03b2e4202ab91df80ef5024b99f9fc0fc6f0f1bf0afa32c4fab79dda90a94e4e\"]"
                    "\"sha256:03b2e4202ab91df80ef5024b99f9fc0fc6f0f1bf0afa32c4fab79dda90a94e4e\",\"sha256:0000000000000000000000000000000000000000000000000000000000000000\"]"
                "the accepted signed start trusting no key",
                startWith
                    "signed-start"
                    ",\"trustedKeys\":[\"sha256:283896296abfee75d246c3f27b8628d5b48dda736b3b902efe49825d3de7f486\",\"sha256:03b2e4202ab91df80ef5024b99f9fc0fc6f0f1bf0afa32c4fab79dda90a94e4e\"]"
                    ""
                "the accepted signed start under an unregistered profile",
                startWith "signed-start" "\"profile\":\"verified\"" "\"profile\":\"audited\""
                "the accepted signed start trusting one key, its two-key form untested",
                startWith
                    "signed-start"
                    ",\"sha256:03b2e4202ab91df80ef5024b99f9fc0fc6f0f1bf0afa32c4fab79dda90a94e4e\"]"
                    "]"
                "the key-absent vector given a key",
                startWith
                    "reject-signed-start-key-absent"
                    "\"profile\":\"verified\""
                    "\"profile\":\"verified\",\"trustedKeys\":[\"sha256:283896296abfee75d246c3f27b8628d5b48dda736b3b902efe49825d3de7f486\"]"
                "the key-malformed vector's key written in lowercase",
                startWith
                    "reject-signed-start-key-malformed"
                    "\"sha256:283896296ABFEE75D246C3F27B8628D5B48DDA736B3B902EFE49825D3DE7F486\""
                    "\"sha256:283896296abfee75d246c3f27b8628d5b48dda736b3b902efe49825d3de7f486\""
                "the key-malformed vector also under an unregistered level",
                startWith
                    "reject-signed-start-key-malformed"
                    "{\"kind\":\"signedStart\","
                    "{\"kind\":\"signedStart\",\"lowestLevel\":\"planted\","
                "the unknown-level vector given a registered level",
                startWith "reject-signed-start-unknown-level" "\"hardware-quoted\"" "\"runtime-quoted\""
                "the twice vector's second declaration dropped",
                startWith
                    "reject-signed-start-twice"
                    ",{\"kind\":\"signedStart\",\"trustedKeys\":[\"sha256:03b2e4202ab91df80ef5024b99f9fc0fc6f0f1bf0afa32c4fab79dda90a94e4e\"],\"id\":\"signed-start-second\",\"children\":[]}"
                    ""
                "a signed-start class dropped from the registry",
                signedStartFindings (registryWith "\"signed-start-key-malformed\"" "\"planted-class\"") (readVector p)
                "a signed-start node the registry does not carry",
                documentFindings {
                    p with
                        Document = p.Document.Replace("### §P3.28 `signedStart`", "### §P3.28 `plantedStart`")
                }
                "a signed-start member the binding does not bind",
                surfaceFindings (withBinding (fun t -> t.Replace("\"lowestLevel\": {", "\"plantedLevel\": {"))) surface
                "a signed-start level bound to a case forge renamed",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"isolated-signer\": \"IsolatedSigner\"", "\"isolated-signer\": \"PlantedSigner\"")))
                    surface
                "a signed-start profile whose absence binds the wrong case",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"absent\": \"Standard\"", "\"absent\": \"Verified\"")))
                    surface
                "the trusted keys named unbound again",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"verifier\": {", "\"unbound\": \"planted\", \"verifier\": {")))
                    surface
                "the trusted keys bound to no verifier",
                surfaceFindings (withBinding (fun t -> t.Replace("\"verifier\": {", "\"plantedVerifier\": {"))) surface
                "the trusted keys' fingerprint renamed",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"member\": \"fingerprint\"", "\"member\": \"plantedFingerprint\"")))
                    surface
                "the trusted keys' verifier one that resolves keys from a store",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace(
                            "\"type\": \"ToolUp.ArtefactSigning.PublicKeyArtefactVerifier\"",
                            "\"type\": \"ToolUp.ArtefactSigning.DefaultArtefactVerifierModule\""
                        )))
                    surface
                "the trusted keys' fingerprint one that answers no string",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace(
                            "\"type\": \"ToolUp.ArtefactSigning.PublicKeyAnchorModule\", \"member\": \"fingerprint\"",
                            "\"type\": \"ToolUp.ArtefactSigning.PublicKeyAnchorModule\", \"member\": \"ofPem\""
                        )))
                    surface
                "the signed start's policy bound to a case forge does not have",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"case\": \"RefuseOnDrift\"", "\"case\": \"PlantedDrift\"")))
                    surface
                "the unsealed-start question renamed",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"member\": \"mayStartUnsealed\"", "\"member\": \"plantedUnsealed\"")))
                    surface
                "the unsealed-start setting renamed",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace(
                            "\"setting\": \"TOOLUP_ACCEPT_UNSEALED_START\"",
                            "\"setting\": \"TOOLUP_ACCEPT_PLANTED\""
                        )))
                    surface
                "the signed start reduced to a step that takes no options",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"member\": \"runWithRetirement\"", "\"member\": \"mayStartUnsealed\"")))
                    surface
                "the signed start's step brought by a future profile",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"since\": \"profile 8.17;", "\"since\": \"profile 99.0;")))
                    surface
                "a modelled-facts node the registry does not carry",
                documentFindings {
                    p with
                        Document = p.Document.Replace("### §P3.27 `modelledFacts`", "### §P3.27 `plantedFacts`")
                }
                "an answer-gate class dropped from the registry",
                answerGateFindings
                    {
                        p with
                            Registry =
                                JsonDocument
                                    .Parse(
                                        p.Registry
                                            .GetRawText()
                                            .Replace("\"answer-gate-without-tier\"", "\"planted-class\"")
                                    )
                                    .RootElement
                    }
                    (readVector p)
                // the kind in the document and not the registry.
                "an answer gate the registry does not carry",
                documentFindings {
                    p with
                        Document = p.Document.Replace("### §P3.22 `answerGate`", "### §P3.22 `plantedGate`")
                }
                // the gate's mode or step reduces to nothing forge has, or to the wrong thing.
                "an answer-gate token bound to no case",
                surfaceFindings (withBinding (fun t -> t.Replace("\"AnswerGateStrict\"", "\"PlantedStrict\""))) surface
                "a registered answer-gate mode the binding does not bind",
                surfaceFindings (withBinding (fun t -> t.Replace("\"annotate\": \"AnswerGateAnnotate\", ", ""))) surface
                "no gate bound to a case other than off's",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"absent\": \"AnswerGateOff\"", "\"absent\": \"AnswerGateAnnotate\"")))
                    surface
                "the answer gate's compose step that is not there",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"withNumericFidelityGate\"", "\"withPlantedGate\"")))
                    surface
                "an answer-gate compose step that does not take the mode",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"withNumericFidelityGate\"", "\"withAnswerProvenanceAnchors\"")))
                    surface
                "an answer-gate compose step §P3.22 does not name",
                surfaceFindings
                    {
                        p with
                            Document =
                                p.Document.Replace("`AICompose.withNumericFidelityGate`", "`AICompose.plantedGate`")
                    }
                    surface
                "an answer-gate compose step brought by a later profile",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"since\": \"profile 7.15;", "\"since\": \"profile 99.0;")))
                    surface
                // a navigation vector refused, or accepted, for the wrong reason.
                "the accepted navigation naming a unit whose pages are not granted",
                navigationWith
                    "ui-control-navigation"
                    "\"buttons\":[\"reorder\"],\"pages\":\"true\""
                    "\"buttons\":[\"reorder\"]"
                "the accepted navigation emptied",
                navigationWith "ui-control-navigation" "\"navigation\":[\"Stock\"]" "\"navigation\":[]"
                "the accepted navigation naming its unit twice",
                navigationWith
                    "ui-control-navigation"
                    "\"navigation\":[\"Stock\"]"
                    "\"navigation\":[\"Stock\",\"Stock\"]"
                "the accepted navigation dropped, so no accepted vector opens a unit from anywhere",
                navigationWith "ui-control-navigation" ",\"navigation\":[\"Stock\"]" ""
                "the ungranted vector's unit granted its pages",
                navigationWith
                    "reject-ui-control-navigation-ungranted"
                    "\"buttons\":[\"reorder\"]}"
                    "\"buttons\":[\"reorder\"],\"pages\":\"true\"}"
                "the empty-navigation vector given an entry",
                navigationWith "reject-ui-control-navigation-empty" "\"navigation\":[]" "\"navigation\":[\"Stock\"]"
                "the navigation class dropped from the registry",
                navigationFindings
                    {
                        p with
                            Registry =
                                JsonDocument
                                    .Parse(
                                        p.Registry
                                            .GetRawText()
                                            .Replace("\"ui-control-navigation-ungranted\"", "\"planted-class\"")
                                    )
                                    .RootElement
                    }
                    (readVector p)
                // navigation in the document and not the registry, or reduced to a seam forge does not have.
                "a navigation member the document's table does not carry",
                documentFindings {
                    p with
                        Document =
                            p.Document.Replace(
                                "| `navigation` | array of strings | OPTIONAL (7.19); absent when no unit's pages are opened from anywhere, never empty |\n",
                                ""
                            )
                }
                "a navigation seam that is not there",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"Authorize\"", "\"member\": \"PlantedAuthorize\"")))
                    surface
                "a navigation seam not given the active module",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"activeModule\": \"activeModule\"", "\"activeModule\": \"plantedModule\"")))
                    surface
                "a navigation seam §P3.17 does not name",
                surfaceFindings
                    {
                        p with
                            Document =
                                p.Document.Replace(
                                    "`IClientToolAuthorizer.Authorize`",
                                    "`IClientToolAuthorizer.PlantedAuthorize`"
                                )
                    }
                    surface
                // a learning-loop vector refused, or accepted, for the wrong reason.
                "the accepted learning loop beside no narrative",
                learningWith "narrative-learning" "\"kind\":\"groundedNarrative\"" "\"kind\":\"plantedNarrative\""
                "an accepted threshold above its window",
                learningWith "narrative-learning" "\"threshold\":\"4\"" "\"threshold\":\"9\""
                "an accepted window longer than the runs a host keeps",
                learningWith "narrative-learning" "\"window\":\"8\"" "\"window\":\"51\""
                "an accepted window written as a number",
                learningWith "narrative-learning" "\"window\":\"8\"" "\"window\":8"
                "an accepted window below the threshold an absent one means",
                vectorWith narrativeLearningFindings "narrative-learning" [
                    "\"window\":\"8\"", "\"window\":\"2\""
                    ",\"threshold\":\"4\"", ""
                ]
                "the accepted learning loop dropped, so no accepted vector carries one",
                learningWith
                    "narrative-learning"
                    ",{\"kind\":\"narrativeLearning\",\"window\":\"8\",\"threshold\":\"4\",\"id\":\"narrative-learning\",\"children\":[]}"
                    ""
                "the without-narrative vector given a narrative",
                learningWith
                    "reject-narrative-learning-without-narrative"
                    "{\"kind\":\"moduleRef\",\"view\":\"bareFeliz\",\"id\":\"trade\",\"children\":[]}"
                    "{\"kind\":\"moduleRef\",\"view\":\"bareFeliz\",\"id\":\"trade\",\"children\":[]},{\"kind\":\"groundedNarrative\",\"id\":\"weekly-review\",\"children\":[]}"
                "the malformed vector's threshold brought within its window",
                learningWith "reject-narrative-learning-malformed" "\"threshold\":\"6\"" "\"threshold\":\"3\""
                "a learning class dropped from the registry",
                narrativeLearningFindings
                    {
                        p with
                            Registry =
                                JsonDocument
                                    .Parse(
                                        p.Registry
                                            .GetRawText()
                                            .Replace("\"narrative-learning-malformed\"", "\"planted-class\"")
                                    )
                                    .RootElement
                    }
                    (readVector p)
                // the learning loop in the document and not the registry, or reduced to what forge does not have.
                "a learning loop the registry does not carry",
                documentFindings {
                    p with
                        Document = p.Document.Replace("### §P3.24 `narrativeLearning`", "### §P3.24 `plantedLearning`")
                }
                "a learning member bound to no field",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"Threshold\"", "\"member\": \"PlantedThreshold\"")))
                    surface
                "a policy field nobody registered or declined",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"MaxEvidence\": \"The refused", "\"PlantedEvidence\": \"The refused")))
                    surface
                "learning defaults the binding cannot reach",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"defaults\"", "\"member\": \"plantedDefaults\"")))
                    surface
                "a registry whose absent window is not forge's default",
                surfaceFindings
                    {
                        p with
                            Registry =
                                JsonDocument
                                    .Parse(p.Registry.GetRawText().Replace("\"default\": \"5\"", "\"default\": \"6\""))
                                    .RootElement
                    }
                    surface
                "a registry bounding the window past the runs forge keeps",
                surfaceFindings
                    {
                        p with
                            Registry =
                                JsonDocument
                                    .Parse(p.Registry.GetRawText().Replace("\"max\": 50 }", "\"max\": 60 }"))
                                    .RootElement
                    }
                    surface
                "the learning compose step that is not there",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"compose\"", "\"member\": \"plantedCompose\"")))
                    surface
                "a learning compose step that does not take the policy",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace(
                            "\"type\": \"ToolUp.AI.NarrativeOffenceHistory.NarrativeOffenceLearning\",\n        \"member\": \"compose\"",
                            "\"type\": \"ToolUp.AI.NarrativePromptHandler\",\n        \"member\": \"withPromptAdmin\""
                        )))
                    surface
                "a learning compose step §P3.24 does not name",
                surfaceFindings
                    {
                        p with
                            Document =
                                p.Document.Replace(
                                    "`NarrativeOffenceLearning.compose`",
                                    "`NarrativeOffenceLearning.planted`"
                                )
                    }
                    surface
                "a learning compose step brought by a later profile",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"since\": \"profile 7.19;", "\"since\": \"profile 99.0;")))
                    surface
                // a delegate-facts vector refused, or accepted, for the wrong reason.
                "the accepted delegated table renamed to one no unit declares",
                delegateWith "delegate-facts" "{\"table\":\"daily-trade\"}" "{\"table\":\"daily-cost\"}"
                "an accepted list naming its table twice",
                delegateWith
                    "delegate-facts"
                    "{\"table\":\"daily-trade\"}"
                    "{\"table\":\"daily-trade\"},{\"table\":\"daily-trade\"}"
                "an accepted list writing its table as a bare string",
                delegateWith "delegate-facts" "[{\"table\":\"daily-trade\"}]" "[\"daily-trade\"]"
                "an accepted list delegating every declared table, so none is held as facts beside it",
                delegateWith
                    "delegate-facts"
                    "{\"table\":\"daily-trade\"}"
                    "{\"table\":\"daily-trade\"},{\"table\":\"daily-margin\"}"
                "the undeclared vector naming only declared tables",
                delegateWith "reject-delegate-facts-table-undeclared" "\"daily-cost\"" "\"daily-margin\""
                "the malformed vector naming each table once",
                delegateWith
                    "reject-delegate-facts-malformed"
                    "{\"table\":\"daily-trade\"},{\"table\":\"daily-trade\"}"
                    "{\"table\":\"daily-trade\"},{\"table\":\"daily-margin\"}"
                "the element vector holding only delegated-table objects",
                delegateWith
                    "reject-delegate-facts-element-malformed"
                    "\"daily-margin\",{\"tabel\":\"daily-margin\"}"
                    "{\"table\":\"daily-margin\"}"
                "a delegate-facts class dropped from the registry",
                delegateFactsFindings
                    {
                        p with
                            Registry =
                                JsonDocument
                                    .Parse(
                                        p.Registry
                                            .GetRawText()
                                            .Replace("\"delegate-facts-table-undeclared\"", "\"planted-class\"")
                                    )
                                    .RootElement
                    }
                    (readVector p)
                // delegate facts in the document and not the registry, or reduced to what forge does not have.
                "a delegate-facts kind the registry does not carry",
                documentFindings {
                    p with
                        Document = p.Document.Replace("### §P3.25 `delegateFacts`", "### §P3.25 `plantedFacts`")
                }
                "a delegate-facts member bound to no field",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"DelegateFacts\"", "\"member\": \"PlantedFacts\"")))
                    surface
                "a delegate-facts member bound to a field that holds no table ids",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"member\": \"DelegateFacts\"", "\"member\": \"FactTableWriter\"")))
                    surface
                "a delegate-facts compose step that does not take the facts options",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace(
                            "\"member\": \"withOptions\",
        \"since\": \"profile 8.4;",
                            "\"member\": \"withToleranceTriggers\",
        \"since\": \"profile 8.4;"
                        )))
                    surface
                "a delegate-facts compose step §P3.25 does not name",
                surfaceFindings
                    {
                        p with
                            Document =
                                p.Document.Replace(
                                    "composed with (`FactsCompose.withOptions`)",
                                    "composed with (`FactsCompose.planted`)"
                                )
                    }
                    surface
                "a delegate-facts compose step brought by a later profile",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"since\": \"profile 8.4;", "\"since\": \"profile 99.0;")))
                    surface
                // a declassification-routine vector refused, or accepted, for the wrong reason.
                "the accepted routine for an operation the profile does not register",
                routineWith "declassification-routine" "\"operation\":\"forecast\"" "\"operation\":\"Forecast\""
                "the accepted routine beside a second for its operation",
                routineWith
                    "declassification-routine"
                    "\"id\":\"forecast-routine\",\"children\":[]}"
                    "\"id\":\"forecast-routine\",\"children\":[]},{\"kind\":\"declassificationRoutine\",\"operation\":\"forecast\",\"rationale\":\"Reviewed.\",\"id\":\"forecast-routine-again\",\"children\":[]}"
                "the accepted routine with a blank rationale",
                routineWith
                    "declassification-routine"
                    "\"rationale\":\"A linear trend over at least eight weeks of a store's units states no single week's figure.\""
                    "\"rationale\":\" \""
                "the accepted routine with a blank version",
                routineWith "declassification-routine" "\"versions\":[\"units-trend@1\"]" "\"versions\":[\" \"]"
                "the accepted routine naming its party twice",
                routineWith
                    "declassification-routine"
                    "\"acceptingScopes\":[\"acme\"]"
                    "\"acceptingScopes\":[\"acme\",\"acme\"]"
                "the accepted routine with an empty list of versions",
                routineWith "declassification-routine" "\"versions\":[\"units-trend@1\"]" "\"versions\":[]"
                "the accepted routine accepted by a party no policy names",
                routineWith
                    "declassification-routine"
                    "\"acceptingScopes\":[\"acme\"]"
                    "\"acceptingScopes\":[\"partner-c\"]"
                "the accepted routines with their versions dropped, so no accepted routine names a version",
                vectorsWith declassificationRoutineFindings [
                    "declassification-routine", ",\"versions\":[\"units-trend@1\"]", ""
                    "declassification-routine-budget", ",\"versions\":[\"units-trend@1\"]", ""
                ]
                // a routine's budget refused, or accepted, for the wrong reason.
                "the accepted budget with a ceiling of no crossing",
                routineWith
                    "declassification-routine-budget"
                    "\"countedCrossings\":\"500\""
                    "\"countedCrossings\":\"0\""
                "the accepted budget with a ceiling that is not a count string",
                routineWith
                    "declassification-routine-budget"
                    "\"countedCrossings\":\"500\""
                    "\"countedCrossings\":\"-5\""
                "the accepted budget with an epoch outside its vocabulary",
                routineWith "declassification-routine-budget" "\"epoch\":\"monthly\"" "\"epoch\":\"weekly\""
                "the accepted budget with a withhold charge outside its vocabulary",
                routineWith
                    "declassification-routine-budget"
                    "\"epoch\":\"monthly\""
                    "\"epoch\":\"monthly\",\"withholdCharge\":\"never\""
                "the accepted budget with its epoch dropped, so no accepted budget names an epoch",
                routineWith "declassification-routine-budget" ",\"epoch\":\"monthly\"" ""
                "the ceiling vector given a ceiling of one crossing",
                routineWith
                    "reject-declassification-routine-ceiling-invalid"
                    "\"countedCrossings\":\"0\""
                    "\"countedCrossings\":\"1\""
                "the ceiling vector also with an epoch outside its vocabulary",
                routineWith
                    "reject-declassification-routine-ceiling-invalid"
                    "\"epoch\":\"monthly\""
                    "\"epoch\":\"weekly\""
                "the unknown-epoch vector given a registered epoch",
                routineWith "reject-declassification-routine-unknown-epoch" "\"epoch\":\"weekly\"" "\"epoch\":\"daily\""
                "the unknown-withhold-charge vector given a registered charge",
                routineWith
                    "reject-declassification-routine-unknown-withhold-charge"
                    "\"withholdCharge\":\"never\""
                    "\"withholdCharge\":\"free\""
                "the ceiling class dropped from the registry",
                declassificationRoutineFindings
                    (registryWith "\"declassification-routine-ceiling-invalid\"" "\"planted-class\"")
                    (readVector p)
                "an epoch vocabulary dropped from the registry",
                declassificationRoutineFindings
                    (registryWith "\"declassificationRoutine.budget.epoch\": {" "\"plantedEpoch\": {")
                    (readVector p)
                "the duplicate vector's second routine for an unregistered operation",
                routineWith
                    "reject-declassification-routine-duplicate"
                    "\"operation\":\"forecast\",\"rationale\":\"A linear trend over at least eight weeks of a store's units states no single week's figure.\",\"acceptingScopes\":[\"acme\"],\"versions\":[\"units-trend@2\"]"
                    "\"operation\":\"pipeline\",\"rationale\":\"A linear trend over at least eight weeks of a store's units states no single week's figure.\",\"acceptingScopes\":[\"acme\"],\"versions\":[\"units-trend@2\"]"
                "the rationale-blank vector given a rationale",
                routineWith
                    "reject-declassification-routine-rationale-blank"
                    "\"rationale\":\"   \""
                    "\"rationale\":\"Reviewed.\""
                "the malformed vector naming its version once",
                routineWith
                    "reject-declassification-routine-malformed"
                    "\"versions\":[\"units-trend@1\",\"units-trend@1\"]"
                    "\"versions\":[\"units-trend@1\"]"
                "the scope-undeclared vector accepted by the declared party",
                routineWith
                    "reject-declassification-routine-scope-undeclared"
                    "\"acceptingScopes\":[\"partner-b\"]"
                    "\"acceptingScopes\":[\"acme\"]"
                "the scope-undeclared vector also naming its party twice",
                routineWith
                    "reject-declassification-routine-scope-undeclared"
                    "\"acceptingScopes\":[\"partner-b\"]"
                    "\"acceptingScopes\":[\"partner-b\",\"partner-b\"]"
                "the unknown-operation vector given the registered operation",
                routineWith
                    "reject-declassification-routine-unknown-operation"
                    "\"operation\":\"pipeline\""
                    "\"operation\":\"forecast\""
                "a routine class dropped from the registry",
                declassificationRoutineFindings
                    {
                        p with
                            Registry =
                                JsonDocument
                                    .Parse(
                                        p.Registry
                                            .GetRawText()
                                            .Replace(
                                                "\"declassification-routine-scope-undeclared\"",
                                                "\"planted-class\""
                                            )
                                    )
                                    .RootElement
                    }
                    (readVector p)
                // the routine in the document and not the registry, or bound to what forge does not hold.
                "a routine the registry does not carry",
                documentFindings {
                    p with
                        Document =
                            p.Document.Replace("### §P3.26 `declassificationRoutine`", "### §P3.26 `plantedRoutine`")
                }
                "an operation token bound to a member forge does not have",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"member\": \"FactOperationId\"", "\"member\": \"PlantedOperationId\"")))
                    surface
                "an operation token stating an id forge does not hold",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace(
                            "\"operationId\": \"toolup.facts.forecast\"",
                            "\"operationId\": \"toolup.facts.planted\""
                        )))
                    surface
                "a registered operation the binding does not bind",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"forecast\": { \"assembly\"", "\"plantedForecast\": { \"assembly\"")))
                    surface
                "a routine field nobody registered",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"Versions\"", "\"member\": \"PlantedVersions\"")))
                    surface
                "an unregistered operation forge does not hold",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"fuaran.compute.pipeline\": {", "\"fuaran.compute.planted\": {")))
                    surface
                "a routine builder that is not there",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"ofLists\"", "\"member\": \"plantedOfLists\"")))
                    surface
                // a routine's budget in the document and not the registry, or bound to what forge does not hold.
                "a budget vocabulary the registry does not carry",
                documentFindings {
                    p with
                        Document =
                            p.Document.Replace(
                                "### §P2.31 `declassificationRoutine.budget.epoch`",
                                "### §P2.31 `declassificationRoutine.budget.plantedEpoch`"
                            )
                }
                "an epoch token bound to no case of the epoch",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"monthly\": \"MonthlyBudget\"", "\"monthly\": \"PlantedBudget\"")))
                    surface
                "a registered epoch token the binding does not bind",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"monthly\": \"MonthlyBudget\"", "\"plantedMonthly\": \"MonthlyBudget\"")))
                    surface
                "a withhold-charge case no token is bound to",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"free\": \"WithholdFree\"", "\"free\": \"WithholdCharged\"")))
                    surface
                "a budget member the binding does not bind",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"countedCrossings\": {", "\"plantedCrossings\": {")))
                    surface
                "the ceiling bound to a charge case forge does not have",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"case\": \"CountedCrossings\"", "\"case\": \"PlantedCrossings\"")))
                    surface
                "a charge case nobody named",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("\"ChargedEpsilon\": \"A calibrated", "\"PlantedEpsilon\": \"A calibrated")))
                    surface
                "a budget field nobody registered",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"ReservationTtl\": \"How long", "\"PlantedTtl\": \"How long")))
                    surface
                "a budget field named unregistered with no reason",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace(
                            "\"NoiseMechanism\": \"The noise mechanism a routine that randomises draws from, which only a chargeable epsilon needs. The profile offers no epsilon charge and no vocabulary of mechanisms, so the reduction leaves it None, a deterministic routine.\"",
                            "\"NoiseMechanism\": \" \""
                        )))
                    surface
                "a budget builder that is not there",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"withEpoch\"", "\"member\": \"plantedWithEpoch\"")))
                    surface
                // an address vector refused, or accepted, for the wrong reason.
                "the accepted narrative selecting by a capture its page lacks",
                addressWith "grounded-narrative-addressed" [ "\"pageCapture\":\"date\"", "\"pageCapture\":\"day\"" ]
                "the accepted captured page with its selecting capture dropped",
                addressWith "grounded-narrative-addressed" [ ",\"pageCapture\":\"date\"", "" ]
                "an accepted address outside the grammar",
                addressWith "grounded-narrative-addressed" [ "\"Trade.Narratives.weekOf\"", "\"weekOf\"" ]
                "the capture-undeclared vector naming its page's capture",
                addressWith "reject-narrative-page-capture-undeclared" [
                    "\"pageCapture\":\"day\"", "\"pageCapture\":\"date\""
                ]
                "the malformed address vector made whole",
                addressWith "reject-narrative-address-malformed" [
                    "\"weekOf\"", "\"Trade.Narratives.weekOf\""
                    "\"page\":\"reports\",\"pageCapture\":\"date\"",
                    "\"page\":\"reports\",\"address\":\"Trade.Narratives.reportDay\",\"pageCapture\":\"date\""
                ]
                "a narrative's address bound to no builder",
                surfaceFindings (withBinding (fun t -> t.Replace("\"withAddress\"", "\"plantedAddress\""))) surface
                "a narrative's page capture bound to no member",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"Capture\"", "\"member\": \"PlantedCapture\"")))
                    surface
                "a page's id bound to no member",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"Id\"", "\"member\": \"PlantedId\"")))
                    surface
                // a narrative's pages: bound wrongly, or a vector accepted or refused for the wrong reason.
                "a narrative's pages bound to no member",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"Narrative\"", "\"member\": \"PlantedNarrative\"")))
                    surface
                "a page form nobody bound",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"permalink\": \"ById\"", "\"planted\": \"ById\"")))
                    surface
                "a page form bound to no case of the capture union",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"dated\": \"ByAddress\"", "\"dated\": \"ByPlanted\"")))
                    surface
                "the accepted permalink page selecting by no capture",
                addressWith "grounded-narrative-pages" [ ",\"capture\":\"id\"", "" ]
                "the accepted narrative serving two latest pages",
                addressWith "grounded-narrative-pages" [
                    "\"form\":\"permalink\",\"capture\":\"id\"", "\"form\":\"latest\""
                ]
                "the form-twice vector made whole",
                addressWith "reject-narrative-page-form-twice" [
                    "{\"page\":\"insights-week\",\"form\":\"dated\",\"capture\":\"date\"},", ""
                ]
                "the beside-page vector without its single page",
                addressWith "reject-narrative-pages-beside-page" [ "\"page\":\"board\",", "" ]
                "the page-twice vector naming its own page",
                addressWith "reject-narrative-pages-page-twice" [
                    "\"page\":\"insights-latest\",\"id\":\"board-briefing\"",
                    "\"page\":\"board\",\"id\":\"board-briefing\""
                ]
                // a knowledge vector refused, or accepted, for the wrong reason.
                "the accepted narrative reading an undeclared collection",
                knowledgeWith knowledgeVector [ "[\"policies\",\"market-notes\"]", "[\"policies\",\"pricing\"]" ]
                "an exported narrative reading the authenticated upload collection",
                knowledgeWith "grounded-narrative-knowledge-uploads" [
                    "\"surface\":\"narrativePublication\"", "\"surface\":\"export\""
                    "[\"policies\",\"team-documents\"]", "[\"team-documents\"]"
                ]
                "the accepted uploads vector reading no uploads collection",
                knowledgeWith "grounded-narrative-knowledge-uploads" [
                    "[\"policies\",\"team-documents\"]", "[\"policies\"]"
                ]
                "the uploads forbidden vector kept inside the deployment",
                knowledgeWith "reject-narrative-knowledge-uploads-forbidden" [
                    "\"surface\":\"export\"", "\"surface\":\"narrativePublication\""
                ]
                "the undeclared vector reading only declared collections",
                knowledgeWith "reject-narrative-knowledge-undeclared" [
                    "[\"policies\",\"pricing\",\"team-documents\"]", "[\"policies\"]"
                ]
                "an exported narrative reading an authenticated collection",
                knowledgeWith knowledgeVector [
                    "\"knowledgeReads\":[\"market-notes\"]", "\"knowledgeReads\":[\"policies\"]"
                ]
                "a narrative reading a role-scoped collection",
                knowledgeWith knowledgeVector [
                    "\"audience\":\"authenticated\",\"id\":\"policies\"",
                    "\"audience\":\"scope\",\"roles\":[\"analyst\"],\"id\":\"policies\""
                ]
                "an authenticated collection read by a narrative serving a public page",
                knowledgeWith knowledgeVector [
                    dailyInsights,
                    "{\"kind\":\"pageRef\",\"route\":\"news\",\"audience\":\"public\",\"view\":\"custom\",\"id\":\"news\",\"children\":[]},"
                    + dailyInsights
                    "\"onCommit\":[\"trade.site\"],\"knowledgeReads\":[\"policies\",\"market-notes\"]",
                    "\"onCommit\":[\"trade.site\"],\"page\":\"news\",\"knowledgeReads\":[\"policies\",\"market-notes\"]"
                ]
                "an authenticated collection read by a narrative serving a public page among its pages",
                knowledgeWith knowledgeVector [
                    dailyInsights,
                    "{\"kind\":\"pageRef\",\"route\":\"news\",\"audience\":\"public\",\"view\":\"custom\",\"id\":\"news\",\"children\":[]},"
                    + dailyInsights
                    "\"onCommit\":[\"trade.site\"],\"knowledgeReads\":[\"policies\",\"market-notes\"]",
                    "\"onCommit\":[\"trade.site\"],\"pages\":[{\"page\":\"news\",\"form\":\"latest\"}],\"knowledgeReads\":[\"policies\",\"market-notes\"]"
                ]
                "an authenticated collection read by a narrative a digest emails",
                knowledgeWith knowledgeVector [
                    dailyInsights,
                    "{\"kind\":\"reportProducer\",\"displayName\":\"Brief\",\"narrative\":\"daily-insights\",\"id\":\"brief\",\"children\":[]},{\"kind\":\"standingSubscription\",\"producer\":\"brief\",\"digest\":{\"sections\":[\"summary\"],\"maxCharacters\":\"2000\"},\"id\":\"daily-brief\",\"children\":[]},"
                    + dailyInsights
                ]
                "the forbidden vector kept inside the deployment",
                knowledgeWith "reject-narrative-knowledge-forbidden" [
                    "\"surface\":\"email\"", "\"surface\":\"narrativePublication\""
                ]
                "the malformed knowledge reads made whole",
                knowledgeWith "reject-narrative-knowledge-malformed" [
                    "\"knowledgeReads\":[]", "\"knowledgeReads\":[\"policies\"]"
                    "[\"policies\",\"policies\"]", "[\"policies\"]"
                ]
                "a narrative's knowledge reads bound to no builder",
                surfaceFindings (withBinding (fun t -> t.Replace("\"withKnowledgeReads\"", "\"plantedReads\""))) surface
                // a template vector refused, or accepted, for the wrong reason.
                "the accepted narrative naming another unit's template",
                templateWith
                    "grounded-narrative-template"
                    "\"template\":\"trade/daily-brief\""
                    "\"template\":\"finance/daily-brief\""
                "the foreign-module vector naming its own unit",
                templateWith
                    "reject-narrative-template-foreign-module"
                    "\"finance/daily-brief\""
                    "\"trade/daily-brief\""
                "the accepted narrative naming a template its unit does not publish",
                templateWith "grounded-narrative-template" "\"trade/daily-brief\"" "\"trade/monthly-brief\""
                "the unresolved vector naming a published template",
                templateWith "reject-narrative-template-unresolved" "\"trade/monthly-brief\"" "\"trade/daily-brief\""
                "a re-wording under another heading in the accepted vector",
                templateWith "grounded-narrative-template" "\"heading\":\"Review\"" "\"heading\":\"The week\""
                "a template reference outside the grammar",
                templateWith "grounded-narrative-template" "\"trade/daily-brief\"" "\"trade/daily brief\""
                "a narrative with neither a template nor a plan of its own",
                templateWith "grounded-narrative-template" "\"template\":\"trade/daily-brief\"," ""
                "the empty re-wording made whole",
                templateWith
                    "reject-narrative-template-malformed"
                    "\"sections\":[]"
                    "\"sections\":[{\"id\":\"review\",\"heading\":\"Review\",\"guidance\":\"Lead.\"}]"
                "a template's re-wording bound to no builder",
                surfaceFindings (withBinding (fun t -> t.Replace("\"reword\"", "\"plantedReword\""))) surface
                // a knowledge-collection vector refused, or accepted, for the wrong reason.
                "the accepted knowledge collections without the knowledge-base layer",
                collectionWith "knowledge-collection" "\"layers\":[\"rag\",\"knowledgeBase\"]" "\"layers\":[\"rag\"]"
                "the without-layer vector given the knowledge-base layer",
                collectionWith
                    "reject-knowledge-collection-without-layer"
                    "\"layers\":[\"rag\"]"
                    "\"layers\":[\"rag\",\"knowledgeBase\"]"
                "a collection id in upper case",
                collectionWith "knowledge-collection" "\"id\":\"policies\"" "\"id\":\"Policies\""
                "a scope audience with no roles",
                collectionWith "knowledge-collection" ",\"roles\":[\"analyst\",\"risk\"]" ""
                "a declared file named twice",
                collectionWith "knowledge-collection" "knowledge/policies/risk.md" "knowledge/policies/trading.md"
                "a second upload container in the accepted vector",
                collectionWith
                    "knowledge-collection"
                    "[{\"kind\":\"uploads\",\"container\":\"team-documents\"}]"
                    "[{\"kind\":\"uploads\",\"container\":\"team-documents\"},{\"kind\":\"uploads\",\"container\":\"more\"}]"
                "the upload-duplicate vector with one upload container",
                collectionWith
                    "reject-knowledge-collection-upload-duplicate"
                    "[{\"kind\":\"uploads\",\"container\":\"board-papers\"}]"
                    "[{\"kind\":\"files\",\"files\":[{\"source\":\"board/agenda.md\",\"contentHash\":\"sha256:0000000000000000000000000000000000000000000000000000000000000000\"}]}]"
                // the kind in the document and not the registry.
                "a knowledge collection the registry does not carry",
                documentFindings {
                    p with
                        Document =
                            p.Document.Replace("### §P3.21 `knowledgeCollection`", "### §P3.21 `plantedCollection`")
                }
                // a knowledge collection's member or step reduces to nothing forge has.
                "a knowledge collection's display name bound to no member",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"DisplayName\"", "\"member\": \"PlantedName\"")))
                    surface
                "a knowledge collection's compose step that is not there",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"withCollections\"", "\"withPlantedCollections\"")))
                    surface
                "a registered knowledge-collection member the binding does not bind",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"publishingScope\": {", "\"plantedScope\": {")))
                    surface
                // a stored-page vector refused, or accepted, for the wrong reason.
                "the accepted stored page without a fact tier",
                storedPageWith "stored-page" "\"EnabledFactStore\"" "\"NoFactStore\""
                "the no-fact-store vector given a fact tier",
                storedPageWith "reject-stored-page-no-fact-store" "\"NoFactStore\"" "\"EnabledFactStore\""
                "the malformed page id made whole",
                storedPageWith "reject-stored-page-malformed" "\"pageId\":\"overview\"" "\"pageId\":\"trade/overview\""
                "a device name as a page segment",
                storedPageWith "stored-page" "\"pageId\":\"trade/overview\"" "\"pageId\":\"trade/Con\""
                "a seed that is not a qualified name",
                storedPageWith "stored-page" "\"Trade.Pages.overviewSeed\"" "\"overviewSeed\""
                "a signing-key setting outside the grammar",
                storedPageWith "stored-page" "\"PAGE_SIGNING_KEY\"" "\"page-signing-key\""
                "one page stored twice",
                storedPageWith
                    "stored-page"
                    "{\"kind\":\"storedPage\","
                    "{\"kind\":\"storedPage\",\"pageId\":\"trade/overview\",\"seed\":\"Trade.Pages.otherSeed\",\"signingKeySetting\":\"PAGE_SIGNING_KEY\",\"id\":\"twin\",\"children\":[]},{\"kind\":\"storedPage\","
                // a start refused, or accepted, for the wrong reason: a key supplied, blank or absent.
                "the unsupplied-key vector's keys both supplied",
                environmentWith
                    storedPageFindings
                    "\"PAGE_SIGNING_KEY\": \"    \""
                    "\"PAGE_SIGNING_KEY\": \"k1\", \"MARGINS_SIGNING_KEY\": \"k2\""
                "the unsupplied-key vector's blank key given a value",
                environmentWith storedPageFindings "\"PAGE_SIGNING_KEY\": \"    \"" "\"PAGE_SIGNING_KEY\": \"k1\""
                "the unsupplied-key vector's absent setting renamed to the blank one",
                storedPageWith "reject-stored-page-key-unsupplied" "\"MARGINS_SIGNING_KEY\"" "\"PAGE_SIGNING_KEY\""
                "the unsupplied-key vector detected at the profile layer",
                environmentWith
                    storedPageFindings
                    "\"reject\": \"stored-page-key-unsupplied\",\n      \"detect\": \"runtime\""
                    "\"reject\": \"stored-page-key-unsupplied\",\n      \"detect\": \"profile\""
                "the unsupplied-key vector also refused by its composition",
                storedPageWith "reject-stored-page-key-unsupplied" "\"EnabledFactStore\"" "\"NoFactStore\""
                "the accepted stored page's key unsupplied",
                environmentWith
                    storedPageFindings
                    "\"PAGE_SIGNING_KEY\": \"synthetic-page-signing-key\""
                    "\"OTHER_SIGNING_KEY\": \"synthetic-page-signing-key\""
                "the accepted stored page with no environment",
                environmentWith
                    storedPageFindings
                    "\"environment\": {\n        \"PAGE_SIGNING_KEY\": \"synthetic-page-signing-key\"\n      },\n"
                    ""
                "the start-time class dropped from the registry",
                storedPageFindings
                    {
                        p with
                            Registry =
                                JsonDocument
                                    .Parse(p.Registry.GetRawText().Replace("\"stored-page-key-unsupplied\",", ""))
                                    .RootElement
                    }
                    (readVector p)
                // the kind in the document and not the registry.
                "a stored page the registry does not carry",
                documentFindings {
                    p with
                        Document = p.Document.Replace("### §P3.20 `storedPage`", "### §P3.20 `plantedPage`")
                }
                // a stored page's member, step or route reduces to nothing forge has.
                "a stored page's seed bound to no member",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"member\": \"Seed\"", "\"member\": \"PlantedSeed\"")))
                    surface
                "a stored page's compose step that is not there",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"withPageRequests\"", "\"withPlantedRequests\"")))
                    surface
                "a registered stored-page member the binding does not bind",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"signingKeySetting\": {", "\"plantedSetting\": {")))
                    surface
                // the seed-at-start step forge does not have, §P3.20 does not name, or a profile not yet out.
                "a stored page's seed-at-start step that is not there",
                surfaceFindings (withBinding (fun t -> t.Replace("\"withPageSeeds\"", "\"withPlantedSeeds\""))) surface
                "a stored page's seed-at-start step §P3.20 does not name",
                surfaceFindings
                    {
                        p with
                            Document =
                                p.Document.Replace(
                                    "`PageDocumentStoreCompose.withPageSeeds`",
                                    "`PageDocumentStoreCompose.plantedSeeds`"
                                )
                    }
                    surface
                "a stored page's seed-at-start step brought by a later profile",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"since\": \"profile 7.14;", "\"since\": \"profile 99.0;")))
                    surface
                // a digest vector refused, or accepted, for the wrong reason.
                "an undeclared section in the accepted digest vector",
                digestWith "standing-subscription-digest" "\"sections\":[\"risks\"" "\"sections\":[\"outlook\""
                "the undeclared section declared after all",
                digestWith "reject-digest-section-undeclared" "\"outlook\"" "\"summary\""
                "the malformed cap made whole",
                digestWith "reject-digest-malformed" "\"maxCharacters\":\"0\"" "\"maxCharacters\":\"2000\""
                "a cap past the bound in the accepted vector",
                digestWith "standing-subscription-digest" "\"maxCharacters\":\"2000\"" "\"maxCharacters\":\"200000\""
                // a refused vector names one user after all.
                "a both-forms vector with one form dropped",
                principalWith "reject-principal-user-both" "\"userId\":\"svc-briefer\"," ""
                // presence decides: a blank userId is still a userId.
                "a blank-beside-a-setting vector with the blank dropped",
                principalWith "reject-principal-user-blank-beside-setting" "\"userId\":\"\"," ""
                "a neither vector naming a user",
                principalWith
                    "reject-principal-user-neither"
                    "\"displayName\":\"Briefing writer\""
                    "\"userId\":\"svc-briefer\",\"displayName\":\"Briefing writer\""
                "a setting name corrected into the grammar",
                principalWith "reject-principal-user-setting-invalid" "briefing-user-id" "BRIEFING_USER_ID"
                // an accepted vector carrying both forms.
                "an accepted principal with both forms",
                principalWith
                    "principal-user-forms"
                    "\"displayName\":\"Briefing writer\""
                    "\"userId\":\"svc-briefer\",\"displayName\":\"Briefing writer\""
                // a principal nothing names is not read; named, its unsupplied setting refuses the start.
                "work naming the principal whose setting nothing supplies",
                principalWith "principal-user-forms" "\"runsAs\":\"digester\"" "\"runsAs\":\"standby\""
                // a refused start whose deployment now supplies a user.
                "a supplied setting in the unsupplied vector",
                environmentWith
                    principalFindings
                    "\"environment\": {},"
                    "\"environment\": { \"BRIEFING_USER_ID\": \"user-briefing\" },"
                "a real value in the blank vector",
                environmentWith
                    principalFindings
                    "\"BRIEFING_USER_ID\": \"   \""
                    "\"BRIEFING_USER_ID\": \"user-briefing\""
                "the setting the delivery vector's work reads supplied",
                environmentWith
                    principalFindings
                    "\"OTHER_USER_ID\": \"user-other\""
                    "\"LOADER_USER_ID\": \"user-loader\""
                // an accepted start whose deployment no longer supplies a user.
                "an accepted vector's setting unsupplied",
                environmentWith
                    principalFindings
                    "\"BRIEFING_USER_ID\": \"user-briefing\""
                    "\"OTHER_USER_ID\": \"user-briefing\""
                "an accepted vector's setting blank",
                environmentWith principalFindings "\"LOADER_USER_ID\": \"user-loader\"" "\"LOADER_USER_ID\": \"  \""
                // forge grows a companion slot nobody registered or declined.
                "a new reflected slot",
                surfaceFindings p {
                    surface with
                        Slots = "IPlantedSeam" :: surface.Slots
                }
                // forge grows a setting.
                "a new reflected setting",
                surfaceFindings p {
                    surface with
                        Knobs = ("PlantedMode", [ "Off"; "On" ]) :: surface.Knobs
                }
                // a registered slot binds an interface forge does not have.
                "a slot bound to nothing",
                surfaceFindings (withBinding (fun t -> t.Replace("\"IVectorStore\"", "\"IPlantedStore\""))) surface
                // the signer's slot, which the check admits by its assembly and its name, never by its assembly.
                "the signer's slot unbound",
                surfaceFindings
                    (withBinding (fun t -> Regex.Replace(t, @",\s*""artefactSigner"": ""IArtefactSigner""", "")))
                    surface
                "the signer's interface renamed",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"IArtefactSigner\"", "\"IArtefactSigners\"")))
                    surface
                "another public interface of the signer's assembly bound",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"IArtefactSigner\"", "\"IArtefactVerifier\"")))
                    surface
                // a registered layer reduces to no type.
                "a layer reducing to no type",
                surfaceFindings
                    (withBinding (fun t ->
                        t.Replace("ToolUp.RAG.RAGCompose.RagOptions", "ToolUp.RAG.RAGCompose.Planted")))
                    surface
                // a declared file's bytes move under the hash that pins them.
                "a declared file whose bytes moved",
                contentFindings p (fun root source ->
                    readContent root source
                    |> Option.map (fun bytes -> Array.append bytes [| 10uy |]))
                // the binding serves declared content somewhere the registry does not fix.
                "a serve prefix the registry does not fix",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"servePrefix\": \"_declared\"", "\"servePrefix\": \"_content\"")))
                    surface
                // the tolerance trigger's builder is not there.
                "a tolerance trigger bound to no builder",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"withToleranceTriggers\"", "\"withPlantedTriggers\"")))
                    surface
                // a token reduces to a case the client's field does not have.
                "a browser-history token bound to no case",
                surfaceFindings (withBinding (fun t -> t.Replace("\"HashHistory\"", "\"PlantedHistory\""))) surface
                // the client's field grows a case nobody registered.
                "a browser-history case nobody registered",
                surfaceFindings
                    (withBinding (fun t -> t.Replace("\"absent\": \"NoBrowserHistory\"", "\"_\": 0")))
                    surface
                // a token reduces to a case the Administration row does not have.
                "an Administration-area token bound to no case",
                surfaceFindings (withBinding (fun t -> t.Replace("\"On\"", "\"PlantedOn\""))) surface
                // the Administration row grows a case nobody registered.
                "an Administration-area case nobody registered",
                surfaceFindings (withBinding (fun t -> t.Replace("\"absent\": \"Off\"", "\"_\": 0"))) surface
                // the document's member table drops a registered member.
                "a member table missing a member",
                documentFindings {
                    p with
                        Document =
                            p.Document.Replace(
                                "| `content` | array of content entry objects (§P3.18) | OPTIONAL (7.1); non-empty when present |\n",
                                ""
                            )
                }
                // the document drops a registered token.
                "a document missing a token",
                documentFindings {
                    p with
                        Document = p.Document.Replace("| `forms` |", "| forms |")
                }
                // §P8 honours a value no core vector demonstrates.
                "an undemonstrated facet value",
                facetFindings {
                    p with
                        Manifest =
                            JsonDocument
                                .Parse(
                                    File
                                        .ReadAllText(Path.Combine(p.Dir, "fixtures", "manifest.json"))
                                        .Replace("\r\n", "\n")
                                        .Replace(
                                            "\"atMostOnce\",\n        \"atLeastOnce\"\n",
                                            "\"atMostOnce\",\n        \"atLeastOnce\",\n        \"exactlyOnceEffective\"\n"
                                        )
                                )
                                .RootElement
                }
                // §P9: prose and data apart, a key the data omits, a rule the host does not enforce, a flag the host
                // does not declare, a condition the host does not enforce and one it enforces that the data omits, a
                // demand no setting's value decides, a member naming a setting §P9.5 omits, and a selector no vector
                // selects.
                "§P9 and its data apart",
                environmentDocumentFindings
                    {
                        p with
                            Document =
                                p.Document.Replace(
                                    "| `--validate-config` | `text` | 0 pass, 1 fail |",
                                    "| `--validate-config` | `text` | 0 pass |"
                                )
                    }
                    environment
                "a key the environment profile omits",
                environmentSettingFindings
                    environment
                    (hostKeys ()
                     @ [
                         {
                             (List.head (hostKeys ())) with
                                 EnvVar = "TOOLUP_PLANTED_KEY"
                         }
                     ])
                "a rule the host does not enforce", environmentRuleFindings environment (hostKeys ()) (fun _ _ -> false)
                "a flag the host does not declare",
                environmentCheckFindings environment (declaredFlags () |> Set.remove StartupModes.JsonFlag)
                "a JSON document the data says starts after other lines",
                environmentCheckFindings
                    (JsonDocument
                        .Parse(
                            File
                                .ReadAllText(Path.Combine(p.Dir, "environment-profile.json"))
                                .Replace("\"start\":\"whole\"", "\"start\":\"fromOpeningLine\"")
                        )
                        .RootElement)
                    (declaredFlags ())
                "a health check the data says needs only the settings",
                environmentCheckFindings
                    (JsonDocument
                        .Parse(
                            File
                                .ReadAllText(Path.Combine(p.Dir, "environment-profile.json"))
                                .Replace("\"needs\":\"running\"", "\"needs\":\"settings\"")
                        )
                        .RootElement)
                    (declaredFlags ())
                "a key judged where the host runs that the data does not judge",
                environmentPostureFindings environment (Set.add "TOOLUP_PLANTED_KEY" ConfigKeys.judgedByPosture)
                "a signer guard that admits every host",
                signingKeyFindings (fun _ _ _ -> ConfigValidation.ValidationResult.Ok)
                "a condition the host does not enforce",
                environmentConditionFindings environment (hostKeys ()) (fun _ -> [])
                "a requirement the host enforces that the data omits",
                environmentConditionFindings
                    (JsonDocument
                        .Parse(
                            File
                                .ReadAllText(Path.Combine(p.Dir, "environment-profile.json"))
                                .Replace("\"requiredWhen\":", "\"plantedWhen\":")
                        )
                        .RootElement)
                    (hostKeys ())
                    hostStartAnswers
                "a cache demand the lock's backend does not select",
                environmentDemandConditionFindings (
                    JsonDocument
                        .Parse(
                            File
                                .ReadAllText(Path.Combine(p.Dir, "environment-profile.json"))
                                .Replace("\"kind\":\"cache\"", "\"kind\":\"messageQueue\"")
                        )
                        .RootElement
                )
                "a member naming a setting that §P9.5 omits",
                environmentNamedFindings
                    {
                        p with
                            Document = p.Document.Replace("| `storedPage.signingKeySetting` |", "| storedPage |")
                    }
                    environment
                "an optional named setting the data states required",
                environmentNamedFindings
                    p
                    (JsonDocument
                        .Parse(
                            File
                                .ReadAllText(Path.Combine(p.Dir, "environment-profile.json"))
                                .Replace(
                                    "\"required\":false,\"whenUnset\":\"The host starts,",
                                    "\"whenUnset\":\"The host starts,"
                                )
                        )
                        .RootElement)
                "a selector the every-demand vector does not select",
                environmentSelectorFindings
                    p
                    (JsonDocument
                        .Parse(
                            File
                                .ReadAllText(Path.Combine(p.Dir, "environment-profile.json"))
                                .Replace("\"when\":[\"slot:dataSource\"]", "\"when\":[\"slot:vectorStore\"]")
                        )
                        .RootElement)
            ]

            for what, findings in planted do
                Expect.isNonEmpty findings (sprintf "planting %s must be reported" what)
        }

        // ── a collection names the publication readers who may see it cited ──
        test "a collection's publication readers: each attack on the named readers goes red" {
            let p = load ()

            // The cited-to vectors, edited as text in each place `edits` names, through `check`; every edit
            // must land or the plant proves nothing.
            let citedWith (check: Profile -> (string -> JsonElement) -> string list) (vector: string) edits =
                check p (fun file ->
                    if file.EndsWith("/" + vector + ".json") then
                        edits
                        |> List.fold
                            (fun (text: string) (from: string, into: string) ->
                                Expect.stringContains text from (sprintf "the plant must land in %s" vector)
                                text.Replace(from, into))
                            ((readVector p file).GetRawText())
                        |> fun text -> JsonDocument.Parse(text).RootElement
                    else
                        readVector p file)

            let accepted = "grounded-narrative-knowledge-cited-to"

            let both =
                "[{\"publishingScope\":\"board-pack\",\"reader\":\"board\"},{\"publishingScope\":\"board-pack\",\"reader\":\"directors\"}]"

            let narrative = "{\"kind\":\"groundedNarrative\",\"displayName\":\"Daily insights\""

            let planted = [
                "a reader named in another case",
                citedWith narrativeKnowledgeFindings accepted [ "\"reader\":\"directors\"", "\"reader\":\"Directors\"" ]
                "a scope named in another case",
                citedWith narrativeKnowledgeFindings accepted [
                    "{\"publishingScope\":\"board-pack\",\"reader\":\"board\"}",
                    "{\"publishingScope\":\"Board-Pack\",\"reader\":\"board\"}"
                ]
                "a role named that no page uses, in place of one a page does",
                citedWith narrativeKnowledgeFindings accepted [ "\"reader\":\"directors\"", "\"reader\":\"auditors\"" ]
                "the dated page read by a superset of the named roles",
                citedWith narrativeKnowledgeFindings accepted [
                    "\"readers\":[\"board\",\"directors\"],\"publishingScope\":\"board-pack\",\"view\":\"custom\",\"captures\"",
                    "\"readers\":[\"board\",\"directors\",\"observers\"],\"publishingScope\":\"board-pack\",\"view\":\"custom\",\"captures\""
                ]
                "the permalink page read over another publishing scope",
                citedWith narrativeKnowledgeFindings accepted [
                    "\"route\":\"board/by-id/{id}\",\"audience\":\"publication\",\"readers\":[\"board\",\"directors\"],\"publishingScope\":\"board-pack\"",
                    "\"route\":\"board/by-id/{id}\",\"audience\":\"publication\",\"readers\":[\"board\",\"directors\"],\"publishingScope\":\"committee-pack\""
                ]
                "the narrative's digest of the same narrative, sent by email",
                citedWith narrativeKnowledgeFindings accepted [
                    narrative,
                    "{\"kind\":\"reportProducer\",\"displayName\":\"Brief\",\"narrative\":\"daily-insights\",\"id\":\"brief\",\"children\":[]},{\"kind\":\"standingSubscription\",\"producer\":\"brief\",\"digest\":{\"sections\":[\"summary\"],\"maxCharacters\":\"2000\"},\"id\":\"daily-brief\",\"children\":[]},"
                    + narrative
                ]
                "the narrative exported beside its pages",
                citedWith narrativeKnowledgeFindings accepted [
                    "\"surface\":\"narrativePublication\"", "\"surface\":\"export\""
                ]
                "the collection's audience later changed to scope",
                citedWith narrativeKnowledgeFindings accepted [
                    "\"audience\":\"authenticated\",\"citedTo\"",
                    "\"audience\":\"scope\",\"roles\":[\"analyst\"],\"citedTo\""
                ]
                "the collection's audience later changed to scope, as a malformed collection",
                citedWith knowledgeCollectionFindings accepted [
                    "\"audience\":\"authenticated\",\"citedTo\"",
                    "\"audience\":\"scope\",\"roles\":[\"analyst\"],\"citedTo\""
                ]
                "the collection's audience later changed to publication",
                citedWith knowledgeCollectionFindings accepted [
                    "\"audience\":\"authenticated\",\"citedTo\"",
                    "\"audience\":\"publication\",\"readers\":[\"board\"],\"publishingScope\":\"board-pack\",\"citedTo\""
                ]
                "the named readers dropped from the accepted vector",
                citedWith narrativeKnowledgeFindings accepted [ ",\"citedTo\":" + both, "" ]
                "the named readers moved onto an uploads collection the narrative reads",
                citedWith narrativeKnowledgeFindings accepted [
                    "\"sources\":[{\"kind\":\"files\",\"files\":[{\"source\":\"knowledge/policies/trading.md\",\"contentHash\":\"sha256:c818837d2740cff0d58e691fcd84be8db83945d97c8e2d5ff2f7de902afec3ab\"}]}]",
                    "\"sources\":[{\"kind\":\"uploads\",\"container\":\"team-documents\"}]"
                ]
                "the reader-unnamed vector with both readers named",
                citedWith narrativeKnowledgeFindings "reject-narrative-knowledge-cited-to-reader-unnamed" [
                    "\"citedTo\":[{\"publishingScope\":\"board-pack\",\"reader\":\"board\"}]", "\"citedTo\":" + both
                ]
                "the public-page vector with its page made a publication",
                citedWith narrativeKnowledgeFindings "reject-narrative-knowledge-cited-to-public-page" [
                    "\"route\":\"board/latest\",\"audience\":\"public\"",
                    "\"route\":\"board/latest\",\"audience\":\"publication\",\"readers\":[\"board\",\"directors\"],\"publishingScope\":\"board-pack\""
                ]
                "the uploads vector with its named readers on a files collection",
                citedWith knowledgeCollectionFindings "reject-knowledge-collection-cited-to-uploads" [
                    "\"kind\":\"uploads\",\"container\":\"team-documents\"}],\"audience\":\"authenticated\",\"citedTo\"",
                    "\"kind\":\"files\",\"files\":[{\"source\":\"knowledge/team.md\",\"contentHash\":\"sha256:c818837d2740cff0d58e691fcd84be8db83945d97c8e2d5ff2f7de902afec3ab\"}]}],\"audience\":\"authenticated\",\"citedTo\""
                ]
            ]

            for what, findings in planted do
                Expect.isNonEmpty findings (sprintf "planting %s must be reported" what)
        }

        test "a collection's publication readers: every 8.17 vector keeps its bytes and its verdict" {
            // Every vector the manifest held at 8.17 is unchanged, byte for byte, and judged as before: the rules
            // that read citedTo find nothing new in a composition that carries none.
            let p = load ()

            let added =
                set [
                    "grounded-narrative-knowledge-cited-to"
                    "reject-narrative-knowledge-cited-to-reader-unnamed"
                    "reject-narrative-knowledge-cited-to-none-named"
                    "reject-narrative-knowledge-cited-to-other-scope"
                    "reject-narrative-knowledge-cited-to-page-superset"
                    "reject-narrative-knowledge-cited-to-public-page"
                    "reject-knowledge-collection-cited-to-beside-scope"
                    "reject-knowledge-collection-cited-to-uploads"
                    "reject-knowledge-collection-cited-to-empty"
                    "reject-knowledge-collection-cited-to-twice"
                    "reject-knowledge-collection-cited-to-not-a-name"
                ]

            let earlier =
                vectorEntries p
                |> List.filter (fun e ->
                    str "id" e
                    |> Option.forall (fun id -> not (added.Contains(id.Substring(id.IndexOf '/' + 1)))))

            Expect.isNonEmpty earlier "the 8.17 vectors are read"

            for e in earlier do
                let doc = readVector p (str "file" e |> Option.defaultValue "")
                let id = str "id" e |> Option.defaultValue "?"

                Expect.isEmpty
                    [
                        for n in nodesOfKind "knowledgeCollection" doc do
                            if (prop "citedTo" n).IsSome then
                                n
                    ]
                    (sprintf "%s carries no citedTo, so it is a composition 8.17 could write" id)
        }

        test "a latest page's list: §P4.128 over every vector, reduced to forge's listing and bound to it" {
            let p = load ()
            expectNone (narrativeRecentFindings p (readVector p))
            expectNone (narrativeRecentBindingFindings p.Binding)

            Expect.equal
                (reduceNarrativeRecent (readVector p "profile-server-app-host/grounded-narrative-pages-recent.json"))
                [
                    "daily-insights", "insights-latest", Some 7
                    "daily-insights", "insights-day", None
                    "daily-insights", "insights-permalink", None
                    "board-briefing", "board", None
                ]
                "the latest page lists the bound recent names, and no other page lists"
        }

        test
            "a latest page's list: a vector accepted or refused for the wrong reason, or a binding gone wrong, is reported" {
            let p = load ()

            // A vector edited as text in each place `edits` names, through `check`; every edit must land or the plant
            // proves nothing.
            let recentWith (check: Profile -> (string -> JsonElement) -> string list) (vector: string) edits =
                check p (fun file ->
                    if file.EndsWith("/" + vector + ".json") then
                        edits
                        |> List.fold
                            (fun (text: string) (from: string, into: string) ->
                                Expect.stringContains text from (sprintf "the plant must land in %s" vector)
                                text.Replace(from, into))
                            ((readVector p file).GetRawText())
                        |> fun text -> JsonDocument.Parse(text).RootElement
                    else
                        readVector p file)

            let withBinding (edit: string -> string) =
                let text = File.ReadAllText(Path.Combine(p.Dir, "surface-binding.json"))

                let edited = edit text
                Expect.notEqual edited text "the plant must land in the surface binding"
                narrativeRecentBindingFindings (JsonDocument.Parse(edited).RootElement)

            let accepted = "grounded-narrative-pages-recent"
            let recent = "\"recent\":\"7\""

            let datedRoles =
                "\"route\":\"insights/{date}\",\"audience\":\"scope\",\"roles\":[\"insights-reader\"]"

            let planted = [
                "the accepted list's dated page read by another role",
                recentWith narrativeRecentFindings accepted [
                    datedRoles, "\"route\":\"insights/{date}\",\"audience\":\"scope\",\"roles\":[\"insights-editor\"]"
                ]
                "the accepted list's dated page made public",
                recentWith narrativeRecentFindings accepted [
                    datedRoles, "\"route\":\"insights/{date}\",\"audience\":\"public\""
                ]
                "the accepted list with neither its dated nor its permalink entry",
                recentWith narrativeRecentFindings accepted [
                    ",{\"page\":\"insights-day\",\"form\":\"dated\",\"capture\":\"date\"},{\"page\":\"insights-permalink\",\"form\":\"permalink\",\"capture\":\"id\"}",
                    ""
                ]
                "the accepted list whose dated and permalink routes each carry a second capture",
                recentWith narrativeRecentFindings accepted [
                    "\"route\":\"insights/{date}\"", "\"route\":\"insights/{site}/{date}\""
                    "\"route\":\"insights/by-id/{id}\"", "\"route\":\"insights/{site}/by-id/{id}\""
                ]
                "a list of none", recentWith memberGrammarFindings accepted [ recent, "\"recent\":\"0\"" ]
                "a list written with a leading zero",
                recentWith memberGrammarFindings accepted [ recent, "\"recent\":\"07\"" ]
                "a list written as a number", recentWith memberGrammarFindings accepted [ recent, "\"recent\":7" ]
                "a list on the permalink page",
                recentWith memberGrammarFindings accepted [
                    "\"form\":\"permalink\",\"capture\":\"id\"}",
                    "\"form\":\"permalink\",\"capture\":\"id\",\"recent\":\"7\"}"
                ]
                "the audience vector with its dated page's role restored",
                recentWith narrativeRecentFindings "reject-narrative-page-recent-audience" [
                    "\"roles\":[\"insights-editor\"]", "\"roles\":[\"insights-reader\"]"
                ]
                "the unlinked vector given back its dated page",
                recentWith narrativeRecentFindings "reject-narrative-page-recent-unlinked" [
                    "\"pages\":[{\"page\":\"insights-latest\",\"form\":\"latest\",\"recent\":\"7\"}]",
                    "\"pages\":[{\"page\":\"insights-latest\",\"form\":\"latest\",\"recent\":\"7\"},{\"page\":\"insights-day\",\"form\":\"dated\",\"capture\":\"date\"}]"
                ]
                "the above-ceiling vector at the ceiling",
                recentWith narrativeRecentFindings "reject-narrative-page-recent-above-ceiling" [
                    "\"recent\":\"51\"", "\"recent\":\"50\""
                ]
                "the unfit vector listing on its latest page only",
                recentWith narrativeRecentFindings "reject-narrative-page-recent-unfit" [
                    "\"capture\":\"date\",\"recent\":\"7\"", "\"capture\":\"date\""
                ]
                "the list bound to a member forge does not have",
                withBinding (fun t -> t.Replace("\"member\": \"Listing\"", "\"member\": \"PlantedListing\""))
                "the list bound to a member that is not an option of the listing",
                withBinding (fun t -> t.Replace("\"member\": \"Listing\"", "\"member\": \"Capture\""))
                "the list's ceiling bound to no member",
                withBinding (fun t -> t.Replace("\"member\": \"Ceiling\"", "\"member\": \"PlantedCeiling\""))
            ]

            for what, findings in planted do
                Expect.isNonEmpty findings (sprintf "planting %s must be reported" what)

            // A dated page with a second capture is passed over for the permalink page, which the list then leads to.
            expectNone (
                recentWith narrativeRecentFindings accepted [
                    "\"route\":\"insights/{date}\"", "\"route\":\"insights/{site}/{date}\""
                ]
            )
        }

        test "a latest page's list: every 8.19 vector keeps its bytes and its verdict" {
            // Every vector the manifest held at 8.19 carries no recent and lists nothing on forge's pages, and the
            // three-page vector a list is written beside encodes byte for byte as it did at 8.12.
            let p = load ()

            let added =
                set [
                    "grounded-narrative-pages-recent"
                    "reject-narrative-page-recent-unfit"
                    "reject-narrative-page-recent-above-ceiling"
                    "reject-narrative-page-recent-unlinked"
                    "reject-narrative-page-recent-audience"
                ]

            let earlier =
                vectorEntries p
                |> List.filter (fun e ->
                    str "id" e
                    |> Option.forall (fun id -> not (added.Contains(id.Substring(id.IndexOf '/' + 1)))))

            Expect.isNonEmpty earlier "the 8.19 vectors are read"

            for e in earlier do
                let doc = readVector p (str "file" e |> Option.defaultValue "")
                let id = str "id" e |> Option.defaultValue "?"

                for n in nodesOfKind "groundedNarrative" doc do
                    for entry in elements "pages" n do
                        Expect.isNone (prop "recent" entry) (sprintf "%s carries no recent" id)

                for narrative, page, bound in reduceNarrativeRecent doc do
                    Expect.isNone bound (sprintf "%s: %s's page %s lists nothing" id narrative page)

                Expect.isEmpty (narrativeRecentFaults doc) (sprintf "%s: §P4.128 finds nothing in it" id)

            let file =
                Path.Combine(p.Dir, "fixtures", "profile-server-app-host", "grounded-narrative-pages.json")

            let bytes = File.ReadAllBytes file

            Expect.equal
                (sha256Hex bytes)
                "bf4cc79d6e6166da32f831b510107b916ee55ebbba6d3a3987d12ae44ba0dcca"
                "the three-page vector holds the digest it was recorded with at 8.12"

            use written = new MemoryStream()

            do
                use writer =
                    new Utf8JsonWriter(
                        written,
                        JsonWriterOptions(Encoder = Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)
                    )

                JsonDocument.Parse(bytes).RootElement.WriteTo writer

            Expect.sequenceEqual
                (written.ToArray())
                bytes
                "the three-page vector, read and written again, is the same bytes: a page with no list adds nothing"
        }
        test
            "a model the deployment hosts itself: §P4.129 to §P4.137 over every vector, reduced to forge's provider and bound to it" {
            let p = load ()
            expectNone (selfHostedModelFindings p (readVector p))
            expectNone (selfHostedBindingFindings p)
            expectNone (selfHostedEnvironmentFindings p (environmentData p) (readVector p))

            let declared file =
                match nodesOfKind "selfHostedModel" (readVector p ("profile-server-app-host/" + file + ".json")) with
                | [ n ] -> n
                | other -> failtestf "%s declares %d self-hosted models" file other.Length

            let whole = reduceSelfHostedModel p.Binding Map.empty (declared "self-hosted-model")

            Expect.equal
                (SelfHostedProvider.SelfHostedSettings.validate whole)
                (Ok whole)
                "the provider admits the settings the whole declaration reduces to"

            Expect.equal whole.Address "http://model-server:8000" "the fixed address is the provider's"
            Expect.equal whole.Model "chat-8b-instruct" "the model is the provider's"
            Expect.equal whole.KeySecret (Some "model-server-key") "the key is named, by the secret it is held under"

            Expect.equal
                whole.Abilities
                {
                    SelfHostedProvider.SelfHostedAbilities.none with
                        Tools = true
                        ConstrainedAnswers = true
                        Streaming = true
                }
                "each named ability is on and the one not named is off"

            let descriptor = SelfHostedProvider.descriptor whole

            Expect.equal
                descriptor.SupportedModels
                [ "chat-8b-instruct" ]
                "the factory reports the declared model alone"

            Expect.isTrue descriptor.Capabilities.ToolUse "the provider claims the tools the declaration names"
            Expect.isFalse descriptor.Capabilities.Vision "and no ability it does not name"

            let supplied =
                reduceSelfHostedModel
                    p.Binding
                    (Map.ofList [ "MODEL_SERVER_ADDRESS", "https://models.internal.example.test" ])
                    (declared "self-hosted-model-address-setting")

            Expect.equal supplied.Address "https://models.internal.example.test" "the address is the setting's value"
            Expect.equal supplied.KeySecret None "no key is named, so none is sent"

            Expect.equal
                supplied.Abilities
                SelfHostedProvider.SelfHostedAbilities.none
                "no ability is named, so none is claimed"

            Expect.equal
                (SelfHostedProvider.SelfHostedSettings.validate (
                    reduceSelfHostedModel p.Binding Map.empty (declared "self-hosted-model-address-setting")
                ))
                (Error [ SelfHostedProvider.SelfHostedSettingError.AddressMissing ])
                "a start with the address setting unset is refused for its address, as §P4.137 says"
        }

        test
            "a model the deployment hosts itself: a vector accepted or refused for the wrong reason, or a binding gone wrong, is reported" {
            let p = load ()

            // A vector edited as text in each place `edits` names, through `check`; every edit must land or the plant
            // proves nothing.
            let modelWith (check: Profile -> (string -> JsonElement) -> string list) (vector: string) edits =
                check p (fun file ->
                    if file.EndsWith("/" + vector + ".json") then
                        edits
                        |> List.fold
                            (fun (text: string) (from: string, into: string) ->
                                Expect.stringContains text from (sprintf "the plant must land in %s" vector)
                                text.Replace(from, into))
                            ((readVector p file).GetRawText())
                        |> fun text -> JsonDocument.Parse(text).RootElement
                    else
                        readVector p file)

            let read (path: string) =
                File.ReadAllText(Path.Combine(p.Dir, path)).Replace("\r\n", "\n")

            let planted (path: string) (from: string) (into: string) =
                let text = read path
                Expect.stringContains text from (sprintf "the plant must land in %s" path)
                JsonDocument.Parse(text.Replace(from, into)).RootElement

            let withBinding from into =
                selfHostedBindingFindings {
                    p with
                        Binding = planted "surface-binding.json" from into
                }

            let withManifest from into =
                selfHostedModelFindings
                    {
                        p with
                            Manifest = planted (Path.Combine("fixtures", "manifest.json")) from into
                    }
                    (readVector p)

            let withData from into =
                selfHostedEnvironmentFindings p (planted "environment-profile.json" from into) (readVector p)

            let whole = "self-hosted-model"
            let address = "\"address\":\"http://model-server:8000\""
            let atAddress (into: string) = [ address, sprintf "\"address\":\"%s\"" into ]

            let weights =
                "sha256:d285e27b4e87bd812f056593d3dc0a50c6fac9a1c490eb771f3cfac2cef8f2e6"

            let plants = [
                "an address carrying a user and a password",
                modelWith selfHostedModelFindings whole (atAddress "https://operator:planted@models.example.test")
                "an address carrying a query",
                modelWith selfHostedModelFindings whole (atAddress "https://models.example.test/?planted=1")
                "an address carrying a fragment",
                modelWith selfHostedModelFindings whole (atAddress "https://models.example.test/#planted")
                "an address that is not absolute",
                modelWith selfHostedModelFindings whole (atAddress "models.example.test")
                "an address of another scheme",
                modelWith selfHostedModelFindings whole (atAddress "ftp://models.example.test")
                "plain http to a dotted name",
                modelWith selfHostedModelFindings whole (atAddress "http://models.example.test")
                "an address at the metadata endpoint",
                modelWith selfHostedModelFindings whole (atAddress "http://169.254.169.254")
                "an address beside its setting",
                modelWith selfHostedModelFindings whole [
                    address, address + ",\"addressSetting\":\"MODEL_SERVER_ADDRESS\""
                ]
                "no address at all", modelWith selfHostedModelFindings whole [ address + ",", "" ]
                "a setting a name no environment can carry",
                modelWith selfHostedModelFindings "self-hosted-model-address-setting" [
                    "\"addressSetting\":\"MODEL_SERVER_ADDRESS\"", "\"addressSetting\":\"MODEL-SERVER-ADDRESS\""
                ]
                "a model name holding a space",
                modelWith selfHostedModelFindings whole [
                    "\"model\":\"chat-8b-instruct\"", "\"model\":\"chat 8b instruct\""
                ]
                "a model name past 256 characters",
                modelWith selfHostedModelFindings whole [
                    "\"model\":\"chat-8b-instruct\"", sprintf "\"model\":\"%s\"" (String.replicate 257 "m")
                ]
                "no model name", modelWith selfHostedModelFindings whole [ "\"model\":\"chat-8b-instruct\",", "" ]
                "weights in uppercase", modelWith selfHostedModelFindings whole [ weights, weights.ToUpperInvariant() ]
                "weights one digit short", modelWith selfHostedModelFindings whole [ weights, weights.Substring(0, 70) ]
                "no weights", modelWith selfHostedModelFindings whole [ sprintf "\"weights\":\"%s\"," weights, "" ]
                "a blank key secret",
                modelWith selfHostedModelFindings whole [ "\"keySecret\":\"model-server-key\"", "\"keySecret\":\" \"" ]
                "an empty list of abilities",
                modelWith selfHostedModelFindings whole [
                    "\"abilities\":[\"tools\",\"constrainedAnswers\",\"streaming\"]", "\"abilities\":[]"
                ]
                "the misplaced vector moved onto a model provider",
                modelWith selfHostedModelFindings "reject-self-hosted-model-misplaced" [
                    "\"slot\":\"embeddingProvider\",\"impl\":\"Local\"",
                    "\"slot\":\"aiProvider\",\"impl\":\"SelfHosted\""
                ]
                "the duplicate vector with its second declaration removed",
                modelWith selfHostedModelFindings "reject-self-hosted-model-duplicate" [
                    "\"id\":\"ai-model\",\"children\":[]},{\"kind\":\"selfHostedModel\",\"address\":\"https://models-b.internal.example.test\"",
                    "\"id\":\"ai-model\",\"children\":[]}],\"planted\":[{\"kind\":\"selfHostedModel\",\"address\":\"https://models-b.internal.example.test\""
                ]
                "the beside-provider vector with its vendor selection removed",
                modelWith selfHostedModelFindings "reject-self-hosted-model-beside-provider" [
                    ",{\"kind\":\"companionSelection\",\"slot\":\"aiProvider\",\"impl\":\"Claude\",\"id\":\"ai-vendor\",\"children\":[]}",
                    ""
                ]
                "the funded vector with its funding removed",
                modelWith selfHostedModelFindings "reject-self-hosted-model-funded" [
                    "{\"kind\":\"aiFunding\",\"policy\":\"strictBYOK\",\"id\":\"ai-funding\",\"children\":[]},", ""
                ]
                "an accepted vector's address setting set blank",
                withManifest
                    "\"MODEL_SERVER_ADDRESS\": \"https://models.internal.example.test\""
                    "\"MODEL_SERVER_ADDRESS\": \" \""
                "an accepted vector's address setting set to the metadata endpoint",
                withManifest
                    "\"MODEL_SERVER_ADDRESS\": \"https://models.internal.example.test\""
                    "\"MODEL_SERVER_ADDRESS\": \"http://169.254.169.254\""
                "the unresolved vector given its address",
                withManifest
                    "\"environment\": {},\n      \"description\": \"A self-hosted model whose address setting"
                    "\"environment\": {\"MODEL_SERVER_ADDRESS\": \"https://models.internal.example.test\"},\n      \"description\": \"A self-hosted model whose address setting"
                "the self-hosted vector with its declaration removed",
                selfHostedEnvironmentFindings p (environmentData p) (fun file ->
                    if file.EndsWith "/environment-self-hosted-model.json" then
                        readVector p "profile-server-app-host/environment-every-demand.json"
                    else
                        readVector p file)
                "no setting the address setting names",
                withData "\"namedBy\":\"selfHostedModel.addressSetting\"" "\"namedBy\":\"plantedModel.addressSetting\""
                "the address setting declared secret",
                withData
                    "\"provenance\":\"operator\",\"actor\":\"operator\",\"namedBy\":\"selfHostedModel.addressSetting\""
                    "\"provenance\":\"operator\",\"secret\":{\"slot\":\"MODEL_ADDRESS_SETTING\"},\"actor\":\"operator\",\"namedBy\":\"selfHostedModel.addressSetting\""
                "the model bound to a field forge does not have",
                withBinding
                    "\"type\": \"SelfHostedProvider.SelfHostedSettings\",\n        \"member\": \"Model\""
                    "\"type\": \"SelfHostedProvider.SelfHostedSettings\",\n        \"member\": \"PlantedModel\""
                "the tools ability bound to the vision field",
                withBinding "\"tools\": \"Tools\"" "\"tools\": \"Vision\""
                "an absent list bound to no value", withBinding "\"absent\": \"none\"" "\"absent\": \"planted\""
                "the weights bound with no reason and no target",
                withBinding "\"unbound\": \"No option of the provider" "\"plantedUnbound\": \"No option of the provider"
                "a refusal of the provider mapped to no class",
                withBinding
                    "\"KeySecretBlank\": \"self-hosted-model-malformed\""
                    "\"KeySecretBlank\": \"planted-class\""
                "the factory bound to a builder forge does not have",
                withBinding "\"member\": \"singleProvider\"" "\"member\": \"plantedProvider\""
                "the model member renamed in the registry",
                selfHostedBindingFindings {
                    p with
                        Registry =
                            planted
                                "registry.json"
                                "{ \"name\": \"model\", \"type\": \"string\", \"presence\": \"required\", \"refusedAs\": \"self-hosted-model-name-invalid\" }"
                                "{ \"name\": \"modelName\", \"type\": \"string\", \"presence\": \"required\", \"refusedAs\": \"self-hosted-model-name-invalid\" }"
                }
                "the kind's section renamed",
                selfHostedBindingFindings {
                    p with
                        Document = p.Document.Replace("### §P3.29 `selfHostedModel`", "### §P3.29 `plantedModel`")
                }
            ]

            for what, findings in plants do
                Expect.isNonEmpty findings (sprintf "planting %s must be reported" what)
        }

        test "a model the deployment hosts itself: every 8.22 vector keeps its bytes, its verdict and its demands" {
            // Every vector the manifest held at 8.22 declares no self-hosted model, fails none of §P4.129 to §P4.136,
            // selects each selector exactly as the 8.22 reading of §P9.1 does, and every round-trip vector declaring
            // none is the same bytes read and written again.
            let p = load ()

            let added =
                set [
                    "self-hosted-model"
                    "self-hosted-model-address-setting"
                    "environment-self-hosted-model"
                    "reject-self-hosted-model-misplaced"
                    "reject-self-hosted-model-duplicate"
                    "reject-self-hosted-model-address-invalid"
                    "reject-self-hosted-model-name-invalid"
                    "reject-self-hosted-model-weights-malformed"
                    "reject-self-hosted-model-malformed"
                    "reject-self-hosted-model-unknown-ability"
                    "reject-self-hosted-model-beside-provider"
                    "reject-self-hosted-model-funded"
                    "reject-self-hosted-model-address-unresolved"
                ]

            let earlier =
                vectorEntries p
                |> List.filter (fun e ->
                    str "id" e
                    |> Option.forall (fun id -> not (added.Contains(id.Substring(id.IndexOf '/' + 1)))))

            Expect.equal (vectorEntries p).Length (earlier.Length + added.Count) "every added vector is in the manifest"

            let selectors =
                entries "demands" (environmentData p)
                |> List.collect (fun d -> strings (prop "when" d))
                |> List.distinct

            let earlierSelects (doc: JsonElement) (selector: string) =
                match selector.Split(':', 2) with
                | [| "slot"; token |] ->
                    nodesOfKind "companionSelection" doc
                    |> List.exists (fun n -> str "slot" n = Some token)
                | _ -> selects doc selector

            let mutable roundTrips = 0

            for e in earlier do
                let file = str "file" e |> Option.defaultValue ""
                let doc = readVector p file
                let id = str "id" e |> Option.defaultValue "?"

                Expect.isEmpty (nodesOfKind "selfHostedModel" doc) (sprintf "%s declares no self-hosted model" id)

                for rule, faults in selfHostedFaults doc do
                    Expect.isEmpty faults (sprintf "%s: %s finds nothing in it" id rule)

                for selector in selectors do
                    Expect.equal
                        (selects doc selector)
                        (earlierSelects doc selector)
                        (sprintf "%s selects %s as it did at 8.22" id selector)

                if str "kind" e = Some "round-trip" then
                    let bytes = File.ReadAllBytes(Path.Combine(p.Dir, "fixtures", file))
                    use written = new MemoryStream()

                    do
                        use writer =
                            new Utf8JsonWriter(
                                written,
                                JsonWriterOptions(Encoder = Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)
                            )

                        JsonDocument.Parse(bytes).RootElement.WriteTo writer

                    Expect.sequenceEqual
                        (written.ToArray())
                        bytes
                        (sprintf "%s, read and written again, is the same bytes" id)

                    roundTrips <- roundTrips + 1

            Expect.isGreaterThan roundTrips 0 "the 8.22 round-trip vectors are read"

            Expect.equal
                (sha256Hex (
                    File.ReadAllBytes(
                        Path.Combine(p.Dir, "fixtures", "profile-server-app-host", "environment-every-demand.json")
                    )
                ))
                "971e5b810442f5f49f147bc8f780251aa79514d83e8d62d079600824eea24902"
                "the every-demand vector, the self-hosted vector's vendor twin, holds the digest it was recorded with"
        }

        test
            "ToolUp.KnowledgeStores.Postgres registration: slot, backend knob, pgvector relationalStore demand, and zero Redis demand" {
            let p = load ()
            let data = environmentData p
            let kbVector = readVector p "profile-server-app-host/knowledge-store-postgres.json"

            Expect.isTrue
                (selects kbVector "knob:KnowledgeStoreBackend=Postgres")
                "selects KnowledgeStoreBackend=Postgres"

            let demands =
                entries "demands" data
                |> List.filter (fun d -> strings (prop "when" d) |> List.contains "knob:KnowledgeStoreBackend=Postgres")

            Expect.equal demands.Length 1 "one relationalStore demand for KnowledgeStoreBackend=Postgres"
            let d = demands.Head
            Expect.equal (str "kind" d) (Some "relationalStore") "demand kind is relationalStore"
            let purpose = str "purpose" d |> Option.defaultValue ""
            Expect.stringContains purpose "pgvector" "purpose declares pgvector requirement"
            Expect.stringContains purpose "zero Redis" "purpose states Redis-free multi-replica rule"

            let carriedBy = strings (prop "carriedBy" d) |> Set.ofList

            Expect.equal
                carriedBy
                (set [
                    ConfigKeys.Names.knowledgeStoreSchema
                    ConfigKeys.Names.knowledgeStoreEmbeddingStorage
                ])
                "carriedBy names both knowledge-store config keys"

            let selectedKinds = selectedDemands data kbVector
            Expect.isTrue (List.contains "relationalStore" selectedKinds) "demands relationalStore"
            Expect.isFalse (List.contains "cache" selectedKinds) "does not demand Redis cache"
        }
    ]