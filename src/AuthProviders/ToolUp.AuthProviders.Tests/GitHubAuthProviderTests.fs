// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Tests.GitHubAuthProviderTests

open ToolUp.Platform.Tests.InProcess.AuthProviderHarness
open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Primitives
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.Secrets
open ToolUp.AuthProviders
open ToolUp.AuthProviders.GitHubAuthConfig
open ToolUp.AuthProviders.GitHubOAuth
open ToolUp.Platform.Scope

// ─── GitHub auth-provider contract tests ─────────────────────────────
//
// Drive `GitHubAuthProvider` against a stub `HttpMessageHandler` that
// impersonates GitHub's REST API — no real github.com credentials, so
// the pack runs green on any checkout. The handler routes on path:
//   POST /applications/{id}/token    → check-token (or 404 for a token
//                                      issued to another app)
//   GET  /user                       → identity (or 401 for a bad token)
//   GET  /user/memberships/orgs/{o}  → active membership (or 403)
//   POST /login/oauth/access_token   → code exchange
// and counts check-token and /user calls so the cache behaviour is
// observable.

/// The OAuth app every provider under test is bound to, and its secret.
[<Literal>]
let private ClientId = "client-123"

[<Literal>]
let private ClientSecret = "the-client-secret"

/// GitHub's `/user` answer for octocat, as recorded. GitHub returns it for
/// any token it minted, whichever app it was minted for.
[<Literal>]
let private RecordedUserJson =
    """{"id":583231,"login":"octocat","name":"The Octocat","email":"octo@github.com"}"""

/// Configurable stub. `userResponse` / `membershipActive` / `tokenBody`
/// let each test shape the GitHub side; `userCalls` records how many
/// `GET /user` requests reached the wire (cache verification).
type private StubGitHub
    (
        ?userStatus: HttpStatusCode,
        ?userJson: string,
        ?membershipActive: bool,
        ?membershipStatus: HttpStatusCode,
        ?tokenJson: string,
        ?checkStatus: HttpStatusCode,
        ?checkJson: string
    ) =
    inherit HttpMessageHandler()

    let userStatus = defaultArg userStatus HttpStatusCode.OK

    let userJson = defaultArg userJson RecordedUserJson

    let membershipActive = defaultArg membershipActive true
    let membershipStatus = defaultArg membershipStatus HttpStatusCode.OK

    let tokenJson =
        defaultArg tokenJson """{"access_token":"gho_stub","scope":"read:user","token_type":"bearer"}"""

    let checkStatus = defaultArg checkStatus HttpStatusCode.OK

    let checkJson =
        defaultArg
            checkJson
            (sprintf
                """{"token":"redacted","app":{"client_id":"%s","name":"Test app"},"user":{"id":583231,"login":"octocat"}}"""
                ClientId)

    let mutable userCallCount = 0
    let mutable checkCallCount = 0
    let mutable checkAuthorization = ""

    member _.UserCalls = userCallCount
    member _.CheckCalls = checkCallCount
    /// The `Authorization` header the last check-token call carried.
    member _.CheckAuthorization = checkAuthorization

    override _.SendAsync(request: HttpRequestMessage, _ct: CancellationToken) : Task<HttpResponseMessage> =
        let path = request.RequestUri.AbsolutePath

        let json (status: HttpStatusCode) (body: string) =
            let resp = new HttpResponseMessage(status)
            resp.Content <- new StringContent(body)
            resp

        let resp =
            if path.Contains "/applications/" && path.EndsWith "/token" then
                Interlocked.Increment(&checkCallCount) |> ignore

                checkAuthorization <-
                    match request.Headers.Authorization with
                    | null -> ""
                    | auth -> string auth

                if
                    request.Method = HttpMethod.Post
                    && path = sprintf "/applications/%s/token" ClientId
                then
                    json checkStatus checkJson
                else
                    // GitHub answers 404 for a client id that is not the
                    // app's own, as it does for a token of another app.
                    json HttpStatusCode.NotFound """{"message":"Not Found"}"""
            elif path.EndsWith "/user" then
                Interlocked.Increment(&userCallCount) |> ignore
                json userStatus userJson
            elif path.Contains "/user/memberships/orgs/" then
                if membershipStatus <> HttpStatusCode.OK then
                    json membershipStatus """{"message":"Not a member"}"""
                else
                    json
                        HttpStatusCode.OK
                        (sprintf """{"state":"%s","role":"member"}""" (if membershipActive then "active" else "pending"))
            elif path.EndsWith "/access_token" then
                json HttpStatusCode.OK tokenJson
            else
                json HttpStatusCode.NotFound """{"message":"Not Found"}"""

        Task.FromResult resp

