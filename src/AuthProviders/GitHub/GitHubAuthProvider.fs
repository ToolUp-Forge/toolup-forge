// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.GitHubAuthProvider

open System
open System.Collections.Concurrent
open System.Net.Http
open System.Security.Cryptography
open System.Text
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.Metrics
open ToolUp.Platform.Secrets
open ToolUp.AuthProviders.GitHubApi
open ToolUp.AuthProviders.GitHubAuthConfig
open ToolUp.Platform.Infra
open ToolUp.Platform.Scope
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config.Auth
open ToolUp.Platform.Compose

// ─── GitHub auth-provider companion ──────────────────────────────────
//
// Server-side `IAuthProvider` that establishes identity from a GitHub
// OAuth access token. Because the token is opaque (no local signature to
// verify), validation is remote and in two steps: GitHub's check-token
// endpoint, authenticated as this deployment's OAuth app, must confirm
// the token was issued to that app (a token minted for another app, or a
// personal access token, is refused there), and only then is the
// identity read from `GET /user`. Optional org allow-listing gates
// admission to members of named organisations.
//
// A short-TTL per-instance cache keyed by a SHA-256 of the token keeps
// those round-trips off the per-request hot path (GitHub's
// authenticated rate limit is 5000/hr/token). The cache lives in the
// provider's closure — no process-wide mutable singleton, matching the
// SDK's per-instance-not-static discipline (see the OIDC provider's
// metrics-sink note).

// ─── Shared default HttpClient ───────────────────────────────────────
//
// `fromConfig` callers don't supply an HttpClient; this lazy single
// instance is shared across every production provider built that way.
// `fromConfigWith` (tests + advanced callers) injects a client backed by
// a stub `HttpMessageHandler`, so the /user + membership calls go through
// the injected client and no real GitHub credentials are needed in CI.
// Built through the platform client factory (egress policy
// handler in front of the same primary handler); byte-identical under
// the default permit-all policy. `fromConfigWith` callers are unaffected:
// an injected client is theirs to build.
let private defaultHttpClient =
    lazy (PlatformHttpClient.create EgressSurface.AuthProvider)

// ─── GitHub-specific metric names ────────────────────────────────────
//
// Reuses the shared `provider` tag + success / no-token counters so a
// dashboard aggregates GitHub alongside OIDC / Entra; GitHub-specific
// outcomes (opaque-token rejection, forbidden/rate-limited, org-denied,
// upstream error, cache hit) get companion-local names on the same
// `toolup.auth.validate.*` prefix.
let private githubTags = Map.ofList [ AuthMetrics.ProviderTag, "github" ]

[<Literal>]
let private ValidateInvalidToken = "toolup.auth.validate.invalid_token_total"

[<Literal>]
let private ValidateForbidden = "toolup.auth.validate.forbidden_total"

[<Literal>]
let private ValidateOrgDenied = "toolup.auth.validate.org_denied_total"

[<Literal>]
let private ValidateUpstreamError = "toolup.auth.validate.upstream_error_total"

[<Literal>]
let private ValidateCacheHit = "toolup.auth.validate.cache_hit_total"

[<Literal>]
let private ValidateForeignToken = "toolup.auth.validate.foreign_token_total"

[<Literal>]
let private ValidateMisconfigured = "toolup.auth.validate.misconfigured_total"

// ─── Token extraction (mirrors OidcAuthProvider.extractToken) ────────

let private extractFromBearerHeader (ctx: HttpContext) : string option =
    match ctx.Request.Headers.TryGetValue "Authorization" with
    | true, values when values.Count > 0 ->
        let value = string values[0]

        if value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) then
            Some(value.Substring 7)
        else
            None
    | _ -> None

let private extractFromCookie (name: string) (ctx: HttpContext) : string option =
    match ctx.Request.Cookies.TryGetValue name with
    | true, value when not (String.IsNullOrEmpty value) -> Some value
    | _ -> None

