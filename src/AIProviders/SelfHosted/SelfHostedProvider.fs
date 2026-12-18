// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module SelfHostedProvider

open System
open System.Net
open System.Net.Http
open System.Text.Json
open ToolUp.AI
open ToolUp.AI.Wire
open ToolUp.Platform
open ToolUp.Platform.AI
open ToolUp.Platform.Infra
open ToolUp.Platform.Secrets
open ToolUp.Platform.Transport
open ToolUp.Remoting.Json

// ─── A model the deployment hosts itself ─────────────────────────
//
// A connector for a chat-completions server the deployment runs (vLLM,
// llama.cpp's server, Ollama and the like), over the OpenAI wire mapping
// (`OpenAIProvider.Wire.fs` is compiled into this assembly; see the
// `.fsproj` link). What makes it different from the vendor connectors is
// what it refuses:
//
//   * It knows no address and no model of its own. Both come from the
//     settings, and a missing or malformed one is refused by name at start.
//   * Its client follows no redirect and uses no proxy, and goes through the
//     egress policy on the `AIProvider` surface, so a policy that admits only
//     the model's own origin is the whole of where a call can go.
//   * It claims no ability the settings do not state.
//   * No text sent or returned leaves in an error: every failure carries a
//     status and a fixed description, never the server's reply body or the
//     part of a stream that arrived.
//   * A structured answer is checked against its schema before it is
//     returned, whatever the server says it constrained.
//   * The server must say which model answered, and it must be the one the
//     settings name.

/// Stable provider identifier.
[<Literal>]
let ProviderId = "self-hosted"

/// The provider's display name.
[<Literal>]
let DisplayName = "Self-hosted model"

/// What the server is stated to do. Each is off unless the deployment says
/// it is on: the provider claims nothing it is not told.
type SelfHostedAbilities = {
    /// The server takes tool definitions and answers with tool calls.
    Tools: bool
    /// The model takes image input.
    Vision: bool
    /// The server constrains an answer to a JSON Schema sent as
    /// `response_format`. Off, the schema rides the system prompt instead;
    /// either way the answer is checked against it.
    ConstrainedAnswers: bool
    /// The server streams its reply. Off, a call that asks for a stream is
    /// served whole and the stream callback is not called.
    Streaming: bool
}

[<RequireQualifiedAccess>]
module SelfHostedAbilities =
    /// Nothing stated: a plain, whole, text-only chat.
    let none: SelfHostedAbilities = {
        Tools = false
        Vision = false
        ConstrainedAnswers = false
        Streaming = false
    }

/// Everything the provider knows about the server, as one record.
type SelfHostedSettings = {
    /// The server's root URL, under which `/v1/chat/completions` and
    /// `/v1/models` sit. Required. `https` to any admitted address; plain
    /// `http` only to a loopback or private address or a single-label host
    /// name (see `SelfHostedSettings.validate`).
    Address: string
    /// The model's name as the server reports it. Required.
    Model: string
    /// The secret-store key (`_platform` scope) holding the server's API key,
    /// sent as a bearer token. `None` sends no credential.
    KeySecret: string option
    /// What the server is stated to do.
    Abilities: SelfHostedAbilities
}

/// A setting refused at start, named.
[<RequireQualifiedAccess>]
type SelfHostedSettingError =
    /// No address is set.
    | AddressMissing
    /// The address is set and not admitted, for `reason`.
    | AddressRefused of reason: string
    /// No model is set.
    | ModelMissing
    /// The model is set and not admitted, for `reason`.
    | ModelRefused of reason: string
    /// A key secret is named, and the name is blank.
    | KeySecretBlank

[<RequireQualifiedAccess>]
module SelfHostedSettingError =
    /// The refusal as one sentence that names the setting.
    let describe (error: SelfHostedSettingError) : string =
        match error with
        | SelfHostedSettingError.AddressMissing ->
            "SelfHostedSettings.Address is missing: the provider has no address of its own."
        | SelfHostedSettingError.AddressRefused reason -> $"SelfHostedSettings.Address is refused: {reason}."
        | SelfHostedSettingError.ModelMissing ->
            "SelfHostedSettings.Model is missing: the provider has no model of its own."
        | SelfHostedSettingError.ModelRefused reason -> $"SelfHostedSettings.Model is refused: {reason}."
        | SelfHostedSettingError.KeySecretBlank ->
            "SelfHostedSettings.KeySecret names a blank secret: name one, or set None to send no credential."