/// In-memory `ISecretStore` returning a fixed client secret.
type private FakeSecretStore(secret: string option) =
    interface ISecretStore with
        member _.GetSecret(_scope, _key) = async { return secret }
        member _.SetSecret(_scope, _key, _value) = async { return Ok() }
        member _.DeleteSecret(_scope, _key) = async { return Ok() }
        member _.ListKeys(_scope) = async { return [] }

let private mkContext () = DefaultHttpContext() :> HttpContext

let private bearerCtx (token: string) =
    let ctx = mkContext ()
    ctx.Request.Headers["Authorization"] <- StringValues("Bearer " + token)
    RequestContextBuilder.ofHttpContext ctx

let private emptyCtx () =
    mkContext () |> RequestContextBuilder.ofHttpContext

let private appConfig = {
    GitHubAuthConfig.defaults with
        ClientId = ClientId
}

let private withSecret (secret: string option) (handler: StubGitHub) (config: GitHubAuthConfig) =
    GitHubAuthProvider.fromConfigWith (new HttpClient(handler)) None (FakeSecretStore secret :> ISecretStore) config

let private testConfig (handler: StubGitHub) allowedOrgs cacheTtl =
    withSecret (Some ClientSecret) handler {
        appConfig with
            AllowedOrgs = allowedOrgs
            CacheTtlSeconds = cacheTtl
    }

let private refusalTests =
    let token = "gho_refused-credential-value"

    let refusedBy (provider: IAuthProvider) (name: string) (expected: string option) =
        testCaseAsync name
        <| async {
            let prepare (ctx: HttpContext) =
                if expected.IsSome then
                    ctx.Request.Headers["Authorization"] <- StringValues("Bearer " + token)

            let! rows = RefusalAudit.rowsFor provider prepare
            RefusalAudit.expectRows expected [ token; "octocat"; "583231"; ClientSecret ] rows
        }

    let refused (name: string) (expected: string option) (handler: StubGitHub) (allowedOrgs: string list) =
        refusedBy (testConfig handler allowedOrgs 0) name expected

    testList "a refused credential is audited with its class" [
        refused "a request with no credential writes no row" None (new StubGitHub()) []
        refused
            "a token GitHub rejects is not recognised"
            (Some CredentialRefusal.NotRecognised)
            (new StubGitHub(userStatus = HttpStatusCode.Unauthorized, userJson = """{"message":"Bad credentials"}"""))
            []
        refused
            "a forbidden or rate-limited identity call leaves the issuer unavailable"
            (Some CredentialRefusal.IssuerUnavailable)
            (new StubGitHub(userStatus = HttpStatusCode.Forbidden, userJson = """{"message":"rate limited"}"""))
            []
        refused
            "an identity answer that cannot be read leaves the issuer unavailable"
            (Some CredentialRefusal.IssuerUnavailable)
            (new StubGitHub(userJson = "not json"))
            []
        refused
            "a user outside every allowed organisation is not admitted"
            (Some CredentialRefusal.NotAdmitted)
            (new StubGitHub(membershipActive = false))
            [ "acme" ]
        refused
            "forge#1292 a token issued to another app is not recognised"
            (Some CredentialRefusal.NotRecognised)
            (new StubGitHub(checkStatus = HttpStatusCode.NotFound))
            []
        refused
            "forge#1292 refused client credentials leave the issuer unavailable"
            (Some CredentialRefusal.IssuerUnavailable)
            (new StubGitHub(checkStatus = HttpStatusCode.Unauthorized))
            []
        refusedBy
            (withSecret None (new StubGitHub()) appConfig)
            "forge#1292 a deployment with no client secret leaves the issuer unavailable"
            (Some CredentialRefusal.IssuerUnavailable)
    ]

