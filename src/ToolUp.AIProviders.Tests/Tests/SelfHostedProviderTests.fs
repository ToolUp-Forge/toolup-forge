// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AIProviders.Tests.Tests.SelfHostedProviderTests

// The self-hosted provider against real local model servers: Kestrel on
// loopback, answering as a chat-completions server would, and as one
// should not (a redirect, an error that repeats the request, an answer
// outside its closed list, a stream that stops half way, no server at all).
// The canary cases put marker text in the prompt, the system prompt and the
// reply, and search every error, log line, metric, trace and audit record
// the paths leave for it.

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Diagnostics.Metrics
open System.Diagnostics.Tracing
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text.Json
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Hosting.Server.Features
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open ToolUp.AI
open ToolUp.Platform
open ToolUp.Platform.AI
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.HealthChecks
open ToolUp.Platform.Testing
open ToolUp.Platform.Transport
open SelfHostedProvider

// ─── Markers ─────────────────────────────────────────────────────

let private promptMarker = "kx-prompt-canary-5d1e"
let private systemMarker = "kx-system-canary-9a7c"
let private replyMarker = "kx-reply-canary-3f2b"
let private markers = [ promptMarker; systemMarker; replyMarker ]

[<Literal>]
let private Model = "local-model-7b"

let private messages = [ AIProviderMessage.text "user" $"Summarise this: {promptMarker}" ]
let private systemPrompt = Some $"You are terse. {systemMarker}"

let private once: RetryPolicy = RetryPolicy.noRetry

let private twice: RetryPolicy = {
    RetryPolicy.noRetry with
        MaxAttempts = 2
}

// ─── A local model server ────────────────────────────────────────

type private Hit = {
    Method: string
    Path: string
    Body: string
    Authorization: string
}

/// One Kestrel server on a free loopback port, answering every request with
/// `answer` and recording what it received.
type private ModelServer(answer: Hit -> HttpContext -> Task) =
    let hits = ConcurrentQueue<Hit>()

    let app =
        let builder = WebApplication.CreateSlimBuilder()
        builder.Logging.ClearProviders() |> ignore
        builder.WebHost.UseUrls "http://127.0.0.1:0" |> ignore
        let app = builder.Build()

        RunExtensions.Run(
            app,
            RequestDelegate(fun ctx ->
                task {
                    use reader = new StreamReader(ctx.Request.Body)
                    let! body = reader.ReadToEndAsync()

                    let hit = {
                        Method = ctx.Request.Method
                        Path = ctx.Request.Path.Value
                        Body = body
                        Authorization = string ctx.Request.Headers.Authorization
                    }

                    hits.Enqueue hit
                    do! answer hit ctx
                }
                :> Task)
        )

        app.StartAsync().GetAwaiter().GetResult()
        app

    member _.Address =
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses
        |> Seq.head

    member _.Hits = List.ofSeq hits

    interface IDisposable with
        member _.Dispose() =
            app.StopAsync().GetAwaiter().GetResult()
            (app :> IDisposable).Dispose()

let private respond (status: int) (body: string) (ctx: HttpContext) : Task =
    task {
        ctx.Response.StatusCode <- status
        ctx.Response.ContentType <- "application/json"
        do! ctx.Response.WriteAsync body
    }
    :> Task

let private completion (model: string option) (content: string) =
    let modelMember =
        match model with
        | Some m -> $"\"model\":{JsonSerializer.Serialize m},"
        | None -> ""

    $"""{{"id":"c1","object":"chat.completion",{modelMember}"choices":[{{"index":0,"message":{{"role":"assistant","content":{JsonSerializer.Serialize content}}},"finish_reason":"stop"}}],"usage":{{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}}}"""

let private chunk (model: string) (content: string) (finish: string option) =
    let finishToken =
        match finish with
        | Some f -> JsonSerializer.Serialize f
        | None -> "null"

    $"""data: {{"model":{JsonSerializer.Serialize model},"choices":[{{"index":0,"delta":{{"content":{JsonSerializer.Serialize content}}},"finish_reason":{finishToken}}}]}}"""
    + "\n\n"

