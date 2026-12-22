// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Tests.OidcAuthProviderTests

open System
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Primitives
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.Metrics
open ToolUp.AuthProviders
open ToolUp.Platform.Tests.Contracts
open ToolUp.AuthProviders.Tests.MockOidcServer
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Config.Auth
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Tests.InProcess.AuthProviderHarness

/// The provider's own seam: a validated token's claims through `mapping`, over
/// the fixture's inner user.
let private seamMapped (mapping: ClaimMapping) (claims: (string * string) list) =
    OidcAuthProvider.applyValidatedClaimMapping mapping (ClaimMappingFixture.token claims) ClaimMappingFixture.innerUser

// The OIDC provider: validation, key-set handling, claim mapping, construction,
// and the provider contract over a mock issuer.

// ─── OidcAuthProvider ───────────────────────────────────────────────
//
// Full-loop JWKS validation via mock-HTTP injection: `fromConfigWith`
// accepts an `HttpClient` whose backing `HttpMessageHandler` we
// control. The stub serves `.well-known/openid-configuration` + JWKS
// payloads built around a fresh RSA key per fixture; JWTs are signed
// with the private half, verified by the provider against the JWKS
// public half. No real OIDC issuer, no Kestrel.
//
// Each fixture uses GUID-suffixed URLs so the module-level JWKS /
// discovery caches in `OidcAuthProvider.Jwks.fs` don't bleed state
// across tests.

module private OidcFixture =
    let private base64UrlEncodeBytes (bytes: byte[]) =
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=')

    type IssuerKey = {
        Rsa: RSA
        Kid: string
        IssuerUrl: string
        JwksUrl: string
        DiscoveryUrl: string
    }

    /// Fresh keypair + unique URLs per call. The RSA instance is
    /// long-lived for the duration of the test; Expecto disposes it
    /// when the test list is garbage-collected.
    let mkKey () : IssuerKey =
        let rsa = RSA.Create 2048
        let unique = Guid.NewGuid().ToString("N").Substring(0, 8)
        let issuer = $"https://oidc-fixture/{unique}"

        {
            Rsa = rsa
            Kid = $"test-key-{unique}"
            IssuerUrl = issuer
            JwksUrl = $"{issuer}/jwks.json"
            DiscoveryUrl = $"{issuer}/.well-known/openid-configuration"
        }

    let private payloadB64 (claims: (string * obj) list) =
        let dict = System.Collections.Generic.Dictionary<string, obj>()

        for k, v in claims do
            dict[k] <- v

        base64UrlEncodeBytes (Encoding.UTF8.GetBytes(JsonSerializer.Serialize dict))

    let private rsaPaddingFor =
        function
        | RS256
        | RS384
        | RS512 -> RSASignaturePadding.Pkcs1
        | PS256 -> RSASignaturePadding.Pss
        | ES256 ->
            // Sentinel never hit at runtime — callers route ES256
            // through `mintEs256` which uses ECDsa, not RSA.
            RSASignaturePadding.Pkcs1

    let private hashFor =
        function
        | RS256
        | PS256
        | ES256 -> HashAlgorithmName.SHA256
        | RS384 -> HashAlgorithmName.SHA384
        | RS512 -> HashAlgorithmName.SHA512

    /// Mint a JWT signed with an RSA-family algorithm (RS256 / RS384 /
    /// RS512 / PS256) carrying `kid` in its header. ES256 is handled
    /// separately via `mintEs256` because it uses an EC key. Claims is
    /// a list of (name, value); strings, ints, and obj are all OK —
    /// `JsonSerializer.Serialize` handles each based on its runtime
    /// type. Exponent of int64 from `futureExp` flows through correctly
    /// because boxed int64 serialises as a JSON number.
    let mintRsa (alg: JwsAlgorithm) (key: IssuerKey) (claims: (string * obj) list) =
        let algStr = JwsAlgorithm.toString alg
        let header = $"""{{"alg":"{algStr}","typ":"JWT","kid":"{key.Kid}"}}"""
        let headerB64 = base64UrlEncodeBytes (Encoding.UTF8.GetBytes header)
        let pB64 = payloadB64 claims
        let message = Encoding.UTF8.GetBytes $"{headerB64}.{pB64}"
        let signature = key.Rsa.SignData(message, hashFor alg, rsaPaddingFor alg)
        let sigB64 = base64UrlEncodeBytes signature
        $"{headerB64}.{pB64}.{sigB64}"

    /// Convenience shorthand for the historical RS256-only callers
    /// — preserves the existing test bodies without churning every
    /// site to `mintRsa RS256`.
    let mintRs256 (key: IssuerKey) (claims: (string * obj) list) = mintRsa RS256 key claims

    /// JWKS JSON containing one RSA public key. RSAParameters export
    /// with `false` keeps the private half out of the response — the
    /// stub serves only what a real JWKS endpoint would.
    let buildJwks (key: IssuerKey) =
        let p = key.Rsa.ExportParameters(false)
        let n = base64UrlEncodeBytes p.Modulus
        let e = base64UrlEncodeBytes p.Exponent
        $"""{{"keys":[{{"kty":"RSA","kid":"{key.Kid}","alg":"RS256","use":"sig","n":"{n}","e":"{e}"}}]}}"""

    // ─── EC (ES256) fixture ─────────────────────────────────────────

    type IssuerEcKey = {
        Ec: ECDsa
        Kid: string
        IssuerUrl: string
        JwksUrl: string
        DiscoveryUrl: string
    }

    /// Fresh P-256 keypair + unique URLs. Mirrors `mkKey` but binds an
    /// `ECDsa` instance instead of `RSA`. Per-test isolation keeps the
    /// module-level JWKS / discovery caches from bleeding state.
    let mkEcKey () : IssuerEcKey =
        let ec = ECDsa.Create(ECCurve.NamedCurves.nistP256)
        let unique = Guid.NewGuid().ToString("N").Substring(0, 8)
        let issuer = $"https://oidc-ec-fixture/{unique}"

        {
            Ec = ec
            Kid = $"test-ec-key-{unique}"
            IssuerUrl = issuer
            JwksUrl = $"{issuer}/jwks.json"
            DiscoveryUrl = $"{issuer}/.well-known/openid-configuration"
        }

    /// Mint an ES256 JWT carrying `kid` in its header. The signature
    /// is emitted in IEEE-P1363 (r||s, 64 bytes for P-256) — the JWS
    /// transport — not the DER form `ECDsa` would default to.
    let mintEs256 (key: IssuerEcKey) (claims: (string * obj) list) =
        let header = $"""{{"alg":"ES256","typ":"JWT","kid":"{key.Kid}"}}"""
        let headerB64 = base64UrlEncodeBytes (Encoding.UTF8.GetBytes header)
        let pB64 = payloadB64 claims
        let message = Encoding.UTF8.GetBytes $"{headerB64}.{pB64}"

        let signature =
            key.Ec.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)

        let sigB64 = base64UrlEncodeBytes signature
        $"{headerB64}.{pB64}.{sigB64}"

    /// JWKS JSON containing one EC public key. `ExportParameters false`
    /// drops the private scalar; the JWKS stub serves only what a real
    /// provider would. `Q.X` / `Q.Y` carry the affine coordinates the
    /// `crv = P-256` curve binds.
    let buildEcJwks (key: IssuerEcKey) =
        let p = key.Ec.ExportParameters(false)
        let x = base64UrlEncodeBytes p.Q.X
        let y = base64UrlEncodeBytes p.Q.Y

        $"""{{"keys":[{{"kty":"EC","kid":"{key.Kid}","alg":"ES256","use":"sig","crv":"P-256","x":"{x}","y":"{y}"}}]}}"""

    /// Minimal OIDC discovery document — `jwks_uri` is the only field
    /// the provider needs. Other endpoints listed for shape-realism
    /// only.
    let buildDiscovery (key: IssuerKey) =
        $"""{{"issuer":"{key.IssuerUrl}","jwks_uri":"{key.JwksUrl}","authorization_endpoint":"{key.IssuerUrl}/auth","token_endpoint":"{key.IssuerUrl}/token","id_token_signing_alg_values_supported":["RS256"]}}"""