let private validate (provider: IAuthProvider) (token: string) =
    provider.ValidateRequest(bearerCtx token) |> Async.RunSynchronously

let private runPreflight (validator: ConfigValidation.IConfigValidator) =
    validator.Validate() |> Async.RunSynchronously

/// The app binding: GitHub's `/user` answers for any token it minted, so a
/// token another OAuth app holds (or a personal access token) must be
/// refused by the check-token call before `/user` is trusted.
let private appBindingTests =
    testList "forge#1292 a token is accepted only when issued to this deployment's app" [
        test "a token another app holds is refused although /user answers for it" {
            let handler = new StubGitHub(checkStatus = HttpStatusCode.NotFound)

            match validate (testConfig handler [] 0) "gho_other-app" with
            | Error msg -> Expect.stringContains msg "not issued to this deployment" "the refusal says why"
            | Ok user -> failtestf "a token of another app signed in as %A" user.UserId

            Expect.equal handler.UserCalls 0 "/user is not asked about a token that is not this app's"
        }

        test "a token issued to the configured app signs in, checked with the app's credentials" {
            let handler = new StubGitHub()

            match validate (testConfig handler [] 0) "gho_this-app" with
            | Ok user -> Expect.equal user.UserId (UserId "583231") "identity from /user"
            | Error e -> failtestf "expected Ok, got %s" e

            let basic =
                "Basic "
                + Convert.ToBase64String(Text.Encoding.UTF8.GetBytes(ClientId + ":" + ClientSecret))

            Expect.equal handler.CheckCalls 1 "one check-token call"
            Expect.equal handler.CheckAuthorization basic "check-token authenticates as the app"
        }

        test "a check-token answer naming another client id is refused" {
            let handler =
                new StubGitHub(checkJson = """{"app":{"client_id":"someone-else"},"user":{"id":583231}}""")

            match validate (testConfig handler [] 0) "gho_mislabelled" with
            | Error _ -> ()
            | Ok _ -> failtest "an answer about another app must not admit"
        }

        test "a check-token answer without the app is refused" {
            let handler = new StubGitHub(checkJson = """{"user":{"id":583231}}""")

            match validate (testConfig handler [] 0) "gho_no-app" with
            | Error _ -> ()
            | Ok _ -> failtest "an answer that does not name the app must not admit"
        }

        test "a deployment with no client secret refuses the token, naming the key" {
            let handler = new StubGitHub()

            match validate (withSecret None handler appConfig) "gho_this-app" with
            | Error msg -> Expect.stringContains msg "github-client-secret" "the error names the key"
            | Ok _ -> failtest "no client secret must fail closed"

            Expect.equal handler.UserCalls 0 "/user is not asked"
        }

        test "a cookie-carried token is checked too" {
            let handler = new StubGitHub(checkStatus = HttpStatusCode.NotFound)

            let provider =
                withSecret (Some ClientSecret) handler {
                    appConfig with
                        TokenLocation = BearerOrCookie "gh_session"
                }

            let ctx = mkContext ()
            ctx.Request.Headers["Cookie"] <- StringValues "gh_session=gho_other-app"

            match
                provider.ValidateRequest(RequestContextBuilder.ofHttpContext ctx)
                |> Async.RunSynchronously
            with
            | Error _ -> Expect.equal handler.CheckCalls 1 "the cookie token reached check-token"
            | Ok _ -> failtest "a cookie-carried token of another app must not sign in"
        }

        test "a positive verdict is cached for the TTL" {
            let handler = new StubGitHub()
            let provider = testConfig handler [] 300
            validate provider "gho_cached" |> ignore
            validate provider "gho_cached" |> ignore
            Expect.equal handler.CheckCalls 1 "the second request is served from the cache"
        }

        test "a refusal is not cached" {
            let handler = new StubGitHub(checkStatus = HttpStatusCode.NotFound)
            let provider = testConfig handler [] 300
            validate provider "gho_refused" |> ignore
            validate provider "gho_refused" |> ignore
            Expect.equal handler.CheckCalls 2 "each request asks GitHub again"
        }

        test "an empty ClientId is refused at construction" {
            Expect.throws
                (fun () ->
                    withSecret (Some ClientSecret) (new StubGitHub()) GitHubAuthConfig.defaults
                    |> ignore)
                "a provider with no app to bind to must not be built"
        }

        test "preflight fails with a named error when the client secret is absent" {
            match
                runPreflight (GitHubAuthProvider.clientSecretValidator (FakeSecretStore None :> ISecretStore) appConfig)
            with
            | ConfigValidation.ValidationResult.Error msg ->
                Expect.stringContains msg "github-client-secret" "the error names the key"
            | other -> failtestf "expected a preflight error, got %A" other
        }

        test "preflight fails with a named error when the client id is empty" {
            match
                runPreflight (
                    GitHubAuthProvider.clientSecretValidator
                        (FakeSecretStore(Some ClientSecret) :> ISecretStore)
                        GitHubAuthConfig.defaults
                )
            with
            | ConfigValidation.ValidationResult.Error msg ->
                Expect.stringContains msg "ClientId" "the error names the field"
            | other -> failtestf "expected a preflight error, got %A" other
        }

        test "preflight passes when the client secret is stored" {
            let result =
                runPreflight (
                    GitHubAuthProvider.clientSecretValidator
                        (FakeSecretStore(Some ClientSecret) :> ISecretStore)
                        appConfig
                )

            Expect.equal result ConfigValidation.ValidationResult.Ok "secret present"
        }
    ]

