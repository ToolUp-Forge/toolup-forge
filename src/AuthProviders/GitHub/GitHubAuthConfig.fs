// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.GitHubAuthConfig

open System
open ToolUp.Platform
open ToolUp.Platform.Secrets
open ToolUp.Platform.Compose

// ─── GitHub auth-provider config + builders ──────────────────────────
//
// GitHub is NOT an OIDC issuer for the OAuth-App flow — it mints an
// *opaque* access token (`gho_…`), never a JWT / JWKS-verifiable
// id_token. So the generic `OidcAuthProvider` cannot validate a GitHub
// bearer: there is no local signature to check. Instead the provider
// first asks GitHub's check-token endpoint, authenticated as this
// deployment's OAuth app (`ClientId` + the client secret from
// `ISecretStore`), whether the bearer was issued to that app, and only
// then reads the identity from `GET {ApiBaseUrl}/user`. A token minted
// for another app, or a personal access token, fails the first call, so
// the identity is proven remotely AND bound to this deployment.
//
// This module carries only the *validator* config (how to read + verify
// an inbound bearer). The browser sign-in leg (authorize-URL + the
// server-side code→token exchange, which needs the OAuth-App client
// secret) lives in `GitHubOAuth.fs` — GitHub OAuth Apps have no PKCE, so
// the exchange must run server-side, unlike the OIDC client package.

/// Declarative configuration for the GitHub `IAuthProvider`. `ClientId`
/// has no default and must be set; `AllowedOrgs` shapes *who* is
/// admitted; everything else has a well-defined default via
/// `GitHubAuthConfig.defaults`.
type GitHubAuthConfig = {
    /// The OAuth App (or GitHub App) client id this deployment signs
    /// users in through. Only a token GitHub issued to this client is
    /// accepted; one minted for any other app, or a personal access
    /// token, is refused. Required: an empty value is refused when the
    /// provider is built.
    ClientId: string
    /// Secret-store key (under the reserved `_platform` scope) holding
    /// the client secret that authenticates the check-token call. The
    /// same key the sign-in leg's code exchange reads. Read per check,
    /// so a rotated secret flows through without rebuilding anything.
    ClientSecretKey: string
    /// GitHub REST API base URL. `https://api.github.com` for github.com;
    /// `https://<host>/api/v3` for a GitHub Enterprise Server install.
    /// Trailing slashes are trimmed by the provider. Must be https
    /// (enforced at construction) — the bearer rides these calls.
    ApiBaseUrl: string
    /// Where the provider extracts the bearer from the request. Reuses
    /// the SDK's `TokenLocation` so a GitHub deployment can pick the same
    /// Bearer-header / cookie / Bearer-or-cookie transport as an OIDC one
    /// (`BearerOrCookie` is the SSE-compatible choice).
    TokenLocation: TokenLocation
    /// Org allow-list. **Empty ⇒ any authenticated GitHub user is
    /// admitted** (identity-only gate). Non-empty ⇒ the user must be an
    /// *active* member of at least one listed org, checked via
    /// `GET /user/memberships/orgs/{org}` (needs the token's `read:org`
    /// scope). Membership is re-checked whenever the identity cache
    /// misses, not on every request.
    AllowedOrgs: string list
    /// TTL (seconds) for the per-token validated-identity cache. Each
    /// successful validation (the check-token verdict, the identity and
    /// any org gate together) is cached keyed by a SHA-256 of the token,
    /// so a busy client costs GitHub one round-trip per TTL window
    /// rather than one per request (GitHub's authenticated rate limit is
    /// 5000/hr/token). A refusal is never cached. **Trade-off:** a token
    /// revoked at GitHub is still honoured for up to TTL. `0` disables
    /// the cache — every request validates live (correct-but-chatty;
    /// only safe under low traffic). Default 300 (5 min).
    CacheTtlSeconds: int
    /// When `true`, and `GET /user` returned no public email, the
    /// provider makes a second best-effort call to `GET /user/emails`
    /// (needs `user:email` scope) to resolve the user's primary verified
    /// address. Off by default — it costs an extra call + a wider scope,
    /// and many deployments don't need the email. A 403 (scope absent)
    /// degrades silently to `Email = None`.
    FetchPrimaryEmail: bool
    /// `User-Agent` sent on every GitHub API call. GitHub *rejects*
    /// requests with no User-Agent, so this is required by the wire
    /// contract; defaults to `"ToolUp-Platform-GitHubAuth"`. Set it to
    /// your app/org name per GitHub's API etiquette guidance.
    UserAgent: string
}

