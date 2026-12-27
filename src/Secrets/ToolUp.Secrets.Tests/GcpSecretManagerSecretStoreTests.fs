module ToolUp.Secrets.Tests.GcpSecretManagerSecretStoreTests

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Expecto
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Secrets
open ToolUp.Platform.Testing
open ToolUp.Secrets.GcpSecretManager

// ─── Env-gated ───────────────────────────────────────────────────────
//
// Runs the `ISecretStore` contract pack against a real GCP Secret
// Manager when `TOOLUP_GCP_PROJECT_ID` is set. Caller identity flows
// through Application Default Credentials — on a GCP-attached test
// runner that's the workload-identity-bound service account; off-GCP
// `GOOGLE_APPLICATION_CREDENTIALS` points at a service-account JSON
// key file.
//
// Tests use GUID-suffixed scope IDs to avoid cross-test collisions.
// Unlike Azure Key Vault (soft-delete) and AWS Secrets Manager
// (scheduled deletion), GCP Secret Manager removes secrets
// irreversibly on DeleteSecret — re-creating the same name
// immediately after delete is unconstrained, so the contract pack's
// per-test fresh scope IDs are belt-and-braces rather than required.
//
// Recommended posture: dedicate a test GCP project for CI with a
// service account scoped to the two roles the companion needs
// (`secretmanager.secretAccessor` + a custom role granting
// `secretmanager.secrets.create` / `.delete` / `.list` +
// `secretmanager.versions.add`). Operators running these against a
// production-shaped project will see leftover `toolup_team_{guid}_*`
// entries — Secret Manager has no built-in TTL, so a periodic sweep
// or one-shot cleanup is required for tidiness.
//
// When the env var is unset, the pack emits a single `pending` test
// — the CI signal shows "skipped" rather than "green" so a missing
// CI-side project ID is visible.

// ─── Service-account key-file parsing (always-on, no GCP access) ─────
//
// The companion's `Auth` module parses the service-account JSON at
// store construction (the `TokenProvider` is built eagerly in the
// store's constructor), so these tests pin the parse path without a
// project, credentials, or network. They exist because the original
// implementation deserialised into non-public CLIMutable records via
// plain `JsonSerializerOptions` — System.Text.Json's reflection
// serialiser only sees public property getters, so construction threw
// `NotSupportedException` on every off-GCP deployment that set
// `GOOGLE_APPLICATION_CREDENTIALS`, and the defect stayed latent
// because the contract pack above is env-gated.
//
// `testSequenced` because the cases mutate the process-global
// `GOOGLE_APPLICATION_CREDENTIALS` env var.

let private withCredentialsFile (json: string) (action: unit -> unit) =
    use dir = TempDir.create "gcp-sa"
    let path = dir.File "service-account.json"
    File.WriteAllText(path, json)
    let prior = Environment.GetEnvironmentVariable "GOOGLE_APPLICATION_CREDENTIALS"
    Environment.SetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS", path)

    try
        action ()
    finally
        Environment.SetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS", prior)

let private wellFormedKeyJson =
    """{
  "type": "service_account",
  "project_id": "parse-test",
  "client_email": "test@parse-test.iam.gserviceaccount.com",
  "private_key": "-----BEGIN PRIVATE KEY-----\nnot-parsed-at-construction\n-----END PRIVATE KEY-----\n",
  "token_uri": "https://oauth2.googleapis.com/token"
}"""

[<Tests>]
let serviceAccountParseTests =
    testSequenced
    <| testList "GcpSecretManagerSecretStore — service-account key parsing" [
        testCase "well-formed key file parses at store construction"
        <| fun _ ->
            withCredentialsFile wellFormedKeyJson (fun () ->
                ToolUp.Secrets.GcpSecretManager.create { ProjectId = "parse-test" } |> ignore)

        testCase "key file missing client_email fails with an actionable message"
        <| fun _ ->
            let json =
                """{ "type": "service_account", "private_key": "-----BEGIN PRIVATE KEY-----\nx\n-----END PRIVATE KEY-----\n" }"""

            withCredentialsFile json (fun () ->
                let ex =
                    try
                        ToolUp.Secrets.GcpSecretManager.create { ProjectId = "parse-test" } |> ignore
                        failtest "expected ArgumentException for missing client_email"
                    with :? ArgumentException as e ->
                        e

                Expect.stringContains ex.Message "client_email" "error names the missing field")

        testCase "key file missing private_key fails with an actionable message"
        <| fun _ ->
            let json =
                """{ "type": "service_account", "client_email": "test@parse-test.iam.gserviceaccount.com" }"""

            withCredentialsFile json (fun () ->
                let ex =
                    try
                        ToolUp.Secrets.GcpSecretManager.create { ProjectId = "parse-test" } |> ignore
                        failtest "expected ArgumentException for missing private_key"
                    with :? ArgumentException as e ->
                        e

                Expect.stringContains ex.Message "private_key" "error names the missing field")
    ]

