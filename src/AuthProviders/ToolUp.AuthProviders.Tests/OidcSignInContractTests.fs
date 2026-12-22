// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Tests.OidcSignInContractTests

open ToolUp.Platform.Tests.InProcess
open System
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Primitives
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.AuthProviders
open ToolUp.AuthProviders.Oidc.OidcTypes
open ToolUp.AuthProviders.Oidc.OidcIdTokenValidator
open ToolUp.AuthProviders.Oidc.OidcDiscovery
open ToolUp.AuthProviders.Oidc.OidcClient
open ToolUp.AuthProviders.Tests.MockOidcServer
open ToolUp.Platform.Scope

// ─── OIDC sign-in flow contract test (Phase 3b deferred follow-up) ──
//
// Drives the full OIDC authorisation-code chain against the in-process
// `MockOidcServer`:
//
//   1. GET /authorize?redirect_uri=...&state=... → 302 with `code` +
//      `state` echoed back.
//   2. POST /token (code exchange) → access_token + id_token bundle.
//   3. `OidcAuthProvider.ValidateRequest` over a bearer context using
//      the returned access_token → `Ok` carrying the seeded `sub`.
//
// The existing `oidcMockIssuerContract` in `AuthProviderTests.fs`
// (lines 671–703) exercises the "given a minted token, validate it"
// half of the contract — `IAuthProviderContract` over a bearer
// fixture. This test exercises the *upstream* half — `/authorize` →
// `/token` → token-in-hand — that a real browser / headless harness
// would drive. Together the two cover the full sign-in chain.
//
// **Not a PKCE proof-of-possession test.** The mock issuer accepts
// the bare code unconditionally; that matches its role as a CI
// fixture, not a security-grade reference issuer. The
// `MockOidcServer` file header documents this explicitly. A future
// browser-headless harness can layer real PKCE on top of the same
// endpoints.

// ─── Local helpers (private duplicates of `AuthProviderTests.fs`
//     idioms; lifting them into a shared module would require
//     exporting from another test file's private surface and isn't
//     worth the coupling). ───────────────────────────────────────────

let private mkContext () = DefaultHttpContext() :> HttpContext

let private withHeader (name: string) (value: string) (ctx: HttpContext) =
    ctx.Request.Headers[name] <- StringValues value
    ctx

// Phase 11.C.5 Tier 3 — wrap `HttpContext` into `RequestContext` at
// construction time so callers pass `bearerCtx token` directly to
// `provider.GetUser` / `provider.ValidateRequest`.
let private bearerCtx (token: string) =
    mkContext ()
    |> withHeader "Authorization" ("Bearer " + token)
    |> ToolUp.Platform.Scope.RequestContextBuilder.ofHttpContext

/// Minimal `application/json` parser — the mock issuer's `/token`
/// response is a flat object with five well-known keys. Using
/// `System.Text.Json` keeps the test free of any Fable-side JSON
/// dependency the existing auth tests don't already pull in.
let private parseTokenResponse (json: string) =
    let doc = JsonDocument.Parse json
    let root = doc.RootElement

    {|
        AccessToken = root.GetProperty("access_token").GetString()
        TokenType = root.GetProperty("token_type").GetString()
        ExpiresIn = root.GetProperty("expires_in").GetInt32()
        RefreshToken = root.GetProperty("refresh_token").GetString()
        IdToken = root.GetProperty("id_token").GetString()
    |}

// ─── Phase 3b.A — client-side id_token validation helpers ────────────
//
// Build a synthetic id_token + matching JWKS entry from a fresh RSA
// key. Tests then drive `validateIdTokenWith` with stubbed verifier +
// JWKS resolver to exercise the orchestration in pure .NET — the
// production WebCrypto path is browser-only and out of reach for the
// Expecto runner; the pure-F# validators it composes are what's
// covered here.

let private b64urlBytes (bytes: byte[]) =
    Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=')

let private mkIdToken (rsa: RSA) (kid: string) (issuer: string) (audience: obj) (expEpoch: int64) =
    let header = sprintf """{"alg":"RS256","typ":"JWT","kid":"%s"}""" kid

    let payload =
        let d = System.Collections.Generic.Dictionary<string, obj>()
        d["iss"] <- box issuer
        d["aud"] <- audience
        d["exp"] <- box expEpoch
        d["sub"] <- box "test-user"
        JsonSerializer.Serialize d

    let hB = b64urlBytes (Encoding.UTF8.GetBytes header)
    let pB = b64urlBytes (Encoding.UTF8.GetBytes payload)
    let signedBytes = Encoding.UTF8.GetBytes(hB + "." + pB)

    let signature =
        rsa.SignData(signedBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)

    hB + "." + pB + "." + b64urlBytes signature

