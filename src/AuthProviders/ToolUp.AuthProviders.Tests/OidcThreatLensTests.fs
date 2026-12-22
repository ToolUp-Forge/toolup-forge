// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Tests.OidcThreatLensTests

open System
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open System.Collections.Concurrent
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Primitives
open Microsoft.Extensions.DependencyInjection
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.Secrets
open ToolUp.AuthProviders
open ToolUp.Remoting.Server
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Config.Auth
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.InProcess

// The threat-lens suite's token lens: a forged, expired, foreign or misdirected
// token never authenticates.

// ─── Shared HttpContext / request helpers (copied from AuthProviderTests'
//     private fixtures — kept local so this suite stays self-contained). ──────────

let private mkContext () = DefaultHttpContext() :> HttpContext

let private withHeader (name: string) (value: string) (ctx: HttpContext) =
    ctx.Request.Headers[name] <- StringValues value
    ctx

let private toReq (ctx: HttpContext) =
    ToolUp.Platform.Scope.RequestContextBuilder.ofHttpContext ctx

let private bearerCtx (token: string) =
    mkContext () |> withHeader "Authorization" ("Bearer " + token) |> toReq

let private futureExp () =
    DateTimeOffset.UtcNow.AddHours(1.0).ToUnixTimeSeconds() |> box

let private pastExp () =
    DateTimeOffset.UtcNow.AddHours(-1.0).ToUnixTimeSeconds() |> box

// ══════════════════════════════════════════════════════════════════════════════
//  Lens 1 — JWT / JWKS crypto (OidcAuthProvider.Jwt / .Jwks)
//
//  Self-contained RSA-signed-JWT + JWKS fixture (mirrors AuthProviderTests'
//  OidcFixture). A fresh keypair + GUID-suffixed URLs per test keep the module-
//  level JWKS caches from bleeding state. Red-team: tampered signature, wrong
//  audience, expired, unknown kid — each must be rejected; a well-formed token
//  against the matching JWKS must be accepted.
// ══════════════════════════════════════════════════════════════════════════════

module private OidcFixture =
    let private b64u (bytes: byte[]) =
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=')

    type IssuerKey = {
        Rsa: RSA
        Kid: string
        IssuerUrl: string
        JwksUrl: string
    }

    let mkKey () : IssuerKey =
        let rsa = RSA.Create 2048
        let unique = Guid.NewGuid().ToString("N").Substring(0, 8)
        let issuer = $"https://threatlens-oidc/{unique}"

        {
            Rsa = rsa
            Kid = $"threatlens-key-{unique}"
            IssuerUrl = issuer
            JwksUrl = $"{issuer}/jwks.json"
        }

    let private payloadB64 (claims: (string * obj) list) =
        let dict = System.Collections.Generic.Dictionary<string, obj>()

        for k, v in claims do
            dict[k] <- v

        b64u (Encoding.UTF8.GetBytes(JsonSerializer.Serialize dict))

    /// Mint an RS256 JWT carrying `kid` in its header, signed with `signingKey`.
    /// The header kid comes from `headerKey` so a forged-kid token can name a key
    /// the JWKS never served.
    let mintRs256With (headerKey: IssuerKey) (signingKey: IssuerKey) (claims: (string * obj) list) =
        let header = $"""{{"alg":"RS256","typ":"JWT","kid":"{headerKey.Kid}"}}"""
        let headerB64 = b64u (Encoding.UTF8.GetBytes header)
        let pB64 = payloadB64 claims
        let message = Encoding.UTF8.GetBytes $"{headerB64}.{pB64}"

        let signature =
            signingKey.Rsa.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)

        $"{headerB64}.{pB64}.{b64u signature}"

    /// The common case: header kid + signature both from the same key.
    let mintRs256 (key: IssuerKey) (claims: (string * obj) list) = mintRs256With key key claims

    /// JWKS JSON containing one RSA public key (private half never exported).
    let buildJwks (key: IssuerKey) =
        let p = key.Rsa.ExportParameters(false)
        let n = b64u p.Modulus
        let e = b64u p.Exponent
        $"""{{"keys":[{{"kty":"RSA","kid":"{key.Kid}","alg":"RS256","use":"sig","n":"{n}","e":"{e}"}}]}}"""