[<RequireQualifiedAccess>]
module SelfHostedSettings =

    /// Settings for the server at `address` serving `model`: no key, no
    /// ability stated.
    let create (address: string) (model: string) : SelfHostedSettings = {
        Address = address
        Model = model
        KeySecret = None
        Abilities = SelfHostedAbilities.none
    }

    // Address classes a model server may sit on at all. The rest (link-local,
    // the cloud metadata endpoints, multicast, broadcast, reserved and
    // transition ranges, "this network") hold no server a deployment runs.
    let private admittedClass (addressClass: AddressClass) =
        match addressClass with
        | AddressClass.Public
        | AddressClass.Loopback
        | AddressClass.PrivateNetwork
        | AddressClass.SharedAddressSpace
        | AddressClass.UniqueLocal -> true
        | _ -> false

    // Address classes plain http is admitted to: the traffic stays on the
    // host or the deployment's own network.
    let private plainHttpClass (addressClass: AddressClass) =
        addressClass <> AddressClass.Public && admittedClass addressClass

    // A host name plain http is admitted to: `localhost`, or a single-label
    // name (a container or service name on the deployment's own network),
    // which public DNS cannot answer.
    let private localName (host: string) =
        String.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || not (host.Contains '.')

    let private addressOf (address: string) : Result<Uri, SelfHostedSettingError> =
        let refused reason =
            Error(SelfHostedSettingError.AddressRefused reason)

        if String.IsNullOrWhiteSpace address then
            Error SelfHostedSettingError.AddressMissing
        else
            match Uri.TryCreate(address.Trim(), UriKind.Absolute) with
            | false, _ -> refused "it is not an absolute URL"
            | true, uri when uri.Scheme <> Uri.UriSchemeHttp && uri.Scheme <> Uri.UriSchemeHttps ->
                refused "its scheme is neither http nor https"
            | true, uri when uri.UserInfo <> "" -> refused "it carries credentials; name the key's secret instead"
            | true, uri when uri.Query <> "" || uri.Fragment <> "" -> refused "it carries a query or a fragment"
            | true, uri ->
                let https = uri.Scheme = Uri.UriSchemeHttps

                match IPAddress.TryParse uri.DnsSafeHost with
                | true, ip ->
                    let addressClass = AddressClass.classify ip

                    if not (admittedClass addressClass) then
                        refused
                            $"it names a {AddressClass.label addressClass} address, where no model server is admitted"
                    elif https || plainHttpClass addressClass then
                        Ok uri
                    else
                        refused "plain http is admitted only to a loopback or private address; use https"
                | _ when https || localName uri.DnsSafeHost -> Ok uri
                | _ ->
                    refused
                        "plain http is admitted only to a loopback or private address, localhost or a single-label host name; use https"

    let private modelOf (model: string) : Result<string, SelfHostedSettingError> =
        if String.IsNullOrWhiteSpace model then
            Error SelfHostedSettingError.ModelMissing
        elif model.Length > 256 then
            Error(SelfHostedSettingError.ModelRefused "it is longer than 256 characters")
        elif model |> Seq.exists (fun c -> Char.IsWhiteSpace c || Char.IsControl c) then
            Error(SelfHostedSettingError.ModelRefused "it contains whitespace or a control character")
        else
            Ok model

    let internal checkedAddress (settings: SelfHostedSettings) : Result<Uri, SelfHostedSettingError list> =
        let errors = [
            match addressOf settings.Address with
            | Error e -> e
            | Ok _ -> ()
            match modelOf settings.Model with
            | Error e -> e
            | Ok _ -> ()
            match settings.KeySecret with
            | Some name when String.IsNullOrWhiteSpace name -> SelfHostedSettingError.KeySecretBlank
            | _ -> ()
        ]

        match errors, addressOf settings.Address with
        | [], Ok uri -> Ok uri
        | errors, _ -> Error errors

    /// Every refusal the settings earn, or the settings as given.
    ///
    /// The address is an absolute `http` or `https` URL with no credentials,
    /// query or fragment, on a host that is not a link-local, cloud-metadata,
    /// multicast, broadcast, reserved or transition address. Plain `http` is
    /// admitted only to a loopback, private (RFC 1918), shared (RFC 6598) or
    /// unique-local address, to `localhost`, or to a single-label host name;
    /// every other host needs `https`, because a dotted name may resolve
    /// anywhere and the text would cross it in the clear. The model is
    /// non-blank, at most 256 characters, with no whitespace or control
    /// character.
    let validate (settings: SelfHostedSettings) : Result<SelfHostedSettings, SelfHostedSettingError list> =
        checkedAddress settings |> Result.map (fun _ -> settings)

