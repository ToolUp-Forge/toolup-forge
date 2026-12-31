<!-- SPDX-License-Identifier: Apache-2.0 -->
<!-- Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK) -->

# Deploying a ToolUp SDK server

Operator-facing reference for running a server built on the ToolUp platform
SDK. This document covers the runtime concerns that are decided at deploy time
rather than in application code — most notably the **network-exposure posture
of the built-in HTTP endpoints**. For how the composition root itself is
assembled (`ServerApp`, `AICompose.withAI` / `RAGCompose.withRAG`, `ServerConfig`,
surfaces), see `docs/platform/`.

## Health and metrics endpoints — authentication posture

The SDK mounts a small set of infrastructure endpoints that sit **outside the
per-route `SurfaceRequirement` authorization boundary** — they are reachable
without an authenticated `Subject`. This is deliberate (probes and scrapers
don't carry bearer tokens), but it means their exposure is a **deployment
decision, not a code decision**: the correct control point for every one of
them is the network layer (load-balancer allowlist, reverse-proxy rule, or
monitoring-network CIDR), and for two of them a `ServerConfig` switch that
removes the route entirely.

Each endpoint below lists what it discloses, whether it is always mounted or
gated, and the recommended proxy-layer rule. **Rule of thumb: only `/health`
and `/ready` should be reachable from the public internet; everything else
should be restricted to the operator / monitoring network or disabled.**

| Endpoint | Auth | Mounted when | Discloses | Recommended exposure |
|---|---|---|---|---|
| `/health` | None | Always | Liveness only — a bare status, no configuration or internal state. | **Public OK.** Point the load balancer's liveness probe here. Safe to leave open. |
| `/ready` | None | Always | Readiness — whether declared dependencies (stores, providers) have come up. No configuration values. | **Public OK.** Point the readiness probe here. Safe to leave open. |
| `/metrics` | None | `ServerConfig.Observability.MetricsEndpoint = FeatureMode.Enabled` | OpenMetrics/Prometheus text: route templates, tag values, request counts and latencies — i.e. your traffic shape. No secrets, no request bodies. | **Restrict to the monitoring network.** Allow only the Prometheus/OTel scraper's source range at the proxy/LB, or set `MetricsEndpoint = FeatureMode.Disabled` to remove the route (clean 404) if you don't scrape it. |
| `/health/rag` | None | RAG is composed (`RAGCompose.withRAG`) | Aggregate RAG telemetry only — rolling-window counts and P50/P95 latencies. **No query plaintext, no per-team / per-user breakdown** (privacy contract). | **Restrict to the monitoring / operator network** at the proxy if you consider aggregate retrieval health sensitive. Lower-risk than `/metrics`, but still not user-facing. |
| `/dev/inspect` | None | `ServerConfig.EnableDevEndpoints = true` (default **`false`**) | Rich diagnostics: registered modules, resolved configuration, startup config-validator outcomes, provider/probe results. This is your deployment's internal shape. | **Never expose in production.** Leave `EnableDevEndpoints = false` on internet-facing deployments; enable it only on a locked-down staging box or behind an operator-only proxy rule. |

Notes:

- **`/health` and `/ready` are exempt from rate limiting, request-timing, and
  the metrics middleware by path prefix**, so probing them cheaply is fine and
  they never distort your latency histograms.
- **`/metrics` and `/dev/inspect` do not authenticate by design.** Do not rely
  on "nobody knows the URL" — treat the network rule (or the config switch) as
  the control. If a request can reach the port, it can read these unless the
  proxy blocks it.
- **`/health/rag` upholds the retrieval privacy contract**: even an operator
  reading it never sees query text — only hashed/aggregate signals. The same
  contract governs the `KnowledgeQueryRejected` audit emitted when a query
  exceeds `RagOptions.withMaxQueryChars` (query hash + length only, never
  plaintext).
- The startup config validators (visible in `/dev/inspect`'s Validators panel)
  will **warn** when an authenticated deployment runs without a rate limiter —
  see `ragRateLimitConfiguredValidator` and `RateLimitModeValidator`. Rate
  limiting is a per-query cost control for retrieval, not just a connection
  guard; configure `ServerConfig.RateLimit` or accept the exposure explicitly.

## Share-token signing key — an operator-managed secret

Every public share link (`/r/{token}`, publishable form submits, any
`IShareTokenStore` token) is HMAC-SHA256-signed with a single 32-byte key held
in the composed `ISecretStore` under the reserved `_platform` scope as
**`share_token_signing_key`**. Treat it exactly as you would a session-signing
key or an auth secret: **provision it, back it up, and know how to rotate it.**

### Pre-provision it before first boot

Set `share_token_signing_key` in the `_platform` container of whatever
`ISecretStore` the deployment composes, to a **base64url-encoded 32+ byte
random value**. On any production-shaped deployment this is not advisory — see
the refusal below.

If the key is absent, `BlobShareTokenStore` generates one with a CSPRNG and
persists it on first use. That convenience is fine for a laptop and wrong for a
deployment, because a key nobody chose is a key nobody knows to back up.

### What losing it costs

**Every outstanding share link stops working, permanently.** Verification is a
signature check against the current key, so a wiped, restored-from-blank, or
re-provisioned secret store causes the key to be silently re-minted and every
previously-issued token to fail as if tampered with. There is no recovery other
than restoring the original key value — the tokens themselves carry no
recoverable secret. Include `share_token_signing_key` in the same backup and
disaster-recovery scope as your database credentials.

### Rotation

Overwrite `share_token_signing_key` with a new base64url-encoded 32+ byte
value. Every process picks the new key up within the signing-key cache TTL
(10 minutes) — **no restart required**. All outstanding tokens then fail
verification. That is the intended effect, and it makes rotation a usable
"revoke every live share link at once" lever as well as a hygiene cadence.
There is no key-id field and no overlap window: one key per deployment, so plan
rotation against your share-link lifetimes (or re-issue the links you mean to
keep).

### Startup refusal, and the acknowledgement

`ShareTokenSigningKeyProvenanceValidator` (preflight name
`share-token-signing-key-provenance`) is **security-class**, so it runs even
under `SkipPreflight`. With a live share-token surface it reports:

| Deployment shape | Key state | Result |
|---|---|---|
| Any | Operator-provisioned | `Ok` — silent |
| `PublicBaseUrl` unset **and** `ReplicaCount = 1` | Anything | `Ok` — silent |
| `PublicBaseUrl` set **or** `ReplicaCount > 1` | Absent | **`Error` — startup refused** |
| …same, with the acknowledgement below | Absent | `Warning` naming the flag |
| …same | Present, but auto-generated by the SDK | `Warning` |

The acknowledgement is `ServerConfig.RiskAcknowledgements.AcceptEphemeralShareTokenKey = true`, or
`TOOLUP_ACCEPT_EPHEMERAL_SHARE_TOKEN_KEY=1`. It is the **non-breaking upgrade
route** for a deployment that is already running: set it, boot, and provision
the key on your own schedule. It never goes silent — the finding is reported as
a `Warning` naming the flag as the reason nothing was refused, so an opt-out
nobody remembers making cannot masquerade as a correct configuration.

### Telling a provisioned key from an auto-generated one

When the SDK mints a key it writes a marker secret,
**`share_token_signing_key_origin` = `auto-generated`**, beside it. That marker
is the only thing distinguishing the two cases — the key values are
indistinguishable — and it is what the last row of the table above reads. So:

- To **adopt** an auto-generated key: read the current value, record it in your
  secret-management system as a managed secret, then **delete the
  `share_token_signing_key_origin` marker**. The warning clears and no share
  link is invalidated.
- To **replace** it: write your own value (rotation, above). Outstanding links
  are invalidated.

A key minted before this marker existed carries none, so it reads as
operator-provisioned. That is deliberate — the store records no origin for it,
and guessing would be worse than the honest classification.

### Multiple replicas

Replicas booting together against an empty secret store used to race: each
minted a key, the last write won, and a token signed by one replica could fail
on another. The store now serialises generation within a process, re-checks the
store inside that gate, and — after persisting — **re-reads and adopts whatever
the store holds**, so a replica never signs with a key the secret store does
not have.

That narrows the window to a single store round-trip; it is not a
compare-and-set, because `ISecretStore` exposes no conditional write. The
complete fix is pre-provisioning, which is why the validator now insists on it.

## Secrets at rest — the master key, and what happens without it

Everything a deployment holds on a user's behalf that is not data ends up in
`ISecretStore`: BYOK provider API keys entered through the settings UI, OAuth
refresh and cached access tokens, webhook signing secrets, per-tenant
credentials. **Whether any of it is encrypted where it lands depends entirely
on which store is composed**, and the SDK's own default is not one that
encrypts.

### The three postures, and which one you are in

| Composed store | `TOOLUP_SECRET_STORE` | Encrypted at rest? |
|---|---|---|
| `FileSecretStore` (the SDK default when nothing else is composed) | `file` | **No** — flat JSON on disk |
| `EnvironmentSecretStore` | `env` | **No** — process environment, read-only |
| `EncryptedSecretStore` over `FileSecretStore`, no master key | unset / `encrypted` | **No** — the wrapper passes values through unchanged |
| `EncryptedSecretStore` over `FileSecretStore`, master key set | unset / `encrypted` | Yes — AES-256-GCM envelope per secret |
| A KMS companion (Key Vault / Secrets Manager / Secret Manager / Vault) | the companion's name | Yes — the service's own managed encryption |

The fourth row is the one that surprises people. `EncryptedSecretStore` is a
decorator: with `TOOLUP_SECRETS_MASTER_KEY` unset it writes plaintext and says
so once, at boot. That is a reasonable development default and a poor
production one.

### Provisioning the master key

Generate one 32-byte key, base64-encoded, once per deployment —
`EncryptedSecretStore.generateMasterKey ()` returns exactly that shape — and
set it as `TOOLUP_SECRETS_MASTER_KEY`. Treat it as you would a database
credential: provision it through your secret-management system, back it up,
and know how to rotate it. **Losing it loses every secret encrypted under it**
— there is no recovery path, because there is no second copy by design.

Rotation is `EncryptedSecretStore.rotateScope`, per scope, decrypting under the
old key and re-encrypting under the new; run it before you change the env var,
then restart. Values that are not envelopes (legacy plaintext written before
the key existed) are left alone, so rotation is safe to re-run and safe to run
mid-migration.

Note the key alone is not enough: the decorator has to be composed. A
deployment on a raw `FileSecretStore` with `TOOLUP_SECRETS_MASTER_KEY` set is
still writing plaintext, and used to pass preflight while doing it.

### The preflight refusal

`secret-store-at-rest-posture` is a **security-class** validator: it inspects
the store that was actually composed and **refuses startup** whenever the
deployment requires authentication and that store does not encrypt at rest.
Security-class means `ServerConfig.SkipPreflight = true` does not bypass it —
the boolean that skips slow connectivity probes must not also be able to turn
off the check standing between a deployment's credentials and a readable disk.

A store the SDK has never heard of — a companion, or your own implementation —
answers for itself by implementing `ISecretStoreAtRestPosture`, a small
optional interface returning `EncryptsAtRest` / `PlaintextAtRest` /
`UnknownAtRest`. A store that implements nothing is treated as not encrypting
and is named in the refusal as *undeclared* rather than as plaintext: the
guard does not assert what nobody established.

### The acknowledgement, and when it is the right answer

Set `TOOLUP_ACCEPT_PLAINTEXT_SECRETS=1` (or, equivalently,
`ServerConfig.RiskAcknowledgements.AcceptPlaintextSecretsWhenAuthRequired = true`; the older
`TOOLUP_ACCEPT_PLAINTEXT_SECRETS_IN_AUTH_MODE=1` spelling sets the same field)
and the refusal becomes a warning that names the acknowledgement as the reason
nothing was refused. The deployment boots, and preflight keeps reporting the
posture rather than going quiet — an opt-out nobody remembers making is worse
than no opt-out at all.

It is the right answer when the **medium** provides the encryption the store
does not: full-disk encryption on the volume holding `secrets*.json`, an
encrypting block device, a KMS-managed bucket behind a blob-backed store. It
is the wrong answer as a way past a failing boot — the credentials really are
readable by anything that can read the medium.

### Recommended production posture

In order of preference: a **KMS-backed companion** (`TOOLUP_SECRET_STORE=azure-key-vault`
/ `aws-secrets-manager` / `gcp-secret-manager` / `vault`), which puts key
custody outside the deployment entirely; failing that, `EncryptedSecretStore`
with a provisioned, backed-up `TOOLUP_SECRETS_MASTER_KEY`. Reach for the
acknowledgement only with a specific medium-level control in mind, and record
which one in your deployment notes — the next operator reading the warning
will need it.

## Placeholders and unresolved references — refused at boot, by name

A provisioning step that cannot fill a setting yet writes a **placeholder** for
an operator to replace, and a host that cannot resolve a reference hands the
process the reference text itself: App Service passes a Key Vault or App
Configuration reference it failed to read through verbatim, as the literal
`@Microsoft.KeyVault(...)` or `@Microsoft.AppConfiguration(...)`. Both are
non-empty, so every presence check passes, and the failure surfaces later and
elsewhere with nothing naming the setting. A check outside the process cannot
catch it either: it can read the vault, never what the process received.

The `config-placeholders` preflight validator **refuses startup** when a key the
configuration registry knows resolves (environment, manifest or profile) to a
value that **begins with** a marker, compared case-insensitively after trimming.
The refusal names each such key, the layer it came from and the marker; it never
shows the value. A value that merely contains a marker's word further in is an
ordinary value and is not refused, and a variable the registry does not know is
not inspected.

The marker convention:

| Marker | What it means |
|---|---|
| `pending-operator:` | A provisioning placeholder. Write it, with a note after the colon, into any setting a script provisions but an operator must fill. |
| `@Microsoft.KeyVault(` | A Key Vault reference the host could not resolve. |
| `@Microsoft.AppConfiguration(` | An App Configuration reference the host could not resolve. |

A deployment whose own provisioning writes a different placeholder adds its
prefixes with `TOOLUP_CONFIG_PLACEHOLDER_MARKERS` (comma-separated, for example
`TODO:,changeme`). The additions extend the built-in set; they never replace it.
When the refusal names a Key Vault reference after the vault already holds the
secret, the host is still serving a cached resolution: fix or re-save the
reference and restart the app so the host resolves it again.

## Boolean flags — which ones refuse a typo

Every boolean environment key is read by one of two parsers, chosen by what
`true` does. The same tokens are accepted by both (`1` / `true` / `yes` / `on`,
case-insensitive, surrounding whitespace ignored); what differs is what they do
with anything else. A value that is only whitespace counts as unset.

A key whose `true` turns a protection or a behaviour **on** takes the strict
parser: a malformed value (`Ture`, `enabled`, `2`) **stops startup**, naming the
key, the value as written and the accepted set. A key whose `true` **disables**
a check or acknowledges a refusal (every `TOOLUP_ACCEPT_*` escape hatch,
`TOOLUP_SKIP_PREFLIGHT`) takes the lenient one: a malformed value reads as
`false`, so the check keeps running. Every boolean key, its direction and its
default are in the [generated table](#config-keys--directions-and-boot-seal-coverage).

The strict keys also accept `0` / `false` / `no` / `off`.

The split exists because a typo has a different cost in each direction. A
mistyped `TOOLUP_REQUIRE_HTTPS` that read as `false` would run the server
without the HTTPS requirement and say nothing; a mistyped
`TOOLUP_ACCEPT_*` that reads as `false` only leaves a refusal standing, which
is the safe failure. A new flag takes the strict parser when `true` turns
something on, and the lenient one when `true` switches a check off.

One escape hatch lowers its refusal in one place only. `TOOLUP_ACCEPT_UNSEALED_START`
lets a host whose composition declares a signed start start with no sealed deploy
record, and only in a local loopback run: set to `true` in a container, a Kubernetes
pod, with more than one replica, with any listen address off loopback (however it is
set: `SERVER_BIND_ADDRESS`, `ASPNETCORE_URLS` / `DOTNET_URLS` / `urls`, or
`Kestrel:Endpoints`) or with a public base URL, it **stops startup** (`unsealed-start`, an error, never a warning), whether or
not the composition declares a signed start. It never relaxes a deploy record that
is supplied, and an allowed start is still recorded as `unsealed`.

Upgrading a deployment whose environment may hold a malformed strict value:
[`docs/migrations/868-hardening-flags-fail-loud.md`](docs/migrations/868-hardening-flags-fail-loud.md).

## Union keys — which ones refuse a typo

The boolean rule above, applied to the keys whose value selects a case (Phase
1051). Every one of them is matched after trimming surrounding whitespace,
case-insensitively; a whitespace-only value counts as unset, and unset keeps
the configured value. What differs is a value that is none of the key's
tokens. The question is the boolean one: an unrecognised token keeps the
configured value, so what could that leave?

- **Protective** — a mistyped token could leave a protection or a behaviour
  the operator asked for switched off (`TOOLUP_SECURITY_HARDENING=stric` would
  boot unhardened, `TOOLUP_REQUIRE_DIRECTORY_PROOF_FOR_DIRECT_ADD=ture` with no
  proof). The value **stops startup**, naming the key, the value as written and
  the accepted tokens.
- **Permissive** — every token the environment can select only switches
  something off, so keeping the configured value is the safe failure. The value
  logs a warning naming the accepted tokens, and the configured value stands.

An unrecognised token on a `TOOLUP_ACCEPT_*` escape hatch is not a union key —
it is a lenient boolean and still reads as `false` — but it is now reported as a
`Warning` row in the startup preflight (`escape-hatch-token`), naming the key and
the value, so the typo is on the first line an operator reads rather than
inferred from the refusal it failed to acknowledge.

Every union key, its direction, its tokens and its default are in the
[generated table](#config-keys--directions-and-boot-seal-coverage).

Upgrading a deployment whose environment may hold a mistyped union token:
[`docs/migrations/1051-redesign-a-defects-composition-and-config.md`](docs/migrations/1051-redesign-a-defects-composition-and-config.md).

## Config keys — directions and boot-seal coverage

The tables below are generated from the config-key registry
(`ConfigKeys.keys` in `src/ToolUp.Platform.Core/Shared/Types/ConfigKeyDescriptor.fs`),
the same entries `ServerConfig.fromEnv` takes each key's parser, default and
bounds from, so they cannot disagree with what the server binds. A key read by
build, test or analyzer tooling rather than by a running server is left out.

The boot seal covers the configuration a deployment states, not only what it
composed: every key the registry marks seal-relevant enters it, rendered from
its resolved value (environment, then manifest, then profile), with an unset
key rendered as its default. A change to any of them is reported as drift
against the sealed binding. A binding sealed before this coverage existed
reports the keys as unrecorded rather than as drift, and re-sealing once
records them.

<!-- BEGIN GENERATED: config-key directions and seal coverage. Regenerate with `dotnet run --project Build.fsproj -- GenerateConfigReference`; do not edit by hand. -->

### Boolean keys

| Key | A malformed value | Default |
|---|---|---|
| `TOOLUP_ACCEPT_ANONYMOUS_MODE_WITH_AI` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_EPHEMERAL_RAG_INDEX` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_EPHEMERAL_SHARE_TOKEN_KEY` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_FORWARDED_HEADERS_FROM_ANY_PROXY` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_HEADER_AUTH_IN_AUTH_MODE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_INMEMORY_OAUTH_STATE_MULTI_INSTANCE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_INMEMORY_SHARE_TOKEN_RATE_LIMITER_MULTI_INSTANCE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_INPROCESS_INGESTION_MULTI_INSTANCE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_INPROCESS_SCHEDULER_MULTI_INSTANCE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_INVITE_BY_EMAIL_WITHOUT_DIRECTORY` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_LOCAL_EMBEDDER_AT_SCALE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_LOCAL_FALLBACK` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_NO_RATE_LIMIT_IN_AUTH_MODE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_PENDING_INVITE_STORE_MULTI_INSTANCE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_PLAINTEXT_SECRETS` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_PLAINTEXT_SECRETS_IN_AUTH_MODE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_PLAIN_DISCLOSURE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_QUERYPARAM_SSE_AUTH_IN_AUTH_MODE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_SAMESITE_ONLY_CSRF_IN_AUTH_MODE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_SHARED_EMBEDDING_CACHE_IN_TEAM_MODE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_STICKY_ROUTED_AI_MULTI_INSTANCE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_UNBOUND_AUDIENCE_IN_AUTH_MODE` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_UNLIMITED_EVENT_RETENTION` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_UNSEALED_START` | reads as `false` (permissive) | `false` |
| `TOOLUP_ACCEPT_UNSIGNED_PUBLISHABLE` | reads as `false` (permissive) | `false` |
| `TOOLUP_AI_PROBE_ON_STARTUP` | reads as `false` (permissive) | `false` |
| `TOOLUP_ALLOW_DEV_ADMIN_BOOTSTRAP` | reads as `false` (permissive) | `false` |
| `TOOLUP_AUDIT_ADMIN_REQUIRED` | reads as `false` (permissive) | `false` |
| `TOOLUP_BACKFILL_MISSED_TICKS` | **stops startup** (protective) | `false` |
| `TOOLUP_ENABLE_CITATION_DEV_ENDPOINT` | **stops startup** (protective) | — |
| `TOOLUP_ENABLE_DEV_ENDPOINTS` | **stops startup** (protective) | `false` |
| `TOOLUP_ENTRA_DIRECTORY_ENABLED` | reads as `false` (permissive) | `false` |
| `TOOLUP_EVENT_TRIGGER_CATCHUP` | **stops startup** (protective) | `false` |
| `TOOLUP_GITHUB_AUTH` | reads as `false` (permissive) | `false` |
| `TOOLUP_GITHUB_FETCH_PRIMARY_EMAIL` | reads as `false` (permissive) | `false` |
| `TOOLUP_HEALTH_STATE_TRACKING` | **stops startup** (protective) | `false` |
| `TOOLUP_INCLUDE_PLATFORM_DEFAULTS` | **stops startup** (protective) | `true` |
| `TOOLUP_LDAP_ALLOW_PLAINTEXT` | reads as `false` (permissive) | `false` |
| `TOOLUP_LDAP_ALLOW_UNTRUSTED_CERT` | reads as `false` (permissive) | `false` |
| `TOOLUP_LDAP_AUTH` | reads as `false` (permissive) | `false` |
| `TOOLUP_LDAP_NESTED_GROUPS` | reads as `false` (permissive) | `true` |
| `TOOLUP_MIGRATE_WEBHOOK_SECRETS` | **stops startup** (protective) | `false` |
| `TOOLUP_MODULE_BINDING_ALLOW_UNBOUND` | **stops startup** (protective) | `true` |
| `TOOLUP_NOTIFY_INVITER_ON_INVITE_EXPIRY` | **stops startup** (protective) | `false` |
| `TOOLUP_OIDC_ADMIT_TEAM_MEMBERS` | **stops startup** (protective) | `false` |
| `TOOLUP_RAG_REFUSE_ON_INDEX_CORRUPTION` | reads as `false` (permissive) | `false` |
| `TOOLUP_REQUIRE_HTTPS` | **stops startup** (protective) | `false` |
| `TOOLUP_SKIP_PREFLIGHT` | reads as `false` (permissive) | `false` |
| `TOOLUP_STRICT_CONFIG` | reads as `false` (permissive) | `false` |
| `TOOLUP_TRUST_FORWARDED_HEADERS` | **stops startup** (protective) | `true` |

### Union keys

| Key | Direction | Accepted tokens | Default |
|---|---|---|---|
| `TOOLUP_AD_ANALYTICS` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_ASSET_STORE` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_AUDIT_FAILURE_POLICY` | protective — **stops startup** | log, logandcontinue, refuse, refuseaction, degrade, degradetofile | `log` |
| `TOOLUP_AUDIT_LOG` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_AUTH_COOKIE_ISSUANCE` | permissive — keeps the default | enabled, on, 1, disabled, off, 0 | `disabled` |
| `TOOLUP_AUTH_MODE` | protective — **stops startup** | oidc | — |
| `TOOLUP_BLOB_STORAGE` | permissive — keeps the default | local, azure, s3, gcs | `local` |
| `TOOLUP_COLUMN_MAPPING` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_COMPOSITION_HOT_SWAP` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_COMPUTE_BUDGET` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_CONFIG_DRIFT_DETECTION` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_CONSENT_AUDIT` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_CONSENT_STATE_STORE` | protective — **stops startup** | no, off, disabled, inmemory, in-memory, entity, entity-backed | `off` |
| `TOOLUP_CONVERSATION_STORE` | protective — **stops startup** | no, off, disabled | `no` |
| `TOOLUP_DATA_INGESTION` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_DATA_SUBJECT_REQUESTS` | permissive — keeps the default | disabled, no, off | `disabled` |
| `TOOLUP_DEPLOYMENT_READINESS` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_DEPLOYMENT_VERIFICATION` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_DISTRIBUTED_LOCK` | permissive — keeps the default | inprocess, in-process, redis | `inprocess` |
| `TOOLUP_ENTITY_OUTBOX` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_ENTITY_STORE` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_EVENT_STORE` | protective — **stops startup** | inmemory, in-memory, persistent | `inmemory` |
| `TOOLUP_EXTERNAL_CONTACT_STORE` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_FACT_STORE_SCHEMA` | protective — **stops startup** | auto-migrate, verify-only | `auto-migrate` |
| `TOOLUP_FACT_STORE_SIGN_IN` | protective — **stops startup** | connection-string, renewed-credential | `connection-string` |
| `TOOLUP_JOB_SCHEDULER` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE` | protective — **stops startup** | halfvec, vector | `halfvec` |
| `TOOLUP_KNOWLEDGE_STORE_SCHEMA` | protective — **stops startup** | auto-migrate, verify-only | `auto-migrate` |
| `TOOLUP_LINEAGE` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_LINEAGE_DURABILITY` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_LOG_FORMAT` | permissive — keeps the default | text, json | `text` |
| `TOOLUP_LOG_LEVEL` | permissive — keeps the default | trace, debug, info, warn, warning, error | `info` |
| `TOOLUP_MAPPING_DRYRUN_BLOCK` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_METRICS_ENDPOINT` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_NOTIFICATION_CHANNEL` | permissive — keeps the default | inprocess, in-process, redis | `inprocess` |
| `TOOLUP_OAUTH_REFRESHER` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_PLATFORM_KNOWLEDGE_BASE` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_PROCESS_PROFILE` | protective — **stops startup** | allinone, all-in-one, web, webonly, worker, workeronly, dispatcher, dispatcheronly | `allinone` |
| `TOOLUP_PUBLIC_RENDERING` | protective — **stops startup** | no, off, disabled | `no` |
| `TOOLUP_RATE_LIMITER` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_RATE_LIMIT_STORE` | protective — **stops startup** | no, off, disabled, inmemory, in-memory, external | `no` |
| `TOOLUP_REQUIRE_DIRECTORY_PROOF_FOR_DIRECT_ADD` | protective — **stops startup** | enabled, on, yes, true, 1, disabled, off, no, false, 0 | `disabled` |
| `TOOLUP_RESULT_STORE` | protective — **stops startup** | no, inmemory, in-memory, persistent | `no` |
| `TOOLUP_SECRET_STORE` | permissive — keeps the default | encrypted, file, env, azure-key-vault, aws-secrets-manager, gcp-secret-manager, vault | `encrypted` |
| `TOOLUP_SECURITY_HARDENING` | protective — **stops startup** | no, off, disabled, default, on, strict | `no` |
| `TOOLUP_SERVERLESS_HOST` | protective — **stops startup** | kestrel, serverless | `kestrel` |
| `TOOLUP_SHARE_TOKEN_STORE` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_SMOKE_TEST` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_SMTP_RECIPIENTS` | protective — **stops startup** | to, bcc | `to` |
| `TOOLUP_SSE_AUTH` | permissive — keeps the default | cookie, cookies, cookieonly, fallback, queryparam | `fallback` |
| `TOOLUP_STATIC_PATH_BEHAVIOUR` | permissive — keeps the default | warn, require, requireexist, require-exist, skip, skipsilent, skip-silent | `warn` |
| `TOOLUP_TEAM_CREATION_POLICY` | protective — **stops startup** | platformadminonly, platform-admin-only, admin, anyauthenticateduser, any, authenticated | `platformadminonly` |
| `TOOLUP_USAGE_METERING` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |
| `TOOLUP_WEBHOOKS` | protective — **stops startup** | enabled, on, yes, disabled, no, off | `disabled` |

### Boot seal coverage

200 keys are sealed by value. 8 secrets are sealed by presence only (set or unset), so the credential is never written into the seal: `TOOLUP_ADMIN_TOKEN`, `TOOLUP_AZURE_STORAGE_CONNECTION_STRING`, `TOOLUP_GCS_CREDENTIALS_JSON`, `TOOLUP_MODULE_BINDING_ANCHORS`, `TOOLUP_REDIS_CONNECTION`, `TOOLUP_SECRETS_MASTER_KEY`, `TOOLUP_SMOKE_TOKEN`, `TOOLUP_SMTP_PASSWORD`.

The 24 keys in the reference's Build & tooling section are not sealed: they are read by build, test and analyzer tooling, never by a running server. Nor are these, so changing one is not drift:

| Key | Why it is not sealed |
|---|---|
| `TOOLUP_CONFIG_PLACEHOLDER_MARKERS` | a preflight input: it changes what a boot refuses, not what is composed |
| `TOOLUP_LOG_FORMAT` | log shape, changed on a live deployment without changing what it composes |
| `TOOLUP_LOG_LEVEL` | log verbosity, turned up and down on a live deployment without changing what it composes |
| `TOOLUP_REPLICA_COUNT` | scaling changes it without changing what is composed |
| `TOOLUP_TRACE_CATEGORIES` | log verbosity, turned up and down on a live deployment without changing what it composes |

<!-- END GENERATED: config-key directions and seal coverage -->

## Steady-state storage cost

Two SDK subsystems produce residue that is **reclaimed only by a scheduled
job**. Neither is a leak in the "grows with traffic" sense — both grow with
*deletion* and *failure* — but both are unbounded over a deployment's lifetime,
and neither reclaims anything at all unless `ServerConfig.JobScheduler` is set
to `InProcessJobScheduler` (or a distributed scheduler companion). A deployment
that composes the schedule and leaves the scheduler off has declared a job that
can never fire; startup warns, and nothing else tells you.

| Residue | What produces it | Reclaimed by | Composed with | Default cadence |
|---|---|---|---|---|
| **Orphaned content blobs** — `{container}/objects/_content/{hash}.data` with no metadata referencing them | A `IDataObjectStore.Save` that wrote its content blob and then died (crash, pod kill, storage error) before writing its metadata blob | `platform.data-object-orphan-sweep` | `ServerApp.withDataObjectOrphanSweep` | Daily 02:00 UTC, 24h grace |
| **Vector-index tombstones** — soft-deleted chunks carrying `_deletedAt` | `IVectorStore.DeleteChunk`, i.e. every document deletion and re-ingestion | `IVectorStore.Vacuum` on a schedule | `RagOptions.withVacuumSchedule` | Daily 03:00 UTC, 7-day retention |

The two cadences are deliberately an hour apart so the reclaim passes do not
contend for the same backing store in the same minute.

### Orphaned content blobs

`IDataObjectStore.Save` writes the content blob **first** and the metadata blob
second — it must, because the metadata names a content hash that has to already
exist. If the process dies between the two writes, the content blob survives
with nothing referencing it. Nothing reclaims it on its own: the in-band orphan
GC runs only on `Delete` / `Evict` / `Erase`, and the object whose save died was
never created, so it is never deleted.

Two consequences, and the second is the one to weigh:

- **Storage cost.** Accrues at the rate of crash-during-save. Small per event,
  unbounded over time.
- **Erasure completeness.** A subject-erasure pass (`IDataObjectStore.Erase`,
  the DSR pipeline) walks *metadata* to decide what to remove or redact.
  Content whose metadata write never landed is invisible to it, so a subject's
  bytes can outlive the erasure that was meant to remove them.

```fsharp
ServerApp.empty
|> ServerApp.withConfig { config with JobScheduler = InProcessJobScheduler }
|> ServerApp.withDataObjectOrphanSweep (
    DataObjectOrphanSweepPolicy.forScopes scopeIds
    |> DataObjectOrphanSweepPolicy.withOrphanSweepSchedule "0 2 * * *"
    |> DataObjectOrphanSweepPolicy.withOrphanSweepGracePeriod (TimeSpan.FromHours 24.0))
```

- **`scopeIds` is explicit, and has to be.** `IBlobStorage` has no
  cross-container enumeration and the SDK does not enumerate tenants, so the
  sweep cannot discover the containers it should visit. Pass the deployment's
  own scope list. An empty list schedules nothing — which is honest, where
  silently defaulting to `_platform` would look composed while sweeping a
  container that holds no data objects.
- **The grace window is not tuning, it is correctness.** A content blob with no
  metadata is indistinguishable from an in-flight `Save` that has not reached
  its metadata write yet. Reclaiming eagerly deletes live content out from
  under a concurrent writer. `withOrphanSweepGracePeriod` therefore clamps
  upward to a 5-minute floor; shorten it only if you know your `Save` latency
  bound, and never to zero.
- **Each run reaches exactly one scope's container.** Reclaims emit one
  `OrphanedContentBlobReclaimed` audit row per blob (content hash, bytes, age)
  plus one `OrphanSweepCompleted` summary per run that removed something, so
  "what did the sweep take, and when" is answerable from the audit trail alone.
  A run that reclaimed nothing writes no rows.
- **A blob the store refused to delete stays listed** and the next run retries
  it; the job reports that run as a transient failure rather than a success.

If you accept the residue — a short-lived deployment, an ephemeral store, a
backing bucket with its own lifecycle rules — compose
`ServerApp.withDataObjectOrphanSweep DataObjectOrphanSweepPolicy.disabled`. It
schedules nothing and registers nothing but the acknowledgement, and it silences
the `data-object-orphan-sweep` preflight warning. Leaving the warning in place is
also a legitimate choice; it never blocks startup.

### Vector-index tombstones

`IVectorStore.DeleteChunk` soft-deletes. Without a scheduled vacuum, tombstones
are reclaimed only when an operator calls `IVectorStore.Vacuum` by hand, so a
long-running replica's memory grows without bound. See the `rag-tombstone-vacuum-schedule`
validator and `docs/rag/concepts.md` (Background services) for the full contract.