/// Stub HttpMessageHandler routing absolute URLs to canned JSON; anything else 404s
/// (surfaces as JwksUnavailable in the provider).
type private StubHttpHandler(routes: Map<string, string>) =
    inherit HttpMessageHandler()

    override _.SendAsync(request: HttpRequestMessage, _ct: CancellationToken) : Task<HttpResponseMessage> =
        match routes.TryFind(string request.RequestUri) with
        | Some body ->
            let response = new HttpResponseMessage(HttpStatusCode.OK)
            response.Content <- new StringContent(body, Encoding.UTF8, "application/json")
            Task.FromResult response
        | None ->
            let response = new HttpResponseMessage(HttpStatusCode.NotFound)
            response.Content <- new StringContent("no stub")
            Task.FromResult response

let private jwksProvider (servedKey: OidcFixture.IssuerKey) (audience: string option) =
    let client =
        new HttpClient(new StubHttpHandler(Map.ofList [ servedKey.JwksUrl, OidcFixture.buildJwks servedKey ]))

    let config = {
        Issuer = None
        Audience = audience
        KeySource = JwksExplicit servedKey.JwksUrl
        TokenLocation = BearerHeader
        ClockSkewSeconds = None
        AcceptedAlgorithms = None
        PreferOidWhenPresent = None
        ClaimMapping = None
    }

    OidcAuthProvider.fromConfigWith client None config

let private lens1Jwt =
    testList "Lens 1 — JWT/JWKS crypto" [
        testCaseAsync "secure: a well-formed RS256 token verified against the matching JWKS is accepted"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = jwksProvider key (Some "threatlens-aud")

            let token =
                OidcFixture.mintRs256 key [ "sub", box "alice"; "aud", box "threatlens-aud"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> ()
            | Error e -> failtestf "secure path: valid token rejected — %s" e
        }

        testCaseAsync "insecure: a token signed by a DIFFERENT key (tampered signature) is rejected"
        <| async {
            let legit = OidcFixture.mkKey ()
            let attacker = { legit with Rsa = RSA.Create 2048 }
            let p = jwksProvider legit None
            // header names the legit kid, but the signature is the attacker's.
            let token =
                OidcFixture.mintRs256With legit attacker [ "sub", box "attacker"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "forged-signature token must be rejected"
            | Error _ -> ()
        }

        testCaseAsync "insecure: a token with the wrong audience is rejected when Audience is bound"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = jwksProvider key (Some "expected-aud")

            let token =
                OidcFixture.mintRs256 key [ "sub", box "alice"; "aud", box "other-aud"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "wrong-audience token must be rejected"
            | Error _ -> ()
        }

        testCaseAsync "insecure: an expired token is rejected"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = jwksProvider key None
            let token = OidcFixture.mintRs256 key [ "sub", box "alice"; "exp", pastExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "expired token must be rejected"
            | Error _ -> ()
        }

        testCaseAsync "insecure: a token signed with an unknown kid is rejected"
        <| async {
            let legit = OidcFixture.mkKey ()

            let forged = {
                OidcFixture.mkKey () with
                    IssuerUrl = legit.IssuerUrl
                    JwksUrl = legit.JwksUrl
            }

            let p = jwksProvider legit None
            // header kid + signature are the forged key's; the JWKS only serves `legit`.
            let token =
                OidcFixture.mintRs256 forged [ "sub", box "attacker"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "unknown-kid token must be rejected"
            | Error _ -> ()
        }
    ]

let tests = testList "ThreatLensRegressionSuite" [ lens1Jwt ]