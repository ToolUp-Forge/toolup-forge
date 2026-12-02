module MyDataPlatform.Tests.EndToEnd

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open ToolUp.Platform
open ToolUp.AuthProviders
open MyDataPlatform.Server
open MyDataPlatform.Tests.Scripted
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose
open ToolUp.KnowledgeBase.Server

// ─── The whole application, end to end, on a loopback port ────────
//
// The synthetic delivery is uploaded through the module's API, both fact
// tables are written, the daily report is generated with every number
// resolving to a fact, and the gated report page refuses an anonymous
// reader while serving one who holds access; a chat answer's figures are
// checked against the facts its turn read. Only the model and the
// embedder are replaced; everything else is the composition `Program.fs`
// runs.

/// The local run's identity: forge's dev-only header provider, with a
/// bootstrap team whose owner is the analyst.
[<Literal>]
let private Analyst = "analyst"

let private freePort () =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    listener.Stop()
    port

/// Completes when the host has started, and stops it on request.
type private Lifetime(lifetime: IHostApplicationLifetime, started: TaskCompletionSource<IHostApplicationLifetime>) =
    interface IHostedService with
        member _.StartAsync _ =
            lifetime.ApplicationStarted.Register(fun () -> started.TrySetResult lifetime |> ignore)
            |> ignore

            Task.CompletedTask

        member _.StopAsync _ = Task.CompletedTask

let private withLifetime (started: TaskCompletionSource<IHostApplicationLifetime>) (app: ServerApp) =
    let register (s: IServiceCollection) =
        s.AddSingleton<IHostedService>(fun sp ->
            Lifetime(sp.GetRequiredService<IHostApplicationLifetime>(), started) :> IHostedService)
        |> ignore

        s

    let ext = app.Extensions

    {
        app with
            Extensions = {
                ext with
                    ServiceConfig =
                        match ext.ServiceConfig with
                        | None -> Some register
                        | Some first -> Some(first >> register)
            }
    }

/// Host the application in a temporary data root and hand `body` a client
/// on its port; the host is stopped whatever `body` does.
let private withHost (body: HttpClient -> unit) =
    let root =
        Path.Combine(Path.GetTempPath(), "dataplatform-e2e-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    let port = freePort ()

    // The local run's settings, exactly as `--local` applies them: one team
    // owned by the analyst, secrets encrypted under a fresh key, and the
    // dev-only acknowledgements a header identity needs to boot.
    for name, value in LocalRun.settings (sprintf "http://127.0.0.1:%d" port) do
        Environment.SetEnvironmentVariable(name, value)

    Environment.SetEnvironmentVariable("TOOLUP_AUTH_MODE", null)
    Environment.SetEnvironmentVariable("TOOLUP_INITIAL_TEAM_ID", "trading")
    Environment.SetEnvironmentVariable("TOOLUP_INITIAL_PLATFORM_ADMIN", Analyst)

    Environment.SetEnvironmentVariable(
        "TOOLUP_SECRETS_MASTER_KEY",
        Convert.ToBase64String(Security.Cryptography.RandomNumberGenerator.GetBytes 32)
    )

    ReferenceData.verify ()

    let logger = ConsoleLogger.fromEnv ()

    let config =
        Composition.configure
            {
                ServerConfig.fromEnv logger ServerConfigOverrides.empty with
                    Port = port
            }
            (Path.Combine(AppContext.BaseDirectory, "content"))

    let storage = Companions.blobStorage (Path.Combine(root, "blobs"))
    let secrets = Companions.secretStore (Path.Combine(root, "secrets"))
    let started = TaskCompletionSource<IHostApplicationLifetime>()

    let app =
        Composition.build {
            Config = config
            Storage = storage
            Secrets = secrets
            ProviderProfile = Companions.providerProfile storage
            AIProviderFactory = ScriptedFactory(ScriptedModel())
            Embedder = constantEmbedder
            Auth = AuthProvider.fromEnv logger OidcAuthProvider.fromConfig
            SignIn = None
        }
        |> withLifetime started

    let running =
        Task.Factory.StartNew((fun () -> ServerApp.run app), TaskCreationOptions.LongRunning)

    let first =
        Task.WhenAny(started.Task :> Task, running :> Task, Task.Delay(TimeSpan.FromSeconds 120.0))
        |> Async.AwaitTask
        |> Async.RunSynchronously

    if not (obj.ReferenceEquals(first, started.Task)) then
        if running.IsFaulted then
            raise running.Exception

        failtestf "the host did not start within 120 s (exited: %b)" running.IsCompleted

    use client =
        new HttpClient(
            new HttpClientHandler(AllowAutoRedirect = false, UseCookies = false),
            BaseAddress = Uri(sprintf "http://127.0.0.1:%d" port)
        )

    try
        body client
    finally
        started.Task.Result.StopApplication()
        running.Wait(TimeSpan.FromSeconds 30.0) |> ignore

let private send (client: HttpClient) (request: HttpRequestMessage) (asUser: string option) =
    asUser |> Option.iter (fun user -> request.Headers.Add("X-User-Id", user))

    let response = client.Send request
    let text = response.Content.ReadAsStringAsync().Result
    response.StatusCode, text

let private page (client: HttpClient) (path: string) (asUser: string option) =
    let request = new HttpRequestMessage(HttpMethod.Get, path)
    request.Headers.Accept.ParseAdd "text/html"
    send client request asUser

let private upload (client: HttpClient) (fileName: string) (csv: string) =
    let request =
        new HttpRequestMessage(
            HttpMethod.Post,
            "/api/DailyTradeApi/Upload",
            Content =
                new StringContent(
                    JsonSerializer.Serialize [| {| FileName = fileName; Csv = csv |} |],
                    Encoding.UTF8,
                    "application/json"
                )
        )

    send client request (Some Analyst)

let private syntheticDelivery () =
    File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "daily-trade.synthetic.csv"))