/// The token and the carrier it rode, which the provider stamps on the
/// request once the token validates (`AcceptedCredential`).
let private extractToken (location: TokenLocation) (ctx: HttpContext) : (string * CredentialCarrier) option =
    let fromHeader =
        Option.map (fun token -> token, CredentialCarrier.Header "Authorization")

    let fromCookie name =
        Option.map (fun token -> token, CredentialCarrier.Cookie name)

    match location with
    | BearerHeader -> extractFromBearerHeader ctx |> fromHeader
    | Cookie name -> extractFromCookie name ctx |> fromCookie name
    | CustomHeader name ->
        match ctx.Request.Headers.TryGetValue name with
        | true, values when values.Count > 0 -> Some(string values[0], CredentialCarrier.Header name)
        | _ -> None
    | BearerOrCookie cookieName ->
        match extractFromBearerHeader ctx with
        | Some _ as token -> fromHeader token
        | None -> extractFromCookie cookieName ctx |> fromCookie cookieName

// ─── Per-token identity cache ────────────────────────────────────────
//
// Keyed by a SHA-256 hex of the token — the raw bearer is never used as
// a dictionary key (it is secret material; the digest is a stable,
// non-reversible handle). Value carries the validated user + the UTC
// instant it expires. Cache is populated only on full success (identity
// + any org gate passed), so a cached hit is safe to admit outright.

let private hashToken (token: string) : string =
    SHA256.HashData(Encoding.UTF8.GetBytes token) |> Convert.ToHexString

// ─── User mapping ────────────────────────────────────────────────────

/// Map a validated GitHub identity to `AuthenticatedUser`. `UserId` is
/// the numeric account id (stable + never reused), run through
/// `IdentitySanitiser` as defence-in-depth before it can flow into a
/// storage-scope path — the numeric id is always clean, but the sanitiser
/// keeps the identity boundary uniform across providers. An id the
/// sanitiser refuses is an `Error`, which the pipeline refuses as a
/// malformed response: it never becomes a sign-in under a placeholder id.
/// `TenantId` / `Roles` stay empty — GitHub org membership gates
/// *admission*, and the SDK's permission model is team-membership driven,
/// not claim-driven.
let private userFromGitHub (ghUser: GitHubUser) (resolvedEmail: string option) : Result<AuthenticatedUser, string> =
    IdentitySanitiser.sanitiseScopeId (string ghUser.Id)
    |> Result.mapError (fun _ -> "GitHub /user response carried an id that is not a valid scope id")
    |> Result.map (fun userId ->
        let displayName =
            match ghUser.Name with
            | Some n when n.Trim() <> "" -> n
            | _ when ghUser.Login <> "" -> ghUser.Login
            | _ -> userId

        {
            UserId = UserId userId
            DisplayName = displayName
            Email = resolvedEmail
            TenantId = None
            Roles = []
            DirectoryRoles = []
            Admission = ToolUp.Platform.Auth.PrincipalAdmission.Member
        })

// ─── Validation pipeline ─────────────────────────────────────────────