let tests =
    testList "GitHubAuthProvider" [
        test "valid token resolves the GitHub identity" {
            let handler = new StubGitHub()
            let provider = testConfig handler [] 0

            let result =
                provider.ValidateRequest(bearerCtx "gho_valid") |> Async.RunSynchronously

            match result with
            | Ok user ->
                Expect.equal user.UserId (UserId "583231") "UserId is the numeric GitHub id"
                Expect.equal user.DisplayName "The Octocat" "DisplayName from name claim"
                Expect.equal user.Email (Some "octo@github.com") "Email carried through"
            | Error e -> failtestf "expected Ok, got Error %s" e
        }

        test "missing token → GetUser anonymous, ValidateRequest Error" {
            let handler = new StubGitHub()
            let provider = testConfig handler [] 0

            let user = provider.GetUser(emptyCtx ()) |> Async.RunSynchronously
            Expect.isTrue (AuthenticatedUser.isAnonymous user) "no token → anonymous"

            match provider.ValidateRequest(emptyCtx ()) |> Async.RunSynchronously with
            | Error _ -> ()
            | Ok _ -> failtest "expected Error for missing token"
        }

        test "GitHub 401 → token rejected" {
            let handler =
                new StubGitHub(userStatus = HttpStatusCode.Unauthorized, userJson = """{"message":"Bad credentials"}""")

            let provider = testConfig handler [] 0

            match provider.ValidateRequest(bearerCtx "gho_bad") |> Async.RunSynchronously with
            | Error _ -> ()
            | Ok _ -> failtest "expected Error for a 401 from GitHub"

            let user = provider.GetUser(bearerCtx "gho_bad") |> Async.RunSynchronously
            Expect.isTrue (AuthenticatedUser.isAnonymous user) "lenient path → anonymous on 401"
        }

        test "org allow-list admits an active member" {
            let handler = new StubGitHub(membershipActive = true)
            let provider = testConfig handler [ "acme" ] 0

            match provider.ValidateRequest(bearerCtx "gho_member") |> Async.RunSynchronously with
            | Ok user -> Expect.equal user.UserId (UserId "583231") "member admitted"
            | Error e -> failtestf "expected Ok for active member, got %s" e
        }

        test "org allow-list rejects a non-member" {
            let handler = new StubGitHub(membershipStatus = HttpStatusCode.Forbidden)
            let provider = testConfig handler [ "acme" ] 0

            match provider.ValidateRequest(bearerCtx "gho_outsider") |> Async.RunSynchronously with
            | Error _ -> ()
            | Ok _ -> failtest "expected Error for a non-member under an org allow-list"
        }

        test "identity cache elides the second /user round-trip" {
            let handler = new StubGitHub()
            let provider = testConfig handler [] 300

            provider.ValidateRequest(bearerCtx "gho_cache")
            |> Async.RunSynchronously
            |> ignore

            provider.ValidateRequest(bearerCtx "gho_cache")
            |> Async.RunSynchronously
            |> ignore

            Expect.equal handler.UserCalls 1 "second validation served from cache"
        }

        test "TTL 0 disables the cache" {
            let handler = new StubGitHub()
            let provider = testConfig handler [] 0

            provider.ValidateRequest(bearerCtx "gho_nocache")
            |> Async.RunSynchronously
            |> ignore

            provider.ValidateRequest(bearerCtx "gho_nocache")
            |> Async.RunSynchronously
            |> ignore

            Expect.equal handler.UserCalls 2 "each request validates live when caching is off"
        }

        test "provider is cryptographically verified" {
            let handler = new StubGitHub()
            let provider = testConfig handler [] 0
            Expect.isTrue provider.IsCryptographicallyVerified "GitHub remote-token validation is not header-trust"
        }

        test "cleartext ApiBaseUrl is refused at construction" {
            let handler = new StubGitHub()

            let build () =
                withSecret (Some ClientSecret) handler {
                    appConfig with
                        ApiBaseUrl = "http://api.github.com"
                }
                |> ignore

            Expect.throws build "http:// base URL must be rejected"
        }

        test "buildAuthorizeUrl carries the OAuth parameters" {
            let config = GitHubOAuthAppConfig.create "client-123" [ "read:user"; "user:email" ]
            let url = buildAuthorizeUrl config "https://app.example.com/callback" "state-xyz"

            Expect.stringContains url "client_id=client-123" "client id present"
            Expect.stringContains url "state=state-xyz" "state present"
            Expect.stringContains url "scope=read%3Auser%20user%3Aemail" "scopes url-encoded + space-joined"
            Expect.stringContains url "redirect_uri=https%3A%2F%2Fapp.example.com%2Fcallback" "redirect uri encoded"
        }

        test "exchangeCode returns the access token on success" {
            let handler = new StubGitHub()
            let httpClient = new HttpClient(handler)
            let secretStore = FakeSecretStore(Some "the-client-secret") :> ISecretStore
            let config = GitHubOAuthAppConfig.create "client-123" [ "read:user" ]

            match
                exchangeCode httpClient secretStore config "code-abc" "https://app/cb"
                |> Async.RunSynchronously
            with
            | Ok token -> Expect.equal token.AccessToken "gho_stub" "access token parsed"
            | Error e -> failtestf "expected Ok, got %s" e
        }

        test "exchangeCode surfaces a GitHub error body" {
            let handler =
                new StubGitHub(
                    tokenJson =
                        """{"error":"bad_verification_code","error_description":"The code passed is incorrect or expired."}"""
                )

            let httpClient = new HttpClient(handler)
            let secretStore = FakeSecretStore(Some "the-client-secret") :> ISecretStore
            let config = GitHubOAuthAppConfig.create "client-123" [ "read:user" ]

            match
                exchangeCode httpClient secretStore config "code-bad" "https://app/cb"
                |> Async.RunSynchronously
            with
            | Error msg -> Expect.stringContains msg "incorrect or expired" "GitHub error surfaced"
            | Ok _ -> failtest "expected Error for a bad code"
        }

        test "exchangeCode fails when the client secret is absent" {
            let handler = new StubGitHub()
            let httpClient = new HttpClient(handler)
            let secretStore = FakeSecretStore None :> ISecretStore
            let config = GitHubOAuthAppConfig.create "client-123" [ "read:user" ]

            match
                exchangeCode httpClient secretStore config "code-abc" "https://app/cb"
                |> Async.RunSynchronously
            with
            | Error _ -> ()
            | Ok _ -> failtest "expected Error when the client secret is missing"
        }

        refusalTests
        appBindingTests
    ]