/// Call one method of the assistant's API as the analyst, over its JSON wire:
/// the argument is the one element of the body's array.
let private assistant (client: HttpClient) (method: string) (argument: obj) =
    let request =
        new HttpRequestMessage(
            HttpMethod.Post,
            "/api/AIAssistantApi/" + method,
            Content = new StringContent(JsonSerializer.Serialize [| argument |], Encoding.UTF8, "application/json")
        )

    let status, body = send client request (Some Analyst)
    Expect.equal status HttpStatusCode.OK (sprintf "%s is answered: %s" method body)
    JsonDocument.Parse(body).RootElement

/// Ask the assistant `question` in a new conversation, wait for the turn to
/// finish, and return the reply as the conversation records it.
let private ask (client: HttpClient) (question: string) =
    let conversationId = Guid.NewGuid()

    let task =
        assistant client "SubmitMessage" {|
            ConversationId = conversationId
            Content = question
            ActiveModule = null
            ActivePage = null
            ActivePageNarrative = null
            OverrideProviderLabel = null
            Surface = "FullPage"
            RetrievalFilters = null
        |}

    let taskId = task.GetProperty("TaskId").GetString()

    let rec await attempts =
        let status = assistant client "GetTaskStatus" taskId

        let finished =
            status.ValueKind = JsonValueKind.Object
            && (let s = status.GetProperty "Status"

                if s.ValueKind = JsonValueKind.Object then
                    failtestf "the turn failed: %s" (s.GetRawText())

                s.GetString() = "AITaskCompleted")

        if not finished then
            if attempts = 0 then
                failtestf "the turn to %s did not finish" question

            Thread.Sleep 100
            await (attempts - 1)

    await 600

    assistant client "GetConversation" (conversationId.ToString())
    |> _.EnumerateArray()
    |> Seq.filter (fun m -> m.GetProperty("Participant").GetString() = "AIAssistant")
    |> Seq.tryLast
    |> Option.defaultWith (fun () -> failtestf "no reply to %s was recorded" question)

/// The gate's verdict on a reply: its mode, and how many of its numbers no
/// class admitted.
let private verdictOf (reply: JsonElement) =
    match reply.GetProperty "Verification" with
    | v when v.ValueKind = JsonValueKind.Object ->
        v.GetProperty("Mode").GetString(), v.GetProperty("Unmatched").GetInt32()
    | _ -> failtestf "the reply carries no verdict: %s" (reply.GetRawText())