// ─── Request containment (always-on, no GCP access) ──────────────────
//
// What reaches the wire for a given secret key, and what a redirect
// does. The store runs over its own production handler; a relay in front
// of it sends requests for the Secret Manager host to a loopback server,
// and the service-account file's `token_uri` names that server too. The
// server is a raw `TcpListener` so the request target is recorded exactly
// as sent, with no normalisation of its own.

type private WireRequest = { Method: string; Target: string }

type private Reply = {
    Status: int
    Location: string option
    Body: string
}

type private LoopbackServer(reply: WireRequest -> Reply) =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    let requests = ConcurrentQueue<WireRequest>()
    let clients = ConcurrentQueue<TcpClient>()

    let serve (client: TcpClient) = task {
        use client = client
        use reader = new StreamReader(client.GetStream(), Encoding.Latin1)
        let! requestLine = reader.ReadLineAsync()

        if not (String.IsNullOrEmpty requestLine) then
            let mutable contentLength = 0
            let mutable inHeaders = true

            while inHeaders do
                let! line = reader.ReadLineAsync()

                if String.IsNullOrEmpty line then
                    inHeaders <- false
                elif line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) then
                    contentLength <- int (line.Substring(line.IndexOf ':' + 1).Trim())

            // A zero-length read would wait for bytes that never come.
            if contentLength > 0 then
                let! _ = reader.ReadBlockAsync(Array.zeroCreate<char> contentLength, 0, contentLength)
                ()

            let parts = requestLine.Split ' '

            let request = { Method = parts[0]; Target = parts[1] }

            requests.Enqueue request
            let answer = reply request

            let location =
                match answer.Location with
                | Some target -> $"Location: {target}\r\n"
                | None -> ""

            let bytes =
                Encoding.UTF8.GetBytes
                    $"HTTP/1.1 {answer.Status} Test\r\n{location}Content-Length: {Encoding.UTF8.GetByteCount answer.Body}\r\nConnection: close\r\n\r\n{answer.Body}"

            do! client.GetStream().WriteAsync(bytes, 0, bytes.Length)
    }

    let acceptLoop = task {
        listener.Start()

        try
            while true do
                let! client = listener.AcceptTcpClientAsync()
                clients.Enqueue client
                // Not awaited: the client may open a connection it never uses.
                serve client |> ignore
        with
        | :? SocketException
        | :? ObjectDisposedException -> ()
    }

    member _.Url = $"http://127.0.0.1:{(listener.LocalEndpoint :?> IPEndPoint).Port}"
    member _.Requests = requests.ToArray() |> List.ofArray

    interface IDisposable with
        member _.Dispose() =
            listener.Stop()
            acceptLoop.Wait(TimeSpan.FromSeconds 10.0) |> ignore

            for client in clients do
                client.Dispose()

type private SecretManagerRelay(target: string, inner: HttpMessageHandler) =
    inherit DelegatingHandler(inner)

    override _.SendAsync(request, cancellationToken) =
        if request.RequestUri.Host = "secretmanager.googleapis.com" then
            request.RequestUri <- Uri(target + request.RequestUri.PathAndQuery)

        base.SendAsync(request, cancellationToken)

let private ok body = {
    Status = 200
    Location = None
    Body = body
}

let private redirectTo location = {
    Status = 307
    Location = Some location
    Body = ""
}

let private tokenPath = "/token"

let private secretPayload =
    let data = Convert.ToBase64String(Encoding.UTF8.GetBytes "stored-value")
    $"""{{"name":"n","payload":{{"data":"{data}"}}}}"""

/// Answers the token exchange, and `reply` for everything else.
let private withToken reply (request: WireRequest) =
    if request.Target = tokenPath then
        ok """{"access_token":"test-token","expires_in":3600}"""
    else
        reply request

let private storeOver (server: LoopbackServer) =
    use rsa = RSA.Create 2048

    let keyJson =
        JsonSerializer.Serialize {|
            client_email = "test@containment.iam.gserviceaccount.com"
            private_key = rsa.ExportPkcs8PrivateKeyPem()
            token_uri = server.Url + tokenPath
        |}

    let mutable store = Unchecked.defaultof<ISecretStore>

    withCredentialsFile keyJson (fun () ->
        store <-
            new GcpSecretManagerSecretStore(
                { ProjectId = "own-project" },
                new SecretManagerRelay(server.Url, Transport.createHandler ())
            ))

    store

let private secretTargets (server: LoopbackServer) =
    server.Requests
    |> List.map (fun request -> request.Method, request.Target)
    |> List.filter (fun (_, target) -> target <> tokenPath)

let private ownSecret =
    "/v1/projects/own-project/secrets/toolup__platform_db-password"