// ─── The schema check ────────────────────────────────────────────

/// The part of JSON Schema a structured answer is checked against.
module internal SchemaCheck =

    type Node = {
        Types: Set<string> option
        Properties: (string * Node) list
        Required: string list
        AdditionalProperties: bool option
        Items: Node option
        Enum: JsonElement list option
    }

    exception Outside of keyword: string * path: string

    let checkedKeywords =
        set [ "type"; "properties"; "required"; "additionalProperties"; "items"; "enum" ]

    let annotations =
        set [ "title"; "description"; "$schema"; "$id"; "$comment"; "default"; "examples" ]

    let typeNames =
        set [ "object"; "array"; "string"; "number"; "integer"; "boolean"; "null" ]

    let rec private parseNode (path: string) (schema: JsonElement) : Node =
        if schema.ValueKind <> JsonValueKind.Object then
            raise (Outside("schema", path))

        for property in schema.EnumerateObject() do
            if
                not (checkedKeywords.Contains property.Name)
                && not (annotations.Contains property.Name)
            then
                raise (Outside(property.Name, path))

        let tryGet (name: string) =
            match schema.TryGetProperty name with
            | true, value -> Some value
            | _ -> None

        let types =
            tryGet "type"
            |> Option.map (fun t ->
                let names =
                    match t.ValueKind with
                    | JsonValueKind.String -> [ t.GetString() ]
                    | JsonValueKind.Array -> [
                        for name in t.EnumerateArray() do
                            if name.ValueKind <> JsonValueKind.String then
                                raise (Outside("type", path))

                            name.GetString()
                      ]
                    | _ -> raise (Outside("type", path))

                if names |> List.exists (typeNames.Contains >> not) then
                    raise (Outside("type", path))

                Set.ofList names)

        let properties =
            match tryGet "properties" with
            | None -> []
            | Some p when p.ValueKind = JsonValueKind.Object -> [
                for member' in p.EnumerateObject() -> member'.Name, parseNode $"{path}.{member'.Name}" member'.Value
              ]
            | Some _ -> raise (Outside("properties", path))

        let required =
            match tryGet "required" with
            | None -> []
            | Some r when r.ValueKind = JsonValueKind.Array -> [
                for name in r.EnumerateArray() do
                    if name.ValueKind <> JsonValueKind.String then
                        raise (Outside("required", path))

                    name.GetString()
              ]
            | Some _ -> raise (Outside("required", path))

        let additional =
            match tryGet "additionalProperties" with
            | None -> None
            | Some a when a.ValueKind = JsonValueKind.True -> Some true
            | Some a when a.ValueKind = JsonValueKind.False -> Some false
            | Some _ -> raise (Outside("additionalProperties", path))

        let items =
            match tryGet "items" with
            | None -> None
            | Some i when i.ValueKind = JsonValueKind.Object -> Some(parseNode $"{path}[]" i)
            | Some _ -> raise (Outside("items", path))

        let enum =
            match tryGet "enum" with
            | None -> None
            | Some e when e.ValueKind = JsonValueKind.Array -> Some [ for value in e.EnumerateArray() -> value.Clone() ]
            | Some _ -> raise (Outside("enum", path))

        {
            Types = types
            Properties = properties
            Required = required
            AdditionalProperties = additional
            Items = items
            Enum = enum
        }

    /// The schema as a check, or the keyword outside the checked part and
    /// where it sits.
    let parse (schema: string) : Result<Node, AIProviderError> =
        try
            use document = JsonDocument.Parse schema
            Ok(parseNode "$" document.RootElement)
        with
        | Outside(keyword, path) ->
            Error(
                SchemaUnsupported(
                    keyword,
                    $"the schema uses '{keyword}' at {path}; this provider checks answers against type, properties, required, additionalProperties (true or false), items (one schema) and enum only"
                )
            )
        | :? JsonException -> Error(PermanentClient(0, "the schema is not valid JSON"))

    let private kindFits (typeName: string) (value: JsonElement) =
        match typeName, value.ValueKind with
        | "object", JsonValueKind.Object
        | "array", JsonValueKind.Array
        | "string", JsonValueKind.String
        | "number", JsonValueKind.Number
        | "boolean", JsonValueKind.True
        | "boolean", JsonValueKind.False
        | "null", JsonValueKind.Null -> true
        | "integer", JsonValueKind.Number ->
            match value.TryGetDecimal() with
            | true, d -> d = Math.Truncate d
            | _ -> false
        | _ -> false

    // The first place `value` does not fit `node`, as a path built from the
    // schema's own names and array indices, never from the answer's text.
    let rec private misfit (path: string) (node: Node) (value: JsonElement) : string option =
        let typeFits = node.Types |> Option.forall (Set.exists (fun t -> kindFits t value))

        let inEnum =
            node.Enum
            |> Option.forall (List.exists (fun allowed -> JsonElement.DeepEquals(allowed, value)))

        if not typeFits || not inEnum then
            Some path
        else
            match value.ValueKind with
            | JsonValueKind.Object ->
                let present (name: string) =
                    match value.TryGetProperty name with
                    | true, _ -> true
                    | _ -> false

                match node.Required |> List.tryFind (present >> not) with
                | Some name -> Some $"{path}.{name}"
                | None ->
                    let declared = node.Properties |> List.map fst |> Set.ofList

                    if
                        node.AdditionalProperties = Some false
                        && value.EnumerateObject() |> Seq.exists (fun p -> not (declared.Contains p.Name))
                    then
                        Some path
                    else
                        node.Properties
                        |> List.tryPick (fun (name, child) ->
                            match value.TryGetProperty name with
                            | true, member' -> misfit $"{path}.{name}" child member'
                            | _ -> None)
            | JsonValueKind.Array ->
                node.Items
                |> Option.bind (fun items ->
                    value.EnumerateArray()
                    |> Seq.indexed
                    |> Seq.tryPick (fun (i, element) -> misfit $"{path}[{i}]" items element))
            | _ -> None

    /// `None` when `content` is a JSON document that fits `node`; otherwise
    /// where it first does not.
    let firstMisfit (node: Node) (content: string) : string option =
        try
            use document = JsonDocument.Parse(if isNull content then "" else content.Trim())
            misfit "$" node document.RootElement
        with :? JsonException ->
            Some "$ (the answer is not a JSON document)"

