module ToolUp.Platform.Tests.InProcess.AuthProviderTests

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
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Config.Auth
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.InProcess.AuthProviderHarness

// ─── HttpContext helpers ─────────────────────────────────────────────
//
// Per-provider tests rather than a shared contract: HeaderAuth and
// StaticJwt disagree on what counts as "valid credentials" (header
// presence vs HS256-signed JWT), and the interface's docstring-level
// contract (GetUser lenient, ValidateRequest strict) isn't uniformly
// upheld today (HeaderAuthProvider's ValidateRequest returns Ok for
// anonymous requests). Tests pin each provider's actual behaviour.

// ─── HeaderAuthProvider ─────────────────────────────────────────────

let private headerAuthTests =
    testList "HeaderAuthProvider" [
        testCaseAsync "GetUser returns anonymous when X-User-Id is absent"
        <| async {
            let provider = HeaderAuthProvider.HeaderAuthProvider() :> IAuthProvider
            let! user = provider.GetUser(mkContext () |> toReq)

            Expect.equal user.UserId (UserId "anonymous") "no header → anonymous"
        }

        testCaseAsync "GetUser populates UserId from X-User-Id header"
        <| async {
            let provider = HeaderAuthProvider.HeaderAuthProvider() :> IAuthProvider
            let ctx = mkContext () |> withHeader "X-User-Id" "alice" |> toReq
            let! user = provider.GetUser ctx

            Expect.equal user.UserId (UserId "alice") "UserId comes from header"
            Expect.equal user.DisplayName "alice" "DisplayName defaults to UserId"
        }

        testCaseAsync "ValidateRequest returns Ok for any request (dev-only behaviour)"
        <| async {
            // HeaderAuthProvider is dev-only and lenient: ValidateRequest
            // never returns Error. Production deployments swap in a
            // real provider — this test pins the current dev behaviour
            // so a future regression away from "always Ok" is caught.
            let provider = HeaderAuthProvider.HeaderAuthProvider() :> IAuthProvider

            match! provider.ValidateRequest(mkContext () |> toReq) with
            | Ok _ -> ()
            | Error e -> failtestf "HeaderAuth ValidateRequest should be Ok; got Error: %s" e
        }
    ]

// ─── StaticJwtAuthProvider ──────────────────────────────────────────

let private testSecret = "test-secret-at-least-32-bytes-long!!"