let private refusedVersions = [
    "@../../../../projects/other-project/secrets/target/versions/latest"
    "@../"
    "@..%2F..%2Fother"
    "@"
    "@0"
    "@03"
    "@-1"
    "@+1"
    "@1.0"
    "@1 "
    "@1\n"
    "@LATEST"
    "@latest?alt=media"
    "@latest#"
    "@3@4"
    "@\u0663"
]

[<Tests>]
let requestContainmentTests =
    testSequenced
    <| testList "GcpSecretManagerSecretStore — request containment" [
        for suffix, version in [ "", "latest"; "@latest", "latest"; "@1", "1"; "@3", "3"; "@120", "120" ] do
            testCaseAsync $"GetSecret 'db-password{suffix}' reads version {version} of its own secret"
            <| async {
                use server = new LoopbackServer(withToken (fun _ -> ok secretPayload))
                let! value = (storeOver server).GetSecret("_platform", "db-password" + suffix)
                Expect.equal value (Some "stored-value") "the payload is decoded"

                Expect.equal
                    (secretTargets server)
                    [ "GET", $"{ownSecret}/versions/{version}:access" ]
                    "one request, for that version"
            }

        for suffix in refusedVersions do
            testCaseAsync $"version suffix %A{suffix} is refused before any request"
            <| async {
                use server = new LoopbackServer(withToken (fun _ -> ok secretPayload))
                let store = storeOver server
                let key = "db-password" + suffix
                let! read = store.GetSecret("_platform", key) |> Async.Catch
                let! written = store.SetSecret("_platform", key, "value")
                let! deleted = store.DeleteSecret("_platform", key)

                Expect.equal server.Requests [] "nothing was sent, the token exchange included"

                match read with
                | Choice2Of2(:? ArgumentException as ex) ->
                    Expect.equal ex.ParamName "key" "the refusal names the argument"
                    Expect.stringContains ex.Message "@version" "the refusal says which part is wrong"
                | other -> failtestf "expected ArgumentException, got %A" other

                Expect.isError written "the write is refused"
                Expect.isError deleted "the delete is refused"
            }

        testCaseAsync "a valid version suffix on a write or a delete still names the whole secret"
        <| async {
            use server = new LoopbackServer(withToken (fun _ -> ok "{}"))
            let store = storeOver server
            let! written = store.SetSecret("_platform", "db-password@3", "value")
            let! deleted = store.DeleteSecret("_platform", "db-password@3")
            Expect.isOk written "written"
            Expect.isOk deleted "deleted"

            Expect.equal
                (secretTargets server)
                [ "POST", ownSecret + ":addVersion"; "DELETE", ownSecret ]
                "the suffix is dropped"
        }

        testCaseAsync "a redirect from Secret Manager is refused and its target never contacted"
        <| async {
            use elsewhere = new LoopbackServer(fun _ -> ok secretPayload)

            use server =
                new LoopbackServer(withToken (fun _ -> redirectTo (elsewhere.Url + "/taken")))

            let store = storeOver server
            let! read = store.GetSecret("_platform", "db-password") |> Async.Catch
            let! written = store.SetSecret("_platform", "db-password", "value")
            let! deleted = store.DeleteSecret("_platform", "db-password")
            let! listed = store.ListKeys "_platform" |> Async.Catch

            Expect.equal elsewhere.Requests [] "the redirect target saw no request"

            match read with
            | Choice2Of2 ex -> Expect.stringContains ex.Message "307" "the read reports the status"
            | Choice1Of2 value -> failtestf "expected a refusal, got %A" value

            Expect.isError written "the write is refused"
            Expect.isError deleted "the delete is refused"
            Expect.isTrue listed.IsChoice2Of2 "the listing is refused"
        }

        testCaseAsync "a redirect from the token endpoint is refused and the signed assertion goes nowhere else"
        <| async {
            use elsewhere =
                new LoopbackServer(fun _ -> ok """{"access_token":"planted","expires_in":3600}""")

            use server = new LoopbackServer(fun _ -> redirectTo (elsewhere.Url + "/taken"))
            let! read = (storeOver server).GetSecret("_platform", "db-password") |> Async.Catch
            Expect.equal elsewhere.Requests [] "the redirect target saw no request"
            Expect.isTrue read.IsChoice2Of2 "the read is refused"
        }
    ]

[<Tests>]
let tests =
    match Environment.GetEnvironmentVariable "TOOLUP_GCP_PROJECT_ID" with
    | null
    | "" ->
        testList "GcpSecretManagerSecretStore" [ ptestCase "skipped — TOOLUP_GCP_PROJECT_ID not set" <| fun _ -> () ]
    | projectId ->
        let factory () =
            ToolUp.Secrets.GcpSecretManager.create { ProjectId = projectId }

        ISecretStoreContract.tests "GcpSecretManagerSecretStore" factory