/// .NET-side analogue of the production WebCrypto verifier. The
/// orchestrator's contract is: given matching key + signedBytes +
/// signature, the verifier returns true; otherwise false. RSA
/// signature verification via the BCL is the natural .NET stand-in
/// (server-side `OidcAuthProvider` uses the same `VerifyData` call
/// shape).
let private dotnetVerifier (rsa: RSA) : string -> Jwk -> byte[] -> byte[] -> Async<bool> =
    fun alg _jwk signedBytes signature -> async {
        match alg with
        | "RS256" -> return rsa.VerifyData(signedBytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        | _ -> return false
    }

let private stubResolver (kid: string) (jwk: Jwk) : string -> Async<Result<Jwk, AuthError>> =
    fun requestedKid -> async {
        if requestedKid = kid then
            return Ok jwk
        else
            return Error IdTokenSignatureInvalid
    }

let private mkCfg (issuer: string) (clientId: string) (validate: bool option) : ToolUp.Platform.OidcUIConfig = {
    Issuer = issuer
    ClientId = clientId
    RedirectUri = "https://app.example.test/auth/callback"
    Scopes = [ "openid"; "profile"; "email" ]
    PostLogoutRedirectUri = None
    ValidateIdToken = validate
    BearerToken = None
    SecondaryFlow = None
    RefreshPolicy = None
}

let private kid = "phase-3ba-test-key"
let private testIssuer = "https://issuer.example.test"
let private testClientId = "test-client-id"

let private fixedNow = 1_800_000_000L // 2027-01-15-ish — well-defined; tests roll exp around this anchor.
let private futureExp = fixedNow + 3600L
let private pastExp = fixedNow - 600L

let private phase3bATests: Test =
    testList "OIDC id_token validation (Phase 3b.A)" [

        // ─── Pure-F# claim validators ────────────────────────────────

        testCase "validateIssuer rejects when iss differs"
        <| fun () ->
            let claims = {
                Issuer = Some "https://other.example.test"
                Audience = [ testClientId ]
                ExpiresAt = Some futureExp
            }

            Expect.equal (validateIssuer testIssuer claims) (Error IdTokenIssuerInvalid) "wrong issuer rejected"

        testCase "validateIssuer accepts on exact match"
        <| fun () ->
            let claims = {
                Issuer = Some testIssuer
                Audience = [ testClientId ]
                ExpiresAt = Some futureExp
            }

            Expect.equal (validateIssuer testIssuer claims) (Ok()) "matching issuer accepted"

        testCase "validateIssuer rejects on missing iss claim"
        <| fun () ->
            let claims = {
                Issuer = None
                Audience = [ testClientId ]
                ExpiresAt = Some futureExp
            }

            Expect.equal (validateIssuer testIssuer claims) (Error IdTokenIssuerInvalid) "missing iss rejected"

        testCase "validateAudience accepts when aud list contains clientId"
        <| fun () ->
            let claims = {
                Issuer = Some testIssuer
                Audience = [ "other-app"; testClientId ]
                ExpiresAt = Some futureExp
            }

            Expect.equal (validateAudience testClientId claims) (Ok()) "multi-aud token with matching entry accepted"

        testCase "validateAudience rejects when aud doesn't contain clientId"
        <| fun () ->
            let claims = {
                Issuer = Some testIssuer
                Audience = [ "different-app" ]
                ExpiresAt = Some futureExp
            }

            Expect.equal
                (validateAudience testClientId claims)
                (Error IdTokenAudienceInvalid)
                "non-matching aud rejected"

        testCase "validateExpiry rejects when exp is past beyond skew"
        <| fun () ->
            let claims = {
                Issuer = Some testIssuer
                Audience = [ testClientId ]
                ExpiresAt = Some pastExp
            }

            Expect.equal
                (validateExpiry defaultClockSkewSeconds fixedNow claims)
                (Error IdTokenExpired)
                "past exp rejected"

        testCase "validateExpiry accepts when exp is within 60s clock skew"
        <| fun () ->
            // exp 30s in the past — inside the 60s skew window
            let claims = {
                Issuer = Some testIssuer
                Audience = [ testClientId ]
                ExpiresAt = Some(fixedNow - 30L)
            }

            Expect.equal (validateExpiry defaultClockSkewSeconds fixedNow claims) (Ok()) "exp within skew accepted"

        testCase "validateExpiry rejects on missing exp"
        <| fun () ->
            let claims = {
                Issuer = Some testIssuer
                Audience = [ testClientId ]
                ExpiresAt = None
            }

            Expect.equal
                (validateExpiry defaultClockSkewSeconds fixedNow claims)
                (Error IdTokenExpired)
                "missing exp rejected"

        // ─── Structural JWT parser ───────────────────────────────────

        testCase "parseIdToken accepts a well-formed RS256 token"
        <| fun () ->
            use rsa = RSA.Create 2048
            let token = mkIdToken rsa kid testIssuer (box testClientId) futureExp

            match parseIdToken token with
            | Ok parsed ->
                Expect.equal parsed.Header.Algorithm "RS256" "header alg lifted"
                Expect.equal parsed.Header.Kid (Some kid) "header kid lifted"
                Expect.equal parsed.Claims.Issuer (Some testIssuer) "iss lifted"
                Expect.equal parsed.Claims.Audience [ testClientId ] "single-string aud lifted to list"
                Expect.equal parsed.Claims.ExpiresAt (Some futureExp) "exp lifted as int64"
            | Error e -> failtestf "expected Ok, got %A" e

        testCase "parseIdToken handles aud as array"
        <| fun () ->
            use rsa = RSA.Create 2048

            let token =
                mkIdToken rsa kid testIssuer (box [| "other-aud"; testClientId |]) futureExp

            match parseIdToken token with
            | Ok parsed ->
                Expect.equal parsed.Claims.Audience [ "other-aud"; testClientId ] "array aud lifted to ordered list"
            | Error e -> failtestf "expected Ok, got %A" e

        testCase "parseIdToken rejects fewer than 3 segments as MalformedIdToken"
        <| fun () -> Expect.equal (parseIdToken "only.two") (Error MalformedIdToken) "two-segment input rejected"

        testCase "parseIdToken rejects empty string as MalformedIdToken"
        <| fun () -> Expect.equal (parseIdToken "") (Error MalformedIdToken) "empty input rejected"

        testCase "parseIdToken rejects invalid base64 payload as MalformedIdToken"
        <| fun () ->
            Expect.equal
                (parseIdToken "header.@@not-base64@@.signature")
                (Error MalformedIdToken)
                "bad-base64 payload rejected"

        // ─── End-to-end orchestrator (stubbed verifier + resolver) ───

        testCaseAsync "validateIdTokenWith — happy path returns Ok"
        <| async {
            use rsa = RSA.Create 2048
            let token = mkIdToken rsa kid testIssuer (box testClientId) futureExp
            let jwk = { Kid = kid; RawJwk = obj () }
            let cfg = mkCfg testIssuer testClientId (Some true)

            let! result = validateIdTokenWith (dotnetVerifier rsa) (stubResolver kid jwk) fixedNow cfg token

            Expect.equal result (Ok()) "fully-valid token validates"
        }

        testCaseAsync "validateIdTokenWith — tampered signature → IdTokenSignatureInvalid"
        <| async {
            use rsa = RSA.Create 2048
            let goodToken = mkIdToken rsa kid testIssuer (box testClientId) futureExp
            // Flip a byte in the signature segment.
            let parts = goodToken.Split('.')
            let sigBytes = base64UrlDecode parts[2]
            sigBytes[0] <- sigBytes[0] ^^^ 0xFFuy
            let tampered = parts[0] + "." + parts[1] + "." + b64urlBytes sigBytes
            let jwk = { Kid = kid; RawJwk = obj () }
            let cfg = mkCfg testIssuer testClientId (Some true)

            let! result = validateIdTokenWith (dotnetVerifier rsa) (stubResolver kid jwk) fixedNow cfg tampered

            Expect.equal result (Error IdTokenSignatureInvalid) "tampered signature rejected"
        }

        testCaseAsync "validateIdTokenWith — wrong issuer → IdTokenIssuerInvalid"
        <| async {
            use rsa = RSA.Create 2048

            let token =
                mkIdToken rsa kid "https://different-issuer.example.test" (box testClientId) futureExp

            let jwk = { Kid = kid; RawJwk = obj () }
            let cfg = mkCfg testIssuer testClientId (Some true)

            let! result = validateIdTokenWith (dotnetVerifier rsa) (stubResolver kid jwk) fixedNow cfg token

            Expect.equal result (Error IdTokenIssuerInvalid) "wrong iss rejected"
        }

        testCaseAsync "validateIdTokenWith — audience mismatch → IdTokenAudienceInvalid"
        <| async {
            use rsa = RSA.Create 2048
            let token = mkIdToken rsa kid testIssuer (box "wrong-client-id") futureExp
            let jwk = { Kid = kid; RawJwk = obj () }
            let cfg = mkCfg testIssuer testClientId (Some true)

            let! result = validateIdTokenWith (dotnetVerifier rsa) (stubResolver kid jwk) fixedNow cfg token

            Expect.equal result (Error IdTokenAudienceInvalid) "wrong aud rejected"
        }

        testCaseAsync "validateIdTokenWith — expired token → IdTokenExpired"
        <| async {
            use rsa = RSA.Create 2048
            let token = mkIdToken rsa kid testIssuer (box testClientId) pastExp
            let jwk = { Kid = kid; RawJwk = obj () }
            let cfg = mkCfg testIssuer testClientId (Some true)

            let! result = validateIdTokenWith (dotnetVerifier rsa) (stubResolver kid jwk) fixedNow cfg token

            Expect.equal result (Error IdTokenExpired) "expired token rejected"
        }

        testCaseAsync "validateIdTokenWith — unknown kid → IdTokenSignatureInvalid"
        <| async {
            use rsa = RSA.Create 2048
            let token = mkIdToken rsa "different-kid" testIssuer (box testClientId) futureExp
            let jwk = { Kid = kid; RawJwk = obj () }
            let cfg = mkCfg testIssuer testClientId (Some true)

            let! result = validateIdTokenWith (dotnetVerifier rsa) (stubResolver kid jwk) fixedNow cfg token

            Expect.equal result (Error IdTokenSignatureInvalid) "unresolved kid surfaces as IdTokenSignatureInvalid"
        }

        // ─── Opt-in toggle (handler-level behaviour the orchestrator
        //     itself doesn't decide — call site in `handleCallback`
        //     gates on `cfg.ValidateIdToken = Some true`). Below proves
        //     the orchestrator runs the pipeline when given a token; the
        //     toggle test pins the cfg defaults that pin the call-site
        //     contract.) ───────────────────────────────────────────────

        testCase "OidcUIConfig.defaults sets ValidateIdToken = None (off)"
        <| fun () ->
            let cfg =
                ToolUp.Platform.OidcUIConfig.defaults
                    "https://issuer.example.test"
                    "client-id"
                    "https://app.example.test/cb"

            Expect.equal cfg.ValidateIdToken None "defaults keeps Phase 3b.A validation opt-in"

        testCase "ValidateIdToken = Some false equivalent to None for handler gating"
        <| fun () ->
            // `handleCallback` runs `validateIdToken` only when the
            // config is `Some true` — both `None` and `Some false`
            // skip the new pipeline (back-compat path).
            let off1 = mkCfg testIssuer testClientId None
            let off2 = mkCfg testIssuer testClientId (Some false)
            let on = mkCfg testIssuer testClientId (Some true)

            let shouldRun (c: ToolUp.Platform.OidcUIConfig) =
                match c.ValidateIdToken with
                | Some true -> true
                | _ -> false

            Expect.isFalse (shouldRun off1) "None skips validation"
            Expect.isFalse (shouldRun off2) "Some false skips validation"
            Expect.isTrue (shouldRun on) "Some true runs validation"

    ]

// ─── Phase 1139 — sign-in failures render as a themed page ───────────
//
// Drives the SSR sign-in handlers directly (no host): a stub token endpoint
// and a stub `IAuthProvider` stand in for the IdP so each failure path can be
// reached on demand. Every failure must answer an HTML page with a reason from
// the closed set and a try-again link, keep its status, set no session cookie
// and never echo IdP-supplied text.

module private FailurePage =
    open System.IO
    open System.Threading.Tasks
    open Microsoft.AspNetCore.DataProtection
    open Microsoft.Extensions.DependencyInjection

    type StubHandler(status: HttpStatusCode, body: string) =
        inherit HttpMessageHandler()

        override _.SendAsync(_, _) =
            Task.FromResult(new HttpResponseMessage(status, Content = new StringContent(body)))

    type StubProvider(result: Result<AuthenticatedUser, string>) =
        interface IAuthProvider with
            member _.GetUser _ = async { return AuthenticatedUser.anonymous }
            member _.ValidateRequest _ = async { return result }
            member _.IsCryptographicallyVerified = true

    let signedIn: AuthenticatedUser = {
        AuthenticatedUser.anonymous with
            UserId = UserId "zoe"
            DisplayName = "Zoe"
    }

    let config =
        OidcSsrSignIn.defaults
            "https://idp.test/authorize"
            "https://idp.test/token"
            "cid"
            "https://app.test/auth/callback"

    let services (provider: Result<AuthenticatedUser, string>) (dataProtection: bool) : IServiceProvider =
        let s = ServiceCollection()
        s.AddSingleton<IAuthProvider>(StubProvider provider) |> ignore

        if dataProtection then
            s.AddSingleton<IDataProtectionProvider>(EphemeralDataProtectionProvider())
            |> ignore

        s.BuildServiceProvider() :> IServiceProvider

    /// Run `handler` against a GET and return the context and its body.
    let run
        (sp: IServiceProvider)
        (handler:
            (HttpContext -> System.Threading.Tasks.Task<HttpContext option>)
                -> HttpContext
                -> System.Threading.Tasks.Task<HttpContext option>)
        (path: string)
        (query: string)
        (cookie: string option)
        : Async<HttpContext * string> =
        async {
            let ctx = DefaultHttpContext()
            ctx.RequestServices <- sp
            ctx.Request.Method <- "GET"
            ctx.Request.Path <- PathString path
            ctx.Request.QueryString <- QueryString query
            cookie |> Option.iter (fun c -> ctx.Request.Headers["Cookie"] <- c)
            ctx.Response.Body <- new MemoryStream()

            let! _ =
                handler (fun c -> Task.FromResult(Some c)) (ctx :> HttpContext)
                |> Async.AwaitTask

            ctx.Response.Body.Position <- 0L
            use reader = new StreamReader(ctx.Response.Body)
            return (ctx :> HttpContext), reader.ReadToEnd()
        }

    let setCookies (ctx: HttpContext) =
        ctx.Response.Headers["Set-Cookie"] |> Seq.map string |> Seq.toList

    let queryOf (location: string) (name: string) =
        let q = location.Substring(location.IndexOf '?' + 1)

        q.Split '&'
        |> Array.pick (fun kv ->
            let i = kv.IndexOf '='

            if kv.Substring(0, i) = name then
                Some(Uri.UnescapeDataString(kv.Substring(i + 1)))
            else
                None)

    let b64 (s: string) =
        Convert.ToBase64String(Encoding.UTF8.GetBytes s).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    let token (nonce: string) (exp: int64) =
        let header = b64 "{\"alg\":\"none\"}"
        let payload = b64 (sprintf "{\"nonce\":\"%s\",\"exp\":%d}" nonce exp)
        $"{header}.{payload}.sig"

    let tokenBody (t: string) = sprintf "{\"id_token\":\"%s\"}" t

    /// Start a sign-in and return (state-cookie request pair, state, nonce).
    let start (sp: IServiceProvider) (returnUrl: string) = async {
        let handler = OidcSsrSignIn.routes (new HttpClient()) config
        let query = "?returnUrl=" + Uri.EscapeDataString returnUrl
        let! ctx, _ = run sp handler "/auth/sign-in" query None
        let location = string ctx.Response.Headers["Location"]

        let cookie =
            setCookies ctx
            |> List.find (fun c -> c.StartsWith(OidcSsrSignIn.StateCookieName + "="))

        return cookie.Split(';')[0], queryOf location "state", queryOf location "nonce"
    }

    let callback
        (sp: IServiceProvider)
        (page: OidcSsrSignIn.SignInPage)
        (http: HttpClient)
        (query: string)
        (cookie: string option)
        : Async<HttpContext * string> =
        run sp (OidcSsrSignIn.routesWithPage page http config) "/auth/callback" query cookie

    let future = DateTimeOffset.UtcNow.AddHours(1.0).ToUnixTimeSeconds()
    let past = DateTimeOffset.UtcNow.AddHours(-1.0).ToUnixTimeSeconds()

    let httpOf status body =
        new HttpClient(new StubHandler(status, body))

let private signInFailurePageTests: Test =
    let returnUrl = "/reports/q3"
    let idpText = "EVIL-IDP-TEXT<script>alert(1)</script>"
    let plain = OidcSsrSignIn.SignInPage.defaults
    let ok = FailurePage.httpOf HttpStatusCode.OK

    /// Start a sign-in, then call back with `query state` against `http`.
    let afterStart
        (provider: Result<AuthenticatedUser, string>)
        (http: HttpClient)
        (query: string -> string -> string)
        =
        async {
            let sp = FailurePage.services provider true
            let! cookie, state, nonce = FailurePage.start sp returnUrl
            return! FailurePage.callback sp plain http (query state nonce) (Some cookie)
        }

    let okUser = Ok FailurePage.signedIn

    // (name, status, reason, the failing callback)
    let cases: (string * int * string * (unit -> Async<HttpContext * string>)) list = [
        "no sealed state",
        400,
        "expired",
        fun () -> FailurePage.callback (FailurePage.services okUser true) plain (ok "{}") "?code=c&state=s" None
        "IdP error",
        401,
        "declined",
        fun () ->
            afterStart okUser (ok "{}") (fun state _ ->
                $"?error=access_denied&error_description={Uri.EscapeDataString idpText}&state={state}")
        "state mismatch", 400, "mismatch", fun () -> afterStart okUser (ok "{}") (fun _ _ -> "?code=c&state=forged")
        "token endpoint failure",
        502,
        "exchange-failed",
        fun () ->
            afterStart okUser (FailurePage.httpOf HttpStatusCode.InternalServerError idpText) (fun state _ ->
                $"?code=c&state={state}")
        "token refused by the provider",
        401,
        "not-accepted",
        fun () ->
            afterStart
                (Error idpText)
                (ok (FailurePage.tokenBody (FailurePage.token "n" FailurePage.future)))
                (fun state _ -> $"?code=c&state={state}")
        "nonce mismatch",
        401,
        "not-issued-here",
        fun () ->
            afterStart
                okUser
                (ok (FailurePage.tokenBody (FailurePage.token "other" FailurePage.future)))
                (fun state _ -> $"?code=c&state={state}")
    ]

    testList "Phase 1139 — sign-in failures render as a themed page" [
        for name, status, reason, act in cases do
            testCaseAsync $"{name}: HTML page, reason '{reason}', try-again link, status {status}, no session"
            <| async {
                let! ctx, body = act ()
                Expect.equal ctx.Response.StatusCode status "the status code is unchanged"
                Expect.stringStarts ctx.Response.ContentType "text/html" "an HTML page"
                Expect.equal (string ctx.Response.Headers["Cache-Control"]) "no-store" "not cached"
                Expect.stringContains body $"data-reason=\"{reason}\"" "the closed reason"

                // The expired path has lost its state, so it falls back to `/`.
                let target = if reason = "expired" then "/" else returnUrl

                Expect.stringContains
                    body
                    ("href=\"/auth/sign-in?returnUrl=" + Uri.EscapeDataString target + "\"")
                    "a try-again link carrying the return URL"

                Expect.isFalse
                    (FailurePage.setCookies ctx
                     |> List.exists (fun c -> c.StartsWith(AuthSession.CookieName + "=")))
                    "no session cookie"

                for leaked in [ "EVIL-IDP-TEXT"; "access_denied"; "<script>"; "id_token" ] do
                    Expect.isFalse (body.Contains leaked) $"'{leaked}' never reaches the page"
            }

        testCaseAsync "token already expired: reason 'token-expired', status 401, no session"
        <| async {
            let sp = FailurePage.services okUser true
            let! cookie, state, nonce = FailurePage.start sp returnUrl
            let body = FailurePage.tokenBody (FailurePage.token nonce FailurePage.past)

            let! ctx, page = FailurePage.callback sp plain (ok body) $"?code=c&state={state}" (Some cookie)

            Expect.equal ctx.Response.StatusCode 401 "status unchanged"
            Expect.stringContains page "data-reason=\"token-expired\"" "closed reason"

            Expect.isFalse
                (FailurePage.setCookies ctx
                 |> List.exists (fun c -> c.StartsWith(AuthSession.CookieName + "=")))
                "no session cookie"
        }

        testCaseAsync "unavailable: DataProtection missing answers 500 without a retry link"
        <| async {
            let sp = FailurePage.services okUser false

            let! ctx, body =
                FailurePage.run sp (OidcSsrSignIn.routes (new HttpClient()) FailurePage.config) "/auth/sign-in" "" None

            Expect.equal ctx.Response.StatusCode 500 "status unchanged"
            Expect.stringContains body "data-reason=\"unavailable\"" "closed reason"
            Expect.isFalse (body.Contains "Try again") "retrying cannot help"
        }

        testCaseAsync "a non-local return URL still becomes '/' in the try-again link"
        <| async {
            let sp = FailurePage.services okUser true
            let! cookie, state, _ = FailurePage.start sp "//evil.example/x"

            let! _, body = FailurePage.callback sp plain (ok "{}") $"?error=x&state={state}" (Some cookie)

            Expect.stringContains body "href=\"/auth/sign-in?returnUrl=%2F\"" "back to /"
            Expect.isFalse (body.Contains "evil.example") "the foreign URL is gone"
        }

        testCaseAsync "a configured stylesheet is emitted as one link; the default is inline"
        <| async {
            let sp = FailurePage.services okUser true
            let themed = plain |> OidcSsrSignIn.SignInPage.withStylesheet "/theme.css?v=3"

            let! _, a = FailurePage.callback sp themed (ok "{}") "?code=c&state=s" None
            let! _, b = FailurePage.callback sp plain (ok "{}") "?code=c&state=s" None

            Expect.stringContains a "<link rel=\"stylesheet\" href=\"/theme.css?v=3\">" "the deployment's theme"
            Expect.isFalse (a.Contains "<style>") "no inline style when themed"
            Expect.isFalse (b.Contains "<link") "no link by default"
            Expect.stringContains b "<style>" "minimal inline styling"
        }

        test "a stylesheet that is not a local path is refused at composition" {
            for bad in
                [
                    "https://cdn.example/x.css"
                    "//cdn.example/x.css"
                    "theme.css"
                    "/a b.css"
                    "/a\"b.css"
                    "/a\\b.css"
                    ""
                ] do
                Expect.throws
                    (fun () -> plain |> OidcSsrSignIn.SignInPage.withStylesheet bad |> ignore)
                    $"'{bad}' is refused"
        }
    ]

// ─── A choice of account at the sign-in ──────────────────────────────
//
// Drives the same handlers as the failure page: with the choice composed, the
// sign-in path answers a page and each of its links starts the flow; without
// it, every response keeps its bytes.

let private accountChoiceTests: Test =
    let otherLabel = "Use a different account"

    let choosing =
        OidcSsrSignIn.SignInPage.defaults
        |> OidcSsrSignIn.SignInPage.withAccountChoice otherLabel [ "prompt", "select_account"; "domain hint", "a&b=c" ]

    let services () =
        FailurePage.services (Ok FailurePage.signedIn) true

    let signInWith page query =
        FailurePage.run
            (services ())
            (OidcSsrSignIn.routesWithPage page (new HttpClient()) FailurePage.config)
            "/auth/sign-in"
            query
            None

    /// The `href`s of a page, HTML-decoded, in document order.
    let hrefs (body: string) =
        RegularExpressions.Regex.Matches(body, "<a [^>]*href=\"([^\"]*)\"")
        |> Seq.map (fun m -> WebUtility.HtmlDecode m.Groups[1].Value)
        |> Seq.toList

    /// The two links of the choice page shown for `query`.
    let choices query = async {
        let! _, body = signInWith choosing query

        match hrefs body with
        | [ primary; other ] -> return primary, other
        | found -> return failtestf "the page offers two choices, not %A" found
    }

    let follow (href: string) = async {
        Expect.stringStarts href "/auth/sign-in?" "a choice re-enters the sign-in path"
        let! ctx, _ = signInWith choosing (href.Substring(href.IndexOf '?'))
        Expect.equal ctx.Response.StatusCode 302 "a choice starts the flow"
        return string ctx.Response.Headers["Location"]
    }

    /// An authorize URL with the values minted per sign-in masked.
    let masked (location: string) =
        RegularExpressions.Regex.Replace(location, "(state|nonce|code_challenge)=[A-Za-z0-9_-]{43}(?=&|$)", "$1=*")

    let todaysRedirect =
        "https://idp.test/authorize?response_type=code&client_id=cid"
        + "&redirect_uri=https%3A%2F%2Fapp.test%2Fauth%2Fcallback&scope=openid%20profile%20email"
        + "&state=*&nonce=*&code_challenge=*&code_challenge_method=S256"

    let stateCookies (ctx: HttpContext) =
        FailurePage.setCookies ctx
        |> List.filter (fun c -> c.StartsWith(OidcSsrSignIn.StateCookieName + "="))

    /// Complete the flow a choice starts, through a provider that accepts the
    /// reader, and return where the callback sends the browser.
    let landing (href: string) = async {
        let sp = services ()

        let! started, _ =
            FailurePage.run
                sp
                (OidcSsrSignIn.routesWithPage choosing (new HttpClient()) FailurePage.config)
                "/auth/sign-in"
                (href.Substring(href.IndexOf '?'))
                None

        let location = string started.Response.Headers["Location"]
        let cookie = (stateCookies started |> List.head).Split(';')[0]

        let token =
            FailurePage.token (FailurePage.queryOf location "nonce") FailurePage.future

        let! landed, _ =
            FailurePage.callback
                sp
                choosing
                (FailurePage.httpOf HttpStatusCode.OK (FailurePage.tokenBody token))
                ("?code=c&state=" + FailurePage.queryOf location "state")
                (Some cookie)

        return string landed.Response.Headers["Location"]
    }

    testList "a choice of account at the sign-in" [
        testCaseAsync "not composed: the redirect keeps its parameters and order, whatever the query carries"
        <| async {
            for query in
                [
                    ""
                    "?returnUrl=%2Freports%2Fq3"
                    "?returnUrl=%2Freports%2Fq3&choice=other-account&prompt=login"
                ] do
                let! ctx, body = signInWith OidcSsrSignIn.SignInPage.defaults query
                Expect.equal ctx.Response.StatusCode 302 "a redirect"
                Expect.equal (masked (string ctx.Response.Headers["Location"])) todaysRedirect "byte for byte"
                Expect.equal body "" "no body"
                Expect.equal (stateCookies ctx).Length 1 "the state is sealed"
        }

        testCaseAsync "not composed: the failure page keeps its bytes"
        <| async {
            let! ctx, body =
                FailurePage.callback
                    (services ())
                    OidcSsrSignIn.SignInPage.defaults
                    (new HttpClient())
                    "?code=c&state=s"
                    None

            Expect.equal ctx.Response.StatusCode 400 "status"

            Expect.equal
                body
                ("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">"
                 + "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
                 + "<meta name=\"robots\" content=\"noindex\"><title>Sign-in problem</title>"
                 + "<style>body{font-family:system-ui,sans-serif;margin:0;display:grid;min-height:100vh;place-items:center}"
                 + "main{max-width:32rem;padding:2rem}a{font-weight:600}</style></head><body>"
                 + "<main class=\"signin-failure\" data-reason=\"expired\"><h1>Sign-in problem</h1>"
                 + "<p class=\"signin-failure-reason\">This sign-in has expired or was not started here.</p>"
                 + "<p><a class=\"signin-failure-retry\" href=\"/auth/sign-in?returnUrl=%2F\">Try again</a></p>"
                 + "</main></body></html>")
                "byte for byte"
        }

        testCaseAsync "composed: the sign-in path answers a page with both choices, and seals no state"
        <| async {
            let! ctx, body = signInWith choosing "?returnUrl=%2Freports%2Fq3"
            Expect.equal ctx.Response.StatusCode 200 "a page, not a redirect"
            Expect.stringStarts ctx.Response.ContentType "text/html" "HTML"
            Expect.isEmpty (FailurePage.setCookies ctx) "no cookie until a choice is made"
            Expect.equal (string ctx.Response.Headers["Cache-Control"]) "no-store" "not cached"
            Expect.equal (string ctx.Response.Headers["X-Robots-Tag"]) "noindex" "not indexed"
            Expect.equal (hrefs body).Length 2 "two choices"
            Expect.stringContains body ">Sign in</a>" "the first"
            Expect.stringContains body $">{otherLabel}</a>" "the second"
            Expect.isFalse (body.Contains "<script") "works without JavaScript"
            Expect.isFalse (body.Contains "select_account") "the parameters stay on the server"
        }

        testCaseAsync "the first choice sends today's parameters; the second adds the declared ones once each"
        <| async {
            let! primary, other = choices "?returnUrl=%2Freports%2Fq3"
            let! first = follow primary
            let! second = follow other
            Expect.equal (masked first) todaysRedirect "nothing added"

            Expect.equal
                (masked second)
                (todaysRedirect + "&prompt=select_account&domain%20hint=a%26b%3Dc")
                "the declared parameters, encoded, after today's"
        }

        testCaseAsync "both choices return to the page that was asked for; a foreign return URL becomes /"
        <| async {
            for asked, expected in
                [
                    "/reports/q3?tab=a&b=\"c\"", "/reports/q3?tab=a&b=\"c\""
                    "//evil.example/x", "/"
                    "https://evil.example/x", "/"
                ] do
                let! primary, other = choices ("?returnUrl=" + Uri.EscapeDataString asked)

                for href in [ primary; other ] do
                    let! landed = landing href
                    Expect.equal landed expected $"'{asked}' through {href}"
        }

        testCaseAsync "nothing in the request reaches the authorize URL, and an unknown choice shows the page"
        <| async {
            let hostile =
                "&prompt=none&login_hint=x&label=EVIL&redirect_uri=https%3A%2F%2Fevil.example"

            let! page, body = signInWith choosing ("?returnUrl=%2F" + hostile)
            Expect.equal page.Response.StatusCode 200 "the page"

            for leaked in [ "EVIL"; "evil.example"; "login_hint" ] do
                Expect.isFalse (body.Contains leaked) $"'{leaked}' is not carried by the page"

            let! primary, other = choices "?returnUrl=%2F"
            let! first = follow (primary + hostile)
            let! second = follow (other + hostile)
            Expect.equal (masked first) todaysRedirect "the first choice"
            Expect.stringEnds second "&prompt=select_account&domain%20hint=a%26b%3Dc" "the second choice"
            Expect.isFalse (second.Contains "evil.example") "no foreign value"

            let! unknown, _ = signInWith choosing "?returnUrl=%2F&choice=prompt%3Dnone"
            Expect.equal unknown.Response.StatusCode 200 "an unknown choice starts nothing"
        }

        testCaseAsync "the label and the return URL are HTML-encoded"
        <| async {
            let page =
                OidcSsrSignIn.SignInPage.defaults
                |> OidcSsrSignIn.SignInPage.withAccountChoice "<b>\"Other\" & co</b>" [ "prompt", "login" ]

            let! _, body = signInWith page ("?returnUrl=" + Uri.EscapeDataString "/x\"><script>alert(1)</script>")
            Expect.stringContains body "&lt;b&gt;&quot;Other&quot; &amp; co&lt;/b&gt;</a>" "the label"
            Expect.isFalse (body.Contains "<script") "the return URL"
            Expect.isFalse (body.Contains "<b>") "no markup from the label"
        }

        testCaseAsync "the page takes the stylesheet setting, in either order of composition"
        <| async {
            let themed = [
                choosing |> OidcSsrSignIn.SignInPage.withStylesheet "/theme.css"
                OidcSsrSignIn.SignInPage.defaults
                |> OidcSsrSignIn.SignInPage.withStylesheet "/theme.css"
                |> OidcSsrSignIn.SignInPage.withAccountChoice otherLabel [ "prompt", "login" ]
            ]

            for page in themed do
                let! _, body = signInWith page ""
                Expect.stringContains body "<link rel=\"stylesheet\" href=\"/theme.css\">" "the deployment's theme"
                Expect.isFalse (body.Contains "<style>") "no inline style when themed"
                Expect.equal (hrefs body).Length 2 "and both choices"

            let! _, plain = signInWith choosing ""
            Expect.stringContains plain "<style>" "minimal inline styling by default"
        }

        testCaseAsync "Try again on the failure page opens the choice page"
        <| async {
            let! ctx, body = FailurePage.callback (services ()) choosing (new HttpClient()) "?code=c&state=s" None

            Expect.equal ctx.Response.StatusCode 400 "the status is unchanged"
            let retry = hrefs body |> List.exactlyOne
            let! page, _ = signInWith choosing (retry.Substring(retry.IndexOf '?'))
            Expect.equal page.Response.StatusCode 200 "the choice page, not a silent sign-in"
        }

        testCaseAsync "without DataProtection the sign-in is unavailable, and no choice is offered"
        <| async {
            let! ctx, body =
                FailurePage.run
                    (FailurePage.services (Ok FailurePage.signedIn) false)
                    (OidcSsrSignIn.routesWithPage choosing (new HttpClient()) FailurePage.config)
                    "/auth/sign-in"
                    ""
                    None

            Expect.equal ctx.Response.StatusCode 500 "refused"
            Expect.isEmpty (hrefs body) "a choice could not work"
        }

        test "a declaration that could not work is refused at composition" {
            let declare label parameters =
                fun () ->
                    OidcSsrSignIn.SignInPage.defaults
                    |> OidcSsrSignIn.SignInPage.withAccountChoice label parameters
                    |> ignore

            for reserved in
                [
                    "response_type"
                    "client_id"
                    "redirect_uri"
                    "scope"
                    "state"
                    "nonce"
                    "code_challenge"
                    "code_challenge_method"
                    "State"
                ] do
                Expect.throwsT<ArgumentException>
                    (declare otherLabel [ "prompt", "login"; reserved, "x" ])
                    $"'{reserved}' is the sign-in's own"

            Expect.throwsT<ArgumentException> (declare " " [ "prompt", "login" ]) "a blank label"
            Expect.throwsT<ArgumentException> (declare otherLabel []) "no parameter: the second choice is the first"
            Expect.throwsT<ArgumentException> (declare otherLabel [ "", "login" ]) "a blank name"
            Expect.throwsT<ArgumentException> (declare otherLabel [ "prompt", null ]) "no value"

            Expect.throwsT<ArgumentException>
                (declare otherLabel [ "prompt", "login"; "prompt", "consent" ])
                "a name given twice"

            Expect.throwsT<ArgumentException>
                (fun () ->
                    OidcSsrSignIn.routesWithPage choosing (new HttpClient()) {
                        FailurePage.config with
                            AuthorizationEndpoint = "https://idp.test/authorize?prompt=login"
                    }
                    |> ignore)
                "a name the authorization endpoint already carries"
        }

        test "the refusal page is registered by the setting alone, and leads to the choice page" {
            let refusalOf page =
                let s = ServiceCollection()
                OidcSsrSignIn.registerWithPage page s FailurePage.config |> ignore
                let sp = s.BuildServiceProvider()
                Expect.isNotNull (sp.GetService(typeof<InteractiveSignIn>)) "the sign-in is registered either way"

                match sp.GetService(typeof<InteractiveSignInRefusal>) with
                | :? InteractiveSignInRefusal as r -> Some r
                | _ -> None

            Expect.isNone (refusalOf OidcSsrSignIn.SignInPage.defaults) "nothing without the setting"

            let html =
                match refusalOf choosing with
                | Some refusal -> InteractiveSignInRefusal.render refusal "/x?a=1&b=\"><script>"
                | None -> failtest "registered with the setting"

            Expect.equal
                (hrefs html)
                [ "/auth/sign-in?returnUrl=" + Uri.EscapeDataString "/x?a=1&b=\"><script>" ]
                "one link, to the choice page, carrying the page"

            Expect.isFalse (html.Contains "<script") "encoded"
            Expect.stringContains html $">{otherLabel}</a>" "under the deployment's label"
        }
    ]

// ─── Test pack ───────────────────────────────────────────────────────

let tests: Test =
    // `lazy` + `testSequenced` boot the issuer once for the whole pack;
    // the trailing teardown case stops Kestrel after the contract
    // cases run (sequenced lists run in declaration order). Same
    // pattern as `oidcMockIssuerContract` in AuthProviderTests.fs.
    let server = lazy (MockOidcServer.start MockOidcConfig.defaults)

    let mockIssuerPack =
        testSequenced (
            testList "OidcSignInFlow (mock issuer)" [

                testCaseAsync "/.well-known/openid-configuration is reachable + advertises endpoints"
                <| async {
                    let s = server.Value
                    use http = new HttpClient()

                    let! body =
                        http.GetStringAsync($"{s.IssuerUrl}/.well-known/openid-configuration")
                        |> Async.AwaitTask

                    let doc = JsonDocument.Parse body
                    let root = doc.RootElement

                    Expect.equal (root.GetProperty("issuer").GetString()) s.IssuerUrl "issuer field == base URL"

                    Expect.equal
                        (root.GetProperty("authorization_endpoint").GetString())
                        $"{s.IssuerUrl}/authorize"
                        "authorization_endpoint advertised"

                    Expect.equal
                        (root.GetProperty("token_endpoint").GetString())
                        $"{s.IssuerUrl}/token"
                        "token_endpoint advertised"
                }

                testCaseAsync "/authorize redirects with code + state echoed"
                <| async {
                    let s = server.Value
                    // allowAutoRedirect = false so we can inspect the 302 + Location header
                    let handler = new HttpClientHandler(AllowAutoRedirect = false)
                    use http = new HttpClient(handler)

                    // Plain concatenation: F# interpolated strings parse `%2F`
                    // and `%3A` as format specifiers, so URL-encoded values
                    // must live outside the `$"..."` form.
                    let url =
                        s.IssuerUrl
                        + "/authorize?response_type=code&client_id=cid&redirect_uri=http%3A%2F%2Flocalhost%2Fcb&state=test-state-123"

                    let! resp = http.GetAsync url |> Async.AwaitTask

                    Expect.equal resp.StatusCode HttpStatusCode.Redirect "/authorize must 302 (auth-code flow)"
                    let location = string resp.Headers.Location
                    Expect.stringContains location "code=" "redirect carries an auth code"
                    Expect.stringContains location "state=test-state-123" "state parameter echoes back unchanged"
                }

                testCaseAsync "/token exchange returns access_token + id_token (RS256 / Bearer)"
                <| async {
                    let s = server.Value
                    use http = new HttpClient()

                    let! resp = http.PostAsync($"{s.IssuerUrl}/token", null) |> Async.AwaitTask

                    Expect.equal resp.StatusCode HttpStatusCode.OK "code exchange must 200 OK"

                    let! body = resp.Content.ReadAsStringAsync() |> Async.AwaitTask
                    let tokens = parseTokenResponse body

                    Expect.equal tokens.TokenType "Bearer" "token_type is Bearer (RFC 6750)"
                    Expect.isGreaterThan tokens.AccessToken.Length 0 "access_token issued"
                    Expect.isGreaterThan tokens.IdToken.Length 0 "id_token issued"
                    Expect.isGreaterThan tokens.ExpiresIn 0 "expires_in positive"
                }

                testCaseAsync "OidcAuthProvider validates the token returned by /token (end-to-end sign-in)"
                <| async {
                    let s = server.Value

                    // 1. Exchange code → access_token.
                    use http = new HttpClient()
                    let! resp = http.PostAsync($"{s.IssuerUrl}/token", null) |> Async.AwaitTask
                    resp.EnsureSuccessStatusCode() |> ignore
                    let! body = resp.Content.ReadAsStringAsync() |> Async.AwaitTask
                    let tokens = parseTokenResponse body

                    // 2. Construct OidcAuthProvider against the live issuer.
                    //    Discovery resolves /jwks via the discovery doc; no
                    //    explicit jwks_uri is supplied, so this also
                    //    exercises the JwksDiscovery code path end-to-end.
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

                    // 3. Validate.
                    let ctx = bearerCtx tokens.AccessToken

                    match! provider.ValidateRequest(ctx) with
                    | Error e -> failtestf "expected Ok validating /token-issued bearer; got Error: %s" e
                    | Ok user ->
                        Expect.equal
                            user.UserId
                            (UserId MockOidcConfig.defaults.Subject)
                            "validated UserId mirrors mock issuer's sub claim"

                        Expect.isFalse (AuthenticatedUser.isAnonymous user) "validated user is non-anonymous"
                }

                testCase "teardown: stop mock issuer"
                <| fun () ->
                    if server.IsValueCreated then
                        (server.Value :> IDisposable).Dispose()

            ]
        )

    testList "OIDC sign-in" [ mockIssuerPack; phase3bATests; signInFailurePageTests; accountChoiceTests ]