/// Full validation: extract → cache lookup → check-token (is the bearer
/// this app's?) → `GET /user` → optional org gate → optional email
/// resolution → map → cache. Only a full success is cached. Shared by
/// `GetUser` (lenient) and `ValidateRequest` (strict). On failure returns
/// the refusal's `CredentialRefusal` class (`None` when the request
/// presented no token, which is not a refusal) and a caller-facing message
/// (suitable for a 401 body — carries no token or secret material).
let private validate
    (httpClient: HttpClient)
    (secretStore: ISecretStore)
    (cache: ConcurrentDictionary<string, DateTimeOffset * AuthenticatedUser>)
    (metrics: IMetricsSink)
    (config: GitHubAuthConfig)
    (ctx: HttpContext)
    : Async<Result<AuthenticatedUser, string option * string>> =
    let incr (counter: string) : unit = metrics.Increment(counter, githubTags)

    // Only GitHub's `401` is a verdict on the token; every other failure
    // means GitHub gave no usable answer, so the issuer was unavailable.
    let refuse (counter: string) (reasonClass: string) (message: string) =
        incr counter
        Error(Some reasonClass, message)

    // Any active membership across the allow-list admits the user. A
    // network error mid-check fails closed (returns the upstream error),
    // never silently admits.
    let rec anyActiveOrg (token: string) (orgs: string list) : Async<Result<bool, GitHubApiError>> = async {
        match orgs with
        | [] -> return Ok false
        | org :: rest ->
            match! checkOrgMembership httpClient config.UserAgent config.ApiBaseUrl token org with
            | Ok true -> return Ok true
            | Ok false -> return! anyActiveOrg token rest
            | Error e -> return Error e
    }

    let resolveEmail (token: string) (ghUser: GitHubUser) : Async<string option> = async {
        match ghUser.Email with
        | Some _ as e -> return e
        | None when config.FetchPrimaryEmail ->
            match! getPrimaryEmail httpClient config.UserAgent config.ApiBaseUrl token with
            | Ok email -> return email
            | Error _ -> return None // best-effort enrichment; never fail validation over it
        | None -> return None
    }

    // The binding: GitHub's check-token endpoint, authenticated with this
    // app's client id + secret, answers only for a token issued to this
    // app. Runs before `/user` is trusted, and fails closed on every
    // answer but a confirmed binding.
    let issuedToThisApp (token: string) = async {
        match! GitHubAuthConfig.readClientSecret secretStore config.ClientSecretKey with
        | Error missing -> return refuse ValidateMisconfigured CredentialRefusal.IssuerUnavailable missing
        | Ok clientSecret ->
            match! checkToken httpClient config.UserAgent config.ApiBaseUrl config.ClientId clientSecret token with
            | Ok() -> return Ok()
            | Error GitHubApiError.Unauthorized ->
                return
                    refuse
                        ValidateForeignToken
                        CredentialRefusal.NotRecognised
                        "GitHub access token was not issued to this deployment's OAuth app"
            | Error(GitHubApiError.Forbidden msg) ->
                return
                    refuse
                        ValidateForbidden
                        CredentialRefusal.IssuerUnavailable
                        (sprintf "GitHub API forbade the token check: %s" msg)
            | Error(GitHubApiError.NetworkError msg) ->
                return
                    refuse
                        ValidateUpstreamError
                        CredentialRefusal.IssuerUnavailable
                        (sprintf "could not reach the GitHub API: %s" msg)
            | Error(MalformedResponse msg) ->
                return
                    refuse
                        AuthMetrics.ValidateMalformed
                        CredentialRefusal.IssuerUnavailable
                        (sprintf "unexpected GitHub API response: %s" msg)
    }

    async {
        match extractToken config.TokenLocation ctx with
        | None ->
            incr AuthMetrics.ValidateNoToken
            return Error(None, "no GitHub token in request")
        | Some(token, carrier) ->
            let cacheKey = hashToken token

            let cached =
                if config.CacheTtlSeconds > 0 then
                    match cache.TryGetValue cacheKey with
                    | true, (expiry, user) when expiry > DateTimeOffset.UtcNow -> Some user
                    | _ -> None
                else
                    None

            match cached with
            | Some user ->
                incr ValidateCacheHit
                AcceptedCredential.stamp ctx.Items (SessionIdentity.accept carrier token)
                return Ok user
            | None ->
                match! issuedToThisApp token with
                | Error refusal -> return Error refusal
                | Ok() ->
                    match! getUser httpClient config.UserAgent config.ApiBaseUrl token with
                    | Error GitHubApiError.Unauthorized ->
                        return
                            refuse
                                ValidateInvalidToken
                                CredentialRefusal.NotRecognised
                                "GitHub rejected the access token"
                    | Error(GitHubApiError.Forbidden msg) ->
                        return
                            refuse
                                ValidateForbidden
                                CredentialRefusal.IssuerUnavailable
                                (sprintf "GitHub API forbade the request: %s" msg)
                    | Error(GitHubApiError.NetworkError msg) ->
                        return
                            refuse
                                ValidateUpstreamError
                                CredentialRefusal.IssuerUnavailable
                                (sprintf "could not reach the GitHub API: %s" msg)
                    | Error(MalformedResponse msg) ->
                        return
                            refuse
                                AuthMetrics.ValidateMalformed
                                CredentialRefusal.IssuerUnavailable
                                (sprintf "unexpected GitHub API response: %s" msg)
                    | Ok ghUser ->
                        // Identity is proven. Apply the org gate (if any)
                        // before admitting, then resolve the email.
                        let! orgResult =
                            if config.AllowedOrgs.IsEmpty then
                                async { return Ok true }
                            else
                                anyActiveOrg token config.AllowedOrgs

                        match orgResult with
                        | Error GitHubApiError.Unauthorized ->
                            return
                                refuse
                                    ValidateInvalidToken
                                    CredentialRefusal.NotRecognised
                                    "GitHub rejected the access token"
                        | Error(GitHubApiError.Forbidden msg) ->
                            return
                                refuse
                                    ValidateForbidden
                                    CredentialRefusal.IssuerUnavailable
                                    (sprintf "GitHub API forbade the org-membership check: %s" msg)
                        | Error(GitHubApiError.NetworkError msg) ->
                            return
                                refuse
                                    ValidateUpstreamError
                                    CredentialRefusal.IssuerUnavailable
                                    (sprintf "could not verify GitHub org membership: %s" msg)
                        | Error(MalformedResponse msg) ->
                            return
                                refuse
                                    AuthMetrics.ValidateMalformed
                                    CredentialRefusal.IssuerUnavailable
                                    (sprintf "unexpected GitHub membership response: %s" msg)
                        | Ok false ->
                            return
                                refuse
                                    ValidateOrgDenied
                                    CredentialRefusal.NotAdmitted
                                    "GitHub user is not an active member of an allowed organisation"
                        | Ok true ->
                            let! resolvedEmail = resolveEmail token ghUser

                            match userFromGitHub ghUser resolvedEmail with
                            | Error msg ->
                                return refuse AuthMetrics.ValidateMalformed CredentialRefusal.IssuerUnavailable msg
                            | Ok user ->
                                if config.CacheTtlSeconds > 0 then
                                    let expiry = DateTimeOffset.UtcNow.AddSeconds(float config.CacheTtlSeconds)
                                    cache[cacheKey] <- (expiry, user)

                                incr AuthMetrics.ValidateSuccess
                                AcceptedCredential.stamp ctx.Items (SessionIdentity.accept carrier token)
                                return Ok user
    }

