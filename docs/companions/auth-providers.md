# Auth provider companions

The Platform's `IAuthProvider` interface is identity-only — given an HTTP request, return the authenticated user. Provider companions translate from specific authentication mechanisms (OIDC, Clerk, static JWT, custom) to the SDK's `AuthenticatedUser` record.

This page is a cross-cutting overview of the shipped provider companions. For full details on the `IAuthProvider` contract + how authentication interacts with the SDK's authorisation model, see [`platform/auth.md`](../platform/auth.md).

## What's shipped

| Companion | Side | Description |
|---|---|---|
| `HeaderAuthProvider` (built into `ToolUp.Platform.Server`) | Server | Trusts `X-User-Id` HTTP header. Dev-only. |
| `StaticJwtAuthProvider` (built into `ToolUp.Platform.Server`) | Server | Validates HS256 JWTs. BCL-only, no external NuGet deps. |
| `ToolUp.AuthProviders.Oidc` | Server | Generic OIDC server-side validator. JWKS discovery + JWS signature verification (RS256 by default; opt in to RS384 / RS512 / ES256 / PS256 via `AuthConfig.AcceptedAlgorithms`). |
| `ToolUp.AuthProviders.Oidc.Client` | Client | OIDC sign-in UI: Authorization Code + PKCE flow. |
| `ToolUp.AuthProviders.GoogleIdentity.Client` | Client | Google Identity Services: the branded sign-in button and opt-in One Tap. A UX layer over the Google OIDC preset, not a second way to sign in. |
| `ToolUp.AuthProviders.ClerkUI` | Client | Clerk sign-in UI; commercial product integration. |
| `ToolUp.AuthProviders.Passkey` | Server | WebAuthn passkeys for a deployment with no external IdP; sessions are the HS256 JWT `StaticJwtAuthProvider` validates. |

Client- vs server-side: the OIDC stack ships as **two packages** because authentication has both ends. The server validates tokens; the client renders the sign-in UX. They share no code but share the OIDC protocol.

## Picking a provider

### `HeaderAuthProvider` (dev / local-only)

Use when:
- Local development; no real auth needed.
- Testing CI/CD where the test user identity is injected via the test harness.

Don't use when:
- Anything reachable from the internet. The header is trivially spoofable.

Setup:

```fsharp
// Default — no withAuth call needed; HeaderAuthProvider is the implicit default
ServerApp.empty
|> ServerApp.withConfig config
|> ServerApp.run
```

The `HeaderAuthProviderModeValidator` `IConfigValidator` emits a `Warning` at preflight when running in authenticated mode without `withAuth` — flags the misconfiguration.

### `StaticJwtAuthProvider` (in-house JWT issuance)

Use when:
- You issue JWTs in-house (your own auth service generates them).
- HS256 is acceptable (symmetric signing key).
- You don't need JWKS discovery.

Setup:

The provider takes one `StaticJwtConfig` record — there is no multi-argument constructor and no clock-skew knob:

```fsharp
let staticJwtConfig: StaticJwtAuthProvider.StaticJwtConfig = {
    Secret = "your-symmetric-signing-key"
    Issuer = Some "https://your-issuer.example.com"
    Audience = Some "your-app-id"
}

let authProvider =
    StaticJwtAuthProvider.StaticJwtAuthProvider(staticJwtConfig) :> IAuthProvider

ServerApp.empty
|> ServerApp.withAuth authProvider
|> ServerApp.run
```

Token validation:
1. Signature (HS256 with `Secret`), after an explicit `alg = HS256` header check — a non-HS256 token is refused before the verifier runs.
2. `exp` claim — present and not expired. A token with no `exp` is rejected outright. The tolerance is the SDK-wide `JwtCrypto.clockSkewSeconds` constant (60s), shared with the OIDC provider's default; this provider exposes no per-deployment override.
3. `nbf` claim, when present — a not-yet-valid token is rejected under the same tolerance.
4. `iss` claim matches `Issuer` (if set).
5. `aud` claim matches `Audience` (if set).

Identity projection:
- `sub` claim → `UserId`. Mandatory, and run through the same `IdentitySanitiser` guard the OIDC provider applies — a missing, empty or refused `sub` is a validation error, never an anonymous fallback.
- `name` claim → `DisplayName` (falls back to the sanitised `sub`).
- `email` claim → `Email`.

### `ToolUp.AuthProviders.Oidc` (production OIDC)

