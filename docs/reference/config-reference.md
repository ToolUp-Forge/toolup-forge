# Configuration reference

<!-- GENERATED FILE — do not edit by hand. Regenerate with `dev-scripts/generate-config-reference.ps1`
     (or `TOOLUP_REGEN_CONFIG_REFERENCE=1 dotnet run --project src/ToolUp.Platform.Tests`). The source
     of truth is `ConfigKeys.all` in src/ToolUp.Platform.Core/Shared/Types/ConfigKeyDescriptor.fs. -->

Every `TOOLUP_*` environment variable the SDK reads, projected from the central config-key registry (237 keys). Most are read at startup by `ServerConfig.fromEnv` or a companion's `create`; the "Build & tooling" section covers the few read by the build and analyzer instead. Run `--print-config` to see the effective resolved value and source of each on a running deployment, `--print-config --diff` for the non-default values only, `--validate-config` to run the startup preflight without booting, or `--health` to ask a running deployment, at the address these settings bind, whether it is ready. With `--json` each prints one JSON document as the whole of its standard output, at every log level; what the process logs as it starts goes to the error stream.

The **Manifest** column says whether a deployment configuration manifest may supply the key: `yes` (its reader resolves through the config-resolution seam), `pending` (registered, but its reader has not migrated yet — the manifest would state it and nothing would read it, so the loader warns), `never` (a secret; the manifest is refused outright, set the environment variable instead), `n/a` (the key is outside the manifest's reach altogether — a build/test/analyzer variable no running server reads, or one of the two variables that name what to load, `TOOLUP_CONFIG_FILE` and `TOOLUP_PROFILE`). Precedence is consumer literal > environment variable > manifest > profile > override record > default.

**A value outside a setting's rule.** Where a setting's value is one of a closed set of tokens and the host refuses any other, a value outside that set is refused: a start ends with exit code 78 on every operating system and names the setting on its error stream (never a secret's value), `--validate-config` reports it as an error naming the setting and its rule and exits 1, and `--print-config` prints it marked `outside its rule` (`outsideRule` in its `--json` form). Where the host instead replaces an unrecognised token by the setting's default, it logs a warning, and `--print-config` names the default it uses (`replacedBy` in its `--json` form).

A manifest can be validated **as it is typed**: [`toolup.config.schema.json`](toolup.config.schema.json) beside this file is generated from the same registry and carries exactly the keys marked `yes` above, with `additionalProperties: false` — so an unknown key, a secret key, a `pending` key and an out-of-enum value are all flagged in the editor rather than at boot. Point at it from the top of the manifest:

```json
{
  "$schema": "./toolup.config.schema.json",
  "TOOLUP_PLATFORM_SURFACES": "team"
}
```

The schema pointer and `$profile` are the only non-registry properties the loader tolerates; neither is bound to a config key.

## Configuration profiles

A **profile** is a named bundle of the keys above, resolved one rung below the manifest — so importing a posture never takes a setting away from the deployment that imported it, and any explicit environment or manifest line still wins. Select one with a `"$profile"` entry in the manifest (which takes precedence) or with the `TOOLUP_PROFILE` environment variable; an unrecognised name refuses startup and lists the available profiles.

A profile is a *claim*, not a bypass. Its values reach every reader through the same resolution seam an environment variable does, so the startup preflight validates the resolved combination exactly as if each key had been typed by hand — and a refusal names the profile in force. `--print-config` labels each value it supplied `profile:<name>`.

No profile carries a secret: a bundle is shared across deployments by design, so a credential in one would be a credential in all of them. Where a posture depends on one, the profile says which variable the operator must set themselves under **Requires**.

A consumer registers its own profiles before building the logger; the 3 below ship with the SDK.

### `dev-single-instance`

A developer machine: one instance, in-process substrates, verbose logs and the /dev/* inspection endpoints open.

| Env var | Value |
|---|---|
| `TOOLUP_REPLICA_COUNT` | `1` |
| `TOOLUP_NOTIFICATION_CHANNEL` | `inprocess` |
| `TOOLUP_DISTRIBUTED_LOCK` | `inprocess` |
| `TOOLUP_LOG_LEVEL` | `debug` |
| `TOOLUP_ENABLE_DEV_ENDPOINTS` | `true` |

### `production-multi-instance`

Several instances behind a load balancer: cross-instance channel, lock and rate-limit store, HTTPS enforced, hardened headers, structured logs.

**Requires** (set these yourself — a profile cannot carry them): `TOOLUP_REDIS_CONNECTION`

| Env var | Value |
|---|---|
| `TOOLUP_REPLICA_COUNT` | `2` |
| `TOOLUP_NOTIFICATION_CHANNEL` | `redis` |
| `TOOLUP_DISTRIBUTED_LOCK` | `redis` |
| `TOOLUP_RATE_LIMITER` | `enabled` |
| `TOOLUP_RATE_LIMIT_STORE` | `external` |
| `TOOLUP_REQUIRE_HTTPS` | `true` |
| `TOOLUP_SECURITY_HARDENING` | `strict` |
| `TOOLUP_LOG_FORMAT` | `json` |

### `serverless`

A serverless host with no long-lived background services: nothing in-process survives an invocation, so state that must outlive one is persisted.

**Requires** (set these yourself — a profile cannot carry them): `TOOLUP_BLOB_STORAGE`

| Env var | Value |
|---|---|
| `TOOLUP_SERVERLESS_HOST` | `serverless` |
| `TOOLUP_JOB_SCHEDULER` | `disabled` |
| `TOOLUP_EVENT_STORE` | `persistent` |
| `TOOLUP_RESULT_STORE` | `persistent` |
| `TOOLUP_LOG_FORMAT` | `json` |

## Storage & secrets

| Env var | Type | Default | Secret | Manifest | Description |
|---|---|---|---|---|---|
| `TOOLUP_AWS_S3_BUCKET` | string | — | no | pending | Target S3 bucket name used when TOOLUP_BLOB_STORAGE=s3. |
| `TOOLUP_AWS_S3_ENDPOINT` | string | — | no | pending | Custom S3-compatible endpoint for the S3 blob-storage companion. |
| `TOOLUP_AWS_S3_REGION` | string | — | no | pending | AWS region for the S3 blob-storage companion. |
| `TOOLUP_AWS_SECRETS_REGION` | string | — | no | pending | AWS region for the Secrets Manager secret-store companion. |
| `TOOLUP_AZURE_KEY_VAULT_URL` | string | — | no | pending | Vault URL for the Azure Key Vault secret-store companion. |
| `TOOLUP_AZURE_STORAGE_CONNECTION_STRING` | string | — | yes | never | Azure Blob Storage connection string used when TOOLUP_BLOB_STORAGE=azure. |
| `TOOLUP_BLOB_STORAGE` | enum: local, azure, s3, gcs | local | no | yes | Selects the IBlobStorage backend. Unrecognised / cloud-without-credentials values warn and fall back to local. |
| `TOOLUP_DEFAULT_STORAGE_QUOTA_BYTES` | int (>= 1, or `none` / `0`) | — | no | yes | Default per-team storage quota in bytes. Unset means unlimited. |
| `TOOLUP_FACT_STORE_SCHEMA` | enum: auto-migrate, verify-only | auto-migrate | no | yes | How the PostgreSQL fact stores reconcile their schema as they start. 'auto-migrate' issues the idempotent migration, which needs a role with the right to change the schema; 'verify-only' checks that the provisioned tables are present and issues no statement that changes the schema, for a role that holds no schema rights. Unset, each store keeps the mode its options name, auto-migrate by default. Read by PostgresFactSchemaMode.fromSetting. An unrecognised value refuses startup. |
| `TOOLUP_FACT_STORE_SIGN_IN` | enum: connection-string, renewed-credential | connection-string | no | yes | How the PostgreSQL fact stores sign in to their database. 'connection-string' signs in as the connection string says, with its password where it carries one; 'renewed-credential' signs in with a short-lived credential the host obtains and renews, and refuses a connection string that carries a password. Read by PostgresSignIn.fromSetting. An unrecognised value refuses startup. |
| `TOOLUP_GCP_PROJECT_ID` | string | — | no | pending | GCP project id for the Secret Manager and Cloud Storage companions. |
| `TOOLUP_GCS_BUCKET` | string | — | no | pending | Target Google Cloud Storage bucket name used when TOOLUP_BLOB_STORAGE=gcs. |
| `TOOLUP_GCS_CREDENTIALS_JSON` | string | — | yes | never | Service-account credentials JSON for the Google Cloud Storage companion. |
| `TOOLUP_GROUNDING_CERTIFICATE_SIGNING_KEY` | string | — | no | yes | Key id of the IArtefactSigner that signs grounding certificates, as its KeyId reports it: an ISecretStore key id for the in-process signer, or the key name or id a key-management signer is built over. Unset, a local loopback run keeps the development signer its composition provides; outside one, a host with a fact tier and a composed signer refuses to start. |
| `TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE` | enum: halfvec, vector | halfvec | no | yes | How ToolUp.KnowledgeStores.Postgres stores chunk and embedding-cache vectors in pgvector. 'halfvec' (the default, requires pgvector >= 0.7.0) stores 2-byte IEEE-754 half-precision vectors up to 4000 HNSW dimensions; 'vector' stores 4-byte single-precision vectors up to 2000 HNSW dimensions. Unset, each store keeps the storage its options name, halfvec by default. Read by KnowledgeStoreSettings.embeddingStorageFromSetting. An unrecognised value refuses startup. |
| `TOOLUP_KNOWLEDGE_STORE_SCHEMA` | enum: auto-migrate, verify-only | auto-migrate | no | yes | How the PostgreSQL knowledge stores reconcile their schema as they start. 'auto-migrate' issues the idempotent migration (including the pgvector extension), which needs a role with DDL rights; 'verify-only' checks that the provisioned tables, pgvector extension, and column types are present and issues no statement that changes the schema, for a role that holds no schema rights. Unset, each store keeps the mode its options name, auto-migrate by default. Read by KnowledgeSchemaMode.fromSetting. An unrecognised value refuses startup. |
| `TOOLUP_SECRETS_MASTER_KEY` | string | — | yes | never | Base64-encoded 32-byte master key for the encrypted local secret store. Unset stores secrets as plaintext at rest (preflight warns). |
| `TOOLUP_SECRETS_PATH` | string | — | no | yes | Filesystem path the file/encrypted secret store reads and writes secrets under. |
| `TOOLUP_SECRET_STORE` | enum: encrypted, file, env, azure-key-vault, aws-secrets-manager, gcp-secret-manager, vault | encrypted | no | yes | Selects the ISecretStore backend. Cloud values require their companion's own env vars; unset uses the encrypted local file store. |

## Auth & identity

| Env var | Type | Default | Secret | Manifest | Description |
|---|---|---|---|---|---|
| `TOOLUP_ADMIN_TOKEN` | string | — | yes | never | Bearer token guarding the crypto-shred encryption-admin endpoints. Unset leaves those endpoints unmounted (preflight warns if the surface is composed). |
| `TOOLUP_ALLOW_DEV_ADMIN_BOOTSTRAP` | bool | false | no | yes | When true in an auth-requiring mode, the first sign-in auto-promotes to Platform Admin (privilege-escalation surface; preflight warns). |
| `TOOLUP_AUTH_COOKIE_ISSUANCE` | enum: enabled, on, 1, disabled, off, 0 | disabled | no | yes | Issues the platform auth cookie alongside the bearer token, so SSE can authenticate without a query parameter. |
| `TOOLUP_AUTH_MODE` | enum: oidc | — | no | yes | Selects the IAuthProvider. Unset uses the dev-only HeaderAuthProvider (trusts X-User-Id); 'oidc' requires TOOLUP_OIDC_ISSUER. An unrecognised value refuses startup. |
| `TOOLUP_ENTRA_DIRECTORY_ENABLED` | bool | false | no | pending | Enables the Entra directory companion for user lookup and invitation via Microsoft Graph. |
| `TOOLUP_ENTRA_DIRECTORY_GRAPH_ENDPOINT` | string | — | no | pending | Microsoft Graph endpoint override for the Entra directory companion. |
| `TOOLUP_ENTRA_DIRECTORY_SENDER_OID` | string | — | no | pending | Object id of the principal used as the sender for directory invitations. |
| `TOOLUP_GITHUB_ALLOWED_ORGS` | string | — | no | pending | Comma-separated GitHub organisations whose members may sign in. Unset allows any account. |
| `TOOLUP_GITHUB_API_BASE_URL` | string | https://api.github.com | no | pending | GitHub API base URL. Override it for GitHub Enterprise. |
| `TOOLUP_GITHUB_AUTH` | bool | false | no | pending | Enables the GitHub OAuth auth provider. |
| `TOOLUP_GITHUB_CACHE_TTL_SECONDS` | int | — | no | pending | Seconds a resolved GitHub identity is cached. |
| `TOOLUP_GITHUB_CLIENT_ID` | string | — | no | pending | Client id of the GitHub OAuth app this deployment signs users in through; required when TOOLUP_GITHUB_AUTH is enabled. The client secret is read from the secret store, never from the environment. |
| `TOOLUP_GITHUB_FETCH_PRIMARY_EMAIL` | bool | false | no | pending | Additionally fetches the primary email address, which requires the user:email scope. |
| `TOOLUP_GITHUB_USER_AGENT` | string | — | no | pending | User-Agent sent on GitHub API calls. |
| `TOOLUP_INITIAL_PLATFORM_ADMIN` | string | — | no | yes | User id (OIDC sub/oid) granted Platform Admin on first boot when no admin exists yet. |
| `TOOLUP_INITIAL_TEAM_ID` | string | — | no | yes | Stable id of the bootstrap team created on first boot. |
| `TOOLUP_INITIAL_TEAM_NAME` | string | — | no | yes | Display name of the bootstrap team created on first boot. |
| `TOOLUP_LDAP_ALLOW_PLAINTEXT` | bool | false | no | pending | Allows an unencrypted LDAP connection, which sends bind credentials in the clear. |
| `TOOLUP_LDAP_ALLOW_UNTRUSTED_CERT` | bool | false | no | pending | Skips LDAP server certificate validation. |
| `TOOLUP_LDAP_AUTH` | bool | false | no | pending | Enables the LDAP / Active Directory auth provider. |
| `TOOLUP_LDAP_BIND_DN` | string | — | no | pending | DN of the service account used to bind before searching. |
| `TOOLUP_LDAP_BIND_SECRET_KEY` | string | — | no | pending | ISecretStore key holding the service-account bind password. The password itself is never read from the environment. |
| `TOOLUP_LDAP_CACHE_TTL_SECONDS` | int | — | no | pending | Seconds a resolved LDAP identity is cached. |
| `TOOLUP_LDAP_CERT_THUMBPRINT` | string | — | no | pending | Pins the LDAP server certificate to this thumbprint. |
| `TOOLUP_LDAP_CHANNEL` | string | — | no | pending | Transport security used for the LDAP connection. |
| `TOOLUP_LDAP_DISPLAY_ATTR` | string | — | no | pending | LDAP attribute the display name is read from. |
| `TOOLUP_LDAP_EMAIL_ATTR` | string | — | no | pending | LDAP attribute the email address is read from. |
| `TOOLUP_LDAP_HOST` | string | — | no | pending | LDAP server hostname. |
| `TOOLUP_LDAP_LOGIN_ATTR` | string | — | no | pending | LDAP attribute the login name is read from. |
| `TOOLUP_LDAP_MEMBEROF_ATTR` | string | — | no | pending | LDAP attribute the group membership is read from. |
| `TOOLUP_LDAP_NESTED_GROUPS` | bool | true | no | pending | Resolves nested group memberships when mapping roles. |
| `TOOLUP_LDAP_PORT` | int | — | no | pending | LDAP server port. Defaults to the standard port for the selected channel. |
| `TOOLUP_LDAP_SEARCH_BASE` | string | — | no | pending | Base DN for user searches. |
| `TOOLUP_LDAP_TIMEOUT_SECONDS` | int | — | no | pending | LDAP operation timeout, in seconds. |
| `TOOLUP_LDAP_USER_ID_ATTR` | string | — | no | pending | LDAP attribute the stable user id is read from. |
| `TOOLUP_LDAP_USER_OBJECTCLASS` | string | — | no | pending | objectClass used to filter user entries. |
| `TOOLUP_OAUTH_REDIRECT_BASE` | string | — | no | yes | Absolute base URL used to build OAuth-connector redirect URIs (must match the provider's registered callback origin). |
| `TOOLUP_OIDC_ADMIT_TEAM_MEMBERS` | bool | false | no | yes | When true, a team membership or a live pending invite to the principal's email also makes it an app member, so adding someone in Team Management is enough for them to sign in. Requires a tenant rule (ClaimMapping.AllowedTenants). Unset: the directory alone decides. |
| `TOOLUP_OIDC_API_ROLE_GRANTS` | string | — | no | yes | Comma-separated allow-list of mapped directory roles (after group aliasing) that are ALSO granted as API roles, which [<RequiresRole>] gates read. Unset grants none: role mapping then governs page audiences only. A blank entry, an entry carrying whitespace, or PlatformAdmin (resolved server-side, never from a token) refuses startup. |
| `TOOLUP_OIDC_AUDIENCE` | string | — | no | yes | Expected OIDC token audience. Unset accepts any audience (preflight warns in authenticated modes). |
| `TOOLUP_OIDC_GROUPS_CLAIM` | string | — | no | yes | Claim whose values (group ids or names) also become directory roles (page audiences only, unless TOOLUP_OIDC_API_ROLE_GRANTS names them), e.g. `groups`. Unset maps no group claim. Same shape rules as TOOLUP_OIDC_ROLES_CLAIM; a group overage (`_claim_names` naming the claim) rejects the token rather than reading as no groups. |
| `TOOLUP_OIDC_ISSUER` | string | — | no | yes | OIDC provider discovery URL. Required when TOOLUP_AUTH_MODE=oidc; missing issuer refuses startup. |
| `TOOLUP_OIDC_PREFLIGHT_TIMEOUT_MS` | int | — | no | pending | Milliseconds the OIDC preflight waits for the issuer discovery document. |
| `TOOLUP_OIDC_ROLES_CLAIM` | string | — | no | yes | Claim whose values become directory roles — the roles audience-gated pages read — e.g. `roles` for Microsoft Entra app roles. A directory role is NOT an API role ([<RequiresRole>]) unless TOOLUP_OIDC_API_ROLE_GRANTS names it. Unset maps no role claim. A string or an array of strings; any other shape rejects the token (fail-closed). |
| `TOOLUP_OIDC_TENANT_ID_CLAIM` | string | — | no | yes | Claim name projected onto AuthenticatedUser.TenantId (e.g. `tid` on Microsoft Entra). Unset leaves TenantId unpopulated. Fail-closed: a token missing the named claim is rejected. |
| `TOOLUP_OIDC_USER_ID_CLAIM` | string | — | no | yes | Claim name projected onto AuthenticatedUser.UserId in place of `sub`, for IdPs whose `sub` is pairwise-pseudonymous (e.g. `oid` on Microsoft Entra). Unset keeps `sub`. Fail-closed: a token missing the named claim is rejected, never silently mapped back to `sub`. |
| `TOOLUP_REQUIRE_DIRECTORY_PROOF_FOR_DIRECT_ADD` | enum: enabled, on, yes, true, 1, disabled, off, no, false, 0 | disabled | no | yes | Requires a directory existence proof before a direct member add writes a membership row (refuses unknown ids; needs an IUserDirectory). |
| `TOOLUP_SSE_AUTH` | enum: cookie, cookies, cookieonly, fallback, queryparam | fallback | no | yes | When set to a cookie value, the OIDC provider also accepts the JWT from the toolup-auth-token cookie so EventSource SSE handshakes authenticate. Unset keeps bearer-header-only. |
| `TOOLUP_TEAM_CREATION_POLICY` | enum: platformadminonly, platform-admin-only, admin, anyauthenticateduser, any, authenticated | platformadminonly | no | yes | Who may create a team: platform admins only, or any authenticated user. |

## Logging & observability

| Env var | Type | Default | Secret | Manifest | Description |
|---|---|---|---|---|---|
| `TOOLUP_APP_NAME` | string | — | no | yes | Display name the platform shell and startup banner present for this deployment. |
| `TOOLUP_HEALTH_STATE_TRACKING` | bool | false | no | yes | Tracks health-check state transitions, so a probe can report how long a component has been unhealthy. |
| `TOOLUP_LOG_FORMAT` | enum: text, json | text | no | yes | Selects the default logger's output shape: human-readable text or structured JSON lines. |
| `TOOLUP_LOG_LEVEL` | enum: trace, debug, info, warn, warning, error | info | no | yes | Floor for the default ConsoleLogger. Error is never silenced. An unrecognised value warns and uses Info. |
| `TOOLUP_METRICS_ENDPOINT` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Exposes the Prometheus-style scrape endpoint for the registered IMetricsSink. |
| `TOOLUP_SLOW_REQUEST_MS` | int (>= 1) | 1000 | no | yes | Milliseconds above which a request is logged as slow. |
| `TOOLUP_TRACE_CATEGORIES` | string | — | no | yes | Comma/semicolon/space-separated whitelist of trace categories to emit. Matched case-sensitively against the categories composed emission sites declare with Logger.registerCategory; the SDK's own canonical category is ai.agent (per-provider-call tracing in the AI agent loop), and a companion or consumer adds its own. A value matching no declared category emits nothing and is reported by the trace-categories startup validator; the composed set with a currently-enabled marker is on the /dev/inspect Trace categories panel. Empty emits no Trace output. |

## Deployment shape

| Env var | Type | Default | Secret | Manifest | Description |
|---|---|---|---|---|---|
| `SERVER_BIND_ADDRESS` | string | — | no | yes | Address the listener binds: an IPv4 or IPv6 literal or localhost (0.0.0.0 for every IPv4 interface, :: for every interface). Unset binds loopback only. A value that is neither refuses startup. |
| `SERVER_PORT` | int (1–65535) | 5000 | no | yes | TCP port the server listens on. A value that is not an integer in 1-65535 refuses startup. |
| `TOOLUP_AUDIT_ADMIN_REQUIRED` | bool | false | no | yes | When true, audit-log read endpoints require Platform Admin rather than team-level access. |
| `TOOLUP_COMPONENT__` | string | — | no | pending | Prefix for per-component config overrides, spelled TOOLUP_COMPONENT__ComponentId__Key. Not read as a variable in its own right. |
| `TOOLUP_CONFIG_FILE` | string | — | no | n/a | Path to the deployment configuration manifest (JSON, keys are these env-var names). Set: the named file must exist. Unset: ./toolup.config.json is probed and used when present, else no manifest is loaded. |
| `TOOLUP_CONFIG_PLACEHOLDER_MARKERS` | string | — | no | yes | Comma-separated value prefixes the startup preflight treats as a provisioning placeholder, added to the built-in set (pending-operator:, @Microsoft.KeyVault(, @Microsoft.AppConfiguration(). A registered key whose value begins with one refuses the boot, naming the key and never the value. |
| `TOOLUP_DISTRIBUTED_LOCK` | enum: inprocess, in-process, redis | inprocess | no | yes | Selects the IDistributedLock backend (the SDK-wide cross-instance lease primitive). 'redis' requires TOOLUP_REDIS_CONNECTION; unset uses InProcessDistributedLock, which is correct for a single instance and excludes nothing across replicas. Read by DistributedLockSelection.fromEnv, which the composition root threads its companion resolvers into. |
| `TOOLUP_ENABLE_DEV_ENDPOINTS` | bool | false | no | yes | Exposes the /dev/* inspection endpoints. Should stay off in production. |
| `TOOLUP_INCLUDE_PLATFORM_DEFAULTS` | bool | true | no | yes | Merges the SDK platform default config schema into the composed surface. |
| `TOOLUP_MAX_FILE_BYTES` | int (1024–10737418240, or `0`) | — | no | yes | Maximum accepted upload size in bytes for file-management endpoints. |
| `TOOLUP_MAX_REQUEST_BODY_BYTES` | int (1024–10737418240, or `none` / `0`) | — | no | yes | Kestrel per-request body cap in bytes. Unset leaves the framework's 30 MB default. |
| `TOOLUP_MAX_SSE_CONNECTIONS_PER_SCOPE` | int (>= 1, or `none` / `0`) | 10 | no | yes | Maximum concurrent SSE connections per scope. |
| `TOOLUP_MODULE` | string | — | no | yes | Restricts the composed surface to a single named module. Intended for local iteration. |
| `TOOLUP_MODULE_BINDING_ANCHORS` | string | — | yes | never | Semicolon-separated module-binding trust anchors, each mac:keyId:scope:key or asym:keyId:alg:base64pubkey. |
| `TOOLUP_NOTIFICATION_CHANNEL` | enum: inprocess, in-process, redis | inprocess | no | yes | Selects the INotificationChannel backend. 'redis' requires TOOLUP_REDIS_CONNECTION; unset uses the single-instance in-memory channel. |
| `TOOLUP_PEER_ROUTE_PREFIXES` | string | — | no | yes | Comma-separated route prefixes served by the cross-deployment peer substrate. |
| `TOOLUP_PLATFORM_SURFACES` | string | — | no | yes | Comma-separated surface profiles the deployment exposes, for example anonymous, user, multi-team or claim-bearer. |
| `TOOLUP_PROCESS_PROFILE` | enum: allinone, all-in-one, web, webonly, worker, workeronly, dispatcher, dispatcheronly | allinone | no | yes | Which role this process plays when the deployment is split: everything, web only, worker only, or dispatcher only. |
| `TOOLUP_PROFILE` | string | — | no | n/a | Name of the configuration profile this deployment imports — a named bundle of keys resolved one rung BELOW the manifest, so any explicit environment or manifest line still wins. A manifest selects one with its "$profile" entry instead, which takes precedence over this variable; an unrecognised name refuses startup and lists the available profiles. |
| `TOOLUP_REDIS_CONNECTION` | string | — | yes | never | Redis connection string for the distributed notification channel / caches / distributed lock used when TOOLUP_NOTIFICATION_CHANNEL=redis or TOOLUP_DISTRIBUTED_LOCK=redis. |
| `TOOLUP_REPLICA_COUNT` | int (>= 1) | 1 | no | yes | Number of instances this deployment runs behind a load balancer. >1 makes multi-instance config validators refuse single-instance substrates. |
| `TOOLUP_REQUIRE_HTTPS` | bool | false | no | yes | When true, the platform enforces HTTPS (redirect + HSTS) for browser-facing surfaces. |
| `TOOLUP_SECURITY_HARDENING` | enum: no, off, disabled, default, on, strict | no | no | yes | Security-header and hardening posture applied to every response. |
| `TOOLUP_SERVERLESS_HOST` | enum: kestrel, serverless | kestrel | no | yes | Host shape the server assumes: the standard Kestrel host, or a serverless host that skips long-lived background services. |
| `TOOLUP_SKIP_PREFLIGHT` | bool | false | no | yes | Skips the entire startup config preflight. Intended for local iteration; a production deployment that sets it boots unvalidated. |
| `TOOLUP_SMOKE_TOKEN` | string | — | yes | never | Bearer token guarding the post-deploy smoke-test endpoint (GET /api/_internal/smoke). |
| `TOOLUP_STATIC_PATH_BEHAVIOUR` | enum: warn, require, requireexist, require-exist, skip, skipsilent, skip-silent | warn | no | yes | How a missing static-content path is treated at boot: warn, refuse to start, or skip silently. |
| `TOOLUP_STORE_EVICTION_MINUTES` | int (fractional values accepted) | 60 | no | yes | Idle minutes before an ephemeral in-memory store entry is evicted. |
| `TOOLUP_STRICT_CONFIG` | bool | false | no | yes | Escalates the unknown-config-key preflight guard from a warning to a startup refusal. Off: a set TOOLUP_* variable whose name is in no registry entry is warned about once at preflight. On: it refuses the boot. |
| `TOOLUP_TRUSTED_PROXY_CIDRS` | string | — | no | yes | Comma-separated CIDR ranges whose X-Forwarded-* headers are trusted. |
| `TOOLUP_TRUST_FORWARDED_HEADERS` | bool | true | no | yes | When true, trusts X-Forwarded-* headers from the upstream proxy. Only safe behind a proxy that strips/re-injects them (preflight warns without RequireHttps). |

## Security preflight escape hatches

| Env var | Type | Default | Secret | Manifest | Description |
|---|---|---|---|---|---|
| `TOOLUP_ACCEPT_ANONYMOUS_MODE_WITH_AI` | bool | false | no | yes | Lowers a startup preflight refusal to a warning: an AI deployment with an Anonymous surface, no rate-limit policy for anonymous callers and a platform-paid provider, attested cost-bounded upstream. |
| `TOOLUP_ACCEPT_EPHEMERAL_RAG_INDEX` | bool | false | no | yes | Allows a RAG index that does not survive a restart. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_EPHEMERAL_SHARE_TOKEN_KEY` | bool | false | no | yes | Acknowledge an auto-generated (ephemeral, operator-unmanaged) share-token HMAC signing key in a production-shaped deployment. Without it, a public or multi-replica deployment whose share_token_signing_key is unprovisioned refuses to boot. |
| `TOOLUP_ACCEPT_FORWARDED_HEADERS_FROM_ANY_PROXY` | bool | false | no | yes | Trusts X-Forwarded-* headers from any peer instead of the configured proxy CIDRs, which lets a client spoof its own IP. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_HEADER_AUTH_IN_AUTH_MODE` | bool | false | no | yes | Acknowledge running the spoofable HeaderAuthProvider in an authenticated mode (only safe behind a mTLS proxy). |
| `TOOLUP_ACCEPT_INMEMORY_OAUTH_STATE_MULTI_INSTANCE` | bool | false | no | yes | Acknowledge the in-memory OAuth state store under a multi-instance deployment (callback may hit a replica without the state). |
| `TOOLUP_ACCEPT_INMEMORY_SHARE_TOKEN_RATE_LIMITER_MULTI_INSTANCE` | bool | false | no | yes | Allows the in-memory share-token rate limiter when ReplicaCount is above 1, making the limit per-instance. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_INPROCESS_INGESTION_MULTI_INSTANCE` | bool | false | no | yes | Allows in-process ingestion when ReplicaCount is above 1, so a document may be ingested more than once. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_INPROCESS_SCHEDULER_MULTI_INSTANCE` | bool | false | no | yes | Allows the in-process job scheduler when ReplicaCount is above 1, so scheduled jobs run on every instance. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_INVITE_BY_EMAIL_WITHOUT_DIRECTORY` | bool | false | no | yes | Acknowledge a team invite-by-email surface mounted with no IUserDirectory (emails silently never send). |
| `TOOLUP_ACCEPT_LOCAL_EMBEDDER_AT_SCALE` | bool | false | no | yes | Allows the local embedding provider at a corpus size it is not built for. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_LOCAL_FALLBACK` | bool | false | no | yes | Acknowledge a cloud-declared blob backend silently falling back to local storage (downgrades the refusal to a warning). |
| `TOOLUP_ACCEPT_NO_RATE_LIMIT_IN_AUTH_MODE` | bool | false | no | yes | Acknowledge an internet-facing authenticated deployment with no rate limiting. |
| `TOOLUP_ACCEPT_PENDING_INVITE_STORE_MULTI_INSTANCE` | bool | false | no | yes | Acknowledge the in-memory pending-invite store under a multi-instance deployment (per-replica drift). |
| `TOOLUP_ACCEPT_PLAINTEXT_SECRETS` | bool | false | no | yes | Acknowledges that the composed secret store does not encrypt at rest. Same acknowledgement as TOOLUP_ACCEPT_PLAINTEXT_SECRETS_IN_AUTH_MODE — either spelling lowers the plaintext-secrets refusals to warnings. |
| `TOOLUP_ACCEPT_PLAINTEXT_SECRETS_IN_AUTH_MODE` | bool | false | no | yes | Allows a plaintext secret store while auth is required. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_PLAIN_DISCLOSURE` | bool | false | no | yes | Accepts a disclosure configuration that cannot withhold anything at the egress surfaces a deployment composes (every policy plain, unscoped and permitting them), where the withheld-point paths are unreachable. Silences a startup preflight finding. |
| `TOOLUP_ACCEPT_QUERYPARAM_SSE_AUTH_IN_AUTH_MODE` | bool | false | no | yes | Acknowledge SSE query-param auth fallback in an authenticated mode (leaks the userId in URLs/logs). |
| `TOOLUP_ACCEPT_SAMESITE_ONLY_CSRF_IN_AUTH_MODE` | bool | false | no | yes | Acknowledge relying on SameSite cookies alone (no server-side CSRF token) for cookie auth. |
| `TOOLUP_ACCEPT_SHARED_EMBEDDING_CACHE_IN_TEAM_MODE` | bool | false | no | yes | Allows a shared embedding cache in a team-scoped deployment, weakening tenant isolation of cached vectors. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_STICKY_ROUTED_AI_MULTI_INSTANCE` | bool | false | no | yes | Allows sticky-routed AI streaming when ReplicaCount is above 1 without a distributed notification channel. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_UNBOUND_AUDIENCE_IN_AUTH_MODE` | bool | false | no | yes | Acknowledge an unset OIDC audience in an authenticated mode (token-reuse risk). |
| `TOOLUP_ACCEPT_UNLIMITED_EVENT_RETENTION` | bool | false | no | yes | Accepts a persistent event store that prunes on neither age nor count in a production or multi-instance shape, where the blob trail grows without bound. Silences a startup preflight warning. |
| `TOOLUP_ACCEPT_UNSEALED_START` | bool | false | no | yes | Allows a host whose composition declares a signed start to start with no sealed deploy record, in a local loopback run only; its boot verdict stays unsealed. True outside a local loopback run (a container, a Kubernetes pod, more than one replica, a listener off loopback or a public base URL), the host refuses to start, whether or not its composition declares a signed start. It never relaxes a deploy record that is supplied. |
| `TOOLUP_ACCEPT_UNSIGNED_PUBLISHABLE` | bool | false | no | yes | Allows publishable surfaces without artefact signing. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_MODULE_BINDING_ALLOW_UNBOUND` | bool | true | no | yes | Allows modules that carry no signed binding manifest to load. |

## Platform subsystems

| Env var | Type | Default | Secret | Manifest | Description |
|---|---|---|---|---|---|
| `TOOLUP_AD_ANALYTICS` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the advertising-analytics surface. |
| `TOOLUP_ASSET_STORE` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the IAssetStore substrate for uploaded media and derivative rendering. |
| `TOOLUP_AUDIT_FAILURE_POLICY` | enum: log, logandcontinue, refuse, refuseaction, degrade, degradetofile | log | no | yes | What happens when an audit sink write fails: log and continue, refuse the action, or degrade to a local file. |
| `TOOLUP_AUDIT_LOG` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the audit log and its sink dispatcher. |
| `TOOLUP_BACKFILL_MISSED_TICKS` | bool | false | no | yes | On startup, runs schedule ticks that were missed while the process was down. |
| `TOOLUP_CALDAV_ENDPOINT` | string | — | no | pending | CalDAV endpoint override, replacing the base URL for every request. |
| `TOOLUP_CALDAV_URL` | string | — | no | pending | Base URL of the CalDAV server the calendar bridge talks to. Relative external calendar ids resolve against it. |
| `TOOLUP_CALDAV_USERNAME` | string | — | no | pending | Username the CalDAV bridge authenticates as. The matching password or app-password comes from ISecretStore, never from the environment. |
| `TOOLUP_COMPOSITION_HOT_SWAP` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Lets a running composition replace a declared component without a redeploy; disabled refuses every swap. |
| `TOOLUP_COMPUTE_BUDGET` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables compute-budget accounting and enforcement for long-running work. |
| `TOOLUP_CONFIG_DRIFT_DETECTION` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables startup detection of drift between persisted config and the composed defaults. |
| `TOOLUP_DEPLOYMENT_READINESS` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the deployment-readiness report surface. |
| `TOOLUP_DEPLOYMENT_VERIFICATION` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the one-command post-deployment verification report. |
| `TOOLUP_ENABLE_CITATION_DEV_ENDPOINT` | bool | — | no | yes | Exposes the RAG citation inspection dev endpoint. |
| `TOOLUP_ENTITY_OUTBOX` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the entity outbox, so entity saves publish transactionally instead of being discarded unpublished. |
| `TOOLUP_ENTITY_STORE` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the IEntityStore substrate (registered entity types and persistence). |
| `TOOLUP_EVENT_STORE` | enum: inmemory, in-memory, persistent | inmemory | no | yes | Selects the IEventStore backend. The persistent option uses the blob-backed store with the 90-day retention policy. |
| `TOOLUP_EVENT_TRIGGER_CATCHUP` | bool | false | no | yes | On startup, replays event triggers that fired while the process was down. |
| `TOOLUP_EXTERNAL_COMPUTE` | string | — | no | pending | Selects the external-compute companion. |
| `TOOLUP_EXTERNAL_COMPUTE_HTTP_` | string | — | no | pending | Prefix for the HTTP external-compute companion settings; the suffix names the setting. Not read as a variable in its own right. |
| `TOOLUP_JOB_SCHEDULER` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Selects the in-process IJobScheduler. Dev-shaped: a multi-instance deployment needs a distributed scheduler companion. |
| `TOOLUP_MIGRATE_WEBHOOK_SECRETS` | bool | false | no | yes | Migrates inline webhook secrets into the secret store on boot. |
| `TOOLUP_MSGRAPH_CALENDAR_CLIENT_ID` | string | — | no | pending | Entra application (client) id the Microsoft Graph calendar bridge signs users in with. The client secret comes from ISecretStore, never from the environment. |
| `TOOLUP_MSGRAPH_CALENDAR_ENDPOINT` | string | — | no | pending | Microsoft Graph calendar bridge endpoint override, replacing both the Graph and the sign-in base URL for every request. |
| `TOOLUP_MSGRAPH_CALENDAR_NOTIFICATION_URL` | string | — | no | pending | Public HTTPS URL of the notification route Microsoft Graph delivers calendar change notifications to. Unset, the bridge declares itself polling-only and opens no subscriptions. |
| `TOOLUP_MSGRAPH_CALENDAR_TENANT` | string | common | no | pending | Entra tenant segment of the Microsoft Graph calendar bridge's sign-in authority: common, organizations, consumers, a tenant id or a verified domain. |
| `TOOLUP_OAUTH_REFRESHER` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the background OAuth token refresher for stored data-source credentials. |
| `TOOLUP_PLATFORM_KNOWLEDGE_BASE` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the platform-level knowledge base, the SDK-shipped document KB surface. |
| `TOOLUP_RESULT_STORE` | enum: no, inmemory, in-memory, persistent | no | no | yes | Selects the result store backing long-running job output retrieval. |
| `TOOLUP_SHARE_TOKEN_STORE` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the IShareTokenStore substrate backing publishable share links (signed tokens + claim store). |
| `TOOLUP_SMOKE_TEST` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the post-boot smoke-test surface, which is itself guarded by TOOLUP_SMOKE_TOKEN. |
| `TOOLUP_USAGE_METERING` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables per-scope usage metering, the counters feeding quota and billing surfaces. |
| `TOOLUP_WEBHOOKS` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables outbound webhook delivery (subscriptions, signing, retry). |
| `TOOLUP_WEBHOOK_URL_ALLOWED_HOSTS` | string | — | no | yes | Comma-separated host allow-list for outbound webhook URLs. Unset allows any host. |

## Data, ingestion & compliance

| Env var | Type | Default | Secret | Manifest | Description |
|---|---|---|---|---|---|
| `TOOLUP_COLUMN_MAPPING` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the column-mapping subsystem for uploaded tabular data. |
| `TOOLUP_CONSENT_AUDIT` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables consent-change auditing. |
| `TOOLUP_CONSENT_STATE_STORE` | enum: no, off, disabled, inmemory, in-memory, entity, entity-backed | off | no | yes | Selects the consent-state backend. |
| `TOOLUP_DATA_INGESTION` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the data-ingestion pipeline (IDataIngestor plus the background ingestion service). |
| `TOOLUP_DATA_SUBJECT_REQUESTS` | enum: disabled, no, off | disabled | no | yes | Disables the data-subject-request surface. Enabling it requires an explicit ErasurePolicy, a compliance decision, so it must be set in ServerConfig. |
| `TOOLUP_LINEAGE` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the lineage store recording dataset and derivation provenance. |
| `TOOLUP_LINEAGE_DURABILITY` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables durable lineage, so a lineage link the store fails to record is retried until recorded or dead-lettered instead of logged and dropped. |
| `TOOLUP_MAPPING_DRYRUN_BLOCK` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | When enabled, a failed column-mapping dry run blocks the import instead of only warning. |

## Notification channels

| Env var | Type | Default | Secret | Manifest | Description |
|---|---|---|---|---|---|
| `TOOLUP_EXTERNAL_CONTACT_STORE` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the external address book: recipients with no platform account, each reachable only on the channels they have consented to. Requires TOOLUP_ENTITY_STORE=enabled. |
| `TOOLUP_META_WHATSAPP_ENDPOINT` | string | — | no | pending | Meta Graph API base-URL override for the WhatsApp Cloud sink. |
| `TOOLUP_META_WHATSAPP_GRAPH_API_VERSION` | string | v26.0 | no | pending | Graph API version the Meta WhatsApp Cloud sink calls (overrides the pinned default). |
| `TOOLUP_META_WHATSAPP_PHONE_NUMBER_ID` | string | — | no | pending | WhatsApp Business phone number id for the Meta WhatsApp Cloud notification sink. |
| `TOOLUP_NOTIFY_INVITER_ON_INVITE_EXPIRY` | bool | false | no | yes | Opt in to emailing the inviter when a pending-by-email team invite expires unconsumed (needs an Email transactional sink). |
| `TOOLUP_SENDGRID_ENDPOINT` | string | — | no | pending | SendGrid API endpoint override. |
| `TOOLUP_SENDGRID_FROM` | string | — | no | pending | Default From address for SendGrid-delivered notifications. |
| `TOOLUP_SENDGRID_FROM_NAME` | string | — | no | pending | Default From display name for SendGrid-delivered notifications. |
| `TOOLUP_SMTP_FROM` | string | — | no | pending | Default From address for SMTP-delivered notifications. |
| `TOOLUP_SMTP_FROM_NAME` | string | — | no | pending | Default From display name for SMTP-delivered notifications. |
| `TOOLUP_SMTP_HOST` | string | — | no | pending | SMTP server hostname for the email notification sink. |
| `TOOLUP_SMTP_PASSWORD` | string | — | yes | never | SMTP password. |
| `TOOLUP_SMTP_PORT` | int | — | no | pending | SMTP server port. |
| `TOOLUP_SMTP_RECIPIENTS` | enum: to, bcc | to | no | pending | Which line of an SMTP-delivered email holds its recipients. 'to' lists every recipient on the To line, where each reads the others' addresses; 'bcc' names none of them in the message, whose To line holds the sender's own address. One send is one email either way. An unrecognised value refuses startup. |
| `TOOLUP_SMTP_TLS` | string | — | no | pending | TLS mode used for the SMTP connection. |
| `TOOLUP_SMTP_USERNAME` | string | — | no | pending | SMTP username. |
| `TOOLUP_TWILIO_ACCOUNT_SID` | string | — | no | pending | Twilio account SID for the SMS notification sink. |
| `TOOLUP_TWILIO_ENDPOINT` | string | — | no | pending | Twilio API endpoint override. |
| `TOOLUP_TWILIO_FROM` | string | — | no | pending | Originating phone number for Twilio-delivered SMS. |
| `TOOLUP_TWILIO_WHATSAPP_CONTENT_SIDS` | string | — | no | pending | Template name to Twilio content SID map for the Twilio WhatsApp notification sink, as comma-separated name[@language]=HX... pairs. |
| `TOOLUP_TWILIO_WHATSAPP_FROM` | string | — | no | pending | WhatsApp-enabled sender number (E.164) for the Twilio WhatsApp notification sink; shares the Twilio account SID and auth token with the SMS sink. |

## Rate limiting

| Env var | Type | Default | Secret | Manifest | Description |
|---|---|---|---|---|---|
| `TOOLUP_RATE_LIMITER` | enum: enabled, on, yes, disabled, no, off | disabled | no | yes | Enables the request rate-limiter middleware. |
| `TOOLUP_RATE_LIMIT_PERMITS` | int (>= 1) | — | no | yes | Requests allowed per window. Set alongside the window and queue keys to switch rate limiting on. |
| `TOOLUP_RATE_LIMIT_QUEUE` | int (>= 1) | — | no | yes | How many requests may queue once the permit count is exhausted. |
| `TOOLUP_RATE_LIMIT_STORE` | enum: no, off, disabled, inmemory, in-memory, external | no | no | yes | Selects where rate-limit counters live. The in-memory store is per-instance and therefore wrong for a multi-instance deployment. |
| `TOOLUP_RATE_LIMIT_WINDOW_SECONDS` | int (>= 1) | — | no | yes | Length of the rate-limit window, in seconds. |
| `TOOLUP_SLOW_RATE_LIMIT_MS` | int (>= 1) | 5000 | no | yes | Milliseconds a request may wait on the rate limiter before that wait is logged as slow. |

## AI

| Env var | Type | Default | Secret | Manifest | Description |
|---|---|---|---|---|---|
| `TOOLUP_AI_MODEL` | string | — | no | pending | Model id passed to the selected AI provider. |
| `TOOLUP_AI_PROBE_ON_STARTUP` | bool | false | no | pending | Probes the configured AI provider during preflight, so a bad key fails at boot rather than on first use. |
| `TOOLUP_AI_PROVIDER` | string | — | no | pending | Selects the IAIProvider companion the AI surface resolves at startup. |
| `TOOLUP_CONVERSATION_STORE` | enum: no, off, disabled | no | no | yes | Disables AI conversation persistence. Enabling it requires a retentionDays value, so it must be set in ServerConfig rather than here. |
| `TOOLUP_EMBEDDING_BATCH_SIZE` | int | 64 | no | yes | Maximum inputs per batched embedding call for the API-backed embedding companion. |
| `TOOLUP_EMBEDDING_DIMENSIONS` | int | — | no | yes | Output dimensionality declared for the selected embedding model. Needed only for a model the companion has no native size for; a wrong value silently corrupts the vector store, so a mismatch against a known model is refused. |
| `TOOLUP_EMBEDDING_MODEL` | string | — | no | yes | Embedding model id passed to the selected embedding-provider companion. |
| `TOOLUP_EMBEDDING_PROVIDER` | string | — | no | yes | Selects the IEmbeddingProvider companion EmbeddingProviderEnv.fromEnv resolves at startup. Unset leaves the composition root's own provider in place, unchanged. |
| `TOOLUP_RAG_REFUSE_ON_INDEX_CORRUPTION` | bool | false | no | pending | Refuses to start when the vector index fails its integrity check, instead of rebuilding it. |

## Public surface & rendering

| Env var | Type | Default | Secret | Manifest | Description |
|---|---|---|---|---|---|
| `TOOLUP_PUBLIC_BASE_URL` | string | — | no | yes | Absolute base URL the deployment is reachable at. Used to build links in emails, share tokens and OAuth redirects. |
| `TOOLUP_PUBLIC_PATH` | string | deploy/public | no | yes | Filesystem path served as static public content. |
| `TOOLUP_PUBLIC_RENDERING` | enum: no, off, disabled | no | no | yes | Disables server-side public page rendering. Enabling it requires a ContentRoot path, so it must be set in ServerConfig rather than here. |

## Build & tooling

These keys are read by the build, the test run or the analyzer, never by a running server. The startup unknown-key preflight guard classifies them as tooling and never reports them, so a development machine that has run a build or a test pack does not warn on its own leftovers.

| Env var | Type | Default | Secret | Manifest | Description |
|---|---|---|---|---|---|
| `TOOLUP_AI_EVAL_JUDGE` | string | — | no | n/a | Eval-time: the provider (claude, openai or gemini) the eval harness's LLM-judge arm calls. Unset leaves every judged case Pending. Never consulted by a running deployment. |
| `TOOLUP_AI_EVAL_JUDGE_MODEL` | string | — | no | n/a | Eval-time: the model the eval harness's LLM judge is pinned to. Unset uses the provider's default model. |
| `TOOLUP_AI_EVAL_MODEL` | string | — | no | n/a | Eval-time: the model the eval harness's live replay provider is pinned to. Unset uses the provider's default model. |
| `TOOLUP_AI_EVAL_PROVIDER` | string | — | no | n/a | Eval-time: the provider (claude, openai or gemini) the ToolUp.AI.Evaluation harness's live replay arm calls; its key comes from that provider's usual variable. Unset leaves the arm Pending. Never consulted by a running deployment. |
| `TOOLUP_APPROVE` | string | — | no | n/a | Test-time: the projections a test run regenerates instead of comparing, by stem (projections.json): `api`, `api:ToolUp.Platform.Core`, `composition,config-reference`, or `1` for every stem. Never set on a running deployment. |
| `TOOLUP_APPROVE_API` | bool | false | no | n/a | Test-time, retired: the old spelling of TOOLUP_APPROVE=api, read until 0.43.0. Rewrites the public-API approval baselines it names instead of comparing against them. Never set on a running deployment. |
| `TOOLUP_BEIR_CACHE` | string | — | no | n/a | Benchmark-only: directory the BEIR retrieval corpus is cached in. |
| `TOOLUP_COOKBOOK_PATH` | string | — | no | n/a | Overrides the path the AG Charts AI cookbook is loaded from. |
| `TOOLUP_CWV_BUDGET` | string | — | no | n/a | Build-time: path to the Core-Web-Vitals budget file the VerifyCoreWebVitalsBudget target checks against. Read only by that target; never consulted by a running deployment. |
| `TOOLUP_CWV_REPORTS` | string | — | no | n/a | Build-time: directory of Lighthouse JSON reports the VerifyCoreWebVitalsBudget target evaluates. Read only by that target; never consulted by a running deployment. |
| `TOOLUP_CWV_SERVER_METRICS` | string | — | no | n/a | Build-time: optional server-counter snapshot the Core-Web-Vitals gate cross-checks against the browser measurement. Unset skips the server-side signal. |
| `TOOLUP_EMIT_SBOM` | bool | false | no | n/a | Build-time: emits a CycloneDX SBOM alongside the packed artefacts. |
| `TOOLUP_ENTERPRISE_COOKBOOK_PATH` | string | — | no | n/a | Overrides the path the AG Grid Enterprise AI cookbook is loaded from. |
| `TOOLUP_PARITY_AZURITE` | string | — | yes | never | Test- and benchmark-only: Azurite emulator connection string; when set, arms the emulator legs of the cloud-parity pack and the RAG load benchmark. |
| `TOOLUP_PERF_BUDGET` | string | — | no | n/a | Build-time: path to the cold-start / hot-path budget file the VerifyPerfBudget target checks against. Read only by that target; never consulted by a running deployment. |
| `TOOLUP_PERF_MEASUREMENTS` | string | — | no | n/a | Build-time: path to the measurement file dev-scripts/perf-budget-gate.ps1 wrote, which the VerifyPerfBudget target decides against. Read only by that target; never consulted by a running deployment. |
| `TOOLUP_PGVECTOR_CONNECTION_STRING` | string | — | yes | never | Test- and benchmark-only: PostgreSQL (pgvector) connection string; when set, arms the live pgvector legs of the vector-store and knowledge-store packs and the RAG load benchmark. |
| `TOOLUP_PG_FULLTEXT_CONNECTION_STRING` | string | — | yes | never | Test- and evaluation-only: PostgreSQL connection string; when set, arms the live legs of the full-text keyword-index companion's test pack and the retrieval evaluation's --sparse-index postgres arm. |
| `TOOLUP_PUBLISH_PUSH_RETRIES` | int | 3 | no | n/a | Build-time: retries of a failed Publish-target push (per package, with backoff) before the target fails naming what is left unpushed, 0 to 10. |
| `TOOLUP_PUBLISH_PUSH_TIMEOUT_SECONDS` | int | 900 | no | n/a | Build-time: seconds each Publish-target `dotnet nuget push` may take (its --timeout), 1 to 7200. |
| `TOOLUP_PUBLISH_SOURCE` | string | — | no | n/a | Build-time: overrides the NuGet source the Publish target pushes to. |
| `TOOLUP_REGEN_CONFIG_REFERENCE` | bool | false | no | n/a | Test-time, retired: the old spelling of TOOLUP_APPROVE=config-reference, read until 0.43.0. Rewrites the generated configuration reference instead of comparing against the committed copy. Never set on a running deployment. |
| `TOOLUP_REMOTING_ANALYZER_AUDIT` | bool | false | no | n/a | Analyzer-time: emits an audit report of remoting API classification. |
| `TOOLUP_TEST_ARGS` | string | — | no | n/a | Build-time: extra arguments passed to each Expecto test pack. |