/// Stamp a refused token's class on the request, so the gate that then
/// refuses the anonymous principal can say why. A request that presented
/// no token stamps nothing.
let private stampRefusal (httpCtx: HttpContext) (reasonClass: string option) : unit =
    match reasonClass with
    | Some refused when not (isNull httpCtx) -> CredentialRefusal.stamp httpCtx.Items refused
    | _ -> ()

// ─── No-op logger fallback (mirrors OidcAuthProvider.noOpLogger) ─────

let private noOpLogger: ILogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

// ─── Construction ────────────────────────────────────────────────────

/// Build a GitHub `IAuthProvider` over an explicit HttpClient + optional
/// metrics sink. Single private implementation behind the public entry
/// points. Each provider instance owns its identity cache + sink via the
/// closure — no shared mutable state.
let private buildProvider
    (httpClient: HttpClient)
    (metrics: IMetricsSink option)
    (logger: ILogger option)
    (secretStore: ISecretStore)
    (config: GitHubAuthConfig)
    : IAuthProvider =
    // Refuse a cleartext API base at construction — the bearer rides
    // every call, and http:// would leak it / admit a MITM substituting
    // the identity response. Surfaces at startup, not as silent trust.
    match Uri.TryCreate(config.ApiBaseUrl, UriKind.Absolute) with
    | false, _ ->
        invalidArg (nameof config) $"GitHubAuthConfig.ApiBaseUrl '{config.ApiBaseUrl}' is not an absolute URL."
    | true, uri when uri.Scheme <> Uri.UriSchemeHttps ->
        invalidArg
            (nameof config)
            $"GitHubAuthConfig.ApiBaseUrl '{config.ApiBaseUrl}' must be https — the access token rides every GitHub API call and cleartext would expose it."
    | true, _ -> ()

    if String.IsNullOrWhiteSpace config.UserAgent then
        invalidArg
            (nameof config)
            "GitHubAuthConfig.UserAgent must not be empty — GitHub rejects API requests with no User-Agent."

    if String.IsNullOrWhiteSpace config.ClientId then
        invalidArg
            (nameof config)
            "GitHubAuthConfig.ClientId must be set — the provider accepts only tokens issued to this OAuth app, and checks each one against it."

    if String.IsNullOrWhiteSpace config.ClientSecretKey then
        invalidArg
            (nameof config)
            "GitHubAuthConfig.ClientSecretKey must not be empty — it names the secret-store key holding the OAuth app's client secret."

    let log = logger |> Option.defaultValue noOpLogger

    let sink =
        metrics |> Option.defaultWith (fun () -> NoOpMetricsSink() :> IMetricsSink)

    let cache = ConcurrentDictionary<string, DateTimeOffset * AuthenticatedUser>()

    { new IAuthProvider with
        member _.GetUser ctx = async {
            let httpCtx = RequestContext.value ctx :?> HttpContext
            let! result = validate httpClient secretStore cache sink config httpCtx

            match result with
            | Ok user ->
                log.Debug $"GitHub auth ok: user={user.UserId}"
                return user
            | Error(reasonClass, msg) ->
                stampRefusal httpCtx reasonClass

                // Lenient path: the missing-token case is the expected,
                // high-volume shape for unauthenticated endpoints and
                // stays at Debug; genuine validation failures log at Warn.
                match reasonClass with
                | None -> log.Debug "GitHub auth (lenient): no token in request → anonymous"
                | Some _ -> log.Warn $"GitHub auth failed (lenient): {msg}"

                return AuthenticatedUser.anonymous
        }

        member _.ValidateRequest ctx = async {
            let httpCtx = RequestContext.value ctx :?> HttpContext
            let! result = validate httpClient secretStore cache sink config httpCtx

            match result with
            | Ok user ->
                log.Debug $"GitHub validate ok: user={user.UserId}"
                return Ok user
            | Error(reasonClass, msg) ->
                stampRefusal httpCtx reasonClass
                log.Warn $"GitHub validate failed: {msg}"
                return Error msg
        }

        // Identity is proven by GitHub's check-token endpoint (the token
        // was issued to this app) and `GET /user` — not by trusting a
        // spoofable request header. That is remote-token validation of
        // the same class the interface's `IsCryptographicallyVerified`
        // gate is written to admit (a validated OIDC token), so `true`
        // is the honest answer: the bearer cannot be forged, and the
        // unverified-provider startup gate must not reject this provider.
        member _.IsCryptographicallyVerified = true
    }