// ─── Errors that carry no text ───────────────────────────────────

/// The same error with nothing the server sent and nothing streamed in it:
/// a status, and a fixed description. The errors this provider makes before
/// a request is sent carry only its own words and pass unchanged.
let rec internal withoutText (error: AIProviderError) : AIProviderError =
    match error with
    | TransientNetwork _ ->
        TransientNetwork
            "the model server could not be reached, did not answer in time, or the egress policy refused it"
    | TransientServer(status, _) -> TransientServer(status, "the model server answered with an error status")
    | PermanentClient(status, _) when status >= 300 && status < 400 ->
        PermanentClient(status, "the model server answered with a redirect, which this provider does not follow")
    | PermanentClient(status, _) when status <> 0 -> PermanentClient(status, "the model server refused the request")
    | MalformedResponse _ -> MalformedResponse "the model server's reply could not be read"
    | StreamingAborted _ -> StreamingAborted("", "the model server's reply stopped part way")
    | RetriesExhausted(attempts, last) -> RetriesExhausted(attempts, withoutText last)
    | PermanentClient _
    | UnsupportedCapability _
    | SchemaUnsupported _ -> error

// ─── The connector ───────────────────────────────────────────────

/// What one call saw of the server's word about the model that answered,
/// and whether a stream reached its end.
type private Observed(model: string) =
    member val Reported: string option = None with get, set
    member val Foreign = false with get, set
    member val Finished = false with get, set

    member this.Note(root: JsonValue) =
        match root |> JsonValue.tryMember "model" |> Option.bind JsonValue.asString with
        | Some reported when reported = model -> this.Reported <- Some reported
        | Some _ -> this.Foreign <- true
        | None -> ()

        let finish =
            root
            |> JsonValue.tryMember "choices"
            |> Option.bind (JsonValue.tryItem 0)
            |> Option.bind (JsonValue.tryMember "finish_reason")
            |> Option.bind JsonValue.asString

        if finish.IsSome then
            this.Finished <- true

/// The server's settings, checked, with the client and credential every
/// call and probe uses.
type internal Prepared = {
    Settings: SelfHostedSettings
    Root: string
    Client: HttpClient
    Credential: unit -> Async<Result<(string * string) list, AIProviderError>>
}

/// The client a self-hosted call goes out on: the egress policy on the
/// `AIProvider` surface in front of a primary that follows no redirect and
/// uses no proxy, so the policy judges the only origin a request reaches.
let internal client () : HttpClient =
    let primary = new SocketsHttpHandler(AllowAutoRedirect = false, UseProxy = false)

    let c =
        ToolUp.Platform.Compose.PlatformHttpClient.createWith EgressSurface.AIProvider primary

    c.Timeout <- TimeSpan.FromMinutes 5.0
    c