let private staticJwtTests =
    let provider (config: StaticJwtAuthProvider.StaticJwtConfig) =
        StaticJwtAuthProvider.StaticJwtAuthProvider(config) :> IAuthProvider

    let defaultConfig: StaticJwtAuthProvider.StaticJwtConfig = {
        Secret = testSecret
        Issuer = None
        Audience = None
    }

    testList "StaticJwtAuthProvider" [
        testCaseAsync "ValidateRequest returns Error when no token is present"
        <| async {
            let p = provider defaultConfig

            match! p.ValidateRequest(mkContext () |> toReq) with
            | Ok _ -> failtest "Expected Error for missing bearer token"
            | Error _ -> ()
        }

        testCaseAsync "ValidateRequest validates a well-formed HS256 token"
        <| async {
            let p = provider defaultConfig

            let token =
                JwtMinter.mint testSecret [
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

        testCaseAsync "GetUser lenient: valid token returns the user"
        <| async {
            let p = provider defaultConfig
            let token = JwtMinter.mint testSecret [ "sub", box "bob"; "exp", futureExp () ]
            let! user = p.GetUser(bearerCtx token)

            Expect.equal user.UserId (UserId "bob") "UserId from valid token"
        }

        testCaseAsync "GetUser lenient: missing token returns anonymous"
        <| async {
            let p = provider defaultConfig
            let! user = p.GetUser(mkContext () |> toReq)

            Expect.equal user.UserId (UserId "anonymous") "no token → anonymous"
        }

        testCaseAsync "Rejects expired tokens"
        <| async {
            let p = provider defaultConfig
            let token = JwtMinter.mint testSecret [ "sub", box "alice"; "exp", pastExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for expired token"
            | Error _ -> ()
        }

        testCaseAsync "Rejects a token with no exp claim (no-expiry is never a safe default)"
        <| async {
            let p = provider defaultConfig
            // No `exp` minted at all. Pre-hardening this was accepted
            // ("no exp = no expiry"); now it must be refused, matching
            // OidcAuthProvider's MissingExpiry behaviour.
            let token = JwtMinter.mint testSecret [ "sub", box "alice" ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for token with no exp claim"
            | Error _ -> ()
        }

        testCaseAsync "Rejects a token whose nbf is in the future"
        <| async {
            let p = provider defaultConfig

            let futureNbf = DateTimeOffset.UtcNow.AddHours(1.0).ToUnixTimeSeconds() |> box

            let token =
                JwtMinter.mint testSecret [ "sub", box "alice"; "exp", futureExp (); "nbf", futureNbf ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for token not yet valid (future nbf)"
            | Error _ -> ()
        }

        testCaseAsync "Accepts a token whose nbf is in the past"
        <| async {
            let p = provider defaultConfig

            let pastNbf = DateTimeOffset.UtcNow.AddHours(-1.0).ToUnixTimeSeconds() |> box

            let token =
                JwtMinter.mint testSecret [ "sub", box "alice"; "exp", futureExp (); "nbf", pastNbf ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok for past nbf; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "alice") "valid nbf accepted"
        }

        testCaseAsync "Rejects tokens signed with a different secret"
        <| async {
            let p = provider defaultConfig

            let token =
                JwtMinter.mint "wrong-secret-used-to-sign-this-token" [ "sub", box "attacker"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for bad signature"
            | Error _ -> ()
        }

        testCaseAsync "Rejects tokens with wrong issuer when Issuer is configured"
        <| async {
            let p =
                provider {
                    defaultConfig with
                        Issuer = Some "https://expected.example.com"
                }

            let token =
                JwtMinter.mint testSecret [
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
            let p =
                provider {
                    defaultConfig with
                        Audience = Some "expected-aud"
                }

            let token =
                JwtMinter.mint testSecret [ "sub", box "alice"; "aud", box "other-aud"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for mismatched audience"
            | Error _ -> ()
        }

        testCaseAsync "Accepts token when Issuer + Audience claims match config"
        <| async {
            let p =
                provider {
                    defaultConfig with
                        Issuer = Some "https://issuer.example.com"
                        Audience = Some "my-app"
                }

            let token =
                JwtMinter.mint testSecret [
                    "sub", box "alice"
                    "iss", box "https://issuer.example.com"
                    "aud", box "my-app"
                    "exp", futureExp ()
                ]

            match! p.ValidateRequest(bearerCtx token) with
            | Error e -> failtestf "Expected Ok with matching claims; got Error: %s" e
            | Ok user -> Expect.equal user.UserId (UserId "alice") "claims matched"
        }

        testCaseAsync "Rejects malformed token"
        <| async {
            let p = provider defaultConfig
            let ctx = bearerCtx "not-even-a-jwt"

            match! p.ValidateRequest ctx with
            | Ok _ -> failtest "Expected Error for malformed token"
            | Error _ -> ()
        }

        testCaseAsync "Rejects a correctly-signed token with no sub claim"
        <| async {
            let p = provider defaultConfig
            // Gap audit 2026-06-12 Auth G2 — pre-hardening this
            // authenticated as the literal "anonymous" sentinel,
            // landing the caller in the shared anonymous scope.
            let token = JwtMinter.mint testSecret [ "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for token with no sub claim"
            | Error _ -> ()
        }

        testCaseAsync "Rejects a token whose sub fails identity sanitisation"
        <| async {
            let p = provider defaultConfig
            // Same sanitiser the OIDC provider applies (Auth G2) — a
            // path-traversal sub must never reach UserId.
            let token =
                JwtMinter.mint testSecret [ "sub", box "../etc/passwd"; "exp", futureExp () ]

            match! p.ValidateRequest(bearerCtx token) with
            | Ok _ -> failtest "Expected Error for path-traversal sub claim"
            | Error _ -> ()
        }
    ]

let private staticJwtRefusalTests =
    let provider (config: StaticJwtAuthProvider.StaticJwtConfig) =
        StaticJwtAuthProvider.StaticJwtAuthProvider(config) :> IAuthProvider

    let config: StaticJwtAuthProvider.StaticJwtConfig = {
        Secret = testSecret
        Issuer = Some "https://issuer.example.com"
        Audience = Some "my-app"
    }

    /// A token the configured issuer and audience would accept; a claim in
    /// `claims` replaces the default of the same name.
    let mint (claims: (string * obj) list) =
        JwtMinter.mint testSecret ([ "iss", box "https://issuer.example.com"; "aud", box "my-app" ] @ claims)

    /// `token` re-headed to name an algorithm the provider does not accept.
    let reheaded (token: string) =
        let header =
            Convert
                .ToBase64String(Encoding.UTF8.GetBytes """{"alg":"HS512","typ":"JWT"}""")
                .Replace('+', '-')
                .Replace('/', '_')
                .TrimEnd('=')

        header + token.Substring(token.IndexOf '.')

    let refusedAs (name: string) (reasonClass: string) (token: string) (secrets: string list) =
        testCaseAsync name
        <| async {
            let! rows =
                RefusalAudit.rowsFor (provider config) (fun ctx ->
                    withHeader "Authorization" ("Bearer " + token) ctx |> ignore)

            let tokenParts =
                token.Split '.' |> Array.filter (fun p -> p.Length > 8) |> List.ofArray

            RefusalAudit.expectRows (Some reasonClass) (tokenParts @ secrets) rows
        }

    let refused (reasonClass: string) = refusedAs reasonClass reasonClass

    testList "StaticJwtAuthProvider — a refused credential is audited with its class" [
        testCaseAsync "a request with no credential writes no row"
        <| async {
            let! rows = RefusalAudit.rowsFor (provider config) ignore
            RefusalAudit.expectRows None [] rows
        }

        refused CredentialRefusal.Malformed "not-even-a-jwt" []
        refused CredentialRefusal.AlgorithmRefused (reheaded (mint [ "sub", box "mallory"; "exp", futureExp () ])) [
            "mallory"
        ]
        refused
            CredentialRefusal.SignatureInvalid
            (JwtMinter.mint "wrong-secret-used-to-sign-this-token" [ "sub", box "attacker"; "exp", futureExp () ])
            [ "attacker" ]
        refused CredentialRefusal.Expired (mint [ "sub", box "mallory"; "exp", pastExp () ]) [ "mallory" ]
        refused CredentialRefusal.NoExpiry (mint [ "sub", box "mallory" ]) [ "mallory" ]
        refused
            CredentialRefusal.NotYetValid
            (mint [
                "sub", box "mallory"
                "exp", futureExp ()
                "nbf", box (DateTimeOffset.UtcNow.AddHours(1.0).ToUnixTimeSeconds())
            ])
            [ "mallory" ]
        refused
            CredentialRefusal.WrongIssuer
            (mint [
                "sub", box "mallory"
                "iss", box "https://rogue.example.com"
                "exp", futureExp ()
            ])
            [ "mallory"; "rogue.example.com" ]
        refused
            CredentialRefusal.WrongAudience
            (mint [ "sub", box "mallory"; "aud", box "rogue-aud"; "exp", futureExp () ])
            [ "mallory"; "rogue-aud" ]
        refused CredentialRefusal.ClaimUnusable (mint [ "sub", box "../etc/passwd"; "exp", futureExp () ]) [
            "etc/passwd"
        ]
        refusedAs
            "a signed token whose exp is not a number is malformed"
            CredentialRefusal.Malformed
            (mint [ "sub", box "mallory"; "exp", box "tomorrow" ])
            [ "mallory" ]
        refusedAs
            "a signed token whose nbf is not a number is malformed"
            CredentialRefusal.Malformed
            (mint [ "sub", box "mallory"; "exp", futureExp (); "nbf", box "yesterday" ])
            [ "mallory" ]
        refusedAs
            "a signed token whose payload is not a JSON object is malformed"
            CredentialRefusal.Malformed
            (JwtMinter.mintRaw testSecret """["mallory"]""")
            [ "mallory" ]
    ]

// ─── AuthProvider.fromEnv dispatch (Gap audit 2026-06-12 Auth G6) ────
//
// Explicit misconfiguration refuses at startup; only genuinely-unset
// mode gets the dev-only HeaderAuthProvider fallback (GP 11). Env vars
// are process-global, so the list is sequenced and each case snapshots
// + restores what it touches.

let private fromEnvTests =
    let withEnv (pairs: (string * string option) list) (body: unit -> unit) =
        let priors =
            pairs |> List.map (fun (n, _) -> n, Environment.GetEnvironmentVariable n)

        try
            for n, v in pairs do
                Environment.SetEnvironmentVariable(n, v |> Option.toObj)

            body ()
        finally
            for n, prior in priors do
                Environment.SetEnvironmentVariable(n, prior)

    let marker =
        { new IAuthProvider with
            member _.GetUser _ = async { return AuthenticatedUser.anonymous }
            member _.ValidateRequest _ = async { return Error "marker" }
            member _.IsCryptographicallyVerified = true
        }

    let oidcStub: AuthProvider.OidcAuthBuilder = fun _ _ -> marker

    /// Run `fromEnv` through a builder that captures the `AuthConfig` it
    /// was handed. Asserting on the CONFIG rather than on the returned
    /// provider is what lets these cases pin the env-to-config mapping
    /// without standing up an IdP.
    let capturedConfig () =
        let mutable captured: AuthConfig option = None

        let capturing: AuthProvider.OidcAuthBuilder =
            fun _ config ->
                captured <- Some config
                marker

        AuthProvider.fromEnv Logger.silent capturing |> ignore

        match captured with
        | Some config -> config
        | None -> failtest "the oidc builder was never invoked — fromEnv did not take the oidc branch"

    testSequenced (
        testList "AuthProvider.fromEnv" [
            testCase "unset TOOLUP_AUTH_MODE falls back to the dev HeaderAuthProvider"
            <| fun () ->
                withEnv [ "TOOLUP_AUTH_MODE", None; "TOOLUP_OIDC_ISSUER", None ] (fun () ->
                    let p = AuthProvider.fromEnv Logger.silent oidcStub
                    Expect.isTrue (p :? HeaderAuthProvider.HeaderAuthProvider) "unset mode keeps the dev fallback")

            testCase "oidc mode with an issuer dispatches to the OIDC builder"
            <| fun () ->
                withEnv
                    [
                        "TOOLUP_AUTH_MODE", Some "oidc"
                        "TOOLUP_OIDC_ISSUER", Some "https://idp.example.com"
                    ]
                    (fun () ->
                        let p = AuthProvider.fromEnv Logger.silent oidcStub
                        Expect.isTrue (obj.ReferenceEquals(p, marker)) "oidc branch builds via the supplied builder")

            testCase "oidc mode without an issuer refuses startup"
            <| fun () ->
                withEnv [ "TOOLUP_AUTH_MODE", Some "oidc"; "TOOLUP_OIDC_ISSUER", None ] (fun () ->
                    Expect.throwsT<ConfigResolver.StartRefusedException>
                        (fun () -> AuthProvider.fromEnv Logger.silent oidcStub |> ignore)
                        "explicit OIDC intent must never degrade to header trust")

            testCase "unrecognised TOOLUP_AUTH_MODE refuses startup"
            <| fun () ->
                withEnv [ "TOOLUP_AUTH_MODE", Some "oidcc"; "TOOLUP_OIDC_ISSUER", None ] (fun () ->
                    Expect.throwsT<ConfigResolver.StartRefusedException>
                        (fun () -> AuthProvider.fromEnv Logger.silent oidcStub |> ignore)
                        "a typo'd mode must refuse rather than boot in header-trust")

            // ─── Claim-mapping env wiring ────────────────────────────

            testCase "neither claim-mapping variable set leaves ClaimMapping = None"
            <| fun () ->
                // GP 11 at the composition root: an existing env-composed
                // deployment must build the same `AuthConfig` it always
                // did. `None` (not `Some ClaimMapping.none`) is the
                // assertion, because only `None` skips the post-validation
                // payload re-read entirely.
                withEnv
                    [
                        "TOOLUP_AUTH_MODE", Some "oidc"
                        "TOOLUP_OIDC_ISSUER", Some "https://idp.example.com"
                        "TOOLUP_OIDC_USER_ID_CLAIM", None
                        "TOOLUP_OIDC_TENANT_ID_CLAIM", None
                    ]
                    (fun () -> Expect.equal (capturedConfig ()).ClaimMapping None "no mapping is configured")

            testCase "TOOLUP_OIDC_USER_ID_CLAIM / _TENANT_ID_CLAIM build the mapping"
            <| fun () ->
                withEnv
                    [
                        "TOOLUP_AUTH_MODE", Some "oidc"
                        "TOOLUP_OIDC_ISSUER", Some "https://idp.example.com"
                        "TOOLUP_OIDC_USER_ID_CLAIM", Some "oid"
                        "TOOLUP_OIDC_TENANT_ID_CLAIM", Some "tid"
                    ]
                    (fun () ->
                        Expect.equal
                            (capturedConfig ()).ClaimMapping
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
                            "both variables reach AuthConfig.ClaimMapping")

            testCase "either claim-mapping variable alone is enough"
            <| fun () ->
                withEnv
                    [
                        "TOOLUP_AUTH_MODE", Some "oidc"
                        "TOOLUP_OIDC_ISSUER", Some "https://idp.example.com"
                        "TOOLUP_OIDC_USER_ID_CLAIM", Some "oid"
                        "TOOLUP_OIDC_TENANT_ID_CLAIM", None
                    ]
                    (fun () ->
                        Expect.equal
                            (capturedConfig ()).ClaimMapping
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
                            "a UserId-only mapping is a legitimate configuration")

            testCase "a whitespace-only claim variable is treated as unset"
            <| fun () ->
                // A claim literally named " " is minted by no IdP, so
                // honouring it would fail every request closed with a
                // message about a claim the operator never meant to name.
                withEnv
                    [
                        "TOOLUP_AUTH_MODE", Some "oidc"
                        "TOOLUP_OIDC_ISSUER", Some "https://idp.example.com"
                        "TOOLUP_OIDC_USER_ID_CLAIM", Some "   "
                        "TOOLUP_OIDC_TENANT_ID_CLAIM", None
                    ]
                    (fun () ->
                        Expect.equal
                            (capturedConfig ()).ClaimMapping
                            None
                            "an empty variable does not become a claim name")

            testCase "a claim name is trimmed"
            <| fun () ->
                withEnv
                    [
                        "TOOLUP_AUTH_MODE", Some "oidc"
                        "TOOLUP_OIDC_ISSUER", Some "https://idp.example.com"
                        "TOOLUP_OIDC_USER_ID_CLAIM", Some " oid "
                        "TOOLUP_OIDC_TENANT_ID_CLAIM", None
                    ]
                    (fun () ->
                        Expect.equal
                            (capturedConfig ()).ClaimMapping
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
                            "surrounding whitespace in an env value never reaches the claim lookup")
        ]
    )

// ─── Aggregated ─────────────────────────────────────────────────────

let tests =
    testList "AuthProviders" [ headerAuthTests; staticJwtTests; staticJwtRefusalTests; fromEnvTests ]