Use when:
- You have an OIDC provider — Auth0, Cognito, Keycloak, Azure AD, Google Workspace, etc.
- Tokens are signed with one of the algorithms in the whitelist (RS256 by default; see [Supported JWS algorithms](#supported-jws-algorithms)).
- You want JWKS auto-discovery (signing keys fetched from the provider; rotation handled).

Setup:

`OidcAuthProvider` is a module of factory functions, not a class — build the declarative `AuthConfig` and hand it to `fromConfig`, which returns an `IAuthProvider` already:

```fsharp
open ToolUp.AuthProviders

let authConfig: AuthConfig = {
    Issuer = Some "https://your-issuer.example.com"
    Audience = Some "your-client-id"
    KeySource = JwksDiscovery "https://your-issuer.example.com"
    TokenLocation = BearerHeader
    ClockSkewSeconds = None
    AcceptedAlgorithms = None
    PreferOidWhenPresent = None
    ClaimMapping = None
}

let authProvider = OidcAuthProvider.fromConfig (Some logger) authConfig

ServerApp.empty
|> ServerApp.withAuth authProvider
|> ServerApp.run
```

Configuration via environment variables (read by the provider at startup):
- `TOOLUP_OIDC_ISSUER` — required.
- `TOOLUP_OIDC_AUDIENCE` — required.
- `TOOLUP_OIDC_CLOCK_SKEW_SECONDS` — optional; default 60.
- `TOOLUP_OIDC_PREFLIGHT_TIMEOUT_MS` — optional; the reachability-probe deadline in milliseconds (default 5000). Raise it for a cold-start-slow tier whose first outbound HTTPS call exceeds 5s, instead of disabling the probe entirely. Range-guarded — a non-numeric / non-positive / absurd value (> 300000) is rejected at preflight rather than silently defaulted. The probe-timeout error message names this var as the lever.
- `TOOLUP_OIDC_USER_ID_CLAIM` / `TOOLUP_OIDC_TENANT_ID_CLAIM` — optional; see [Claim mapping](#claim-mapping-mapping-a-non-sub-identity) below.

`OidcAuthValidator` `IConfigValidator` probes `.well-known/openid-configuration` at preflight; refuses startup if unreachable. `ServerConfig.SkipPreflight = true` bypasses.

Pair with `ToolUp.AuthProviders.Oidc.Client` for the browser-side sign-in flow.

#### Claim mapping (mapping a non-`sub` identity)

By default the provider maps the OIDC `sub` claim onto `AuthenticatedUser.UserId` and leaves `TenantId` unpopulated. That is correct for most issuers and wrong for a family of them: some IdPs mint a **pairwise pseudonymous** `sub` — a different value per relying party, so it changes when the application is re-registered — and publish a stable identifier under a different claim name instead. Microsoft Entra is the canonical example (`oid` is tenant-wide stable, `sub` is per-app-registration), but the shape is not Entra-specific.

`AuthConfig.ClaimMapping` names the claims to project, so the generic provider covers the whole family rather than needing one decorator per IdP:

```fsharp
let authConfig: AuthConfig = {
    Issuer = Some oidcIssuerUrl
    Audience = Some audience
    KeySource = JwksDiscovery oidcIssuerUrl
    TokenLocation = BearerHeader
    ClockSkewSeconds = None
    AcceptedAlgorithms = None
    PreferOidWhenPresent = None
    ClaimMapping =
        Some {
            ClaimMapping.none with
                UserIdClaim = Some "oid"    // -> AuthenticatedUser.UserId
                TenantIdClaim = Some "tid"  // -> AuthenticatedUser.TenantId
        }
}
```

Or, for an env-composed deployment (`AuthProvider.fromEnv`):

```bash
TOOLUP_OIDC_USER_ID_CLAIM=oid
TOOLUP_OIDC_TENANT_ID_CLAIM=tid
```

Either field may be set alone. `ClaimMapping = None` (the default, and what both variables unset produce) leaves the provider's behaviour byte-for-byte unchanged — the payload is not even re-read.

**Three properties are worth knowing before you turn it on.**

*It is applied after validation, and cannot weaken it.* The projection runs only once the token's signature has verified against the resolved JWKS key and `iss` / `aud` / `exp` / `nbf` have all passed. It re-reads the payload segment that was just accepted, so it reads already-trusted bytes; it is not a second validation path, and every code path either returns the validated identity or an error. Mapped values still go through the same `IdentitySanitiser` guard `sub` does — a mapped claim becomes a storage-scope container name exactly as `sub` does, and is held to the identical rule.

**Team Management as a way in.** With `ClaimMapping.AdmitTeamMembers` (`TOOLUP_OIDC_ADMIT_TEAM_MEMBERS=true`), a team membership or a live pending invite to the token's email meets the member rule as well as `RequiredRoles`, so adding someone in Team Management is enough for them to sign in. It requires a non-empty `AllowedTenants`. Off by default: without it a person added in Team Management still needs a role from the directory.

*It is fail-closed.* If a named claim is absent from a validated token, is not a JSON string, is empty, or is refused by the sanitiser, **the request is rejected** — it does not fall back to `sub`. Naming a claim asserts that your IdP mints it; a silent fallback would hand the deployment a *different* identity for the same human at the exact moment the IdP's configuration drifted, and would do it invisibly. The rejection names the claim and the reason, so a mapping that stops being satisfiable is a diagnosable authentication failure rather than a mysterious wave of new users. Verify the claim is present in a real token from your issuer before enabling this in production.

*Turning it on renames every existing identity.* `UserId` is the key for RBAC entries, `TOOLUP_INITIAL_PLATFORM_ADMIN` matching, audit records, and (through the storage-scope resolver) the container every scoped read and write lands in. A deployment that switches from `sub` to `oid` will see previously-known users as new ones, with no data. Plan it as an identity migration, not a config tweak. The `oidc-claim-mapping-advisory` config validator announces an active mapping in the startup preflight summary for this reason — it is a `Warning`, never a refusal; the configuration is supported.

**Relationship to `PreferOidWhenPresent`.** That flag is a single-IdP convenience with *fallback* semantics: it prefers `oid` and falls back to `sub` when absent, and `AuthProvider.fromEnv` auto-enables it for `login.microsoftonline.com` / `ciamlogin.com` issuers. `ClaimMapping` is the generic form and is fail-closed. When both are set, `ClaimMapping.UserIdClaim` wins — it is the explicit operator instruction and the stricter of the two. They resolve identically for a token that carries `oid`, and differ only for one that does not.

**Role and group claims (Phase 987).** `ClaimMapping.RolesClaim` / `GroupsClaim` (`TOOLUP_OIDC_ROLES_CLAIM` / `TOOLUP_OIDC_GROUPS_CLAIM`; `ClaimMapping.directoryRoles` names the conventional `roles` and `groups`) project the IdP's role and group claims onto `AuthenticatedUser.DirectoryRoles`, renaming group ids through `GroupAliases`. **Directory roles gate pages only (Phase 993):** a mapped role reaches `AuthenticatedUser.Roles` — what `[<RequiresRole>]` reads — only when `ClaimMapping.ApiRoleGrants` (`TOOLUP_OIDC_API_ROLE_GRANTS`) names it, matched after aliasing; the allow-list is empty by default, and a malformed entry or `PlatformAdmin` refuses startup. `AllowedTenants` and `RequiredRoles` form an optional admission gate. **Phase 996:** `PublicationReaders` names directory roles that admit a principal the member rule (`RequiredRoles`) refuses as a *publication reader*. A publication reader is never an app user: it reads only the `Publication` pages naming one of its roles, and every `/api` route refuses it (Phase 1002: routes open to anonymous callers included). It resolves to its own subject whatever the deployment's Surfaces, and holds no scope of its own ([migration](../migrations/1002-publication-reader-subject.md)). Setting `PublicationReaders` without `RequiredRoles` refuses startup ([migration](../migrations/996-publication-audience.md)). The roles reach `AccessContext.TokenRoles`, which audience-gated pages read — module RBAC stays SDK-owned. Malformed role claims and a group overage reject the token rather than reading as "no roles". The worked example, including interactive sign-in for server-rendered pages, is [Gated SSR — identity-provider groups](../platform/gated-ssr.md#readers-governed-by-the-identity-providers-groups).

#### Wiring `IMetricsSink`

When the deployment registers a real `IMetricsSink` (default-shipped Prometheus sink under `MetricsEndpoint = FeatureMode.Enabled`, or the `OtelMetricsSink` companion), construct the auth provider via the metered overloads so the auth pipeline emits `toolup.auth.validate.*` counters tagged `provider=oidc` alongside the SDK's other observability metrics:

```fsharp
open ToolUp.Platform.Metrics
open ToolUp.AuthProviders

// Resolve the sink from the SDK's DI container after `compose` registers it.
let metrics: IMetricsSink option =
    serviceProvider.GetService<IMetricsSink>() |> Option.ofObj

// Production shorthand:
let auth = OidcAuthProvider.fromConfigMetered (Some logger) metrics authConfig

// Or, for the env-driven dispatcher:
let authFromEnv =
    AuthProvider.fromEnvMetered
        logger
        metrics
        ToolUp.AuthProviders.OidcAuthProvider.fromConfigMetered

ServerApp.empty
|> ServerApp.withAuth auth
|> ServerApp.run
```

The non-metered constructors (`fromConfig` / `fromConfigWith` / `AuthProvider.fromEnv`) remain unchanged and elide emission. Each provider instance binds its own sink in its closure — there is no module-level mutable state. See [the auth-metrics DI migration doc](../migrations/9e-A-auth-metrics-di.md) for the full migration shape (Entra mirrors this pattern via `createMetered` / `fromEnvMetered`).

#### Supported JWS algorithms

The provider's signature-verification step dispatches on the JWT header's `alg` field. The deployment-trusted set is controlled by `AuthConfig.AcceptedAlgorithms` — `None` resolves to `[ RS256 ]` (the historical default; every existing consumer is byte-for-byte unchanged). Operators opt in to additional algorithms explicitly:

```fsharp
let authConfig: AuthConfig = {
    Issuer = Some oidcIssuerUrl
    Audience = Some audience
    KeySource = JwksDiscovery oidcIssuerUrl
    TokenLocation = BearerHeader
    ClockSkewSeconds = None
    AcceptedAlgorithms = Some [ RS256; ES256 ]   // ← e.g. Cognito-shape interop
    PreferOidWhenPresent = None
    ClaimMapping = None
}
```

| `alg` | Crypto | JWK shape | Typical issuers |
|---|---|---|---|
| `RS256` | RSA + SHA-256 + PKCS#1 v1.5 | `{ "kty": "RSA", "n": "...", "e": "AQAB" }` | OIDC ecosystem default — Entra / Azure AD / Auth0 / Okta / Keycloak / Google / Clerk |
| `RS384` | RSA + SHA-384 + PKCS#1 v1.5 | Same as RS256 (key shape is hash-agnostic) | Hardened RSA deployments wanting a stronger hash |
| `RS512` | RSA + SHA-512 + PKCS#1 v1.5 | Same as RS256 | Rarely issued in practice; supported for completeness |
| `ES256` | ECDSA over P-256 + SHA-256 (IEEE-P1363 signature transport, not DER) | `{ "kty": "EC", "crv": "P-256", "x": "...", "y": "..." }` | AWS Cognito (some configurations), Firebase Auth federated paths, dynamic-client OIDC flows |
| `PS256` | RSA + SHA-256 + PSS padding | Same RSA key shape as RS256 (PSS is a signature-side choice) | Sites that ban PKCS#1 v1.5 by policy |

Rejected by design:

- `HS256` (and other symmetric MAC variants) — OIDC's trust model forbids sharing symmetric secrets with browser-side parties. Use `StaticJwtAuthProvider` for in-house HS256 issuance instead.
- `EdDSA` / `Ed25519` — deferred until customer demand surfaces.

An inbound token whose `alg` is not in the configured `AcceptedAlgorithms` is rejected with `UnsupportedAlgorithm "<name>"` even if its signature would verify against the JWKS — the trust set is operator-owned, not auto-widened by the SDK. See [`docs/migrations/3-A-oidc-algorithm-whitelist.md`](../migrations/3-A-oidc-algorithm-whitelist.md) for the security rationale + the per-IdP opt-in matrix.

#### Key revocation: what the window actually is

**By default, a signing key the issuer has revoked keeps validating tokens on a
given instance for up to 10 minutes while the issuer is reachable — and for as
long as JWKS fetches keep failing.** The second half is the one that surprises
people: once a refresh is failing, the provider prefers serving the
last-known-good key set over failing every sign-in, so the window is bounded by
provider *availability*, not by the TTL.

That is a deliberate availability-over-revocation default, and it matches how
mainstream OIDC libraries behave: an issuer blip should not take your
application down. It is the wrong default if your threat model includes signing-
key compromise. Three levers change it, all on `OidcHardening` and all off by
default (GP 11) — a deployment that keeps `OidcHardening.defaults` is
byte-for-byte the pre-Phase-463 provider:

| Lever | What it bounds | Cost |
|---|---|---|
| `JwksCacheTtl = Some ts` | The ordinary window, while the issuer is healthy. `Some TimeSpan.Zero` disables the JWKS cache outright — every validation re-fetches, and nothing is served from cache, stale fallback included. | One JWKS round-trip per validated request at zero; proportionally fewer as the TTL rises. |
| `FailClosedOnStaleJwks = true` | The **outage** window. A failing refresh surfaces the error instead of serving keys that may have been revoked since the last success. | Sign-in fails while your IdP is unreachable. This is the trade, stated plainly. |
| `JwksEvictionSignal = Some …` | The window **across instances**. A fetch failure on one instance publishes a `CustomNotification`; subscribed siblings evict their own entry for that URL. | One notification per failed fetch. Needs a distributed `INotificationChannel` companion — the in-process default reaches only the publishing process. |

Without the third lever the fleet-wide window is not "the TTL" — it is the TTL
measured independently per instance, with no instance able to observe another's
trouble. Wiring it is two steps, because the OIDC provider is a props-injected
companion the SDK composition root does not reference, so nothing in the SDK can
subscribe on its behalf:

```fsharp
open ToolUp.AuthProviders
open ToolUp.AuthProviders.OidcJwksCacheTypes

// A stable identity for THIS instance. Machine name is the container / pod
// name under every orchestrator the SDK targets; the pid disambiguates
// several instances colocated on one host.
let instanceId =
    sprintf "%s/%d" System.Environment.MachineName System.Environment.ProcessId

let provider =
    OidcAuthProvider.fromConfigHardened
        (Some logger)
        { OidcAuthProvider.OidcHardening.defaults with
            JwksCacheTtl = Some(System.TimeSpan.FromMinutes 2.0)
            FailClosedOnStaleJwks = true
            JwksEvictionSignal = Some { Channel = channel; OriginReplicaId = instanceId } }
        authConfig

// The receiving half — same channel, same id, once at compose time.
// `OidcJwksCache` is nested inside the `OidcAuthProvider` module.
OidcAuthProvider.OidcJwksCache.subscribeToEvictions channel instanceId (Some logger)
|> Async.RunSynchronously
|> ignore
```

`OidcAuthProvider.OidcJwksCache.evictUrl jwksUrl` is the manual lever for an operator who has
just revoked a key and does not want to wait out the TTL on the instance they
are looking at.

**What none of this bounds: per-token revocation.** This provider does not
perform token introspection (RFC 7662) — revocation is observed only through the
key set. A token whose individual grant was revoked, while its signing key
remains published, keeps validating until its `exp`, regardless of every setting
above. Keep access-token lifetimes short; that is the control that applies here.

### `ToolUp.AuthProviders.Oidc.Client` (browser sign-in)

Browser-side counterpart to the OIDC server provider. Implements OAuth 2.0 Authorization Code + PKCE.

Setup:

The companion exports a **handler** the consumer registers; there is no `register` side effect to call, and the OIDC config rides `AuthUIMode` rather than a separate provider value.

```fsharp
open ToolUp.AuthProviders.Oidc

let oidcConfig =
    OidcUIConfig.defaults
        "https://your-issuer.example.com"
        "your-client-id"
        "https://your-app.example.com/callback"
    // Scopes default to [ "openid"; "profile"; "email" ].

Client.run
    { ClientConfig.defaults with
        AppName = "MyApp"
        Auth.AuthUI = OidcAuthUI oidcConfig
        Composition.Handlers = {
            ClientHandlerRegistry.empty with
                AuthUIHandlers = [ OidcRegister.handler ]
                SignOutHandler = Some(OidcRegister.signOutHandler oidcConfig)
        } }
    modules
```

#### Provider presets

`OidcPresets` returns a fully-formed `OidcAppConfig` per known identity provider, so the per-provider knobs a consumer would otherwise hand-roll (and get wrong once) live as code. Each preset's descriptive metadata is derived from its `PresetKind` — `PresetKind.label` / `.issuerForm` / `.autoAddedScopes` / `.notes` / `.expectsDecodableAccessToken` / `.defaultBearerToken` / `.opaqueAccessTokenIsUnfixable` — and the `OidcCoherenceValidator` renders it at preflight.

| Preset | Inputs | What the preset encodes |
|---|---|---|
| `OidcPresets.generic` | `issuer + clientId + redirectUri` | No provider quirks. Spec-minimum scopes (`openid profile email`); `ValidateIdToken = Some true` (no provider knowledge to judge the boundary by, so the safer default). For Okta, Keycloak, custom OIDC. |
| `OidcPresets.entraWorkforce` | `tenantId + clientId + redirectUri` | Workforce v2.0 issuer; the load-bearing `api://{clientId}/access_as_user` scope; `offline_access`. |
| `OidcPresets.entraExternalId` | `tenantSubdomain + clientId + redirectUri` | CIAM `*.ciamlogin.com` v2.0 issuer; `offline_access`; `ValidateIdToken = Some true`. Pipe through `OidcPresets.withEntraSignUpUserFlow` for the dual-button sign-up affordance — see [Secondary flow](#secondary-flow--the-sign-up-affordance). |
| `OidcPresets.entraExternalIdWithDomain` | `tenantSubdomain + customDomain + clientId + redirectUri` | As above, with a custom CIAM domain replacing the `*.ciamlogin.com` host. |
| `OidcPresets.auth0` | `domain + clientId + redirectUri` | Tenant URL **with** trailing slash (Auth0's `iss` claim shape); `offline_access`. Tokens stay opaque unless an `audience` extra parameter is passed. |
| `OidcPresets.google` | `clientId + redirectUri` | Fixed issuer `https://accounts.google.com` — no tenant parameter. Spec-minimum scopes; `ValidateIdToken = Some true`. Refresh tokens ride the `access_type=offline` **authorize parameter**, not an `offline_access` scope. Access tokens are always opaque, so the preset defaults `BearerToken` to `IdTokenBearer` — see [Bearer-token strategy](#bearer-token-strategy). |

##### Worked example — Google sign-in

Google needs no tenant, region, or custom-domain input, so the preset takes only the two values the app registration gives you:

```fsharp
open ToolUp.AuthProviders.Oidc
open ToolUp.AuthProviders.Oidc.OidcAppConfig

// One declaration; both sides project from it.
let googleCfg: OidcAppConfig =
    OidcPresets.google
        "1234567890-abcdefg.apps.googleusercontent.com"   // OAuth 2.0 Client ID
        "https://app.example.com/auth/callback"           // an Authorised redirect URI

Client.run
    { ClientConfig.defaults with
        AppName = "MyApp"
        Auth.AuthUI = OidcAuthUI(OidcAppConfig.toClientConfig googleCfg)
        Composition.Handlers = {
            ClientHandlerRegistry.empty with
                AuthUIHandlers = [ OidcRegister.handler ]
        } }
    modules
```

Server side, bind the issuer and audience from the same value rather than restating them:

```fsharp
open ToolUp.AuthProviders

let authConfig: AuthConfig = {
    Issuer = Some googleCfg.Issuer          // https://accounts.google.com
    Audience = Some googleCfg.Audience      // the OAuth client id
    KeySource = JwksDiscovery googleCfg.Issuer
    TokenLocation = BearerHeader
    ClockSkewSeconds = None
    AcceptedAlgorithms = None               // RS256 — what Google signs with
    PreferOidWhenPresent = None
    ClaimMapping = None
}

ServerApp.empty
|> ServerApp.withAuth (OidcAuthProvider.fromConfig (Some logger) authConfig)
|> ServerApp.withConfigValidator (
    OidcCoherenceValidator.OidcCoherenceValidator(googleCfg) :> ConfigValidation.IConfigValidator)
|> ServerApp.run
```

**Refresh tokens are an authorize-parameter concern.** Google ignores `offline_access`, which is why the preset does not request it. Ask for offline access explicitly, via the extras channel:

```fsharp
// `prompt=consent` matters as much as `access_type=offline`: Google issues a
// refresh token only on a user's FIRST consent for a given client, so a
// re-authorising user silently gets none without a consent re-prompt.
OidcClient.beginSignInWithExtras
    (OidcAppConfig.toClientConfig googleCfg)
    [ "access_type", "offline"; "prompt", "consent" ]
```

The same channel carries `hd` for Workspace-domain restriction (`[ "hd", "example.com" ]`) — treat it as a hint that shapes the account chooser, and verify the `hd` claim server-side rather than trusting the parameter.

**Google access tokens are always opaque, and the preset handles it.** Unlike Auth0 — where a dashboard-configured API audience flips the access token to a decodable JWT — Google has no such knob, so `PresetKind.expectsDecodableAccessToken Google` is `false` and no deployment-side action changes that. The preset therefore selects the **`id_token`** as the session's bearer (`PresetKind.defaultBearerToken Google` is `IdTokenBearer`), which is why the `authConfig` above works unchanged: an id_token is an ordinary RS256 JWT signed by the same JWKS key set, with `aud` = the client id, which is exactly what `Audience = Some googleCfg.Audience` binds against. See [Bearer-token strategy](#bearer-token-strategy) for the mechanism and for the deployments that need to state it by hand.

Keep `ValidateIdToken = Some true` (the preset's default) so a tampered id_token is caught at the callback as well as at the server — under this strategy the id_token *is* the session credential, which makes the client-side check worth more here than anywhere else.

The whole loop, end to end:
1. Redirect to `{Issuer}/authorize` with PKCE challenge (plus `access_type=offline` + `prompt=consent` if you want a refresh token).
2. User authenticates at the issuer.
3. Issuer redirects back to `{RedirectUri}` with auth code.
4. Client exchanges code for tokens (with PKCE verifier). The response carries an **opaque** `access_token` and a signed `id_token`.
5. The declared bearer strategy picks the `id_token`; it persists in `localStorage` and is sent on every API request.
6. `OidcAuthProvider` validates it against Google's JWKS — `iss` = `https://accounts.google.com`, `aud` = the client id — and the request is authenticated.
7. `classifyStoredToken` reports `FreshJwt` on a later cold start (not `OpaqueToken`, as it would for the access token), so a stale session is recovered by refresh rather than by a forced re-sign-in.
8. The pre-expiry timer reads `exp` off the id_token and refreshes at `exp − 60s`; the token endpoint reissues an id_token on the `refresh_token` grant, and that reissued token becomes the new bearer.

Token refresh in general: the client reads `exp` from whichever token is the bearer and calls `{Issuer}/token` with the refresh token shortly before it expires. No manual intervention.

#### Bearer-token strategy

Most identity providers issue a JWT access token, and the SDK sends it as the HTTP `Authorization: Bearer` credential. Some do not: their access tokens are **opaque** — random strings carrying no claims — so a deployment signs in successfully and then 401s on every API call, because `OidcAuthProvider`'s bearer path validates a JWT against the issuer's JWKS and an opaque string has nothing to validate.

`BearerTokenKind` lets a deployment declare which of the two tokens the session stores and sends:

| Value | Meaning |
|---|---|
| `AccessTokenBearer` | Send the `access_token`. The OAuth-conventional choice and the SDK default. |
| `IdTokenBearer` | Send the `id_token`. An id_token is a JWT by OIDC mandate, signed by the same key set, with `iss` = the issuer and `aud` = the client id — so the **unchanged** server-side provider validates it end to end. |

Declare it on `OidcAppConfig`:

```fsharp
let cfg = {
    OidcAppConfig.create issuer clientId redirectUri with
        BearerToken = Some IdTokenBearer
}
```

`None` — the default on every config, preset or hand-built — resolves through `OidcAppConfig.resolveBearerToken`: the consumer's explicit choice if there is one, else the preset's own default, else `AccessTokenBearer`. A deployment that says nothing therefore behaves exactly as it did before this option existed.

**Which presets default to which, and why the rule is not the obvious one.** Three presets report `expectsDecodableAccessToken = false`, and only one of them defaults to the id_token — because they say `false` for three different reasons:

- **`Generic`** — the SDK has no provider knowledge, so it cannot *claim* the access token is decodable. It may well be a perfectly good JWT. Defaulting these deployments to the id_token would change working behaviour on an absence of information.
- **`Auth0`** — opaque *by default*, and fixable by configuration: set an API audience in the Auth0 dashboard, pass it as the `audience` extra parameter, and the access token becomes a decodable JWT addressed to that API. The remedy belongs to the deployment.
- **`Google`** — opaque *always*, with **no knob that changes it**. The access-token strategy cannot be made to work by any deployment-side action, which is what makes an SDK-chosen default correct here and presumptuous in the other two cases.

`PresetKind.defaultBearerToken` encodes that distinction, and `PresetKind.opaqueAccessTokenIsUnfixable` is the predicate behind it. Reach for `Some IdTokenBearer` yourself when your IdP has opaque access tokens and no preset covers it.

**Audience must be the client id under this strategy.** An id_token's `aud` claim is always the client id — the OIDC spec says so — while `OidcAppConfig.Audience` is what the server-side validator binds against. A config that sets `Audience` to something else (an Auth0 API identifier, a separately-presented workforce API audience) *and* selects the id_token bearer authenticates nobody: the coherence validator refuses startup with a rule-14 **Error** rather than letting the deployment discover it at the first API call. Conversely, leaving a `Google` config on the access-token strategy raises a rule-15 **Warning** — a Warning rather than an Error, because an explicit `Some AccessTokenBearer` is legitimate for a deployment that validates the opaque token by some other means.

**What follows for free, and what does not.** The token store holds exactly one bearer slot, so everything reading it agrees with the strategy by construction rather than by a rule anyone maintains — `classifyStoredToken` reports `FreshJwt` where it used to report `OpaqueToken`, and the pre-expiry timer keys off the id_token's own `exp` instead of falling back to a fixed cadence. What does *not* come free is refresh: under `IdTokenBearer` the token endpoint must reissue an `id_token` on the `refresh_token` grant (issuers do when the `openid` scope is in play). If one does not, the refresh **fails loudly** with a typed `TokenExchangeFailed` and the session drops to the sign-in screen. It deliberately does not fall back to the access token — that would silently swap the session's bearer to a token class the server cannot validate, which is the failure this whole mechanism exists to remove.

Not implemented, deliberately: **RFC 7662 token introspection**. Google does not implement it, and its `tokeninfo` endpoint is a Google-ism rather than a standard, so it belongs in preset notes and not in the substrate. Introspection can be cut as its own seam if a real IdP demands it.

#### Secondary flow — the "Sign up" affordance

Some identity providers host more than one journey behind the same app registration: an Entra External ID tenant with a separate sign-up user flow, a Google deployment that wants an explicit re-consent path, a Keycloak realm with a required action. The sign-in screen expresses that as a **second button** beside "Sign in".

It is one sign-in, not two. Both buttons run the same Authorization Code + PKCE flow with the same client id, the same redirect URI, the same freshly-minted `state` / `nonce` / PKCE challenge, and land on the same callback and the same token path. They differ in exactly one thing: the extra parameters appended to the authorize request, which is what the provider routes the second journey on.

Declare it on `OidcAppConfig`:

```fsharp
let cfg =
    OidcPresets.entraExternalId "<tenant-subdomain>" "<client-id>" "<redirect-uri>"
    |> OidcPresets.withEntraSignUpUserFlow "<sign-up-user-flow-policy-id>"
```

`withEntraSignUpUserFlow` is a thin binding over the vendor-neutral `withSecondaryFlow label extras`, which is what the slot actually is:

| Field | Meaning |
|---|---|
| `Label` | The button's text — `"Sign up"` for the Entra binding. |
| `ExtraAuthorizeParams` | Query parameters appended to the authorize request **for this button only**. `[ "p", policyId ]` for an Entra user flow. |

So a Google deployment offering explicit re-consent — Google issues a refresh token only on a user's first consent unless consent is re-prompted — needs no Google-specific SDK surface:

```fsharp
let cfg =
    OidcPresets.google "<client-id>" "<redirect-uri>"
    |> OidcPresets.withSecondaryFlow "Re-consent" [ "prompt", "consent" ]
```

**No preset supplies one.** Which journeys a deployment offers its users is a product decision, not a provider quirk, so every preset returns `SecondaryFlow = None` and a config that declares nothing renders exactly the single-button screen it rendered before (GP 11).

**The keys must be provider-specific.** The client emits `response_type`, `client_id`, `redirect_uri`, `scope`, `state`, `nonce`, `code_challenge` and `code_challenge_method` itself; extras are *appended*, never merged, so repeating one of those emits it twice and an issuer's handling of a duplicate is undefined — for `redirect_uri` or `code_challenge` that is the callback's security. The coherence validator's **rule 16** refuses such a config at preflight (Error), and warns on a flow that is declared but inert: a blank label, or no extra parameters at all (two buttons issuing one request).

**This replaced the dual-button shell of the client-side Entra External ID companion, which is removed as of 0.23.0.** That companion existed partly because the generic shell had no sign-up affordance; the authorize request its "Sign up" button issued (`p=<policyId>` alongside the full OAuth / PKCE set) is the request the preset path issues now, parameter for parameter, and the SDK test pack asserts the exact set. See [the removal migration](../migrations/0.23.0-entra-external-id-removal.md), the earlier [deprecation note](../migrations/0.4.0-entra-external-id-deprecation.md) and [the secondary-flow migration](../migrations/748-oidc-secondary-flow.md).

#### Automatic pre-expiry token refresh

A signed-in shell renews its own bearer. `OidcAuthUI.OidcShell` arms a single browser timer at sign-in (and on mount over a restored session), refreshes at `exp − 60 s`, re-arms against the new expiry, and cancels on unmount. **It is on by default and there is nothing to wire** — a shell that let its bearer lapse and then failed the next API call is the worse default, and long-lived sessions are now the norm with offline / PWA support and co-editing.

The expiry is read from the **bearer the session is actually sending** — the `id_token`'s `exp` under `IdTokenBearer`, the access token's under `AccessTokenBearer` — so the [bearer strategy](#bearer-token-strategy) and the timer agree by construction rather than by a rule anyone has to keep. A bearer whose `exp` cannot be read at all (an opaque access token, an encrypted-payload JWT) falls back to a fixed 300 s cadence.

**Three behaviours worth knowing, because each covers a way a session used to die quietly:**

| Situation | What happens |
|---|---|
| A background tab wakes past its margin | Browsers throttle timers in background tabs, so the armed timer has not fired and the bearer has already expired. The shell listens for `visibilitychange` (and `online`) and refreshes immediately when the session is inside its margin. A wake that is *not* inside the margin deliberately leaves the armed timer alone rather than re-arming it — a re-arm on every tab-focus would push an opaque-token refresh out indefinitely. |
| The browser is offline when the timer fires | **No request is made.** A refresh with no link cannot succeed, and the failure it produces is indistinguishable from an issuer refusing the grant. The timer re-checks in 30 s, and a reconnect (`online`) triggers an immediate check. |
| A refresh fails | A **transport** failure (`NetworkError`) is a retry — the grant is intact and the session survives an outage of any length. Any other failure means the issuer answered and refused (a revoked or rotated-away refresh token), and the shell drops to the sign-in screen with no half-authenticated state. |

Everything above is policy, and all of it is adjustable on `OidcAppConfig.RefreshPolicy` — `None` (the default on every preset and on `OidcAppConfig.create`) reproduces the behaviour described, byte for byte (GP 11):

```fsharp
// A slow or rate-limited token endpoint: start the refresh earlier.
let entraCfg =
    OidcPresets.entraExternalId "<tenant-subdomain>" "<client-id>" "<redirect-uri>"
    |> OidcPresets.withRefreshMargin 120.0

// An opaque-token provider with a short token lifetime: the fallback
// cadence is the only lifetime the client can know about.
let googleCfg =
    OidcPresets.google "<client-id>" "<redirect-uri>"
    |> OidcPresets.withRefreshFallback 600.0

// A host app that renews the bearer itself.
let manualCfg =
    OidcPresets.generic "<issuer>" "<client-id>" "<redirect-uri>"
    |> OidcPresets.withoutAutoRefresh
```

| Knob | Default | What it is for |
|---|---|---|
| `Enabled` | on | The deliberate opt-out, for a deployment renewing the bearer by some other means. |
| `SafetyMarginSeconds` | `60.0` | Seconds ahead of `exp`. The refresh has to *complete* before `exp`, not merely start. |
| `FallbackSeconds` | `300.0` | Cadence when the bearer carries no readable `exp`. The knob that matters for opaque-token providers. |
| `RefreshOnWake` | on | The `visibilitychange` / `online` catch-up. Turn it off only for a token endpoint that cannot absorb a check per tab-focus; the armed timer still fires, late. |

`OidcPresets.withRefreshPolicy` sets all four at once; build the record from `OidcRefreshPolicy.none ()` and a record update so a future knob does not break the call. A non-positive or non-finite number is rejected in favour of the default rather than honoured — a `nan` margin would arm a timer that never fires, which is the failure this exists to prevent.

**A consumer driving renewal manually** calls `OidcClient.refreshAccessToken cfg` directly; that entry point is unchanged and is what the timer itself calls. See [the refresh-policy migration](../migrations/755-oidc-refresh-policy.md).

#### Client-side `id_token` validation (opt-in)

By default, the callback handler binds the returned `id_token` to *this* sign-in attempt via nonce validation (mandatory; on by default since Cluster B1), then trusts the id_token's signature / `iss` / `aud` / `exp` until the server validates them on the next protected request. Opt in to immediate client-side validation by setting `OidcUIConfig.ValidateIdToken = Some true`:

```fsharp
let oidcConfig = {
    OidcUIConfig.defaults issuer clientId redirectUri with
        ValidateIdToken = Some true
}
```

With this enabled, after the nonce check the callback handler:
1. Fetches the issuer's JWKS via OIDC discovery (`{Issuer}/.well-known/openid-configuration` → `jwks_uri`). Cached in `sessionStorage` with a 10-minute TTL — short enough to follow a key rotation, long enough that a multi-page session doesn't refetch on every navigation. Mirrors the server-side cache TTL.
2. Verifies the RS256 signature against the JWK matching the JWT header's `kid` via WebCrypto (`crypto.subtle.verify`). Pure browser-native; no npm deps.
3. Validates `iss` equals `OidcUIConfig.Issuer`, `aud` contains `OidcUIConfig.ClientId`, and `exp` is in the future (60s clock-skew tolerance — mirrors the server-side default).
4. On any failure: clears local state and returns a typed `AuthError` (`MalformedIdToken` / `IdTokenSignatureInvalid` / `IdTokenIssuerInvalid` / `IdTokenAudienceInvalid` / `IdTokenExpired`).

The pipeline is defence-in-depth — the server's `OidcAuthProvider.ValidateRequest` is the authoritative gate, but failing fast at the callback shortens the time between "issuer issued a bad token" and "user sees a clear error." `ValidateIdToken` defaults to `None` (off) in the 0.3.x line; the default flips to `true` in a coordinated minor bump once consumers have adopted. Algorithm dispatch currently supports RS256 only (the universal OIDC default); wider algorithm support (ES256 / RS384 / RS512 / PS256) lands as an additive follow-on alongside the server-side algorithm-list expansion.

See [migration: 3b-A-oidc-id-token-validation](../migrations/3b-A-oidc-id-token-validation.md) for the consumer-side rollout.

### Entra External ID (Microsoft's customer-facing CIAM tier)

Entra External ID is served by the **generic OIDC pair plus a preset** — `ToolUp.AuthProviders.Oidc` on the server, `ToolUp.AuthProviders.Oidc.Client` on the browser, and `OidcPresets.entraExternalId` (or `entraExternalIdWithDomain` for a custom CIAM host) supplying the External-ID-specific knowledge that is easy to get wrong with raw config:

1. **Issuer URL construction.** `https://<tenantSubdomain>.ciamlogin.com/<tenantSubdomain>/v2.0`, or `https://<customDomain>/<tenantSubdomain>/v2.0` with a custom domain. Always v2.0 — the v1.0 endpoint exists but rejects the bound audience format current app registrations use, and the resulting `InvalidAudience` is hard to diagnose from logs.
2. **Scopes.** `offline_access` is in the preset's default set (the generic OIDC defaults omit it; External ID requires it for refresh-token issuance).
3. **`ValidateIdToken = Some true`.** Client-side id_token validation (signature + `iss` + `aud` + `exp` via WebCrypto) runs on every callback. The generic `OidcUIConfig.defaults` leaves this `None`; a customer-facing CIAM surface is where defence-in-depth at the boundary is worth the WebCrypto verify per sign-in.

```fsharp
// Default CIAM host — `<tenant>.ciamlogin.com`.
let entraCfg =
    OidcPresets.entraExternalId
        "<tenant-subdomain>"
        "<client-id>"
        "https://app.example.com/auth/callback"

// A tenant configured with a custom CIAM domain: the host is replaced,
// the tenant subdomain stays in the path segment.
let entraCustomDomainCfg =
    OidcPresets.entraExternalIdWithDomain
        "<tenant-subdomain>"
        "login.mybrand.com"
        "<client-id>"
        "https://app.example.com/auth/callback"
```

Two further pieces of External-ID behaviour are configured on top of the preset rather than baked into it, because neither is a provider property:

- **`oid` -> `UserId` / `tid` -> `TenantId` claim mapping.** External ID's `oid` is constant per user per tenant where `sub` varies per app registration, so most deployments want it. Set `AuthConfig.ClaimMapping = Some { ClaimMapping.none with UserIdClaim = Some "oid"; TenantIdClaim = Some "tid" }` on the server provider — see [Claim mapping](#claim-mapping-mapping-a-non-sub-identity), and note it is **fail-closed**: a validated token that does not carry the named claim is rejected rather than silently resolving a different identity.
- **The sign-up user flow.** `OidcPresets.withEntraSignUpUserFlow "<policyId>"` adds the "Sign up" button beside "Sign in" and routes it through that policy — see [Secondary flow](#secondary-flow--the-sign-up-affordance).

> **Removed in 0.23.0 — the `ToolUp.AuthProviders.EntraExternalId` and `ToolUp.AuthProviders.EntraExternalId.Client` companions.** Both were soft-deprecated at 0.4.0 in favour of the preset path above, and the two capabilities that kept them alive — the claim remapping and the dual-button sign-up affordance — are now substrate. The migration is mechanical and needs no Entra-side configuration change: [`docs/migrations/0.23.0-entra-external-id-removal.md`](../migrations/0.23.0-entra-external-id-removal.md). One capability did **not** move: routing the *primary* "Sign in" button through its own user-flow policy (the old `SignInPolicyId`) has no generic equivalent, because the secondary-flow slot is by definition a second journey and the primary flow carries no extras. A deployment that relies on it needs a `CustomAuthUI` wrapper of its own.

#### Entra portal setup

Unchanged by the companion removal — the preset path runs against the same tenant and app registration.

1. **Create an External ID tenant.** Entra portal -> External Identities -> Create external tenant. Note the tenant name (the short form, not the GUID).
2. **Register the app.** External Identities -> Applications -> New registration. Single-page application; redirect URI matches the `RedirectUri` you wire client-side.
3. **Enable ID + access tokens** in the app registration's Authentication blade.
4. **User-flow policies.** Identity providers -> User flows -> create separate sign-up and sign-in flows if you want them split. Note the sign-up policy id — it is what `OidcPresets.withEntraSignUpUserFlow` takes. (A policy for the *primary* sign-in button has no preset-path equivalent; see the removal note above.)
5. **Federated identity providers** (optional) — Identity providers -> add Google / Apple / Facebook / Microsoft consumer accounts. The federated provider's identifier surfaces as the `idp` claim on issued tokens.
6. **API permissions.** Application -> API permissions -> add at least `openid` / `profile` / `email` / `offline_access` (Microsoft Graph delegated).
7. **Claim mapping.** Under the user-flow blade, ensure `oid`, `tid` and `email` are emitted on the issued tokens (External ID emits these by default) — `AuthConfig.ClaimMapping` is fail-closed, so a token missing a claim it names is rejected. `idp` is emitted alongside them for a deployment that reads it from the bearer token in its own audit decorator; the SDK exposes no helper for it.

For the full operator playbook including federated-IdP wiring and the invitation flow, see [`docs/migrations/3d-entra-external-id-invitations.md`](../migrations/3d-entra-external-id-invitations.md).

### `ToolUp.AuthProviders.GoogleIdentity.Client` (Google branded button + One Tap)

#### When to bother

**Google sign-in already works without this package.** `ToolUp.AuthProviders.Oidc.Client` plus
`OidcPresets.google` — the [worked example](#worked-example--google-sign-in) above — is a complete
Google sign-in: redirect, PKCE, callback, session, sign-out. Nothing about it is provisional, and a
deployment that never installs this companion is not missing a feature.

This companion exists for the two things that specifically require loading Google's own JavaScript
library, and it is worth the vendor script only if you want one of them:

- **Google's rendered branded button.** Google's brand guidelines ask for their button rather than a
  look-alike, and only the GIS library renders it.
- **One Tap.** The prompt offering a returning visitor their Google account without a click.

Everything else — the session, the bearer, sign-out, the server side — is unchanged either way. If
neither of those is a requirement, stop at the redirect flow and skip this section.

#### Composition

```fsharp
open ToolUp.AuthProviders.GoogleIdentity
open ToolUp.AuthProviders.GoogleIdentity.GoogleIdentityConfig

// The only required input: Google's issuer is a fixed constant, so
// there is no tenant, region, or custom domain to get wrong.
let googleUi =
    GoogleIdentityUIConfig.create "1234567890-abcdefg.apps.googleusercontent.com"

Client.run
    { ClientConfig.defaults with
        AppName = "MyApp"
        Auth.AuthUI = GoogleIdentityRegister.authUI googleUi
        Composition.Handlers = {
            ClientHandlerRegistry.empty with
                AuthUIHandlers = [ GoogleIdentityRegister.handler ]
                SignOutHandler = Some(GoogleIdentityRegister.signOutHandler googleUi)
        } }
    modules
```

The server side is **unchanged from the redirect flow** — same `OidcAuthProvider`, same issuer, same
audience. This companion adds no server-side identity code, because it changes how the user reaches a
session, not what the session is.

**One Tap is off unless asked for.** Auto-prompting a deployment's visitors is a product decision the
SDK does not make on its behalf (GP 11), so the default composition renders the button and nothing
else:

```fsharp
let googleUiWithOneTap = GoogleIdentityUIConfig.withOneTap googleUi
```

`AutoSelect` (signing a returning visitor straight back in, no click) is a further opt-in on top, and
only reachable when One Tap is on.

#### Content-Security-Policy

The GIS library is fetched from `accounts.google.com`, injects an iframe, calls back to Google's
origin, and installs its own stylesheet. Under an enforced CSP all four are blocked unless the policy
was widened — and the failure is silent: the header is emitted, the app boots green, and the button
never renders for anyone.

Widen it by composition rather than by hand-editing a header:

```fsharp
ServerApp.empty
|> ServerApp.withCspContributor (GoogleIdentityServicesCspContributor())
|> ServerApp.withConfigValidator (
    GoogleIdentityCspValidator.GoogleIdentityCspValidator(serverConfig, services) :> ConfigValidation.IConfigValidator)
```

The second line is a startup preflight. Registering it is how a deployment *declares* that it renders
the Google button — nothing on the server can observe a client-tier composition by itself, since
`ClientConfig` never reaches that process — and it then warns if no contributor covers Google's
origins. It matches on the host rather than on our own type, so a deployment that widened its policy
its own way is not nagged; it warns rather than aborting, because the policy may be terminated at a
proxy this app cannot see. A redirect-flow deployment needs none of these origins and never registers
it.

#### What the session is

GIS returns exactly one value: an `id_token` JWT signed by Google. There is no access token, and
decisively no refresh token — the credential flow has no token endpoint to exchange against.

The bridge validates the credential's `iss` / `aud` / `exp` (and `nonce`, when one was configured),
then stores it through the **same** `OidcTokenStore.persistTokens` call the redirect flow makes. That
is the whole of the "one session" guarantee: `classifyStoredToken`, `signOut` and the pre-expiry
refresh timer all take the projected `OidcUIConfig`, so a GIS session and a redirect-flow session are
the same session to everything downstream. There is no parallel session machinery. A refused
credential raises the ordinary `AuthError` cases (`IdTokenIssuerInvalid`, `IdTokenAudienceInvalid`,
`IdTokenExpired`, `NonceMismatch`), so one error screen serves both entry points.

Two consequences follow from Google's flow rather than from any SDK choice, and both are worth
knowing before adopting:

1. **The bearer is a real JWT.** `classifyStoredToken` reports `FreshJwt` for a GIS session where the
   Google *redirect* flow reports `OpaqueToken` — Google's access tokens are always opaque, its
   id_tokens never are. The server validates it against Google's JWKS with no extra wiring.
2. **There is no refresh token, so the session cannot be renewed silently.** The refresh timer arms
   as usual, finds nothing to refresh at expiry, and the shell returns to the sign-in screen — a
   re-prompt roughly hourly. A deployment needing long-lived sessions uses the redirect flow with
   `access_type=offline`, which is where Google issues refresh tokens; the two can be composed
   together off one client id.

Sign-out clears Google's auto-select state *before* the shared OIDC sign-out. The ordering is
load-bearing: reversed, One Tap can sign the visitor straight back in on the next page load and
sign-out looks broken.

### `ToolUp.AuthProviders.ClerkUI` (Clerk integration)

Wraps Clerk's React components and surfaces them through the `AuthUIProvider` registry — one provider among peers: it registers under the `"clerk"` tag and is selected through the vendor-neutral `ProviderAuthUI` config case like any other sign-in companion. Clerk is a commercial product — this companion is a thin integration shim, not a Clerk redistribution.

Setup:

```fsharp
open ToolUp.AuthProviders

Client.run
    { ClientConfig.defaults with
        AppName = "MyApp"
        Auth.AuthUI = ClerkRegister.authUI { PublishableKey = BundleConstants.clerkPublishableKey }
        Composition.Handlers =
            { ClientHandlerRegistry.empty with
                AuthUIHandlers = [ ClerkRegister.handler ] } }
    modules
```

`ClerkRegister.authUI` is the companion's typed smart constructor for the neutral case — it returns `ProviderAuthUI ("clerk", box cfg)`. (The vendor-named `ClerkAuthUI` core case was removed in Phase 1074; see [`docs/migrations/494-vendor-neutral-auth-ui.md`](../migrations/494-vendor-neutral-auth-ui.md).)

Server-side, validate the bearer token via:
- `StaticJwtAuthProvider` with Clerk's signing key.
- Or a custom `IAuthProvider` that calls Clerk's verification API.

Configuration via environment / Vite env:
- `CLERK_PUBLISHABLE_KEY` — required client-side.
- Server-side signing key — see Clerk's docs.

`#if DEBUG` in the consuming app typically controls Clerk activation — debug skips sign-in, release enables it.

### `ToolUp.AuthProviders.Passkey` (passkeys, no external IdP)

The passkey companion runs the WebAuthn ceremonies itself, and a completed registration signs the enrolled
identity in. That makes registration an authentication step, so the server decides who is enrolling and the
request never chooses an existing user id. `register/begin` admits the first of these that holds:

- **A signed-in session.** The passkey is added to the session's user, with the session's email. This is the
  only way to add a passkey to a user who already exists.
- **The bootstrap token**, unspent. It enrols a fresh deployment's first credential and is spent on that
  enrolment. The consumed marker is a create-only blob in the `_platform` container of the credential store
  (`auth/passkey-bootstrap/consumed.json`), so every replica sharing the store sees it.
- **An invitation link's token** (`inviteToken`, the `/invite/<token>` secret). The server mints the identity,
  and completion consumes one use of the link and adds the member with the invited role. Knowing an invited
  email address admits nothing.
- **Open registration** (`AllowOpenRegistration = true`), for a new user id only.

On the bootstrap and open paths a username that already holds a passkey, is a platform admin or is a member
of any team is refused, at begin and again at completion. User verification is required on both ceremonies
unless `PasskeyConfig.UserVerificationWaiver` names a reason to lower it. To make the bootstrap user the first
platform admin, enrol a new username with the token, then set `TOOLUP_INITIAL_PLATFORM_ADMIN` to it and
restart. The companion's [README](https://github.com/ToolUp-Forge/toolup-forge/blob/main/src/AuthProviders/Passkey/README.md)
has the configuration table; [`docs/migrations/1285-passkey-registration-proves-who-is-enrolling.md`](../migrations/1285-passkey-registration-proves-who-is-enrolling.md)
has the adoption steps.

### `ToolUp.AuthProviders.GitHub` (GitHub OAuth)

GitHub's OAuth access token is opaque, so the provider validates it remotely, and in two steps. GitHub's
check-token endpoint, authenticated with the deployment's OAuth app client id (`GitHubAuthConfig.ClientId`) and
client secret, must first confirm the token was issued to that app; only then is the identity read from
`GET /user`. `/user` alone answers for any token GitHub minted, whichever app holds it, so without the check
the operator of another GitHub app the user signed into could replay that app's token here. The check covers
a token carried in a cookie as well as a bearer header.

- **The client secret comes from `ISecretStore`**, under the `_platform` scope by
  `GitHubAuthConfig.ClientSecretKey` (default `github-client-secret`, the key the sign-in leg reads too).
  Register `GitHubAuthProvider.clientSecretValidator secretStore config` with `ServerApp.withConfigValidator`,
  and a deployment with no secret stored fails preflight with an error naming the key. Without the secret the
  provider refuses every token.
- **Caching.** A confirmed token is cached with its identity for `CacheTtlSeconds` (default 300 seconds); a
  refusal is never cached.
- **Personal access tokens are refused.** A personal access token was not issued to the app, so it does not
  sign anyone in. A machine caller uses a platform service account instead, a named, scoped, revocable
  identity with its own bearer tokens ([`platform/agent-hosting.md`](../platform/agent-hosting.md#1-enable-service-accounts)).

The companion's [README](https://github.com/ToolUp-Forge/toolup-forge/blob/main/src/AuthProviders/GitHub/README.md)
has the builders and the configuration table; [`docs/migrations/1292-the-github-provider-accepts-only-tokens-issued-to-this-deployment.md`](../migrations/1292-the-github-provider-accepts-only-tokens-issued-to-this-deployment.md)
has the adoption steps.

### `ToolUp.AuthProviders.LdapActiveDirectory` (LDAP / Active Directory)

Binds to the directory as the user over HTTP Basic. Three behaviours worth knowing before you point it at a production directory:

- **One answer for every refused credential.** An unknown login name, a name two entries answer to, a wrong password and a throttled attempt all return the same message (`the directory did not accept the presented credentials`) and the same audit class (`credential_not_recognised`), so a caller cannot tell which login names exist. The distinction is in the server log and in the per-cause `toolup.auth.validate.*` counters.
- **Failed sign-ins are throttled in process.** Per login name (case-insensitive) the provider stops asking the directory after 3 failures in 15 minutes, and per source address after 10 failures in 15 minutes, using `TokenAttemptThrottle`. The caps sit below the lockout threshold directories commonly use (5 to 10), so the provider refuses before the directory locks the account. The counters are per process and do not survive a restart; a success does not clear them. Behind a proxy, configure forwarded headers so the source address is the client's.
- **The identity cache is short.** `CacheTtlSeconds` defaults to 30 seconds. A password changed or revoked at the directory is still honoured for up to that long. Set it to `0` to bind on every request, or raise it knowingly through `TOOLUP_LDAP_CACHE_TTL_SECONDS`.

## Directory companions

A *directory* companion is not an `IAuthProvider`. It implements `IUserDirectory`, a separate substrate the SDK's team-management surface uses to look people up rather than to sign them in: a typeahead over the identity provider's directory (`SearchUsers`), a reverse batch lookup that turns stored user ids into names and emails in the admin tables (`ResolveUsers`), and a branded invitation email (`NotifyInvitation`).

They are optional in the strongest sense — a deployment that registers none gets `Ok []` from the typeahead handler, the invite form degrades to a plain email input, and the invite still lands via the pending-by-email store with the invitee told out of band. Register one with `ServerApp.withUserDirectory`, independently of which `IAuthProvider` signs users in.

| Companion | Directory | Auth model |
|---|---|---|
| `ToolUp.AuthProviders.EntraDirectory` | Microsoft Graph (Entra / Azure AD) | App-only via `DefaultAzureCredential` — managed identity in production, `az login` locally. |
| `ToolUp.AuthProviders.GoogleDirectory` | Google Workspace (Admin SDK Directory API + Gmail API) | Service-account JSON + domain-wide delegation, read from `ISecretStore`. |

### `ToolUp.AuthProviders.GoogleDirectory` (Google Workspace directory)

The Google analogue of `EntraDirectory`: same three capabilities, same degradation semantics, a materially different auth model. BCL `HttpClient` throughout — no Google client SDK in the dependency graph.

Google Workspace has no managed-identity equivalent for these APIs. The only application-scoped path is **domain-wide delegation**: a service account, authorised by a Workspace super-admin, may impersonate users in the domain for an explicit list of OAuth scopes. Every call therefore runs *as some user*, and the two capabilities need two different subjects — directory reads impersonate a Workspace admin (only an admin may list the directory), while the invitation email impersonates the sender mailbox (Gmail sends as whoever the token impersonates). Tokens are minted with an RS256-signed JWT-bearer grant and cached per subject and scope set.

Scopes requested, and no others:

- `https://www.googleapis.com/auth/admin.directory.user.readonly` — always.
- `https://www.googleapis.com/auth/gmail.send` — only when `SenderUserId` is set. Send-only; it grants no mailbox read.

Wiring. The service-account JSON comes from the deployment's `ISecretStore`, never an environment variable or a file path — a delegated key can impersonate any user in the domain, so it belongs behind an audited secret backend. That is also why this companion ships no `fromEnv`:

```fsharp
open ToolUp.AuthProviders
open ToolUp.AuthProviders.GoogleDirectory

let directoryConfig = {
    GoogleDirectoryConfig.defaults with
        Domain = "example.com"
        ImpersonatedAdmin = "directory-reader@example.com"
        SenderUserId = Some "invites@example.com"
}

let directory = GoogleDirectory.create secretStore directoryConfig

ServerApp.empty
|> ServerApp.withConfig config
|> ServerApp.withUserDirectory directory
|> ServerApp.run
```

`CredentialScopeId` / `CredentialSecretKey` default to `_platform` / `google_directory_service_account`; the stored value is the key file's contents verbatim.

Ship the pair alongside it. `GoogleDirectoryConfigValidator.create` performs a real token exchange per requested scope at preflight — which is exactly where Google enforces the delegation, so a mint is proof the grant exists. A missing credential or an ungranted directory scope aborts startup; an ungranted *Gmail* scope is a `Warning`, because invitation email degrading is a real loss but not a reason to refuse to boot. `GoogleDirectoryHealth.create` adds a readiness probe that makes a live authenticated directory call.

Query shape. Google's `query` parameter ANDs multiple `field:value` prefix terms — there is no OR — so matching display name *or* email is two requests (`name:'…'`, `email:'…'`) merged and de-duplicated by id. `EntraDirectory` expresses the same intent as one OData filter with `or` clauses; the observable behaviour is the same. A minimum prefix of 2 characters is enforced server-side.

Errors follow `EntraDirectory` exactly: transient directory failures (and a credential that will not load, and a delegation that was never granted) surface as `Error "directory unavailable: …"` under the typeahead input; mail-send failures as `Error "notification unavailable: …"`, which the invite handler swallows. `SenderUserId = None` disables the mail path with no other consequence. An id `ResolveUsers` cannot find is skipped, never an error.

The permission-grant walkthrough — both consoles, in order, with the PowerShell for the Cloud half — is in the companion's own [README](https://github.com/ToolUp-Forge/toolup-forge/blob/main/src/AuthProviders/GoogleDirectory/README.md).

## Writing a custom provider

For an auth mechanism not covered by the shipped companions (LDAP / SAML / proprietary / etc.):

```fsharp
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Auth

type MyAuthProvider(config: MyAuthConfig) =
    interface IAuthProvider with
        member _.GetUser(ctx: RequestContext) = async {
            // Unwrap the opaque `RequestContext` to the underlying
            // `HttpContext` at one site per impl.
            let httpCtx = RequestContext.value ctx :?> HttpContext
            let token = httpCtx.Request.Headers.["Authorization"].ToString().Replace("Bearer ", "")
            match validateToken token with
            | Ok claims ->
                return {
                    UserId = UserId claims.Subject
                    DisplayName = claims.Name
                    Email = claims.Email
                    TenantId = None
                    Roles = []
                    DirectoryRoles = []
                    Admission = PrincipalAdmission.Member
                }
            | Error _ -> return AuthenticatedUser.anonymous
        }
        member _.ValidateRequest(ctx: RequestContext) = async {
            let httpCtx = RequestContext.value ctx :?> HttpContext
            // Cheap pre-checks + validate the bearer token; return
            // `Ok user` on success or `Error reason` on failure.
            return Error "not implemented"
        }

        // Required, and deliberately without a default: `true` when the
        // provider proves identity cryptographically (a verified JWT
        // signature, mTLS), `false` when it trusts ambient request data
        // such as a header. The startup `header-auth-mode` validator
        // refuses to boot an auth-requiring deployment whose provider
        // reports `false`.
        member _.IsCryptographicallyVerified = true
```

Pair with an `AuthUIProvider` if you need a client-side sign-in UI. Register via `withAuth` on `ServerApp`.

See [`platform/auth.md`](../platform/auth.md) for the full authoring guide + production hardening checklist.

## How auth interacts with the SDK

The auth provider is identity-only. The SDK adds:

- **`AccessContext`** — userId + teamId + mode + permissions + platform role. Resolved per-request by `ScopeResolutionMiddleware`.
- **`PlatformRole`** — `Member` (default) or `PlatformAdmin` (deployment-wide admin).
- **`TeamRole`** — `Owner` / `Admin` / `Member`. Per-team.
- **`ModulePermissions`** — per-team, per-module. `Read | Write | Admin | NoAccess`. Empty map = unrestricted.

Module API handlers are wrapped by `ServerModule.withGuardedApi`, which checks `ModulePermissions` before invoking. The auth provider doesn't see permissions; the SDK does.

SSE has its own auth caveat — `EventSource` can't send custom headers, so OIDC bearer tokens need an alternative path (query string with short-lived tokens, session cookie, or a pre-handshake POST). See [`platform/auth.md`](../platform/auth.md) "SSE auth caveat".

### Where the client keeps the bearer token (Phase 133)

By default (`ClientConfig.Auth.HttpOnlySession = FeatureMode.Disabled`) the client writes the JWT to `localStorage` **and** a `document.cookie`. Neither can be `HttpOnly` — only a server `Set-Cookie` can be — so both stores are reachable by any injected script, and an XSS escalates directly to bearer-token theft. This is acceptable only for dev / the EventSource-handshake path, or for a SPA that accepts the exposure and ships a strict CSP (the Phase 9j generator / Phase 129 header baseline) as the mitigation. **Do not describe the JS cookie as "equivalent to localStorage for security" — name the exposure: a JS-readable bearer is XSS-exfiltratable.**

On this default path the client checks its cookie write (Phase 1047). The server-rendered sign-in (`OidcSsrSignIn`) writes the same cookie name `HttpOnly`, and a browser drops a script write over an `HttpOnly` cookie without an error. When the token the client just wrote is not in `document.cookie`, the client sends it to `POST /api/auth/session` instead, and the server replaces its own cookie. The event streams then authenticate on the SPA's token rather than on a server token that expires first. Composing the server sign-in mounts that route, so no extra configuration is needed. See [the SSE auth caveat](../platform/auth.md#sse-auth-caveat).

The production-shape alternative is the **server-set HttpOnly cookie**. Set `ServerConfig.SecurityPosture.AuthCookieIssuance = FeatureMode.Enabled` and `ClientConfig.Auth.HttpOnlySession = FeatureMode.Enabled`: the client POSTs its freshly-acquired JWT once to `POST /api/auth/session`, the server validates it through the registered `IAuthProvider`, and reflects it into an `HttpOnly; Secure; SameSite=Strict` cookie. The JWT never enters `localStorage` or a JS-readable cookie; the browser sends the cookie automatically for SSE and same-origin XHR. Pair with `TokenLocation = BearerOrCookie "toolup-auth-token"` (the reflect call reads the header; every later request + SSE reads the cookie) and the `IAuthBridge` refresh model. See [`docs/migrations/133-httponly-auth-cookie.md`](../migrations/133-httponly-auth-cookie.md) for the full adoption recipe and the OidcClient-PKCE compatibility caveat.

## Hardening checklist for production

- Real auth provider (not `HeaderAuthProvider`).
- `ServerConfig.SecurityPosture.AuthCookieIssuance = FeatureMode.Enabled` + `ClientConfig.Auth.HttpOnlySession = FeatureMode.Enabled` + `TokenLocation = BearerOrCookie "toolup-auth-token"` — move the JWT out of JS-readable storage into a server-set HttpOnly cookie (Phase 133). For paths that must keep a JS-readable bearer, ship a strict CSP instead.
- `ServerConfig.SecurityPosture.RequireHttps = true`.
- `ServerConfig.SecurityPosture.TrustForwardedHeaders = true` (default; opt out with `TOOLUP_TRUST_FORWARDED_HEADERS=0` only on a direct-bind dev shell).
- `ServerConfig.SecurityPosture.SecurityHeaders = StrictSecurityHeaders`.
- `ServerConfig.CorsConfig` — explicit allow-list for browser callers.
- `TOOLUP_INITIAL_PLATFORM_ADMIN` set for the bootstrap admin user.
- OIDC issuer trusted at the network layer (TLS pin if possible).
- `IConfigValidator` preflight runs at boot; refuses to start on `Error` outcomes.