let internal prepare
    (secretStore: ISecretStore)
    (settings: SelfHostedSettings)
    : Result<Prepared, SelfHostedSettingError list> =
    SelfHostedSettings.checkedAddress settings
    |> Result.map (fun uri -> {
        Settings = settings
        Root = uri.AbsoluteUri.TrimEnd '/'
        Client = client ()
        Credential =
            match settings.KeySecret with
            | None -> fun () -> async { return Ok [] }
            | Some name ->
                Connector.secretHeader
                    (fun () -> secretStore.GetSecret(ScopeKey.PlatformContainer, name))
                    $"the key secret '{name}' the settings name is not set in the secret store"
                    (fun key -> [ "Authorization", $"Bearer {key}" ])
    })

/// The provider's capabilities: exactly the abilities stated.
let capabilities (settings: SelfHostedSettings) : AIProviderCapabilities = {
    Streaming = settings.Abilities.Streaming
    ToolUse = settings.Abilities.Tools
    Vision = settings.Abilities.Vision
    SupportsPromptCaching = false
    SupportsTriage = false
    TriageModelId = None
    ProviderName = ProviderId
    Model = settings.Model
}

/// The provider's descriptor, for `DefaultAIProviderFactory.singleProvider`:
/// the one model the settings name.
let descriptor (settings: SelfHostedSettings) : AIProviderDescriptor = {
    Id = ProviderId
    DisplayName = DisplayName
    SupportedModels = [ settings.Model ]
    DefaultModel = settings.Model
    Capabilities = capabilities settings
}

[<Literal>]
let private UnservedReason = "not the model the settings name"

