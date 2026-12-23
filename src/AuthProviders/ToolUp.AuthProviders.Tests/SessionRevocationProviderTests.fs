// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Tests.SessionRevocationProviderTests

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Expecto
open Giraffe
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Primitives
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Config
open ToolUp.Platform.Config.Auth
open ToolUp.Platform.Config.NotificationChannel
open ToolUp.Platform.Compose
open ToolUp.Platform.Scope
open ToolUp.Platform.Scope.SessionRegistry
open ToolUp.AuthProviders
open ToolUp.AuthProviders.GitHubAuthConfig
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Tests.Support
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Tests.InProcess.SessionRevocationHarness

// Each shipped provider stamps the credential it accepted, so the session a
// request carries is one a member can list and an administrator can revoke.

let private issuer =
    lazy (MockOidcServer.start MockOidcServer.MockOidcConfig.defaults)

/// A distinct token per call: two tokens minted in the same second for one
/// subject are otherwise byte-identical, so each carries its own `jti`.
let private mintToken () =
    issuer.Force().MintTokenFor(user, [ "jti", box (Guid.NewGuid().ToString "N") ])

let private oidcProvider () : IAuthProvider =
    let s = issuer.Force()

    OidcAuthProvider.fromConfigWith (new HttpClient()) None {
        Issuer = Some s.IssuerUrl
        Audience = None
        KeySource = JwksDiscovery s.IssuerUrl
        TokenLocation = BearerOrCookie AuthSession.CookieName
        ClockSkewSeconds = None
        AcceptedAlgorithms = None
        PreferOidWhenPresent = None
        ClaimMapping = None
    }

let private startFixture () =
    startFixtureWith (oidcProvider ()) (ToolUp.Platform.Testing.Fakes.standardSecretStore ())

// ─── The GitHub provider stamps what it accepted ─────────────────────

[<Literal>]
let private GitHubClientId = "client-123"

/// Answers check-token for `GitHubClientId` and `GET /user`; any other token
/// (`refused-token`) is unknown to the check-token endpoint.
type private StubGitHub() =
    inherit HttpMessageHandler()

    override _.SendAsync(request: HttpRequestMessage, _ct: CancellationToken) : Task<HttpResponseMessage> = task {
        let path = request.RequestUri.AbsolutePath

        let! body =
            match request.Content with
            | null -> Task.FromResult ""
            | content -> content.ReadAsStringAsync()

        let json (status: HttpStatusCode) (text: string) =
            let resp = new HttpResponseMessage(status)
            resp.Content <- new StringContent(text)
            resp

        return
            if path = sprintf "/applications/%s/token" GitHubClientId then
                if body.Contains "refused-token" then
                    json HttpStatusCode.NotFound """{"message":"Not Found"}"""
                else
                    json
                        HttpStatusCode.OK
                        (sprintf """{"app":{"client_id":"%s"},"user":{"id":583231,"login":"octocat"}}""" GitHubClientId)
            elif path.EndsWith "/user" then
                json HttpStatusCode.OK """{"id":583231,"login":"octocat","name":"The Octocat"}"""
            else
                json HttpStatusCode.NotFound """{"message":"Not Found"}"""
    }

let private gitHubProvider (location: TokenLocation) =
    let config = {
        GitHubAuthConfig.defaults with
            ClientId = GitHubClientId
            TokenLocation = location
            CacheTtlSeconds = 60
    }

    let secrets = ToolUp.Platform.Testing.Fakes.standardSecretStore ()

    secrets.SetSecret(ScopeKey.PlatformContainer, config.ClientSecretKey, "the-client-secret")
    |> Async.RunSynchronously
    |> ignore

    GitHubAuthProvider.fromConfigWith (new HttpClient(new StubGitHub())) None secrets config

let private gitHubStamp (provider: IAuthProvider) (header: string option) (cookie: string option) =
    let ctx = DefaultHttpContext()

    header
    |> Option.iter (fun t -> ctx.Request.Headers["Authorization"] <- StringValues("Bearer " + t))

    cookie
    |> Option.iter (fun t -> ctx.Request.Headers["Cookie"] <- StringValues(AuthSession.CookieName + "=" + t))

    provider.ValidateRequest(RequestContextBuilder.ofHttpContext ctx)
    |> Async.RunSynchronously
    |> ignore

    AcceptedCredential.ofItems ctx.Items |> Option.map _.Carrier

let private gitHubTests =
    testList "GitHub provider stamps the credential it accepted" [
        testCase "a cookie, a header, both, a cache hit, and a refusal"
        <| fun () ->
            let provider = gitHubProvider (BearerOrCookie AuthSession.CookieName)
            let cookie = Some(CredentialCarrier.Cookie AuthSession.CookieName)
            let header = Some(CredentialCarrier.Header "Authorization")
            Expect.equal (gitHubStamp provider None (Some "gho_a")) cookie "a cookie-carried token"
            Expect.equal (gitHubStamp provider None (Some "gho_a")) cookie "the same token from the cache"
            Expect.equal (gitHubStamp provider (Some "gho_b") None) header "a header-carried token"
            Expect.equal (gitHubStamp provider (Some "gho_b") (Some "gho_a")) header "the header wins when both ride"
            Expect.isNone (gitHubStamp provider None (Some "refused-token")) "a refused token stamps nothing"
    ]

let private passkeyConfig =
    ToolUp.AuthProviders.Passkey.PasskeyTypes.PasskeyConfig.create "example.com" "Example" [ "https://example.com" ]

let private passkeySecret = "passkey-signing-secret-at-least-32-b"

let private startPasskey () =
    let secrets = ToolUp.Platform.Testing.Fakes.standardSecretStore ()

    secrets.SetSecret(
        ToolUp.AuthProviders.Passkey.PasskeyTypes.PasskeyConfig.PlatformContainer,
        ToolUp.AuthProviders.Passkey.PasskeyTypes.PasskeyConfig.SigningKeySecretName,
        passkeySecret
    )
    |> Async.RunSynchronously
    |> ignore

    startFixtureWith (PasskeyAuthProvider.PasskeyAuthProvider passkeyConfig) secrets

/// What the passkey ceremony mints once an assertion verifies.
let private mintPasskey () =
    ToolUp.AuthProviders.Passkey.PasskeySessionToken.mint passkeySecret passkeyConfig {
        UserId = UserId user
        DisplayName = "Zoe"
        Email = None
    }

let private passkeyTests =
    testList "StaticJwt and passkey providers stamp the credential they accepted" [
        testCase "a passkey session token is a recorded session, refused once revoked"
        <| recordedAndRevocable startPasskey mintPasskey
    ]

let tests =
    testList "Phase 1293 — session revocation reads the credential the provider accepted" [
        middlewareTests startFixture mintToken
        gitHubTests
        passkeyTests
    ]