/// Set the named environment variables (None = unset) for the body, then
/// restore what was there. Registered in the env-mutating sequenced group.
let private withEnvVars (vars: (string * string option) list) (body: unit -> 'a) : 'a =
    let prior =
        vars
        |> List.map (fun (name, _) -> name, Environment.GetEnvironmentVariable name)

    try
        for name, value in vars do
            Environment.SetEnvironmentVariable(name, Option.toObj value)

        body ()
    finally
        for name, value in prior do
            Environment.SetEnvironmentVariable(name, value)

/// The client id is a declared configuration key read from the environment;
/// the client secret stays in the secret store and is never an env var.
let envTests =
    testList "GitHubAuthProvider environment configuration" [
        test "TOOLUP_GITHUB_CLIENT_ID is a declared configuration key, not a secret" {
            match ConfigKeys.all |> List.tryFind (fun d -> d.EnvVar = "TOOLUP_GITHUB_CLIENT_ID") with
            | Some descriptor ->
                Expect.isFalse descriptor.IsSecret "a client id is public; the secret is not an env var"
            | None -> failtest "TOOLUP_GITHUB_CLIENT_ID has no ConfigKeyDescriptor"

            Expect.isFalse
                (ConfigKeys.all
                 |> List.exists (fun d -> d.EnvVar = "TOOLUP_GITHUB_CLIENT_SECRET"))
                "the client secret is read through the secret store, never declared as an env var"
        }

        test "GitHubAuthConfig.fromEnv reads the client id" {
            let config =
                withEnvVars [ "TOOLUP_GITHUB_CLIENT_ID", Some ClientId ] (fun () -> GitHubAuthConfig.fromEnv ())

            Expect.equal config.ClientId ClientId "client id from TOOLUP_GITHUB_CLIENT_ID"
        }

        test "fromEnv with a blank client id binds to TOOLUP_GITHUB_CLIENT_ID" {
            let provider =
                withEnvVars [ "TOOLUP_GITHUB_AUTH", Some "1"; "TOOLUP_GITHUB_CLIENT_ID", Some ClientId ] (fun () ->
                    GitHubAuthProvider.fromEnv None (FakeSecretStore(Some ClientSecret) :> ISecretStore) "")

            Expect.isSome provider "enabled, with the client id supplied by the environment"
        }

        test "tryFromEnvWithSecretStore registers the client-secret preflight" {
            let validators =
                withEnvVars [ "TOOLUP_GITHUB_AUTH", Some "1"; "TOOLUP_GITHUB_CLIENT_ID", Some ClientId ] (fun () ->
                    GitHubAuthValidator.tryFromEnvWithSecretStore (FakeSecretStore None :> ISecretStore))

            Expect.equal validators.Length 2 "reachability probe plus the app-binding preflight"

            match runPreflight validators[1] with
            | ConfigValidation.ValidationResult.Error msg ->
                Expect.stringContains msg "github-client-secret" "an absent secret names its secret-store key"
            | other -> failtestf "expected a preflight error, got %A" other

            let disabled =
                withEnvVars [ "TOOLUP_GITHUB_AUTH", None ] (fun () ->
                    GitHubAuthValidator.tryFromEnvWithSecretStore (FakeSecretStore None :> ISecretStore))

            Expect.isEmpty disabled "no validators when GitHub auth is not enabled"
        }
    ]