/// Stream `chunks`, then end as `ending` says: "done" sends a finish and
/// `[DONE]`; "eof" just stops; "abort" resets the connection.
let private stream (model: string) (chunks: string list) (ending: string) (ctx: HttpContext) : Task =
    task {
        ctx.Response.StatusCode <- 200
        ctx.Response.ContentType <- "text/event-stream"

        for text in chunks do
            do! ctx.Response.WriteAsync(chunk model text None)
            do! ctx.Response.Body.FlushAsync()

        match ending with
        | "done" ->
            do! ctx.Response.WriteAsync(chunk model "" (Some "stop"))
            do! ctx.Response.WriteAsync "data: [DONE]\n\n"
        | "abort" ->
            do! Task.Delay 50
            ctx.Abort()
        | _ -> ()
    }
    :> Task

let private answering (model: string option) (content: string) =
    fun (_: Hit) ctx -> respond 200 (completion model content) ctx

/// Answers a chat with `content` and the model list with `listed`.
let private chatAndList (content: string) (listed: string list) =
    fun (hit: Hit) ctx ->
        if hit.Path = "/v1/models" then
            let data =
                listed
                |> List.map (fun id -> $"""{{"id":{JsonSerializer.Serialize id},"object":"model"}}""")

            respond 200 $"""{{"object":"list","data":[{String.concat "," data}]}}""" ctx
        else
            respond 200 (completion (Some Model) content) ctx

/// A loopback address no server listens on.
let private deadAddress () =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    listener.Stop()
    $"http://127.0.0.1:{port}"

// ─── The provider under test ─────────────────────────────────────

let private store = TestSecretStore()

let private providerAt (settings: SelfHostedSettings) : IAIProvider =
    match SelfHostedProvider.create store settings with
    | Ok provider -> provider
    | Error errors -> failwithf "settings refused: %A" errors

let private plainAt (address: string) =
    providerAt (SelfHostedSettings.create address Model)

let private withAbilities (abilities: SelfHostedAbilities) (address: string) =
    providerAt {
        SelfHostedSettings.create address Model with
            Abilities = abilities
    }