/// Construct a GitHub `IAuthProvider` from a declarative
/// `GitHubAuthConfig`, using a custom `HttpClient` (tests inject a stub
/// `HttpMessageHandler`; advanced callers a pre-configured client with
/// proxy / timeout policy). The returned provider confirms through
/// GitHub's check-token endpoint that each inbound bearer was issued to
/// `config.ClientId` (authenticating with the client secret it reads from
/// `secretStore` under `config.ClientSecretKey`), reads the identity from
/// `GET /user`, applies any org allow-list, and caches the validated
/// identity for `CacheTtlSeconds`.
///
/// `logger` receives observational events (validation success / failure
/// reasons). Messages never include the token or any secret material.
/// `GetUser` is lenient (failure → `anonymous`); `ValidateRequest` is
/// strict (failure → `Error <reason>`).
let fromConfigWith
    (httpClient: HttpClient)
    (logger: ILogger option)
    (secretStore: ISecretStore)
    (config: GitHubAuthConfig)
    : IAuthProvider =
    buildProvider httpClient None logger secretStore config

/// Production shorthand — uses a process-wide lazy `HttpClient`.
let fromConfig (logger: ILogger option) (secretStore: ISecretStore) (config: GitHubAuthConfig) : IAuthProvider =
    buildProvider defaultHttpClient.Value None logger secretStore config

/// Metrics-enabled production shorthand — pair with a resolved
/// `IMetricsSink` (e.g. from the SDK's DI container at compose time) so
/// the provider emits `toolup.auth.validate.*` counters tagged
/// `provider=github`. Passing `None` is equivalent to `fromConfig`.
let fromConfigMetered
    (logger: ILogger option)
    (metrics: IMetricsSink option)
    (secretStore: ISecretStore)
    (config: GitHubAuthConfig)
    : IAuthProvider =
    buildProvider defaultHttpClient.Value metrics logger secretStore config