let tests =
    testSequenced
    <| testList "the application, end to end" [
        testCase "a delivery becomes facts and a grounded report, served only to its readers"
        <| fun () ->
            withHost (fun client ->
                let status, body = upload client "daily-trade.synthetic.csv" (syntheticDelivery ())
                Expect.equal status HttpStatusCode.OK (sprintf "the upload is answered: %s" body)

                let result = JsonDocument.Parse(body).RootElement.GetProperty "Result"

                Expect.isTrue
                    (result.GetProperty("Accepted").GetBoolean())
                    (sprintf "the synthetic delivery is accepted: %s" body)

                let tables =
                    result.GetProperty("Tables").EnumerateArray()
                    |> Seq.map (fun t -> t.GetProperty("TableId").GetString(), t.GetProperty("Rows").GetInt32())
                    |> Map.ofSeq

                Expect.equal
                    tables
                    (Map [ "trade.channel", 12; "trade.site", 4 ])
                    "both fact tables are written, one row per subject per day"

                let narratives =
                    result.GetProperty("Narratives").EnumerateArray()
                    |> Seq.map _.GetString()
                    |> List.ofSeq

                Expect.exists
                    narratives
                    (fun n -> n.StartsWith "daily-trading-report: published")
                    (sprintf "the daily report is published with every figure grounded: %A" narratives)

                let anonymous, anonymousBody = page client "/insights/latest" None
                Expect.equal anonymous HttpStatusCode.Unauthorized "an anonymous reader is refused the report"

                Expect.isFalse (anonymousBody.Contains "Headline by site") "and is shown none of it"

                let reader, readerBody = page client "/insights/latest" (Some Analyst)
                Expect.equal reader HttpStatusCode.OK "a reader with access is served the report"
                Expect.stringContains readerBody "Headline by site" "the report's sections are rendered"
                Expect.stringContains readerBody "uk-web" "with the model's grounded paragraph")

        testCase "the assistant's figures are checked in Strict: an invented one is withheld, recorded ones stand"
        <| fun () ->
            withHost (fun client ->
                let status, body = upload client "daily-trade.synthetic.csv" (syntheticDelivery ())
                Expect.equal status HttpStatusCode.OK (sprintf "the upload is answered: %s" body)

                let grounded = ask client GroundedQuestion
                let groundedText = grounded.GetProperty("Content").GetString()
                let mode, unmatched = verdictOf grounded
                Expect.equal mode "Strict" "the template composes the gate in Strict"

                Expect.stringStarts
                    groundedText
                    "Between 2026-01-12 and 2026-01-13, uk-web's daily revenue was "
                    "a recorded figure, its dates and a re-derived difference are returned whole"

                Expect.isFalse (groundedText.Contains "withheld") (sprintf "nothing is withheld: %s" groundedText)
                Expect.equal unmatched 0 (sprintf "every number is admitted: %s" groundedText)

                let classes = grounded.GetProperty("Verification").GetRawText()

                for admission in [ "GroundedValue"; "DeclaredComparison"; "NotAQuantity" ] do
                    Expect.stringContains
                        classes
                        admission
                        (sprintf "a recorded figure, a re-derived comparison and a date are each admitted: %s" classes)

                let ungrounded = ask client UngroundedQuestion
                let ungroundedText = ungrounded.GetProperty("Content").GetString()
                let _, unmatched = verdictOf ungrounded

                Expect.stringStarts
                    ungroundedText
                    "uk-web's revenue on a recorded day was "
                    "the sentence quoting a recorded figure stands"

                Expect.isFalse
                    (ungroundedText.Contains InventedFigure)
                    (sprintf "the invented figure is not shown: %s" ungroundedText)

                Expect.stringContains ungroundedText "figure withheld" "its sentence is withheld behind a flag"
                Expect.equal unmatched 1 "one figure is unverified")

        testCase "the glossary is a declared file the application ships, pinned by its bytes"
        <| fun () ->
            let bytes =
                File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, Knowledge.GlossaryFile))

            Expect.equal
                ("sha256:"
                 + Convert.ToHexString(Security.Cryptography.SHA256.HashData bytes).ToLowerInvariant())
                Knowledge.GlossaryHash
                "the shipped glossary's raw bytes are the ones its declaration pins"

            Expect.equal
                Knowledge.glossary.Sources
                [
                    KnowledgeCollections.KnowledgeCollectionSource.Files [
                        {
                            Source = Knowledge.GlossaryFile
                            ContentHash = Knowledge.GlossaryHash
                        }
                    ]
                ]
                "the collection's one source is that file, so it can be cited"

        testCase "a malformed delivery is rejected whole, naming every problem"
        <| fun () ->
            withHost (fun client ->
                let csv =
                    "Date,Site,Channel,Orders,Shoppers,Revenue,Units\n2026-01-12,uk-web,direct,-4,10,10.00,3\n1999-01-01,uk-web,search,1,1,1.00,1\n"

                let status, body = upload client "broken.csv" csv
                Expect.equal status HttpStatusCode.OK "the upload is answered"

                let result = JsonDocument.Parse(body).RootElement.GetProperty "Result"
                Expect.isFalse (result.GetProperty("Accepted").GetBoolean()) "nothing is written"

                let problems =
                    result.GetProperty("Problems").EnumerateArray()
                    |> Seq.map _.GetString()
                    |> List.ofSeq

                Expect.equal problems.Length 2 (sprintf "both bad lines are named: %A" problems))
    ]