/// Stub `HttpMessageHandler` that routes requests by absolute URL to
/// pre-registered response bodies. Anything not in the map returns
/// 404 — surfaces as `JwksUnavailable` in the provider.
type private StubHttpHandler(routes: Map<string, string>) =
    inherit HttpMessageHandler()

    override _.SendAsync(request: HttpRequestMessage, _ct: CancellationToken) : Task<HttpResponseMessage> =
        let url = string request.RequestUri

        match routes.TryFind url with
        | Some body ->
            let response = new HttpResponseMessage(HttpStatusCode.OK)
            response.Content <- new StringContent(body, Encoding.UTF8, "application/json")
            Task.FromResult response
        | None ->
            let response = new HttpResponseMessage(HttpStatusCode.NotFound)
            response.Content <- new StringContent($"no stub for {url}")
            Task.FromResult response

let private oidcTests =
    let mkClient (routes: (string * string) list) : HttpClient =
        new HttpClient(new StubHttpHandler(Map.ofList routes))

    let mkProviderExplicit (key: OidcFixture.IssuerKey) (issuer: string option) (audience: string option) =
        let client = mkClient [ key.JwksUrl, OidcFixture.buildJwks key ]

        let config = {
            Issuer = issuer
            Audience = audience
            KeySource = JwksExplicit key.JwksUrl
            TokenLocation = BearerHeader
            ClockSkewSeconds = None
            AcceptedAlgorithms = None
            PreferOidWhenPresent = None
            ClaimMapping = None
        }

        OidcAuthProvider.fromConfigWith client None config

    let mkProviderDiscovery (key: OidcFixture.IssuerKey) (audience: string option) =
        let client =
            mkClient [
                key.DiscoveryUrl, OidcFixture.buildDiscovery key
                key.JwksUrl, OidcFixture.buildJwks key
            ]

        let config = {
            Issuer = Some key.IssuerUrl
            Audience = audience
            KeySource = JwksDiscovery key.IssuerUrl
            TokenLocation = BearerHeader
            ClockSkewSeconds = None
            AcceptedAlgorithms = None
            PreferOidWhenPresent = None
            ClaimMapping = None
        }

        OidcAuthProvider.fromConfigWith client None config

    testList "OidcAuthProvider" [
        testCaseAsync "ValidateRequest validates an RS256 token against JwksExplicit"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None None

            let token =
                OidcFixture.mintRs256 key [
                    "sub", box "alice"
                    "name", box "Alice"
                    "email", box "alice@example.com"
                    "exp", futureExp ()
                ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok; got Error: %s" e
            | Ok user ->
                Expect.equal user.UserId (UserId "alice") "UserId from sub"
                Expect.equal user.DisplayName "Alice" "DisplayName from name"
                Expect.equal user.Email (Some "alice@example.com") "Email from email"
        }

        testCaseAsync "ValidateRequest validates via OIDC discovery (JwksDiscovery)"
        <| async {
            // Exercises the .well-known fetch + jwks_uri extraction path,
            // confirming the discovery flow uses the injected HttpClient.
            let key = OidcFixture.mkKey ()
            let p = mkProviderDiscovery key None

            let token =
                OidcFixture.mintRs256 key [ "sub", box "bob"; "iss", box key.IssuerUrl; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "bob") "UserId from sub via discovery flow"
        }

        testCaseAsync "Phase 134: refuses a cleartext (http) discovered jwks_uri"
        <| async {
            // Issuer is https (construction-time requireHttps passes), but
            // a hostile / compromised metadata document returns an http
            // jwks_uri. The request-time guard must refuse before fetching
            // keys over a MITM-substitutable channel — even though the stub
            // WOULD serve a valid key set at that URL.
            let key = OidcFixture.mkKey ()
            let evilJwksUrl = "http://evil.example/jwks.json"

            let discoveryDoc =
                $"""{{"issuer":"{key.IssuerUrl}","jwks_uri":"{evilJwksUrl}","authorization_endpoint":"{key.IssuerUrl}/auth","token_endpoint":"{key.IssuerUrl}/token","id_token_signing_alg_values_supported":["RS256"]}}"""

            let client =
                mkClient [ key.DiscoveryUrl, discoveryDoc; evilJwksUrl, OidcFixture.buildJwks key ]

            let config = {
                Issuer = Some key.IssuerUrl
                Audience = None
                KeySource = JwksDiscovery key.IssuerUrl
                TokenLocation = BearerHeader
                ClockSkewSeconds = None
                AcceptedAlgorithms = None
                PreferOidWhenPresent = None
                ClaimMapping = None
            }

            let p = OidcAuthProvider.fromConfigWith client None config

            let token =
                OidcFixture.mintRs256 key [ "sub", box "mallory"; "iss", box key.IssuerUrl; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected refusal of cleartext discovered jwks_uri, but validation succeeded"
            | Error _ -> ()
        }

        testCaseAsync "Phase 134: permits a loopback-http discovered jwks_uri (local dev IdP)"
        <| async {
            // The loopback carve-out applies to the discovered endpoint too,
            // so a local mock IdP serving keys over http on a loopback host
            // still validates.
            let key = OidcFixture.mkKey ()
            let loopbackJwksUrl = "http://127.0.0.1/oidc-fixture-jwks.json"

            let discoveryDoc =
                $"""{{"issuer":"{key.IssuerUrl}","jwks_uri":"{loopbackJwksUrl}","authorization_endpoint":"{key.IssuerUrl}/auth","token_endpoint":"{key.IssuerUrl}/token","id_token_signing_alg_values_supported":["RS256"]}}"""

            let client =
                mkClient [ key.DiscoveryUrl, discoveryDoc; loopbackJwksUrl, OidcFixture.buildJwks key ]

            let config = {
                Issuer = Some key.IssuerUrl
                Audience = None
                KeySource = JwksDiscovery key.IssuerUrl
                TokenLocation = BearerHeader
                ClockSkewSeconds = None
                AcceptedAlgorithms = None
                PreferOidWhenPresent = None
                ClaimMapping = None
            }

            let p = OidcAuthProvider.fromConfigWith client None config

            let token =
                OidcFixture.mintRs256 key [ "sub", box "devuser"; "iss", box key.IssuerUrl; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "loopback-http discovered jwks_uri should be permitted; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "devuser") "loopback dev IdP validates"
        }

        testCaseAsync "GetUser lenient: valid token returns the user"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None None
            let token = OidcFixture.mintRs256 key [ "sub", box "carol"; "exp", futureExp () ]
            let! user = p.GetUser(bearerCtx token)

            Expect.equal user.UserId (UserId "carol") "UserId from valid token"
        }

        testCaseAsync "GetUser lenient: missing token returns anonymous"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None None
            let! user = p.GetUser(mkContext () |> toReq)

            Expect.equal user.UserId (UserId "anonymous") "no token → anonymous"
        }

        testCaseAsync "Rejects expired tokens"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None None
            let token = OidcFixture.mintRs256 key [ "sub", box "alice"; "exp", pastExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for expired token"
            | Error _ -> ()
        }

        testCaseAsync "Rejects tokens signed by a different key"
        <| async {
            // Two distinct keypairs share a kid: a forged token signed by
            // the attacker's key carries the legitimate kid in its header
            // but the provider verifies against the legitimate JWKS, which
            // is the public half of the legitimate key.
            let legitKey = OidcFixture.mkKey ()

            let attackerKey = { legitKey with Rsa = RSA.Create 2048 }

            let p = mkProviderExplicit legitKey None None

            let token =
                OidcFixture.mintRs256 attackerKey [ "sub", box "attacker"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for bad signature"
            | Error _ -> ()
        }

        testCaseAsync "Rejects tokens with wrong issuer when Issuer is configured"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key (Some "https://expected.example.com") None

            let token =
                OidcFixture.mintRs256 key [
                    "sub", box "alice"
                    "iss", box "https://other.example.com"
                    "exp", futureExp ()
                ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for mismatched issuer"
            | Error _ -> ()
        }

        testCaseAsync "Rejects tokens with wrong audience when Audience is configured"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None (Some "expected-aud")

            let token =
                OidcFixture.mintRs256 key [ "sub", box "alice"; "aud", box "other-aud"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for mismatched audience"
            | Error _ -> ()
        }

        testCaseAsync "Accepts token when Issuer + Audience claims match config"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key (Some key.IssuerUrl) (Some "my-app")

            let token =
                OidcFixture.mintRs256 key [
                    "sub", box "alice"
                    "iss", box key.IssuerUrl
                    "aud", box "my-app"
                    "exp", futureExp ()
                ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok with matching claims; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "alice") "claims matched"
        }

        testCaseAsync "Rejects tokens with unknown kid"
        <| async {
            // Forge a token whose kid header doesn't match any JWKS
            // entry. The provider tries a force-refresh on kid-miss;
            // the refresh hits the same stub (still only the legit kid)
            // and returns UnknownKid.
            let legitKey = OidcFixture.mkKey ()

            let forgedKey = {
                legitKey with
                    Kid = $"forged-kid-{Guid.NewGuid():N}"
                    Rsa = RSA.Create 2048
            }

            let p = mkProviderExplicit legitKey None None

            let token =
                OidcFixture.mintRs256 forgedKey [ "sub", box "attacker"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for unknown kid"
            | Error _ -> ()
        }

        testCaseAsync "Rejects tokens with no kid in the header"
        <| async {
            // Hand-mint a token without kid in the header. The provider
            // requires kid to route to a JWKS entry; absence is
            // MalformedToken "header has no kid".
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None None

            let base64UrlEncodeBytes (bytes: byte[]) =
                Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=')

            let header = """{"alg":"RS256","typ":"JWT"}"""
            let headerB64 = base64UrlEncodeBytes (Encoding.UTF8.GetBytes header)

            let payload =
                let dict = System.Collections.Generic.Dictionary<string, obj>()
                dict["sub"] <- box "alice"
                dict["exp"] <- futureExp ()
                JsonSerializer.Serialize dict

            let payloadB64 = base64UrlEncodeBytes (Encoding.UTF8.GetBytes payload)
            let message = Encoding.UTF8.GetBytes $"{headerB64}.{payloadB64}"

            let signature =
                key.Rsa.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)

            let token = $"{headerB64}.{payloadB64}.{base64UrlEncodeBytes signature}"

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for missing kid"
            | Error _ -> ()
        }

        testCaseAsync "Rejects HS256-signed tokens (algorithm not RS256)"
        <| async {
            // The HS256 path belongs to StaticJwtAuthProvider; OIDC
            // rejects non-RS256 algorithms outright with
            // UnsupportedAlgorithm.
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None None

            let hs256Token =
                JwtMinter.mint "any-secret-32-bytes-long-blah-blah!!" [ "sub", box "alice"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx hs256Token) with
            | Ok _ -> failtest "Expected Error for HS256 token against OIDC provider"
            | Error _ -> ()
        }

        testCaseAsync "Rejects malformed token"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None None
            let ctx = bearerCtx "not-even-a-jwt"

            match! p.ValidateRequest ctx with
            | Ok _ -> failtest "Expected Error for malformed token"
            | Error _ -> ()
        }

        // ─── Phase 3.A — algorithm whitelist + per-algorithm verify ──

        testCaseAsync "Default config accepts RS256 only (no AcceptedAlgorithms set)"
        <| async {
            // The whole pre-Phase-3.A test suite above is the
            // RS256-Ok proof for this lane. Pair it with an RS384
            // rejection against the same default config to lock in
            // the byte-for-byte backward-compat guarantee: today's
            // deployments inherit `AcceptedAlgorithms = None`, which
            // resolves to `[RS256]`.
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None None

            let rs384Token =
                OidcFixture.mintRsa RS384 key [ "sub", box "alice"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx rs384Token) with
            | Ok _ -> failtest "Default RS256-only whitelist should reject RS384"
            | Error _ -> ()
        }

        testCaseAsync "RS384 token validates when whitelist includes RS384"
        <| async {
            let key = OidcFixture.mkKey ()

            let client =
                new HttpClient(new StubHttpHandler(Map.ofList [ key.JwksUrl, OidcFixture.buildJwks key ]))

            let config = {
                Issuer = None
                Audience = None
                KeySource = JwksExplicit key.JwksUrl
                TokenLocation = BearerHeader
                ClockSkewSeconds = None
                AcceptedAlgorithms = Some [ RS256; RS384 ]
                PreferOidWhenPresent = None
                ClaimMapping = None
            }

            let p = OidcAuthProvider.fromConfigWith client None config

            let token =
                OidcFixture.mintRsa RS384 key [ "sub", box "alice"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok for RS384; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "alice") "RS384-signed token validated"
        }

        testCaseAsync "RS512 token validates when whitelist includes RS512"
        <| async {
            let key = OidcFixture.mkKey ()

            let client =
                new HttpClient(new StubHttpHandler(Map.ofList [ key.JwksUrl, OidcFixture.buildJwks key ]))

            let config = {
                Issuer = None
                Audience = None
                KeySource = JwksExplicit key.JwksUrl
                TokenLocation = BearerHeader
                ClockSkewSeconds = None
                AcceptedAlgorithms = Some [ RS512 ]
                PreferOidWhenPresent = None
                ClaimMapping = None
            }

            let p = OidcAuthProvider.fromConfigWith client None config

            let token =
                OidcFixture.mintRsa RS512 key [ "sub", box "alice"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok for RS512; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "alice") "RS512-signed token validated"
        }

        testCaseAsync "PS256 token validates when whitelist includes PS256"
        <| async {
            // PS256 uses the same RSA key shape as RS256 but PSS padding.
            // Reuses the existing RSA JWKS (PSS / PKCS#1 distinction is
            // signature-side only — the JWK key material is identical).
            let key = OidcFixture.mkKey ()

            let client =
                new HttpClient(new StubHttpHandler(Map.ofList [ key.JwksUrl, OidcFixture.buildJwks key ]))

            let config = {
                Issuer = None
                Audience = None
                KeySource = JwksExplicit key.JwksUrl
                TokenLocation = BearerHeader
                ClockSkewSeconds = None
                AcceptedAlgorithms = Some [ PS256 ]
                PreferOidWhenPresent = None
                ClaimMapping = None
            }

            let p = OidcAuthProvider.fromConfigWith client None config

            let token =
                OidcFixture.mintRsa PS256 key [ "sub", box "alice"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok for PS256; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "alice") "PS256-signed token validated"
        }

        testCaseAsync "ES256 token validates when whitelist includes ES256 (EC JWKS)"
        <| async {
            // The Cognito / Firebase-shaped path: EC JWKS, ES256
            // signature in IEEE-P1363 form.
            let key = OidcFixture.mkEcKey ()

            let client =
                new HttpClient(new StubHttpHandler(Map.ofList [ key.JwksUrl, OidcFixture.buildEcJwks key ]))

            let config = {
                Issuer = None
                Audience = None
                KeySource = JwksExplicit key.JwksUrl
                TokenLocation = BearerHeader
                ClockSkewSeconds = None
                AcceptedAlgorithms = Some [ RS256; ES256 ]
                PreferOidWhenPresent = None
                ClaimMapping = None
            }

            let p = OidcAuthProvider.fromConfigWith client None config

            let token = OidcFixture.mintEs256 key [ "sub", box "alice"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok for ES256; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "alice") "ES256-signed token validated"
        }

        testCaseAsync "ES256 token rejected when whitelist is [RS256] (operator trust set wins)"
        <| async {
            // The signature itself would verify against the EC JWKS —
            // but the operator's `AcceptedAlgorithms = Some [RS256]`
            // explicitly excludes ES256. Reject with
            // `UnsupportedAlgorithm "ES256"`, not `InvalidSignature`,
            // because the rejection is policy-driven, not crypto-
            // driven.
            let key = OidcFixture.mkEcKey ()

            let client =
                new HttpClient(new StubHttpHandler(Map.ofList [ key.JwksUrl, OidcFixture.buildEcJwks key ]))

            let config = {
                Issuer = None
                Audience = None
                KeySource = JwksExplicit key.JwksUrl
                TokenLocation = BearerHeader
                ClockSkewSeconds = None
                AcceptedAlgorithms = Some [ RS256 ]
                PreferOidWhenPresent = None
                ClaimMapping = None
            }

            let p = OidcAuthProvider.fromConfigWith client None config

            let token = OidcFixture.mintEs256 key [ "sub", box "alice"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Whitelist [RS256] should reject ES256 even with valid EC signature"
            | Error e ->
                Expect.stringContains
                    e
                    "ES256"
                    "Error message should name the rejected algorithm so the operator can widen the whitelist if intentional"
        }

        // ─── Phase 341 — azp multi-audience binding (RFC 8725 §3.9) ──

        testCaseAsync "Rejects a multi-audience token without a matching azp (RFC 8725 §3.9)"
        <| async {
            // aud carries THIS app plus a second party; without azp the
            // token was never disambiguated to this app, so it must not
            // validate even though the expected audience is a member.
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None (Some "my-app")

            let token =
                OidcFixture.mintRs256 key [
                    "sub", box "alice"
                    "aud", box [| "my-app"; "attacker-app" |]
                    "exp", futureExp ()
                ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "multi-audience token without azp must be rejected"
            | Error _ -> ()
        }

        testCaseAsync "Accepts a multi-audience token whose azp matches the expected audience"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None (Some "my-app")

            let token =
                OidcFixture.mintRs256 key [
                    "sub", box "alice"
                    "aud", box [| "my-app"; "other-app" |]
                    "azp", box "my-app"
                    "exp", futureExp ()
                ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "matching azp should validate; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "alice") "multi-aud + matching azp accepted"
        }

        testCaseAsync "Rejects a multi-audience token whose azp names a different party"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None (Some "my-app")

            let token =
                OidcFixture.mintRs256 key [
                    "sub", box "alice"
                    "aud", box [| "my-app"; "attacker-app" |]
                    "azp", box "attacker-app"
                    "exp", futureExp ()
                ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "azp naming a different party must be rejected"
            | Error _ -> ()
        }

        testCaseAsync "Single-audience token is unaffected by the azp rule (no azp required)"
        <| async {
            // Backward-compat (GP 11): the azp binding only applies when
            // aud carries MORE THAN ONE entry. A single-audience token
            // with no azp continues to validate exactly as before.
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None (Some "my-app")

            let token =
                OidcFixture.mintRs256 key [ "sub", box "alice"; "aud", box "my-app"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "single-audience token should validate without azp; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "alice") "single-aud unchanged"
        }

        // ─── Phase 341 — iat-based maximum token age ─────────────────

        testCaseAsync "Rejects a token older than the configured max age"
        <| async {
            let key = OidcFixture.mkKey ()

            let client =
                new HttpClient(new StubHttpHandler(Map.ofList [ key.JwksUrl, OidcFixture.buildJwks key ]))

            let config = {
                Issuer = None
                Audience = None
                KeySource = JwksExplicit key.JwksUrl
                TokenLocation = BearerHeader
                ClockSkewSeconds = None
                AcceptedAlgorithms = None
                PreferOidWhenPresent = None
                ClaimMapping = None
            }

            let hardening = {
                OidcAuthProvider.OidcHardening.defaults with
                    MaxTokenAgeSeconds = Some 300L
            }

            let p = OidcAuthProvider.fromConfigWithHardened client None hardening config

            // iat two hours ago, exp still in the future — expiry is fine,
            // but the absolute age exceeds the 300s bound.
            let oldIat = DateTimeOffset.UtcNow.AddHours(-2.0).ToUnixTimeSeconds() |> box

            let token =
                OidcFixture.mintRs256 key [ "sub", box "alice"; "iat", oldIat; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "token older than the configured max age must be rejected"
            | Error _ -> ()
        }

        testCaseAsync "Accepts a fresh token within the configured max age"
        <| async {
            let key = OidcFixture.mkKey ()

            let client =
                new HttpClient(new StubHttpHandler(Map.ofList [ key.JwksUrl, OidcFixture.buildJwks key ]))

            let config = {
                Issuer = None
                Audience = None
                KeySource = JwksExplicit key.JwksUrl
                TokenLocation = BearerHeader
                ClockSkewSeconds = None
                AcceptedAlgorithms = None
                PreferOidWhenPresent = None
                ClaimMapping = None
            }

            let hardening = {
                OidcAuthProvider.OidcHardening.defaults with
                    MaxTokenAgeSeconds = Some 300L
            }

            let p = OidcAuthProvider.fromConfigWithHardened client None hardening config
            let freshIat = DateTimeOffset.UtcNow.ToUnixTimeSeconds() |> box

            let token =
                OidcFixture.mintRs256 key [ "sub", box "alice"; "iat", freshIat; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "fresh token within max age should validate; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "alice") "fresh token accepted"
        }

        testCaseAsync "Rejects a token with no iat when a max age is configured"
        <| async {
            let key = OidcFixture.mkKey ()

            let client =
                new HttpClient(new StubHttpHandler(Map.ofList [ key.JwksUrl, OidcFixture.buildJwks key ]))

            let config = {
                Issuer = None
                Audience = None
                KeySource = JwksExplicit key.JwksUrl
                TokenLocation = BearerHeader
                ClockSkewSeconds = None
                AcceptedAlgorithms = None
                PreferOidWhenPresent = None
                ClaimMapping = None
            }

            let hardening = {
                OidcAuthProvider.OidcHardening.defaults with
                    MaxTokenAgeSeconds = Some 300L
            }

            let p = OidcAuthProvider.fromConfigWithHardened client None hardening config
            // No iat minted — the age bound cannot be honoured, so reject.
            let token = OidcFixture.mintRs256 key [ "sub", box "alice"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "max-age configured but no iat must be rejected"
            | Error _ -> ()
        }

        testCaseAsync "Default provider ignores iat when no max age is configured (GP 11)"
        <| async {
            // A very old iat is harmless without a configured bound — the
            // default provider preserves prior behaviour byte-for-byte.
            let key = OidcFixture.mkKey ()
            let p = mkProviderExplicit key None None
            let oldIat = DateTimeOffset.UtcNow.AddDays(-30.0).ToUnixTimeSeconds() |> box

            let token =
                OidcFixture.mintRs256 key [ "sub", box "alice"; "iat", oldIat; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "old iat with no max age should validate; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "alice") "iat ignored without a max-age bound"
        }
    ]

// ─── OidcAuthProvider — metrics emission (Phase 9e.A) ───────────────
//
// Confirms the per-instance `IMetricsSink` wiring lands the canonical
// `toolup.auth.validate.*` counters with the `provider=oidc` tag, and
// that the no-metrics constructor path is a no-op (no module-level
// state side effects between fixtures — the prior `setMetricsSink`
// pattern carried that hazard).

let private oidcMetricsTests =
    let mkClient (routes: (string * string) list) : HttpClient =
        new HttpClient(new StubHttpHandler(Map.ofList routes))

    let mkConfig (key: OidcFixture.IssuerKey) : AuthConfig = {
        Issuer = None
        Audience = None
        KeySource = JwksExplicit key.JwksUrl
        TokenLocation = BearerHeader
        ClockSkewSeconds = None
        AcceptedAlgorithms = None
        PreferOidWhenPresent = None
        ClaimMapping = None
    }

    testList "OidcAuthProvider — metrics emission" [
        testCaseAsync "Successful validation increments validate.success with provider=oidc"
        <| async {
            let key = OidcFixture.mkKey ()
            let client = mkClient [ key.JwksUrl, OidcFixture.buildJwks key ]
            let sink = Fakes.TestMetricsSink()

            let provider =
                OidcAuthProvider.fromConfigWithMetrics client None (Some(sink :> IMetricsSink)) (mkConfig key)

            let token = OidcFixture.mintRs256 key [ "sub", box "alice"; "exp", futureExp () ]

            match! provider.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok; got Error: %s" e
            | Ok _ ->
                let entries = sink.Increments |> Seq.toList

                Expect.equal entries.Length 1 "Exactly one increment expected for a single successful validation"

                let counter, tags = entries[0]
                Expect.equal counter AuthMetrics.ValidateSuccess "Success counter name"

                Expect.equal (Map.tryFind AuthMetrics.ProviderTag tags) (Some "oidc") "Provider tag identifies oidc"
        }

        testCaseAsync "Missing token increments validate.no_token"
        <| async {
            let key = OidcFixture.mkKey ()
            let client = mkClient [ key.JwksUrl, OidcFixture.buildJwks key ]
            let sink = Fakes.TestMetricsSink()

            let provider =
                OidcAuthProvider.fromConfigWithMetrics client None (Some(sink :> IMetricsSink)) (mkConfig key)

            match! provider.ValidateRequest(mkContext () |> toReq) with
            | Ok _ -> failtest "Expected Error for missing bearer token"
            | Error _ ->
                let counters = sink.Increments |> Seq.map fst |> Seq.toList

                Expect.contains counters AuthMetrics.ValidateNoToken "no_token counter emitted"
        }

        testCaseAsync "Expired token increments validate.expired"
        <| async {
            let key = OidcFixture.mkKey ()
            let client = mkClient [ key.JwksUrl, OidcFixture.buildJwks key ]
            let sink = Fakes.TestMetricsSink()

            let provider =
                OidcAuthProvider.fromConfigWithMetrics client None (Some(sink :> IMetricsSink)) (mkConfig key)

            let token = OidcFixture.mintRs256 key [ "sub", box "alice"; "exp", pastExp () ]

            match! provider.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for expired token"
            | Error _ ->
                let counters = sink.Increments |> Seq.map fst |> Seq.toList

                Expect.contains counters AuthMetrics.ValidateExpired "expired counter emitted"
        }

        testCaseAsync "Provider built without a sink elides emission and does not throw"
        <| async {
            // Constructed via the legacy `fromConfigWith` (no metrics)
            // — the validation path must complete identically, including
            // the same set of outcomes a metered provider would emit.
            // The absence of a sink is signalled by the provider running
            // to completion without any module-level state being touched
            // (the prior `setMetricsSink` setter pattern is retired).
            let key = OidcFixture.mkKey ()
            let client = mkClient [ key.JwksUrl, OidcFixture.buildJwks key ]
            let provider = OidcAuthProvider.fromConfigWith client None (mkConfig key)

            let token = OidcFixture.mintRs256 key [ "sub", box "alice"; "exp", futureExp () ]

            match! provider.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "alice") "validation succeeds without a sink"
        }

        testCaseAsync "Two provider instances bind independent sinks (no cross-instance pollution)"
        <| async {
            // The setter pattern leaked sinks across providers via the
            // module-level `metricsSink`. Per-instance binding under
            // 9e.A removes that hazard — assert it directly: a
            // validation against provider A's sink does not surface on
            // provider B's sink.
            let key = OidcFixture.mkKey ()
            let client = mkClient [ key.JwksUrl, OidcFixture.buildJwks key ]
            let sinkA = Fakes.TestMetricsSink()
            let sinkB = Fakes.TestMetricsSink()

            let providerA =
                OidcAuthProvider.fromConfigWithMetrics client None (Some(sinkA :> IMetricsSink)) (mkConfig key)

            let providerB =
                OidcAuthProvider.fromConfigWithMetrics client None (Some(sinkB :> IMetricsSink)) (mkConfig key)

            let token = OidcFixture.mintRs256 key [ "sub", box "alice"; "exp", futureExp () ]

            let! _ = providerA.ValidateRequest(bearerCtx token)

            Expect.equal (Seq.length sinkA.Increments) 1 "A sink saw provider A's increment"
            Expect.equal (Seq.length sinkB.Increments) 0 "B sink saw no leakage from provider A"
        }
    ]

// ─── OidcAuthProvider — IAuthProvider contract via mock issuer ──────
//
// Same provider as `oidcTests`, but driven through the reusable
// `IAuthProviderContract` pack over a *real* Kestrel OIDC issuer +
// genuine OIDC discovery (no `StubHttpMessageHandler`). This adds
// real-socket / real-discovery fidelity and is the deferred Phase 3b
// "local OIDC mock issuer for e2e testing" deliverable.
//
// `lazy` + `testSequenced` boot the issuer once for the whole pack;
// the trailing teardown case stops Kestrel after the contract cases
// (sequenced lists run in declaration order).

let private oidcMockIssuerContract =
    let server = lazy (MockOidcServer.start MockOidcConfig.defaults)

    let fixture: IAuthProviderContract.AuthProviderContractFixture =
        let s = server.Value

        let config = {
            Issuer = Some s.IssuerUrl
            Audience = None
            KeySource = JwksDiscovery s.IssuerUrl
            TokenLocation = BearerHeader
            ClockSkewSeconds = None
            AcceptedAlgorithms = None
            PreferOidWhenPresent = None
            ClaimMapping = None
        }

        let provider = OidcAuthProvider.fromConfigWith (new HttpClient()) None config

        {
            Name = "OidcAuthProvider via MockOidcServer"
            Provider = provider
            ValidCtx = fun () -> bearerCtx (s.MintAccessToken())
            ExpectedUserId = MockOidcConfig.defaults.Subject
            ExpiredCtx = fun () -> bearerCtx (s.MintExpiredToken())
            EmptyCtx = fun () -> mkContext () |> toReq
        }

    testSequenced (
        testList "OidcAuthProvider (mock issuer)" [
            IAuthProviderContract.tests fixture
            testCase "teardown: stop mock issuer"
            <| fun () ->
                if server.IsValueCreated then
                    (server.Value :> IDisposable).Dispose()
        ]
    )

// ─── OIDC construction guards (Gap audit 2026-06-12 Auth G3) ────────
//
// Cleartext discovery / JWKS URLs are refused at construction — a MITM
// on an http fetch substitutes the key set and forged tokens validate.
// Loopback http is the dev escape hatch (local mock IdP without TLS).

let private oidcConstructionTests =
    let mkConfig (keySource: KeySource) = {
        Issuer = None
        Audience = None
        KeySource = keySource
        TokenLocation = BearerHeader
        ClockSkewSeconds = None
        AcceptedAlgorithms = None
        PreferOidWhenPresent = None
        ClaimMapping = None
    }

    testList "OidcAuthProvider construction" [
        testCase "refuses an http non-loopback issuer"
        <| fun () ->
            Expect.throwsT<ArgumentException>
                (fun () ->
                    OidcAuthProvider.fromConfig None (mkConfig (JwksDiscovery "http://idp.example.com"))
                    |> ignore)
                "cleartext issuer must be refused at construction"

        testCase "refuses an http non-loopback explicit JWKS URL"
        <| fun () ->
            Expect.throwsT<ArgumentException>
                (fun () ->
                    OidcAuthProvider.fromConfig None (mkConfig (JwksExplicit "http://idp.example.com/jwks.json"))
                    |> ignore)
                "cleartext JWKS URL must be refused at construction"

        testCase "permits an http loopback issuer (dev escape hatch)"
        <| fun () ->
            OidcAuthProvider.fromConfig None (mkConfig (JwksDiscovery "http://127.0.0.1:54321"))
            |> ignore

        testCase "permits an https issuer"
        <| fun () ->
            OidcAuthProvider.fromConfig None (mkConfig (JwksDiscovery "https://idp.example.com"))
            |> ignore
    ]

// ─── Phase 341 — strict fail-closed on stale JWKS ────────────────────
//
// Drives the internal `OidcAuthProviderJwks.getJwksCore` directly (via
// InternalsVisibleTo) so the time-gated stale window is deterministic:
// seed the process cache with a successful fetch, then force a re-fetch
// (an already-elapsed ttl) against a failing client. Default mode serves
// the stale cache; strict mode (fail-closed) surfaces the fetch error.
//
// Phase 463 note: the forcing device here used to be `TimeSpan.Zero`, and
// is now a one-tick ttl. Zero no longer means "already expired" — it means
// the JWKS cache is DISABLED, which by design serves nothing at all,
// stale fallback included (see `OidcJwksTtlTests`). A one-tick ttl is
// what this case always meant: expired, but still a cache.

let private oidcStaleJwksTests =
    testList "OidcAuthProvider — strict JWKS fail-closed (Phase 341)" [
        testCaseAsync "default serves stale cached keys on refresh failure; strict mode fails closed"
        <| async {
            let key = OidcFixture.mkKey ()

            let okClient =
                new HttpClient(new StubHttpHandler(Map.ofList [ key.JwksUrl, OidcFixture.buildJwks key ]))

            // Empty route map → every fetch 404s (JwksUnavailable).
            let failClient = new HttpClient(new StubHttpHandler(Map.empty))

            let tenMin = TimeSpan.FromMinutes 10.0
            let oneMin = TimeSpan.FromMinutes 1.0
            // Expired for any entry seeded a moment ago, but still an
            // ENABLED cache — see the Phase 463 note above.
            let elapsed = TimeSpan.FromTicks 1L

            // 1. Seed the process cache with a successful fetch.
            let! seeded = OidcAuthProviderJwks.getJwksCore okClient Logger.silent key.JwksUrl false false tenMin oneMin

            // 2. Default (failClosed=false): an elapsed ttl forces a re-fetch
            //    that fails → the stale fallback serves the seeded key set.
            let! staleDefault =
                OidcAuthProviderJwks.getJwksCore failClient Logger.silent key.JwksUrl false false elapsed oneMin

            // 3. Strict (failClosed=true): same stale window → Error, no serve.
            let! staleStrict =
                OidcAuthProviderJwks.getJwksCore failClient Logger.silent key.JwksUrl false true elapsed oneMin

            match seeded with
            | Ok keys -> Expect.equal keys.Count 1 "seed fetch returns the one JWKS key"
            | Error e -> failtestf "seed fetch should succeed; got %A" e

            match staleDefault with
            | Ok keys -> Expect.equal keys.Count 1 "default mode serves the stale cached key set"
            | Error e -> failtestf "default mode should serve stale keys on fetch failure; got %A" e

            match staleStrict with
            | Ok _ -> failtest "strict mode must fail closed on a stale-key window, not serve cached keys"
            | Error _ -> ()
        }
    ]

// ─── Phase 341 — OidcAuthValidator audience-none preflight warning ───
//
// A reachable issuer (MockOidcServer) is required so the reachability
// probe succeeds and the audience-none advisory can surface as a
// `Warning` (a probe failure would be the more-severe `Error`).

let private oidcAudiencePreflightTests =
    let server = lazy (MockOidcServer.start MockOidcConfig.defaults)

    testSequenced (
        testList "OidcAuthValidator audience preflight (Phase 341)" [
            testCaseAsync "warns when audience is unset (aud check would be skipped)"
            <| async {
                let s = server.Value
                let v = OidcAuthValidator.createWithAudience s.IssuerUrl None

                match! v.Validate() with
                | ConfigValidation.Warning msg ->
                    Expect.stringContains msg "audience" "warning names the unbound audience"
                | other -> failtestf "expected a Warning for unset audience; got %A" other
            }

            testCaseAsync "ok when an audience is configured"
            <| async {
                let s = server.Value
                let v = OidcAuthValidator.createWithAudience s.IssuerUrl (Some "my-app")

                match! v.Validate() with
                | ConfigValidation.Ok -> ()
                | other -> failtestf "expected Ok with a configured audience; got %A" other
            }

            testCase "teardown: stop mock issuer"
            <| fun () ->
                if server.IsValueCreated then
                    (server.Value :> IDisposable).Dispose()
        ]
    )

// The removed companion's own answer is not re-implemented here. For
// every vector this pack drives it is recoverable from the vector
// itself, so it is asserted as a LITERAL at each case below — see the
// `RECORDED:` note on each.

let private oidcClaimMappingTests =
    let mkMappedProvider (key: OidcFixture.IssuerKey) (mapping: ClaimMapping option) =
        let client =
            new HttpClient(new StubHttpHandler(Map.ofList [ key.JwksUrl, OidcFixture.buildJwks key ]))

        let config = {
            Issuer = None
            Audience = None
            KeySource = JwksExplicit key.JwksUrl
            TokenLocation = BearerHeader
            ClockSkewSeconds = None
            AcceptedAlgorithms = None
            PreferOidWhenPresent = None
            ClaimMapping = mapping
        }

        OidcAuthProvider.fromConfigWith client None config

    /// Every hostile shape `IdentitySanitiser` refuses, as the seam must
    /// see them: a mapped claim becomes a storage-scope container name
    /// exactly as `sub` does, so it is held to the identical rule.
    let hostileClaimValues = [
        "../../etc", "parent-directory traversal"
        "..\\..\\secrets", "backslash traversal"
        "tenants/other/secrets", "embedded path separator"
        "CON", "Windows reserved device name"
        ".hidden", "leading period"
        "has space", "embedded whitespace"
        String.replicate 300 "a", "over-length identifier"
    ]

    /// Identifiers a real deployment actually uses — these must survive
    /// the seam byte-for-byte, or the mapping is a naming policy rather
    /// than a projection.
    let benignClaimValues = [
        "9f1c2e7a-4b3d-4e5f-8a90-1122334455ab", "GUID-shaped Entra `oid`"
        "0123abcd4567", "opaque hex id"
        "seller-eu-1", "hyphenated regional id"
        "peer_2", "underscored id"
        "tenant.eu.buyer", "dotted hierarchical id"
    ]

    testList "OidcAuthProvider — claim mapping (AuthConfig.ClaimMapping)" [
        // ─── GP 11 — the unmapped path is untouched ──────────────────

        testCaseAsync "no mapping configured resolves `sub` exactly as before"
        <| async {
            let key = OidcFixture.mkKey ()
            let p = mkMappedProvider key None

            let token =
                OidcFixture.mintRs256 key [
                    "sub", box "alice"
                    "oid", box "alice-object-id"
                    "tid", box "alice-tenant"
                    "exp", futureExp ()
                ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok; got Error: %s" e
            | Ok user ->
                Expect.equal user.UserId (UserId "alice") "UserId still comes from `sub`"

                Expect.equal
                    user.TenantId
                    None
                    "TenantId is still unprojected — an `oid`/`tid`-bearing token changes nothing without a mapping"
        }

        testCase "an explicitly-supplied empty mapping is a no-op"
        <| fun () ->
            // `ClaimMapping.none` and `ClaimMapping = None` must agree,
            // so a builder that starts from `none` and sets nothing does
            // not accidentally acquire fail-closed behaviour.
            match
                OidcAuthProvider.applyValidatedClaimMapping
                    ClaimMapping.none
                    (ClaimMappingFixture.token [])
                    ClaimMappingFixture.innerUser
            with
            | Ok user -> Expect.equal user ClaimMappingFixture.innerUser "the user is returned unchanged"
            | Error(claim, reason) -> failtestf "expected a no-op; got a rejection on '%s': %s" claim reason

        // ─── The happy path, end to end through the real provider ────

        testCaseAsync "a configured `oid` mapping projects it onto UserId through the full validation pipeline"
        <| async {
            let key = OidcFixture.mkKey ()

            let p =
                mkMappedProvider
                    key
                    (Some {
                        UserIdClaim = Some "oid"
                        TenantIdClaim = Some "tid"
                        RolesClaim = None
                        GroupsClaim = None
                        GroupAliases = Map.empty
                        AllowedTenants = []
                        RequiredRoles = []
                        ApiRoleGrants = Set.empty
                        AdmitTeamMembers = false
                        PublicationReaders = []
                    })

            let token =
                OidcFixture.mintRs256 key [
                    "sub", box "pairwise-pseudonymous-subject"
                    "oid", box "stable-object-id"
                    "tid", box "home-tenant"
                    "name", box "Alice"
                    "exp", futureExp ()
                ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok; got Error: %s" e
            | Ok user ->
                Expect.equal user.UserId (UserId "stable-object-id") "UserId comes from the mapped `oid`, not `sub`"
                Expect.equal user.TenantId (Some "home-tenant") "TenantId comes from the mapped `tid`"
                Expect.equal user.DisplayName "Alice" "unmapped claims are resolved exactly as before"
        }

        testCaseAsync "a mapping naming `sub` reproduces the default identity"
        <| async {
            // The degenerate case is worth pinning: it proves the seam
            // is a projection over claim NAMES and not a special case
            // for `oid`.
            let key = OidcFixture.mkKey ()

            let p =
                mkMappedProvider
                    key
                    (Some {
                        UserIdClaim = Some "sub"
                        TenantIdClaim = None
                        RolesClaim = None
                        GroupsClaim = None
                        GroupAliases = Map.empty
                        AllowedTenants = []
                        RequiredRoles = []
                        ApiRoleGrants = Set.empty
                        AdmitTeamMembers = false
                        PublicationReaders = []
                    })

            let token = OidcFixture.mintRs256 key [ "sub", box "alice"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok; got Error: %s" e
            | Ok user ->
                Expect.equal user.UserId (UserId "alice") "mapping `sub` onto UserId is the identity projection"
        }

        // ─── Fail-closed: every way a named claim can be unusable ────

        testCaseAsync "a validated token missing the mapped claim is REJECTED, not fallen back"
        <| async {
            // The whole decision this phase records. The token is
            // otherwise perfect — signature, exp, `sub` all fine — so a
            // fallback implementation would return `Ok "alice"` here and
            // the deployment would silently see a different identity.
            let key = OidcFixture.mkKey ()

            let p =
                mkMappedProvider
                    key
                    (Some {
                        UserIdClaim = Some "oid"
                        TenantIdClaim = None
                        RolesClaim = None
                        GroupsClaim = None
                        GroupAliases = Map.empty
                        AllowedTenants = []
                        RequiredRoles = []
                        ApiRoleGrants = Set.empty
                        AdmitTeamMembers = false
                        PublicationReaders = []
                    })

            let token = OidcFixture.mintRs256 key [ "sub", box "alice"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok user -> failtestf "expected a fail-closed rejection; got Ok with UserId '%s'" user.UserId.Value
            | Error message ->
                Expect.stringContains message "oid" "the rejection names the claim that could not be honoured"

                Expect.stringContains
                    message
                    "absent"
                    "the rejection says the claim was absent rather than reporting a generic token failure"
        }

        testCaseAsync "GetUser degrades to anonymous when the mapped claim is missing"
        <| async {
            // `GetUser` is the lenient path: every validation failure
            // becomes anonymous rather than an error. A mapping failure
            // must ride the SAME path — an unmapped-but-authenticated
            // user leaking through the lenient entry point would defeat
            // the fail-closed decision on exactly the surfaces that use
            // it.
            let key = OidcFixture.mkKey ()

            let p =
                mkMappedProvider
                    key
                    (Some {
                        UserIdClaim = Some "oid"
                        TenantIdClaim = None
                        RolesClaim = None
                        GroupsClaim = None
                        GroupAliases = Map.empty
                        AllowedTenants = []
                        RequiredRoles = []
                        ApiRoleGrants = Set.empty
                        AdmitTeamMembers = false
                        PublicationReaders = []
                    })

            let token = OidcFixture.mintRs256 key [ "sub", box "alice"; "exp", futureExp () ]
            let! user = p.GetUser(bearerCtx token)

            Expect.isTrue
                (AuthenticatedUser.isAnonymous user)
                "a token whose mapping cannot be honoured yields no identity on the lenient path"
        }

        testCase "a mapped claim of a non-string JSON kind is rejected, naming the kind"
        <| fun () ->
            let mapping = {
                UserIdClaim = Some "oid"
                TenantIdClaim = None
                RolesClaim = None
                GroupsClaim = None
                GroupAliases = Map.empty
                AllowedTenants = []
                RequiredRoles = []
                ApiRoleGrants = Set.empty
                AdmitTeamMembers = false
                PublicationReaders = []
            }

            let cases = [
                """{"sub":"alice","oid":12345}""", "Number"
                """{"sub":"alice","oid":{"nested":"object"}}""", "Object"
                """{"sub":"alice","oid":["a","b"]}""", "Array"
                """{"sub":"alice","oid":true}""", "True"
            ]

            for payload, expectedKind in cases do
                match
                    OidcAuthProvider.applyValidatedClaimMapping
                        mapping
                        (ClaimMappingFixture.tokenRawJson payload)
                        ClaimMappingFixture.innerUser
                with
                | Ok user ->
                    failtestf "expected rejection for a %s claim; got UserId '%s'" expectedKind user.UserId.Value
                | Error(claim, reason) ->
                    Expect.equal claim "oid" "the failure is attributed to the mapped claim"

                    Expect.stringContains
                        reason
                        expectedKind
                        $"the reason names the JSON kind actually found ({expectedKind})"

        testCase "a mapped claim present but empty is rejected"
        <| fun () ->
            match
                seamMapped
                    {
                        UserIdClaim = Some "oid"
                        TenantIdClaim = None
                        RolesClaim = None
                        GroupsClaim = None
                        GroupAliases = Map.empty
                        AllowedTenants = []
                        RequiredRoles = []
                        ApiRoleGrants = Set.empty
                        AdmitTeamMembers = false
                        PublicationReaders = []
                    }
                    [ "oid", "" ]
            with
            | Ok user -> failtestf "expected rejection for an empty claim; got UserId '%s'" user.UserId.Value
            | Error(claim, reason) ->
                Expect.equal claim "oid" "the failure is attributed to the mapped claim"
                Expect.stringContains reason "empty" "the reason distinguishes empty from absent"

        testCase "a mapped claim refused by IdentitySanitiser is rejected, never applied raw"
        <| fun () ->
            // Two separate claims, and the second is the important one:
            // rejecting is necessary but not sufficient — a seam that
            // rejected the request AFTER writing the raw value onto the
            // user would still be a traversal.
            for value, description in hostileClaimValues do
                Expect.isFalse
                    (IdentitySanitiser.sanitiseScopeId value |> Result.isOk)
                    $"corpus row '{description}' must be one IdentitySanitiser refuses"

                match
                    seamMapped
                        {
                            UserIdClaim = Some "oid"
                            TenantIdClaim = None
                            RolesClaim = None
                            GroupsClaim = None
                            GroupAliases = Map.empty
                            AllowedTenants = []
                            RequiredRoles = []
                            ApiRoleGrants = Set.empty
                            AdmitTeamMembers = false
                            PublicationReaders = []
                        }
                        [ "oid", value ]
                with
                | Ok user -> failtestf "expected rejection for a %s; got UserId '%s'" description user.UserId.Value
                | Error(claim, _) -> Expect.equal claim "oid" $"the {description} rejection names the mapped claim"

        testCase "a well-formed mapped claim survives byte-for-byte"
        <| fun () ->
            // The negative control for the row above: without it, a seam
            // that had broken and started refusing EVERYTHING would pass
            // every hostile assertion.
            for value, description in benignClaimValues do
                match
                    seamMapped
                        {
                            UserIdClaim = Some "oid"
                            TenantIdClaim = Some "tid"
                            RolesClaim = None
                            GroupsClaim = None
                            GroupAliases = Map.empty
                            AllowedTenants = []
                            RequiredRoles = []
                            ApiRoleGrants = Set.empty
                            AdmitTeamMembers = false
                            PublicationReaders = []
                        }
                        [ "oid", value; "tid", value ]
                with
                | Error(claim, reason) -> failtestf "a %s was refused on '%s': %s" description claim reason
                | Ok user ->
                    Expect.equal user.UserId (UserId value) $"a well-formed {description} reaches UserId unchanged"
                    Expect.equal user.TenantId (Some value) $"a well-formed {description} reaches TenantId unchanged"

        testCase "a failing TenantId mapping rejects even when the UserId mapping succeeded"
        <| fun () ->
            // Partial application is not a state the seam may reach: a
            // user carrying a mapped UserId and an unmapped TenantId is
            // exactly the half-configured identity fail-closed exists to
            // refuse.
            match seamMapped ClaimMappingFixture.entraShaped [ "oid", "stable-object-id" ] with
            | Ok user -> failtestf "expected rejection; got a partially-mapped user (UserId '%s')" user.UserId.Value
            | Error(claim, _) -> Expect.equal claim "tid" "the failure is attributed to the claim that was missing"

        // ─── The removed companion's recorded behaviour (Phase 749) ──

        testCase "PARITY — the seam reproduces the companion's recorded mapping on every claim-bearing vector"
        <| fun () ->
            // RECORDED: for every vector below the removed decorator's
            // candidate chain produced the claim value verbatim —
            // `oid` -> UserId (preferred over `sub`), `tid` -> TenantId
            // — because each is a value `IdentitySanitiser` accepts.
            // Until Phase 749 this case drove the live companion and
            // compared; the companion's answer is now the literal on the
            // right, which is the same assertion with one fewer moving
            // part.
            let vectors =
                [
                    [ "oid", "entra-object-id"; "tid", "entra-tenant" ], "the companion's own control vector"
                    [ "oid", "user-1"; "tid", "tenant-1"; "sub", "pairwise-subject" ],
                    "`oid` wins over `sub`, as it did on the companion"
                ]
                @ (benignClaimValues
                   |> List.map (fun (value, description) -> [ "oid", value; "tid", value ], description))

            for claims, description in vectors do
                let expectedUserId = claims |> List.find (fst >> (=) "oid") |> snd
                let expectedTenantId = claims |> List.find (fst >> (=) "tid") |> snd

                match seamMapped ClaimMappingFixture.entraShaped claims with
                | Error(claim, reason) ->
                    failtestf "seam refused the parity vector (%s) on '%s': %s" description claim reason
                | Ok seam ->
                    Expect.equal seam.UserId (UserId expectedUserId) $"UserId parity on {description}"
                    Expect.equal seam.TenantId (Some expectedTenantId) $"TenantId parity on {description}"

        testCase "PARITY — the control vector is genuinely mapped, not merely agreed on"
        <| fun () ->
            // The anti-vacuity guard the parity case above needs: a
            // mapping that had stopped applying claims altogether would
            // return the inner user and still satisfy an equality
            // assertion written against it. RECORDED: the companion
            // returned "entra-object-id" here, not the inner subject.
            let claims = [ "oid", "entra-object-id"; "tid", "entra-tenant" ]

            match seamMapped ClaimMappingFixture.entraShaped claims with
            | Error(claim, reason) -> failtestf "seam refused the control vector on '%s': %s" claim reason
            | Ok seam ->
                Expect.notEqual
                    seam.UserId
                    ClaimMappingFixture.innerUser.UserId
                    "the seam genuinely overrides the inner UserId, as the companion did"

                Expect.equal seam.UserId (UserId "entra-object-id") "the seam projects the claim, not the inner subject"
                Expect.equal seam.TenantId (Some "entra-tenant") "the seam genuinely overrides the inner TenantId"

        testCase "DIVERGENCE — the seam is fail-closed exactly where the companion fell back"
        <| fun () ->
            // The one deliberate behavioural difference between the
            // removed companion and the substrate that replaced it, and
            // the only migration hazard a consumer coming off the
            // companion can be bitten by. RECORDED: on BOTH token shapes
            // the companion returned the INNER user as a success — a
            // different identity from the one the operator's mapping
            // asked for. The seam rejects instead, so the divergence is
            // safe in the direction that matters; it is pinned here so
            // it stays a documented behaviour rather than a surprise.
            let divergent = [
                [ "sub", "pairwise-subject" ], "the token carries no `oid` at all"
                [ "oid", "../../etc"; "sub", "pairwise-subject" ], "the `oid` is refused by IdentitySanitiser"
            ]

            for claims, description in divergent do
                match
                    seamMapped
                        {
                            UserIdClaim = Some "oid"
                            TenantIdClaim = None
                            RolesClaim = None
                            GroupsClaim = None
                            GroupAliases = Map.empty
                            AllowedTenants = []
                            RequiredRoles = []
                            ApiRoleGrants = Set.empty
                            AdmitTeamMembers = false
                            PublicationReaders = []
                        }
                        claims
                with
                | Ok user ->
                    failtestf
                        "the seam must reject where the companion fell back (%s); got UserId '%s'"
                        description
                        user.UserId.Value
                | Error(claim, _) -> Expect.equal claim "oid" $"the rejection names `oid` ({description})"

        testCase "the seam never resolves an identity the companion would have refused"
        <| fun () ->
            // The safety direction of the divergence, stated as a
            // property rather than a case list. RECORDED: for every
            // hostile value the companion fell back to the inner user
            // and so never yielded the raw value either — the seam is
            // strictly the safer of the two, never the looser.
            for value, description in hostileClaimValues do
                match
                    seamMapped
                        {
                            UserIdClaim = Some "oid"
                            TenantIdClaim = None
                            RolesClaim = None
                            GroupsClaim = None
                            GroupAliases = Map.empty
                            AllowedTenants = []
                            RequiredRoles = []
                            ApiRoleGrants = Set.empty
                            AdmitTeamMembers = false
                            PublicationReaders = []
                        }
                        [ "oid", value ]
                with
                | Ok user -> failtestf "the seam accepted a %s as UserId '%s'" description user.UserId.Value
                | Error _ -> ()
    ]

let tests =
    testList "AuthProviders" [
        oidcTests
        oidcConstructionTests
        oidcMetricsTests
        oidcMockIssuerContract
        oidcStaleJwksTests
        oidcAudiencePreflightTests
        oidcClaimMappingTests
    ]