type private SelfHostedAIProvider(prepared: Prepared) =
    let settings = prepared.Settings
    let abilities = settings.Abilities
    let caps = capabilities settings
    let canServe (model: string) = model = settings.Model

    let connector (observed: Observed) : Connector<OpenAIStreaming.StreamState> = {
        Capabilities = fun _ -> caps
        CanServe = canServe
        UnservedReason = UnservedReason
        IsVisionCapable = fun _ -> abilities.Vision
        StructuredOutput =
            if abilities.ConstrainedAnswers then
                StructuredOutput.Native
            else
                StructuredOutput.ViaPrompt
        Client = prepared.Client
        Credential = prepared.Credential
        Endpoint = fun _ -> Endpoint.At $"{prepared.Root}/v1/chat/completions"
        Body =
            fun call ->
                OpenAIProviderWire.callBody
                    call.Model
                    call.Messages
                    call.Tools
                    call.SystemPrompt
                    call.Streaming
                    call.Schema
        ParseResponse =
            fun _ body ->
                JsonHost.parse body |> Option.iter observed.Note
                OpenAIProviderWire.parseResponse body
        Stream =
            fun _ ->
                observed.Finished <- false
                let inner = OpenAIStreaming.processor

                {
                    Initial = inner.Initial
                    Step =
                        fun state line ->
                            if not (isNull line) && line.Trim() = "data: [DONE]" then
                                observed.Finished <- true

                            StreamProcessor.dataPayload line
                            |> Option.bind JsonHost.parse
                            |> Option.iter observed.Note

                            let next, text = inner.Step state line
                            next, (if observed.Foreign then None else text)
                    Finish =
                        fun state ->
                            let trailing, reply = inner.Finish state
                            (if observed.Foreign then None else trailing), reply
                }
        RateLimitFloor = None
        Pause = Connector.sleep
    }

    let send
        (options: AIProviderCallOptions)
        (messages: AIProviderMessage list)
        (tools: AIProviderToolDef list)
        (systemPrompt: string option)
        (schema: string option)
        (onStream: (string -> unit) option)
        (retryPolicy: RetryPolicy)
        : Async<Result<AIProviderCallResponse, AIProviderError>> =
        async {
            if not (List.isEmpty tools) && not abilities.Tools then
                return Error(UnsupportedCapability("tools", "the settings do not state that this server takes tools"))
            else
                let served, outcome =
                    ModelOverrideOutcome.resolve canServe UnservedReason settings.Model options

                let observed = Observed served
                let streaming = onStream |> Option.filter (fun _ -> abilities.Streaming)

                let request = {
                    ConfiguredModel = settings.Model
                    Model = served
                    Options = options
                    Messages = messages
                    Tools = tools
                    SystemPrompt = systemPrompt
                    Schema = schema
                    Streaming = streaming.IsSome
                }

                let! cancellationToken = Async.CancellationToken

                let! result = async {
                    try
                        return! ProviderCall.send (connector observed) request streaming retryPolicy cancellationToken
                    with
                    | :? OperationCanceledException as cancelled -> return raise cancelled
                    | ex ->
                        return
                            Error(PermanentClient(0, $"the call failed before it was answered ({ex.GetType().Name})"))
                }

                match result with
                | Error error -> return Error(withoutText error)
                | Ok _ when observed.Foreign ->
                    return
                        Error(
                            MalformedResponse "the model server reported a model other than the one the settings name"
                        )
                | Ok _ when observed.Reported.IsNone ->
                    return Error(MalformedResponse "the model server did not report which model answered")
                | Ok _ when streaming.IsSome && not observed.Finished ->
                    return Error(StreamingAborted("", "the model server's reply stopped part way"))
                | Ok response ->
                    let reported = defaultArg observed.Reported served

                    let model =
                        match outcome with
                        | ConfiguredModel _ -> ConfiguredModel reported
                        | OverrideHonoured _ -> OverrideHonoured reported
                        | OverrideFellBack(requested, _, reason) -> OverrideFellBack(requested, reported, reason)

                    return Ok { Response = response; Model = model }
        }

    let viaPrompt options messages tools systemPrompt schema retryPolicy = async {
        let answered = ref None

        let plain =
            { new IAIProvider with
                member _.Capabilities = caps

                member _.SendMessage(m, t, s, _, r) = async {
                    let! result = send options m t s None None r

                    return
                        result
                        |> Result.map (fun call ->
                            answered.Value <- Some call.Model
                            call.Response)
                }

                member _.SendStructuredMessage(_, _, _, _, _) = async {
                    return Error(UnsupportedCapability("structured-output", "served through the system prompt"))
                }
            }

        let! result = IAIProviderDefaults.sendStructuredViaFallback plain messages tools systemPrompt schema retryPolicy

        return
            result
            |> Result.map (fun response -> {
                Response = response
                Model = answered.Value |> Option.defaultValue (ConfiguredModel settings.Model)
            })
    }

    let structured options messages tools systemPrompt (schema: string) retryPolicy = async {
        match SchemaCheck.parse schema with
        | Error refusal -> return Error refusal
        | Ok check ->
            let! result =
                if abilities.ConstrainedAnswers then
                    send options messages tools systemPrompt (Some schema) None retryPolicy
                else
                    viaPrompt options messages tools systemPrompt schema retryPolicy

            return
                result
                |> Result.bind (fun call ->
                    match SchemaCheck.firstMisfit check call.Response.Content with
                    | None -> Ok call
                    | Some path ->
                        Error(
                            SchemaUnsupported(
                                "structured-output",
                                $"the answer does not fit the schema it was asked for, first at {path}; it is not quoted"
                            )
                        ))
    }

    let responseOf (call: Async<Result<AIProviderCallResponse, AIProviderError>>) = async {
        let! result = call
        return result |> Result.map _.Response
    }

    interface IAIProvider with
        member _.Capabilities = caps

        member _.SendMessage(messages, tools, systemPrompt, onStream, retryPolicy) =
            send AIProviderCallOptions.none messages tools systemPrompt None onStream retryPolicy
            |> responseOf

        member _.SendStructuredMessage(messages, tools, systemPrompt, schema, retryPolicy) =
            structured AIProviderCallOptions.none messages tools systemPrompt schema retryPolicy
            |> responseOf

    interface IAIProviderModelOverride with
        member _.SendMessageWith(options, messages, tools, systemPrompt, onStream, retryPolicy) =
            send options messages tools systemPrompt None onStream retryPolicy

        member _.SendStructuredMessageWith(options, messages, tools, systemPrompt, schema, retryPolicy) =
            structured options messages tools systemPrompt schema retryPolicy

/// A provider for the server and model `settings` name, its key (when one
/// is named) read from `secretStore` on every call; or every refusal the
/// settings earn. Call it once, at start: each provider holds its own client.
let create
    (secretStore: ISecretStore)
    (settings: SelfHostedSettings)
    : Result<IAIProvider, SelfHostedSettingError list> =
    prepare secretStore settings
    |> Result.map (fun prepared -> SelfHostedAIProvider prepared :> IAIProvider)