let private run (call: Async<'T>) : 'T = call |> Async.RunSynchronously

/// Run `body` with the egress policy admitting only `origins` for the
/// platform component, and audit rows recorded to `audit`.
let private underPolicy (origins: string list) (audit: IAuditLog) (body: unit -> 'T) : 'T =
    EgressEnforcement.install (
        EgressPolicy.bind false (Some(Map.ofList [ EgressPolicy.platformComponent, EgressGrant.ofOrigins origins ]))
    )

    EgressEnforcement.bindAudit audit

    try
        body ()
    finally
        EgressEnforcement.reset ()

type private RecordingAuditLog() =
    let rows = ConcurrentQueue<string>()
    member _.Rows = List.ofSeq rows

    interface IAuditLog with
        member _.Record(scope, actor, audit) = async {
            rows.Enqueue(sprintf "%A %A %A" scope actor audit)
            return Ok()
        }

        member _.GetAuditTrail(_, _, _) = async { return [] }

// ─── Everything a call leaves behind ─────────────────────────────

type private EventCapture(lines: ConcurrentQueue<string>) =
    inherit EventListener()

    override this.OnEventSourceCreated(source) =
        if source.Name.StartsWith "System.Net" then
            this.EnableEvents(source, EventLevel.Verbose)

    override _.OnEventWritten(event) =
        let payload =
            if isNull event.Payload then
                ""
            else
                event.Payload |> Seq.map string |> String.concat " "

        lines.Enqueue $"{event.EventSource.Name} {event.EventName} {event.Message} {payload}"

/// Console output, `System.Net` event-source events, every metric
/// measurement's tags, every activity's tags, events and status, recorded
/// while it is alive.
type private Capture() =
    let lines = ConcurrentQueue<string>()
    let console = new StringWriter()
    let priorOut = Console.Out
    let priorError = Console.Error
    let events = new EventCapture(lines)
    let meters = new MeterListener()

    let activities =
        new ActivityListener(
            ShouldListenTo = (fun _ -> true),
            Sample = (fun _ -> ActivitySamplingResult.AllDataAndRecorded),
            ActivityStopped =
                (fun activity ->
                    let tags =
                        activity.TagObjects
                        |> Seq.map (fun t -> $"{t.Key}={t.Value}")
                        |> String.concat " "

                    let activityEvents =
                        activity.Events
                        |> Seq.map (fun e ->
                            let eventTags =
                                e.Tags |> Seq.map (fun t -> $"{t.Key}={t.Value}") |> String.concat " "

                            $"{e.Name} {eventTags}")
                        |> String.concat " "

                    lines.Enqueue
                        $"activity {activity.OperationName} {activity.DisplayName} {tags} {activityEvents} {activity.StatusDescription}")
        )

    do
        Console.SetOut console
        Console.SetError console

        meters.InstrumentPublished <- fun instrument listener -> listener.EnableMeasurementEvents instrument

        meters.SetMeasurementEventCallback<double>(
            MeasurementCallback<double>(fun instrument _ tags _ -> lines.Enqueue(Capture.Render(instrument, tags)))
        )

        meters.SetMeasurementEventCallback<int64>(
            MeasurementCallback<int64>(fun instrument _ tags _ -> lines.Enqueue(Capture.Render(instrument, tags)))
        )

        meters.SetMeasurementEventCallback<int>(
            MeasurementCallback<int>(fun instrument _ tags _ -> lines.Enqueue(Capture.Render(instrument, tags)))
        )

        meters.Start()
        ActivitySource.AddActivityListener activities

    /// One measurement's instrument and tags as a line.
    static member Render
        (instrument: Instrument, tags: ReadOnlySpan<Collections.Generic.KeyValuePair<string, obj>>)
        : string =
        let mutable rendered = instrument.Meter.Name + " " + instrument.Name

        for tag in tags do
            rendered <- rendered + $" {tag.Key}={tag.Value}"

        rendered

    /// Everything recorded so far.
    member _.Lines = string console :: List.ofSeq lines

    interface IDisposable with
        member _.Dispose() =
            Console.SetOut priorOut
            Console.SetError priorError
            meters.Dispose()
            activities.Dispose()
            events.Dispose()

/// Every place a marker is found in `texts`.
let private leaks (texts: string seq) = [
    for text in texts do
        for marker in markers do
            if not (isNull text) && text.Contains marker then
                marker
]

let private errorText (result: Result<'T, AIProviderError>) =
    match result with
    | Ok _ -> []
    | Error e -> [ AIProviderError.toMessage e; sprintf "%A" e ]

// ─── Settings ────────────────────────────────────────────────────

let private settingsTests =
    testList "settings" [
        test "a missing address and a missing model are refused, each by name" {
            match SelfHostedSettings.validate (SelfHostedSettings.create "" " ") with
            | Ok _ -> failtest "refused"
            | Error errors ->
                Expect.containsAll
                    errors
                    [ SelfHostedSettingError.AddressMissing; SelfHostedSettingError.ModelMissing ]
                    "both named"

                let described =
                    errors |> List.map SelfHostedSettingError.describe |> String.concat " "

                Expect.stringContains described "SelfHostedSettings.Address" "names the address"
                Expect.stringContains described "SelfHostedSettings.Model" "names the model"
        }

        test "a provider is not built from settings that are refused" {
            Expect.isError (SelfHostedProvider.create store (SelfHostedSettings.create "" Model)) "no address"

            Expect.isError
                (SelfHostedProviderHealth.create store (SelfHostedSettings.create "http://10.0.0.1" ""))
                "no model"
        }

        testList "addresses refused" [
            for address in
                [
                    "models"
                    "ftp://10.0.0.1"
                    "http://user:secret@10.0.0.1"
                    "http://10.0.0.1/?debug=1"
                    "http://10.0.0.1/#x"
                    "http://169.254.169.254"
                    "https://169.254.169.254"
                    "http://0.0.0.0:8000"
                    "http://224.0.0.1"
                    "http://8.8.8.8:8000"
                    "http://models.example.com:8000"
                ] ->
                test address {
                    match SelfHostedSettings.validate (SelfHostedSettings.create address Model) with
                    | Error [ SelfHostedSettingError.AddressRefused _ ] -> ()
                    | other -> failtestf "expected the address refused, got %A" other
                }
        ]

        testList "addresses admitted" [
            for address in
                [
                    "http://127.0.0.1:8000"
                    "http://[::1]:8000"
                    "http://localhost:11434"
                    "http://10.1.2.3:8000"
                    "http://192.168.0.20"
                    "http://100.64.1.1:8000"
                    "http://vllm:8000"
                    "https://models.example.com"
                    "https://8.8.8.8"
                ] ->
                test address {
                    Expect.isOk (SelfHostedSettings.validate (SelfHostedSettings.create address Model)) "admitted"
                }
        ]

        test "a model with whitespace and a blank key secret are refused by name" {
            let settings = {
                SelfHostedSettings.create "http://10.0.0.1" "two words" with
                    KeySecret = Some " "
            }

            match SelfHostedSettings.validate settings with
            | Error [ SelfHostedSettingError.ModelRefused _; SelfHostedSettingError.KeySecretBlank ] -> ()
            | other -> failtestf "expected the model and key refused, got %A" other
        }

        test "no ability is claimed that is not stated" {
            let provider = plainAt "http://10.0.0.1:8000"
            let caps = provider.Capabilities
            Expect.isFalse caps.Streaming "streaming"
            Expect.isFalse caps.ToolUse "tools"
            Expect.isFalse caps.Vision "vision"
            Expect.isFalse caps.SupportsTriage "triage"
            Expect.isNone caps.TriageModelId "no cheaper model"
            Expect.equal caps.Model Model "the named model"

            let descriptor =
                SelfHostedProvider.descriptor (SelfHostedSettings.create "http://10.0.0.1" Model)

            Expect.equal descriptor.SupportedModels [ Model ] "one model"
        }
    ]

// ─── Calls ───────────────────────────────────────────────────────

let private callTests =
    testList "calls" [
        test "a policy admitting only the model's address completes a call, whole and streamed, with no credential" {
            use server =
                new ModelServer(fun hit ctx ->
                    if hit.Body.Contains "\"stream\":true" then
                        stream Model [ "hello "; "there" ] "done" ctx
                    else
                        respond 200 (completion (Some Model) "hello there") ctx)

            let audit = RecordingAuditLog()

            underPolicy [ server.Address ] audit (fun () ->
                let whole =
                    (plainAt server.Address).SendMessage(messages, [], systemPrompt, None, once)
                    |> run

                match whole with
                | Ok r -> Expect.equal r.Content "hello there" "whole"
                | Error e -> failtestf "whole call failed: %A" e

                let deltas = ResizeArray<string>()

                let streamed =
                    (withAbilities
                        {
                            SelfHostedAbilities.none with
                                Streaming = true
                        }
                        server.Address)
                        .SendMessage(messages, [], systemPrompt, Some deltas.Add, once)
                    |> run

                match streamed with
                | Ok r -> Expect.equal r.Content "hello there" "streamed"
                | Error e -> failtestf "streamed call failed: %A" e

                Expect.equal (String.concat "" deltas) "hello there" "the deltas arrived")

            Expect.isEmpty audit.Rows "nothing refused"

            Expect.all server.Hits (fun h -> h.Authorization = "") "no credential sent"
            Expect.all server.Hits (fun h -> h.Path = "/v1/chat/completions") "the chat route"
        }

        test "a call says which model the server reports answered" {
            use server = new ModelServer(answering (Some Model) "ok")

            match
                (plainAt server.Address).SendMessageWith(AIProviderCallOptions.none, messages, [], None, None, once)
                |> run
            with
            | Ok r -> Expect.equal r.Model (ConfiguredModel Model) "the server's word"
            | Error e -> failtestf "failed: %A" e
        }

        test "a per-call model the settings do not name is not served" {
            use server = new ModelServer(answering (Some Model) "ok")

            match
                (plainAt server.Address)
                    .SendMessageWith(AIProviderCallOptions.forModel "gpt-4o", messages, [], None, None, once)
                |> run
            with
            | Ok r ->
                Expect.isTrue (ModelOverrideOutcome.fellBack r.Model) "reported as not served"
                Expect.equal (ModelOverrideOutcome.served r.Model) Model "served on the named model"
            | Error e -> failtestf "failed: %A" e

            Expect.all server.Hits (fun h -> h.Body.Contains $"\"model\":\"{Model}\"") "the request names the model"
        }

        test "a named key is sent as a bearer token; a named key that is not set sends nothing" {
            use server = new ModelServer(answering (Some Model) "ok")
            let keyed = TestSecretStore()
            keyed.Seed(ScopeKey.PlatformContainer, "MODEL_SERVER_KEY", "k-123")

            let settings = {
                SelfHostedSettings.create server.Address Model with
                    KeySecret = Some "MODEL_SERVER_KEY"
            }

            let provider =
                SelfHostedProvider.create keyed settings |> Result.defaultWith (failwithf "%A")

            Expect.isOk (provider.SendMessage(messages, [], None, None, once) |> run) "keyed call"
            Expect.equal (server.Hits |> List.map _.Authorization) [ "Bearer k-123" ] "bearer"

            let unset =
                SelfHostedProvider.create (TestSecretStore()) settings
                |> Result.defaultWith (failwithf "%A")

            match unset.SendMessage(messages, [], None, None, once) |> run with
            | Error(PermanentClient(0, _)) -> ()
            | other -> failtestf "expected a refusal before sending, got %A" other

            Expect.equal server.Hits.Length 1 "nothing more was sent"
        }

        test "a redirect to a second address is refused, and the second address receives nothing" {
            use second = new ModelServer(answering (Some Model) "from the second address")

            use first =
                new ModelServer(fun _ ctx ->
                    ctx.Response.StatusCode <- 307
                    ctx.Response.Headers.Location <- $"{second.Address}/v1/chat/completions"
                    Task.CompletedTask)

            let audit = RecordingAuditLog()

            let check result =
                match result with
                | Error(PermanentClient(307, _)) -> ()
                | other -> failtestf "expected the redirect refused, got %A" other

            check ((plainAt first.Address).SendMessage(messages, [], None, None, once) |> run)

            underPolicy [ first.Address ] audit (fun () ->
                check ((plainAt first.Address).SendMessage(messages, [], None, None, once) |> run))

            Expect.equal first.Hits.Length 2 "the first address was asked"
            Expect.isEmpty second.Hits "the second address received nothing"
        }

        test "the client uses no proxy, so a configured proxy receives nothing" {
            use proxy = new ModelServer(answering (Some Model) "from the proxy")
            use server = new ModelServer(answering (Some Model) "direct")

            let prior = HttpClient.DefaultProxy

            HttpClient.DefaultProxy <-
                { new IWebProxy with
                    member _.Credentials
                        with get () = null
                        and set _ = ()

                    member _.GetProxy _ = Uri proxy.Address
                    member _.IsBypassed _ = false
                }

            try
                match (plainAt server.Address).SendMessage(messages, [], None, None, once) |> run with
                | Ok r -> Expect.equal r.Content "direct" "answered directly"
                | Error e -> failtestf "failed: %A" e
            finally
                HttpClient.DefaultProxy <- prior

            Expect.isEmpty proxy.Hits "the proxy received nothing"
        }

        test "tools are refused when the settings do not state them, and nothing is sent" {
            use server = new ModelServer(answering (Some Model) "ok")

            let tool: AIProviderToolDef = {
                Name = "lookup"
                Description = "d"
                InputSchema = """{"type":"object"}"""
            }

            match
                (plainAt server.Address).SendMessage(messages, [ tool ], None, None, once)
                |> run
            with
            | Error(UnsupportedCapability("tools", _)) -> ()
            | other -> failtestf "expected tools refused, got %A" other

            Expect.isEmpty server.Hits "nothing sent"
        }

        test "a reply naming another model is refused, and a stream naming one forwards nothing" {
            use server =
                new ModelServer(fun hit ctx ->
                    if hit.Body.Contains "\"stream\":true" then
                        stream "another-model" [ "text" ] "done" ctx
                    else
                        respond 200 (completion (Some "another-model") "text") ctx)

            match (plainAt server.Address).SendMessage(messages, [], None, None, once) |> run with
            | Error(MalformedResponse _) -> ()
            | other -> failtestf "expected a refusal, got %A" other

            let deltas = ResizeArray<string>()

            let streaming =
                withAbilities
                    {
                        SelfHostedAbilities.none with
                            Streaming = true
                    }
                    server.Address

            match streaming.SendMessage(messages, [], None, Some deltas.Add, once) |> run with
            | Error(MalformedResponse _) -> ()
            | other -> failtestf "expected a refusal, got %A" other

            Expect.isEmpty deltas "nothing forwarded"
        }

        test "a reply that does not say which model answered is refused" {
            use server = new ModelServer(answering None "text")

            match (plainAt server.Address).SendMessage(messages, [], None, None, once) |> run with
            | Error(MalformedResponse _) -> ()
            | other -> failtestf "expected a refusal, got %A" other
        }

        test "a stream that stops half way, cleanly or by reset, is aborted with no partial text in the error" {
            for ending in [ "eof"; "abort" ] do
                use server =
                    new ModelServer(fun _ ctx -> stream Model [ "first "; replyMarker ] ending ctx)

                let deltas = ResizeArray<string>()

                let provider =
                    withAbilities
                        {
                            SelfHostedAbilities.none with
                                Streaming = true
                        }
                        server.Address

                match provider.SendMessage(messages, [], None, Some deltas.Add, once) |> run with
                | Error(StreamingAborted(partial, _)) -> Expect.equal partial "" $"{ending}: no partial text"
                | other -> failtestf "%s: expected aborted, got %A" ending other
        }

        test "a server that cannot be reached is a fixed transient failure" {
            match (plainAt (deadAddress ())).SendMessage(messages, [], None, None, once) |> run with
            | Error(TransientNetwork detail) ->
                Expect.stringContains detail "could not be reached" "a fixed description"
            | other -> failtestf "expected unreachable, got %A" other
        }

        test "a stream the caller cancels part way leaves none of its text in what is raised or returned" {
            // Set when the caller's cancellation reaches the server as an aborted request: a provider that
            // stopped reading but left the request running would leave it unset until the server gave up.
            let aborted = TaskCompletionSource()

            use server =
                new ModelServer(fun _ ctx ->
                    task {
                        ctx.Response.StatusCode <- 200
                        ctx.Response.ContentType <- "text/event-stream"
                        do! ctx.Response.WriteAsync(chunk Model replyMarker None)
                        do! ctx.Response.Body.FlushAsync()

                        try
                            do! Task.Delay(TimeSpan.FromSeconds 30.0, ctx.RequestAborted)
                        with _ ->
                            if ctx.RequestAborted.IsCancellationRequested then
                                aborted.TrySetResult() |> ignore
                    }
                    :> Task)

            use cancel = new Threading.CancellationTokenSource()

            let provider =
                withAbilities
                    {
                        SelfHostedAbilities.none with
                            Streaming = true
                    }
                    server.Address

            let call =
                provider.SendMessage(messages, [], systemPrompt, Some(fun _ -> cancel.Cancel()), once)

            let outcome =
                try
                    match Async.RunSynchronously(call, cancellationToken = cancel.Token) with
                    | Ok _ -> failtest "a cancelled stream returned an answer"
                    | Error e -> [ AIProviderError.toMessage e; sprintf "%A" e ]
                with :? OperationCanceledException as cancelled -> [ cancelled.ToString() ]

            Expect.isTrue cancel.IsCancellationRequested "the stream reached the caller before it was cancelled"
            Expect.isEmpty (leaks outcome) "no marker in what was raised or returned"

            Expect.isTrue
                (aborted.Task.Wait(TimeSpan.FromSeconds 10.0))
                "the cancellation reached the model server: the request was aborted, not left running"
        }
    ]

// ─── Closed lists ────────────────────────────────────────────────

let private colourSchema =
    """{"type":"object","properties":{"colour":{"type":"string","enum":["red","green"]}},"required":["colour"],"additionalProperties":false}"""

let private structuredTests =
    testList "closed lists" [
        for constrained in [ true; false ] ->
            testList (if constrained then "constrained" else "through the prompt") [
                let provider address =
                    withAbilities
                        {
                            SelfHostedAbilities.none with
                                ConstrainedAnswers = constrained
                        }
                        address

                yield test "an answer inside the list is returned" {
                    use server = new ModelServer(answering (Some Model) """{"colour":"red"}""")

                    match
                        (provider server.Address).SendStructuredMessage(messages, [], None, colourSchema, once)
                        |> run
                    with
                    | Ok r -> Expect.equal r.Content """{"colour":"red"}""" "returned"
                    | Error e -> failtestf "failed: %A" e

                    let body = (List.exactlyOne server.Hits).Body

                    Expect.equal
                        (body.Contains "response_format")
                        constrained
                        "the schema is sent only when constrained"
                }

                for index, answer in
                    List.indexed [
                        $$"""{"colour":"{{replyMarker}}"}"""
                        $$"""{"colour":"red","{{replyMarker}}":1}"""
                        """{"shade":"red"}"""
                        replyMarker
                    ] ->
                    test $"an answer outside the schema is refused without quoting it ({index})" {
                        use server = new ModelServer(answering (Some Model) answer)

                        let result =
                            (provider server.Address).SendStructuredMessage(messages, [], None, colourSchema, once)
                            |> run

                        match result with
                        | Error(SchemaUnsupported _) -> ()
                        | other -> failtestf "expected refused, got %A" other

                        Expect.isEmpty (leaks (errorText result)) "not quoted"
                    }

                yield test "a schema using a keyword outside the checked part is refused before sending" {
                    use server = new ModelServer(answering (Some Model) "{}")

                    match
                        (provider server.Address)
                            .SendStructuredMessage(messages, [], None, """{"oneOf":[{"type":"string"}]}""", once)
                        |> run
                    with
                    | Error(SchemaUnsupported("oneOf", _)) -> ()
                    | other -> failtestf "expected refused, got %A" other

                    Expect.isEmpty server.Hits "nothing sent"
                }
            ]
    ]

// ─── Health ──────────────────────────────────────────────────────

let private healthTests =
    testList "health" [
        test "the probe lists the model and sends no prompt" {
            use server = new ModelServer(chatAndList "x" [ "other"; Model ])

            let probe =
                SelfHostedProviderHealth.create store (SelfHostedSettings.create server.Address Model)
                |> Result.defaultWith (failwithf "%A")

            Expect.equal (probe.Check() |> run) Healthy "healthy"
            let hit = List.exactlyOne server.Hits
            Expect.equal (hit.Method, hit.Path, hit.Body) ("GET", "/v1/models", "") "a model list request, no body"
        }

        test "a server that does not list the model, or cannot be reached, is unhealthy" {
            use server = new ModelServer(chatAndList "x" [ "other" ])

            let probe address =
                SelfHostedProviderHealth.create store (SelfHostedSettings.create address Model)
                |> Result.defaultWith (failwithf "%A")

            match (probe server.Address).Check() |> run with
            | Unhealthy message -> Expect.stringContains message "does not list" "named"
            | other -> failtestf "expected unhealthy, got %A" other

            match (probe (deadAddress ())).Check() |> run with
            | Unhealthy message -> Expect.stringContains message "could not be reached" "named"
            | other -> failtestf "expected unhealthy, got %A" other
        }
    ]

// ─── The canary ──────────────────────────────────────────────────

/// Every failing path, and the success paths, with markers in the prompt,
/// the system prompt and the reply: what the calls returned, and what the
/// run left in the console, the `System.Net` events, the metrics, the
/// traces, the audit log and the egress denial ledger.
let private canaryRun () : string list * string list * int =
    use capture = new Capture()
    let audit = RecordingAuditLog()
    let texts = ResizeArray<string>()
    let mutable paths = 0

    let note (result: Result<'T, AIProviderError>) =
        paths <- paths + 1
        texts.AddRange(errorText result)

    let streaming = {
        SelfHostedAbilities.none with
            Streaming = true
    }

    let echo status =
        fun (hit: Hit) ctx ->
            respond status $"""{{"error":{{"message":{JsonSerializer.Serialize("you sent " + hit.Body)}}}}}""" ctx

    // An error that repeats the request, refused and retried.
    for status in [ 400; 422; 500; 503 ] do
        use server = new ModelServer(echo status)

        note (
            (plainAt server.Address).SendMessage(messages, [], systemPrompt, None, twice)
            |> run
        )

        note (
            (withAbilities streaming server.Address).SendMessage(messages, [], systemPrompt, Some ignore, twice)
            |> run
        )

    // A redirect whose body repeats the request.
    use second = new ModelServer(answering (Some Model) replyMarker)

    use redirecting =
        new ModelServer(fun hit ctx ->
            ctx.Response.StatusCode <- 307
            ctx.Response.Headers.Location <- $"{second.Address}/v1/chat/completions"
            ctx.Response.WriteAsync("moved: " + hit.Body))

    note (
        (plainAt redirecting.Address).SendMessage(messages, [], systemPrompt, None, once)
        |> run
    )

    // A reply that is not JSON, and one that is JSON of the wrong shape.
    use garbled =
        new ModelServer(fun _ ctx -> respond 200 $"not json {replyMarker}" ctx)

    note (
        (plainAt garbled.Address).SendMessage(messages, [], systemPrompt, None, once)
        |> run
    )

    // The model the server reports carries the reply.
    use foreign = new ModelServer(answering (Some replyMarker) replyMarker)

    note (
        (plainAt foreign.Address).SendMessage(messages, [], systemPrompt, None, once)
        |> run
    )

    note (
        (withAbilities streaming foreign.Address).SendMessage(messages, [], systemPrompt, Some ignore, once)
        |> run
    )

    // A stream that stops half way, cleanly and by reset.
    for ending in [ "eof"; "abort" ] do
        use halfway =
            new ModelServer(fun _ ctx -> stream Model [ "first "; replyMarker ] ending ctx)

        note (
            (withAbilities streaming halfway.Address).SendMessage(messages, [], systemPrompt, Some ignore, twice)
            |> run
        )

    // An answer outside its closed list, constrained and through the prompt.
    use outside =
        new ModelServer(answering (Some Model) $$"""{"colour":"{{replyMarker}}"}""")

    for constrained in [ true; false ] do
        note (
            (withAbilities
                {
                    SelfHostedAbilities.none with
                        ConstrainedAnswers = constrained
                }
                outside.Address)
                .SendStructuredMessage(messages, [], systemPrompt, colourSchema, once)
            |> run
        )

    // No server at all.
    note (
        (plainAt (deadAddress ())).SendMessage(messages, [], systemPrompt, None, twice)
        |> run
    )

    // The policy refuses the model's address.
    use refused = new ModelServer(answering (Some Model) replyMarker)

    underPolicy [ "https://elsewhere.example" ] audit (fun () ->
        note (
            (plainAt refused.Address).SendMessage(messages, [], systemPrompt, None, once)
            |> run
        )

        texts.AddRange(EgressEnforcement.recentDenials () |> List.map (sprintf "%A")))

    // Success, whole and streamed, under a policy admitting the model only.
    use answering' =
        new ModelServer(fun hit ctx ->
            if hit.Body.Contains "\"stream\":true" then
                stream Model [ "a "; replyMarker ] "done" ctx
            else
                respond 200 (completion (Some Model) replyMarker) ctx)

    underPolicy [ answering'.Address ] audit (fun () ->
        note (
            (plainAt answering'.Address).SendMessage(messages, [], systemPrompt, None, once)
            |> run
        )

        note (
            (withAbilities streaming answering'.Address).SendMessage(messages, [], systemPrompt, Some ignore, once)
            |> run
        ))

    // The health probe of a server whose model list carries the reply.
    use listing = new ModelServer(chatAndList replyMarker [ replyMarker ])

    for address in [ listing.Address; garbled.Address; deadAddress () ] do
        let probe =
            SelfHostedProviderHealth.create store (SelfHostedSettings.create address Model)
            |> Result.defaultWith (failwithf "%A")

        paths <- paths + 1
        texts.Add(sprintf "%A" (probe.Check() |> run))

    List.ofSeq texts @ audit.Rows @ capture.Lines, capture.Lines, paths

let private canaryTests =
    testList "the canary" [
        test "no marker sent or returned is found in any error, log line, metric, trace or audit record" {
            let texts, captured, paths = canaryRun ()
            Expect.isGreaterThanOrEqual paths 20 "every path ran"

            Expect.exists captured (fun line -> line.StartsWith "System.Net.Http http.client") "metrics were recorded"

            Expect.exists captured (fun line -> line.StartsWith "activity System.Net.Http") "traces were recorded"

            Expect.exists captured (fun line -> line.StartsWith "System.Net.Http RequestStart") "events were recorded"
            Expect.isEmpty (leaks texts) "no marker found"
        }

        test "the search finds a marker when one is there: the OpenAI connector's error over the same server" {
            use server =
                new ModelServer(fun hit ctx ->
                    respond 400 $"""{{"error":{{"message":"you sent {hit.Body.Replace("\"", "'")}"}}}}""" ctx)

            let client = new HttpClient(BaseAddress = Uri server.Address)

            let openAI =
                ConnectorProvider(OpenAIProvider.connector client (fun () -> async { return Some "k" }), Model)
                :> IAIProvider

            let result = openAI.SendMessage(messages, [], systemPrompt, None, once) |> run
            Expect.isNonEmpty (leaks (errorText result)) "the unredacted error carries the prompt"
        }
    ]

let tests =
    testList "SelfHosted" [ settingsTests; callTests; structuredTests; healthTests; canaryTests ]