/// Metrics-enabled variant of `fromConfigWith` — same role as
/// `fromConfigMetered` but accepts a custom `HttpClient`. Tests typically
/// use this with a stub `HttpMessageHandler` + a recording metrics sink
/// to assert per-outcome counter emission.
let fromConfigWithMetrics
    (httpClient: HttpClient)
    (logger: ILogger option)
    (metrics: IMetricsSink option)
    (secretStore: ISecretStore)
    (config: GitHubAuthConfig)
    : IAuthProvider =
    buildProvider httpClient metrics logger secretStore config

let private enabledFromEnv () : bool =
    match Environment.GetEnvironmentVariable ConfigKeys.Names.githubAuth with
    | null
    | "" -> false
    | raw ->
        match raw.Trim().ToLowerInvariant() with
        | "1"
        | "true"
        | "yes"
        | "on"
        | "enabled" -> true
        | _ -> false

/// `GitHubAuthConfig.fromEnv` with an explicit client id layered over
/// `TOOLUP_GITHUB_CLIENT_ID`: a non-blank `clientId` wins, a blank one
/// leaves the environment's value in place.
let private configFromEnv (clientId: string) : GitHubAuthConfig =
    let fromEnv = GitHubAuthConfig.fromEnv ()

    if String.IsNullOrWhiteSpace clientId then
        fromEnv
    else
        { fromEnv with ClientId = clientId }

/// Metrics-enabled variant of `fromEnv` — wires an optional
/// `IMetricsSink` into the constructed provider when `TOOLUP_GITHUB_AUTH`
/// is enabled.
let fromEnvMetered
    (logger: ILogger option)
    (metrics: IMetricsSink option)
    (secretStore: ISecretStore)
    (clientId: string)
    : IAuthProvider option =
    if enabledFromEnv () then
        Some(fromConfigMetered logger metrics secretStore (configFromEnv clientId))
    else
        None

/// Construct directly from environment variables. Gated on an explicit
/// `TOOLUP_GITHUB_AUTH` opt-in (`1` / `true` / `yes` / `on` / `enabled`)
/// so a deployment that doesn't use GitHub — and hasn't set the flag —
/// gets `None` and can fall back to another provider without a
/// `try`/`with`. When enabled, config layers `GitHubAuthConfig.fromEnv`
/// over the defaults (`TOOLUP_GITHUB_CLIENT_ID`, `_ALLOWED_ORGS`,
/// `_API_BASE_URL`, …) and binds the provider to the OAuth app `clientId`,
/// or to `TOOLUP_GITHUB_CLIENT_ID` when `clientId` is blank.
let fromEnv (logger: ILogger option) (secretStore: ISecretStore) (clientId: string) : IAuthProvider option =
    fromEnvMetered logger None secretStore clientId

/// Startup preflight for the app binding: refuses to start a deployment
/// whose secret store holds no client secret under `config.ClientSecretKey`
/// (or whose `ClientId` is empty), with an error that names the key. Pass
/// the same `secretStore` and `config` the provider was built with, and
/// register it with `ServerApp.withConfigValidator`. Without the secret
/// the provider refuses every token, so a deployment that skips the
/// preflight fails closed at the first sign-in instead.
let clientSecretValidator (secretStore: ISecretStore) (config: GitHubAuthConfig) : ConfigValidation.IConfigValidator =
    { new ConfigValidation.IConfigValidator with
        member _.Name = "github-auth client secret"
        member _.Timeout = ConfigValidation.IConfigValidator.defaultTimeout

        member _.Validate() = async {
            if String.IsNullOrWhiteSpace config.ClientId then
                return
                    ConfigValidation.ValidationResult.Error
                        "GitHubAuthConfig.ClientId is empty — set it to the OAuth app's client id; the provider accepts only tokens issued to that app."
            else
                match! GitHubAuthConfig.readClientSecret secretStore config.ClientSecretKey with
                | Result.Ok _ -> return ConfigValidation.ValidationResult.Ok
                | Result.Error missing -> return ConfigValidation.ValidationResult.Error missing
        }
    }