// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AIProviders.Tests.Tests.SelfHostedProfileTests

open System
open System.IO
open System.Reflection
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Expecto
open FSharp.Reflection
open ToolUp.Platform.Tests.Support.CompositionProfileDocument

// The composition profile's self-hosted model kind (§P2.37, §P3.29, §P4.129 to
// §P4.137), held to the provider that answers it. The rest of the profile is
// held in the Platform pack; this kind reduces to the provider's own settings,
// so its cases run where the provider is.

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
    ]