module GitHubAuthConfig =
    /// Canonical public GitHub REST API base.
    [<Literal>]
    let DefaultApiBaseUrl = "https://api.github.com"

    [<Literal>]
    let DefaultUserAgent = "ToolUp-Platform-GitHubAuth"

    [<Literal>]
    let DefaultCacheTtlSeconds = 300

    /// The secret-store key both the provider and the sign-in leg read the
    /// OAuth app's client secret from.
    [<Literal>]
    let DefaultClientSecretKey = "github-client-secret"

    /// Sensible defaults — public github.com, bearer-header transport, no
    /// org restriction, 5-minute identity cache, no extra email call.
    /// `ClientId` is empty and must be set: callers override the fields
    /// they care about with `{ defaults with ClientId = "…"; … }`.
    let defaults: GitHubAuthConfig = {
        ClientId = ""
        ClientSecretKey = DefaultClientSecretKey
        ApiBaseUrl = DefaultApiBaseUrl
        TokenLocation = BearerHeader
        AllowedOrgs = []
        CacheTtlSeconds = DefaultCacheTtlSeconds
        FetchPrimaryEmail = false
        UserAgent = DefaultUserAgent
    }

    let private envVar name =
        match Environment.GetEnvironmentVariable name with
        | null
        | "" -> None
        | value -> Some value

    let private parseBool (raw: string) : bool =
        match raw.Trim().ToLowerInvariant() with
        | "1"
        | "true"
        | "yes"
        | "on"
        | "enabled" -> true
        | _ -> false

    /// Split a comma / whitespace separated org list, trimming blanks.
    let private parseOrgs (raw: string) : string list =
        raw.Split([| ','; ';'; ' '; '\t'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.map _.Trim()
        |> Array.filter (fun s -> s <> "")
        |> Array.toList

    /// Read the OAuth app's client secret from `secretStore` under the
    /// reserved `_platform` scope. An absent or blank secret is an error
    /// that names the key and scope, so the operator knows what to store.
    let readClientSecret (secretStore: ISecretStore) (clientSecretKey: string) : Async<Result<string, string>> = async {
        match! secretStore.GetSecret(ScopeKey.PlatformContainer, clientSecretKey) with
        | Some secret when not (String.IsNullOrWhiteSpace secret) -> return Ok secret
        | _ ->
            return
                Error(
                    sprintf
                        "GitHub OAuth client secret not found in the secret store under key '%s' (scope %s)."
                        clientSecretKey
                        ScopeKey.PlatformContainer
                )
    }

    /// Read a `GitHubAuthConfig` from the standard `TOOLUP_GITHUB_*`
    /// environment variables, layered over `defaults`. Every var is
    /// optional here; the provider refuses an empty `ClientId` when built.
    /// The client secret is never an environment variable: it is read from
    /// the secret store under `ClientSecretKey`.
    ///
    ///   - `TOOLUP_GITHUB_CLIENT_ID`         — the OAuth app's client id.
    ///   - `TOOLUP_GITHUB_API_BASE_URL`      — override for GHES.
    ///   - `TOOLUP_GITHUB_ALLOWED_ORGS`      — comma-separated org allow-list.
    ///   - `TOOLUP_GITHUB_CACHE_TTL_SECONDS` — identity-cache TTL; a
    ///                                          set-but-invalid value fails
    ///                                          fast rather than silently
    ///                                          reverting to the default.
    ///   - `TOOLUP_GITHUB_FETCH_PRIMARY_EMAIL` — truthy enables the
    ///                                          `/user/emails` fallback.
    ///   - `TOOLUP_GITHUB_USER_AGENT`        — override the API User-Agent.
    let fromEnv () : GitHubAuthConfig = {
        ClientId =
            envVar ConfigKeys.Names.githubClientId
            |> Option.map _.Trim()
            |> Option.defaultValue defaults.ClientId
        ClientSecretKey = defaults.ClientSecretKey
        ApiBaseUrl =
            envVar ConfigKeys.Names.githubApiBaseUrl
            |> Option.defaultValue defaults.ApiBaseUrl
        TokenLocation = defaults.TokenLocation
        AllowedOrgs =
            envVar ConfigKeys.Names.githubAllowedOrgs
            |> Option.map parseOrgs
            |> Option.defaultValue []
        CacheTtlSeconds =
            // A SET-but-unparseable / negative value previously would
            // silently fall back to the default — a typo'd TTL becomes a
            // security-relevant setting nobody knew was ignored. Fail
            // fast; leaving it unset still uses the 300s default.
            envVar ConfigKeys.Names.githubCacheTtlSeconds
            |> Option.map (fun s ->
                match Int32.TryParse(s.Trim()) with
                | true, n when n >= 0 -> n
                | _ ->
                    failwithf
                        "TOOLUP_GITHUB_CACHE_TTL_SECONDS = '%s' is not a valid TTL. Expected a non-negative integer (seconds); 0 disables the cache, leave unset for the %ds default."
                        s
                        DefaultCacheTtlSeconds)
            |> Option.defaultValue defaults.CacheTtlSeconds
        FetchPrimaryEmail =
            envVar ConfigKeys.Names.githubFetchPrimaryEmail
            |> Option.map parseBool
            |> Option.defaultValue defaults.FetchPrimaryEmail
        UserAgent =
            envVar ConfigKeys.Names.githubUserAgent
            |> Option.defaultValue defaults.UserAgent
    }