# ToolUp Platform — security rules

**RulesetVersion:** `0.11.0`
**Applies to:** the `ToolUp.*` NuGet packages published at version `0.11.0`
**Status:** current
**Last reviewed:** 2026-07-28 (every evidence path verified to resolve on this date)
**Canonical path:** `/security/rules/0.11/`
**License:** Apache-2.0 — this document and the source it cites are public

---

## What this document is

ToolUp Platform is a modular F# full-stack SDK for building multi-tenant
analytical applications. This document states, rule by rule, **what the SDK
enforces** — and cites, for every rule, the file in the public source tree where
that enforcement lives.

It exists so that a compliance officer, security reviewer, or vendor-risk
assessor can answer a security questionnaire about a product built on this SDK
**without contacting the maintainers and without reading the source tree end to
end**. Each rule is written to be quotable in a questionnaire response and
verifiable by a reviewer with nothing more than a clone of the repository at the
matching version tag.

**There are no aspirational rules in this document.** A control that is planned,
partial, or unenforced is either absent or listed in
[§10 Out of scope and known limitations](#10-out-of-scope-and-known-limitations).
If you find a rule whose evidence does not support it, that is a defect — report
it via [`SECURITY.md`](../../SECURITY.md).

### What this document is *not*

- **Not a certification.** Nothing here asserts SOC 2, ISO 27001, HIPAA, or any
  other attestation. Certification is a property of a deployment and the
  organisation operating it, never of an SDK.
- **Not legal advice.** Where the document names a regulation, it describes a
  mechanism, not an obligation.
- **Not a statement about any particular deployment.** A product built on this
  SDK composes companions, adds its own application modules, and chooses its own
  configuration. This document is the floor beneath that product, not the whole
  of it. See [§How to apply this to a deployment](#how-to-apply-this-to-a-deployment).

---

## How to read a rule

Every rule has three parts and one label.

> **RULE-ID — Statement of the rule.**
> *Enablement:* one of the three labels below.
> What it means in practice.
> **Evidence:** repository-relative paths.

**Enablement labels** — a reviewer should read these first, because they decide
whether a rule is a property of the SDK or a configuration item to verify in the
deployment under review:

| Label | Meaning | What a reviewer should do |
|---|---|---|
| **Always on** | Structural. Cannot be turned off by configuration, and in several cases cannot be turned off even by the preflight-skip escape hatch. | Accept as a property of the SDK version. |
| **Default on** | Active in a stock composition; an operator can weaken it, and doing so is an explicit, named configuration act. | Ask the deployment to evidence that it has not been weakened. |
| **Opt-in** | Substrate that exists and is contract-tested, but is inert until the deployment composes it. | Ask the deployment whether it is composed. The rule says what you get if it is. |

The **Opt-in** label is not a hedge — it is a deliberate design commitment. The
SDK's Guiding Principles 11 and 13 require that a new capability defaults to its
prior behaviour and that a deployment which does not use a subsystem pays nothing
for it. The consequence for a reviewer is that an opt-in control is a question
for the *vendor of the product*, not for the SDK.

### Evidence conventions

- Every path is **repository-relative** and resolvable in the public
  Apache-2.0 repository at the tag matching this RulesetVersion.
- A `Phase NN` label denotes a unit of shipped work; the label appears in the
  repository's own commit messages and migration documents, so
  `git log --oneline --grep "Phase NN"` resolves it. The **file path** is the
  primary evidence; the phase label is a convenience for locating the change
  that introduced it.
- `docs/migrations/*.md` entries are the consumer-facing change notes. Where a
  rule changed a default, the migration entry states exactly what changed and
  what a deployment must do — these are useful to a reviewer assessing whether a
  deployment on an older version has the control at all.

---

## How these rules are verified

The SDK's security posture is machine-checkable in four independent ways. A
reviewer who wants to go beyond reading this document should use these rather
than auditing source by hand.

### Startup preflight — misconfiguration refuses to boot

`IConfigValidator` implementations run once at the end of composition, **before
the server binds its port**. An `Error`-severity finding raises
`ConfigPreflightFailedException` and the process never serves a request. There
are approximately fifty shipped validators; the security-relevant ones are cited
individually throughout this document.

The escape hatch matters and is deliberately narrow: `SkipPreflight` suppresses
only the **external-probe** class of validators (those that reach out to a
network dependency). Validators marked `ISecurityClassValidator` or
`IStructuralClassValidator` run regardless — a deployment cannot skip its way
past a security rule.

**Evidence:** `src/ToolUp.Platform.Core/Shared/IConfigValidator.fs` ·
`src/ToolUp.Platform.Server/Server/ConfigValidatorAggregator.fs` ·
`src/ToolUp.Platform.Server/Server/Compose/ComposeConfigValidators.fs` ·
`docs/platform/composition-roots.md` (§"What `SkipPreflight` skips — and what it
never skips") · `docs/migrations/281-composition-preflight.md` ·
`docs/migrations/327-security-class-validator-property.md`

### Contract test packs — one conformance bar for every implementation

Every extension-point interface ships an executable contract pack. Any
implementation — first-party, third-party, or one written by the deployment —
can be run against the same bar. Eighty-nine packs ship at this version,
including `IPermissionStoreContract`, `ISubjectResolverContract`,
`IShareTokenStoreContract`, `ISecretStoreContract`, `IAuditSinkContract`,
`IDataSubjectRequestContract`, `IClientToolAuthorizerContract`,
`StoreIdSanitisingContract`, and `FailClosedContract`.

**Evidence:** `src/ToolUp.Platform.Tests/Contracts/` (89 packs) ·
`docs/platform/portability-rules.md` (§"Conformance bar")

### Machine-readable manifests, gated by golden baselines in CI

Four aspects of a composition are emitted as machine-readable JSON and diffed
against a committed baseline in the test suite. The one that matters most to a
security reviewer is the **authorization-surface manifest**: it enumerates every
externally reachable entry point with its normalised authorization requirement,
classified as `ExplicitRequirement`, `InheritedDefaultDeny`, `GatedInHandler`, or
`AnonymousReachable`. **A change that makes a new endpoint anonymously reachable
fails the build**, so an accidental exposure cannot ship quietly.

`GatedInHandler` (Phase 627) is the declared middle ground: anonymous at the
attribute layer, but the component states that its handler performs the check.
It exists because the headline `AnonymousReachable` set was **overstating**
exposure — several shipped records are blanket-anonymous by attribute while
genuinely gated inside the handler, and thirty-odd such entries in the headline
list are how a real open door stops standing out. It is deliberately ranked
*below* `InheritedDefaultDeny`: the dispatcher does let the caller through, and
nothing in the manifest can verify handler code, so losing a declared gate still
diffs as a critical weakening. A reviewer reads the `gate:in-handler=…` token to
see what was claimed, and verifies it themselves.

**Evidence:** `src/ToolUp.Platform.Server/Server/AuthorizationSurface.fs` ·
`src/ToolUp.Platform.Tests/InProcess/ContentAdminAuthorizationTests.fs` (§G) ·
`composition-baselines/authorization-surface-baseline.json` ·
`composition-baselines/composition-baseline.json` ·
`composition-baselines/data-footprint-baseline.json` ·
`composition-baselines/event-topology-baseline.json` ·
`src/ToolUp.Platform.Tests/Composition/CompositionBaselineTests.fs` ·
`docs/migrations/438-authorization-surface.md`

### The composition rule set is itself published as versioned data

The invariants the composition validator enforces are not buried in imperative
code — they are declared as data (rule code, severity, class, description, pure
evaluator) and exported as a manifest. `classifiedRuleManifest` additionally
publishes each rule's **class**, which is precisely what an external checker
needs in order to know which invariants `SkipPreflight` can never disable.

Each rule carries its own semantic version, and corrections to a published rule
are distributed through a committed **errata channel** rather than by silently
editing history. The errata file currently ships empty — no rule has yet needed
a correction — which is itself the useful signal.

**Evidence:** `src/ToolUp.Platform.Server/Server/CompositionValidator.fs`
(`ruleManifest`, `classifiedRuleManifest`) ·
`src/ToolUp.Platform.Server/Server/CompositionRuleVersioning.fs` (per-rule
`RuleVersion` / `RuleVersionBump` + errata loader) ·
`rule-errata/README.md` · `rule-errata/composition-rule-errata.json` ·
`composition-baselines/rule-manifest-baseline.json` ·
`src/ToolUp.Platform.Server/Server/DataFootprint.fs` and
`src/ToolUp.Platform.Server/Server/EventTopology.fs` (two further preflight
families exporting their own classified manifests) ·
`docs/migrations/294-invariant-rule-manifest.md` ·
`docs/platform/composition-roots.md`

### Optional shift-left analyzer

A Roslyn-equivalent F# analyzer reproduces the runtime authorization classifier's
matching at compile time, so an unclassified API method is a build error in CI
rather than a startup refusal in staging.

**Evidence:** `src/ToolUp.Remoting.Analyzers/Analyzer.fs` ·
`src/ToolUp.Remoting.Analyzers/Recognition.fs` (diagnostic `TUR0001`) ·
`docs/migrations/195-compile-time-analyzer-auth-audit-attributes.md`

---

## 1. Tenant isolation

The SDK's central structural claim: a handler cannot read another tenant's data
by forgetting to filter, because it never had the opportunity to filter in the
first place. Isolation is carried by the type system and the scope resolver, not
by a "remember to add the WHERE clause" convention. This is Guiding Principle 4.

> **TI-1 — The storage scope is derived from the resolved subject; handler code
> cannot synthesise it.**
> *Enablement:* Always on.
> Each request resolves to a typed `Subject` (one of four kinds: anonymous,
> user, team member, claim bearer). A `StorageScope` is derived from that
> `Subject` by the resolver and flows to the stores. A handler receives the
> scope; it cannot construct one for a tenant other than the one the request
> resolved to, and no shipped store method accepts an unresolved scope.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/Types/Subject.fs` (the four
> subject kinds) ·
> `src/ToolUp.Platform.Core/Shared/Types/StorageScope.fs` ·
> `src/ToolUp.Platform.Core/Shared/Interfaces/ISubjectResolver.fs` ·
> `src/ToolUp.Platform.Server/Server/Scope/DefaultSubjectResolver.fs` ·
> `src/ToolUp.Platform.Server/Server/Scope/StorageScopeResolver.fs` (the four
> shipped resolvers and the container-prefix construction) ·
> `src/ToolUp.Platform.Server/Server/Middleware.fs` (`Middleware.fromSubject`) ·
> `src/ToolUp.Platform.Tests/Contracts/ISubjectResolverContract.fs` ·
> `docs/platform/surfaces.md`
>
> **The rule extends to background jobs.** A job runs under the scope the
> platform resolved when it was scheduled, and two controls stop a scheduling
> caller from pointing it at another scope:
>
> - The job API schedules (`Schedule`) only a handler the deployment declared
>   wire-schedulable, and none is declared by default. An undeclared handler
>   gets the answer an unknown name gets, so the wire cannot schedule or
>   discover a platform handler. `TriggerOnce` fires an existing job in the
>   caller's own scope and cannot choose its handler or payload.
> - The job API serves no caller whose scope is the platform container, and a
>   handler whose payload names a target scope, container or descriptor refuses
>   one that is not its job's own before it acts. A registration forged in the
>   job store is therefore refused at execution as well as at scheduling. The
>   one exception is a job registered under the platform container, which may
>   name a tenant (the OAuth token refresh).
>
> **A tenant cannot stop platform work in its own scope.** The platform
> registers some of its own jobs under a tenant's scope (the offboarding
> grace-period poll, the tenant lifecycle run, data-ingestion runs, the
> provider token refresh and status probe, data-subject exports, retention and
> orphan sweeps, fact recomputation and coherence checks, narrative runs,
> asset derivatives, ingestion retries, report renders), and the shipped
> companions register two more families under the tenant scopes a deployment
> lists (the declared-delivery watch in `ToolUp.DataSources.Common`, from
> data-sources 0.40.1; the Google channel and Microsoft subscription renewals
> in `ToolUp.Calendar.Google` and `ToolUp.Calendar.Microsoft`, from calendar
> 0.39.4). Each such handler is
> declared protected where it is registered (`declareProtected`), and the job
> API answers `Cancel`, `Disable` and `Enable` on a protected handler's job with
> a fixed refusal (`ProtectedHandlerRefusal`, an `Error`, not an exception) for
> every caller but a platform administrator. The job is read in the caller's
> own scope, so a job id from another scope is answered as an unknown id and
> the refusal reveals nothing about it. A handler cannot be declared both
> wire-schedulable and protected: the composition is refused.
>
> **Evidence (jobs):**
> `src/ToolUp.Platform.Server/Server/JobApiHandler.fs`
> (`declareWireSchedulable`, `declareProtected`) ·
> `src/ToolUp.Platform.Server/Server/Compose/ComposeTenantLifecycle.fs` and
> `src/ToolUp.Platform.Server/Server/Compose/ComposeJobs.fs` (the platform's
> own declarations) ·
> `src/DataSources/Common/DeclaredDelivery.fs` (`withDeclaredDataSources`),
> `src/Calendar/Google/GoogleCalendarChannels.fs` (`withChannelRenewal`) and
> `src/Calendar/Microsoft/MicrosoftGraphCalendarSubscriptions.fs`
> (`withSubscriptionRenewal`) (the companions' declarations) ·
> `src/ToolUp.Platform.Server/Server/IJobHandler.fs` (`JobPayloadScope`) ·
> `src/ToolUp.Platform.Server/Server/LifecycleJobHandler.fs` ·
> `src/ToolUp.Platform.Server/Server/ScheduledDeprovisionJobHandler.fs` ·
> `src/ToolUp.Platform.Tests/JobApiHandlerNamespaceTests.fs` ·
> `docs/migrations/1283-wire-schedulable-job-handlers.md` (Phase 1283) ·
> `docs/migrations/1360-protected-job-handlers.md` (Phases 1360, 1370)

> **TI-1b — Membership caches are invalidated by event, and a deprovisioned
> tenant's cache entries are evicted, so a warm cache cannot resolve a revoked
> membership back into a live scope.**
> *Enablement:* Always on.
> The active-team probe is cached with a short sliding TTL for latency, but
> invalidation is event-driven on membership change rather than left to TTL
> expiry, and a tenant-lifecycle hook evicts the affected entries on
> deprovisioning. Handler code that re-reads team membership locally races the
> probe and is the documented failure shape — the substrate's own path is the
> correct one.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/Scope/StorageScopeResolver.fs`
> (`InvalidateUser`, `MembershipChanged` handling) ·
> `src/ToolUp.Platform.Server/Server/Lifecycle/MembershipCacheLifecycle.fs` ·
> `src/ToolUp.Platform.Tests/Contracts/ITenantLifecycleContract.fs` ·
> `docs/platform/security.md` (§"Public landing + team SaaS + share links",
> cross-team switcher note)

> **TI-1c — The anonymous session id is server-issued, so a caller cannot select
> another anonymous session's scope by naming it.**
> *Enablement:* Always on for any deployment declaring an anonymous surface.
> An anonymous visitor's storage scope is keyed on a session id, which makes
> that id an authorisation input. It is therefore minted by the server and
> returned to the browser sealed in an HttpOnly cookie; the request headers
> that also carry it (`X-User-Id`, the SSE `?userId=` query string) are
> treated as echoes with no authority. A request presenting no valid seal is
> issued a fresh session rather than granted the one it asked for, so there is
> no first-use window in which a caller can bind itself to an id of its own
> choosing. The requirement is carried on `SubjectResolutionRequest` as a
> distinct verified flag rather than by convention, so a replacement
> `ISubjectResolver` is held to it by the shipped contract pack.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/AnonymousSessionBinding.fs` ·
> `src/ToolUp.Platform.Core/Shared/Interfaces/ISubjectResolver.fs`
> (`SessionIdVerified`) ·
> `src/ToolUp.Platform.Server/Server/Scope/DefaultSubjectResolver.fs` (step 3) ·
> `src/ToolUp.Platform.Server/Server/Middleware.fs`
> (`SubjectRequestExtractor`, `fallbackAnonymous`) ·
> `src/ToolUp.Platform.Tests/InProcess/AnonymousSessionBindingTests.fs` ·
> `src/ToolUp.Platform.Tests/Contracts/ISubjectResolverContract.fs` ·
> `docs/migrations/337-signed-anonymous-session-binding.md` (Phase 337)

> **TI-2 — Caller-supplied identifiers that become storage keys are validated at
> the store seam, not at the caller.**
> *Enablement:* Always on.
> Every caller-supplied id that would become a segment of a blob key —
> `teamId`, `userId`, `scopeId`, `tokenId` — is validated before any read or
> write. Traversal-shaped ids (`../`, backslashes, NUL and control characters,
> whitespace), the reserved `_platform` scope, and Windows reserved device names
> are **rejected**, not sanitised-and-continued. The guarantee is enforced by
> decorators at the `ITeamStore`, `IPermissionStore`, and `IShareTokenStore`
> parameter seams, so it holds regardless of which caller reached the store.
> **Evidence:** `src/ToolUp.Platform.Server/Server/Scope/StoreIdSanitising.fs` ·
> `src/ToolUp.Platform.Tests/Contracts/StoreIdSanitisingContract.fs` ·
> `docs/migrations/131-identity-sanitisation-store-seam.md` (Phase 131)

> **TI-3 — Rate-limit partitions are derived from the resolved subject kind, and
> the anonymous partition is not client-controllable.**
> *Enablement:* Default on for any deployment admitting a non-anonymous surface
> (see AN-1); the specific budgets are operator-chosen.
> Partition keys are implied by subject kind, not authored: `ip:{clientIp}` for
> anonymous, `user:{userId}`, `team:{teamId}`, `token:{tokenId}`. Anonymous
> traffic deliberately partitions on IP rather than on the client-supplied
> session header, because a client can rotate a header freely and would
> otherwise claim an arbitrary multiple of the anonymous budget. Per-shape
> budgets are independent, so an anonymous burst cannot consume authenticated
> headroom.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/Config/RuntimeModes.fs`
> (`module RateLimitPolicy`, `partitionFor`) ·
> `src/ToolUp.Platform.Server/Server/RateLimiting.fs` (builds the partitioned
> limiter from the resolved subject) ·
> `src/ToolUp.Platform.Server/Server/RateLimitMiddleware.fs` ·
> `src/ToolUp.Platform.Core/Shared/IRateLimiter.fs` (`RateLimitKey` — identity
> by value, for the outbound provider partition) ·
> `src/ToolUp.Platform.Server/Server/InProcessRateLimiter.fs` ·
> `src/ToolUp.Platform.Server/Server/IRateLimitStore.fs` and
> `src/RateLimit/Redis/RedisRateLimitStore.fs` (the distributed-counter seam and
> a shipped implementation) ·
> `src/ToolUp.Platform.Tests/Contracts/IRateLimiterContract.fs` ·
> `src/ToolUp.Platform.Tests/Contracts/IRateLimitStoreContract.fs` ·
> `docs/platform/security.md` (§"Per-shape rate-limiting guidance")

> **TI-4 — A deployment with no rate limiter and an authenticated surface is
> refused at startup unless the operator explicitly accepts the gap.**
> *Enablement:* Always on (structural-class validator).
> `RateLimitModeValidator` raises an `Error` when `Surfaces` contains any
> non-anonymous profile and no rate-limit policy is configured. The operator can
> proceed only by setting `AcceptNoRateLimitWhenAuthRequired = true`, which
> downgrades the finding to a warning — an explicit, greppable acceptance rather
> than a silent default.
> **Evidence:** `src/ToolUp.Platform.Server/Server/RateLimitModeValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/RateLimitConfigValidator.fs` ·
> `docs/platform/security.md` (§"Validator coverage")

> **TI-5 — An in-memory rate limiter paired with a scale-out deployment is
> refused or warned at startup.**
> *Enablement:* Always on.
> Distribution capability is declared as data (`IsDistributed: bool`) rather
> than inferred, and a validator refuses the combination of a single-process
> limiter with a multi-replica shape — the failure mode where a documented
> ceiling is silently multiplied by the replica count.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/IShareTokenRateLimiter.fs` ·
> `src/ToolUp.Platform.Server/Server/RateLimiterInstanceValidator.fs` ·
> `docs/migrations/136-share-link-token-leak-hardening.md` (Phase 136)

> **TI-6 — Per-tenant cryptographic separation is available, and destroying a
> tenant's key renders that tenant's data unreadable — on the replica serving the
> request when the call returns, and across the remaining replicas at minute
> grain.**
> *Enablement:* Opt-in.
> See [EN-3](#4-encryption) for the propagation mechanism and the two startup
> preflight checks that cover a scale-out deployment. Listed here because
> crypto-shred is the isolation control most often asked about in vendor
> questionnaires — and because the honest timing answer to that question is a
> bounded window, not "instantly", whenever more than one replica is serving.

---

> **TI-7 — A `ResolvedScope` is minted by the resolver and nowhere else; what
> crosses a persistence or wire boundary is a `ScopeKey`.**
> *Enablement:* Always on.
> The fact tier's scope type is the proof that a scope came from the platform's
> scope resolution: its representation is private, and its mints are internal
> to `ToolUp.Platform.Server` — the scope-resolution middleware
> (`ScopeResolution.remember`), the carrier that re-mints a job's sealed scope at
> execution (`ScopeCarrier.Redeem` → `ResolvedScope.ofCarried`), and the
> `DeclaredPrincipalResolver` that resolves a principal a deployment declared.
> No string-to-`ResolvedScope` function is public or internal. Every member of
> `IFactStore`, `IAnswerPlanner`, `IFactDisclosureGate`, `IFactClausePlanner`,
> `IFactResolver`, `IFactTableWriter`, `IProvenanceGraph` and the narrative
> grounding and certificate seams takes a `ResolvedScope`, so no read, write or
> disclosure check can be addressed to a shard nobody resolved. Platform-carried
> work (a job, a recompute, a coherence sweep) runs under the scope its runner
> re-minted; a job registered under a shard that carries no re-minted scope is
> refused by name, never run under its carried string and never under the
> anonymous shard. Standing work a deployment declares (a coherence sweep, a
> peer egress route, a report subscription) resolves a declared principal at
> the composition edge. The concrete executors' operator members (`ExportScope`,
> `CountScope`, `RebuildIndex`, `MigrateIds`, `QueryShard`, `ExplainQuery`) are
> keyed by shard id and reachable only by code holding the concrete executor —
> a composition root's operator task — never through `IFactStore`.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/Types/ResolvedScope.fs` (private
> representation, internal mints) ·
> `src/ToolUp.Platform.Server/Server/Scope/StorageScopeResolver.fs`
> (`ScopeResolution`) · `src/ToolUp.Platform.Server/Server/CarriedScopeToken.fs` ·
> `src/ToolUp.Facts.Server/Server/IFactStore.fs` ·
> `src/ToolUp.Platform.Tests/InProcess/ScopeChokePointTests.fs` (the mints are
> internal; a write or job with no resolved scope recomputes nothing) ·
> `src/ToolUp.Platform.Tests/InProcess/FactInvalidationTests.fs` and
> `src/ToolUp.Platform.Tests/InProcess/CoherenceCheckTests.fs` (a job carrying no
> re-minted scope is refused by name) ·
> `src/ToolUp.Platform.Tests/Support/TestScope.fs` (the test pack's one stand-in
> for the resolver) · `docs/migrations/1157-one-scope-form.md` (Phase 1157)

## 2. Authentication

The SDK does not implement an identity provider. It consumes one, and enforces
the properties of the *edge* — which subject a request resolves to, how the
credential is carried, and what the deployment is refused permission to do
carelessly.

> **AN-1 — A deployment declaring any authenticated surface cannot start without
> an authentication provider.**
> *Enablement:* Always on.
> `SurfaceCoherenceValidator` refuses startup on ten declared coherence
> violations. Rule 8 is the load-bearing one here: any non-anonymous surface
> combined with a composition root that never wired an auth provider is an
> `Error`, and the process does not bind its port.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/SurfaceCoherenceValidator.fs` ·
> `docs/platform/security.md` (§"Validator coverage as a hardening lever" —
> the full ten-rule table)

> **AN-2 — The development header-auth provider cannot be the production posture
> silently.**
> *Enablement:* Always on.
> `HeaderAuthProvider` trusts a request header for identity and exists for local
> development only. A validator surfaces its use against an authenticated
> surface; the operator must set `AcceptHeaderAuthWhenAuthRequired` to proceed.
> A related validator refuses silent auto-bootstrap of a development
> administrator in a deployment shaped for production.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/HeaderAuthProviderModeValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/AutoBootstrapDevAdminModeValidator.fs` ·
> `src/ToolUp.Platform.Core/Shared/Interfaces/IAuthProvider.fs` (the
> vendor-neutral contract every provider satisfies) ·
> `docs/migrations/129-secure-by-default-request-edge.md` (Phase 129a) ·
> `docs/platform/auth.md` · `docs/companions/auth-providers.md`

> **AN-3 — An OIDC provider advertising a non-loopback plaintext JWKS endpoint is
> refused.**
> *Enablement:* Always on (when the OIDC provider is composed).
> The discovery document's `jwks_uri` must be `https://`, or `http://` on
> loopback. A provider advertising plaintext over the network — a
> misconfiguration or an active downgrade attempt — is refused rather than
> silently trusted for signing-key retrieval.
> **Evidence:** `src/AuthProviders/Oidc/OidcAuthProvider.Jwks.fs` ·
> `src/AuthProviders/OidcClient/OidcDiscovery.fs` ·
> `docs/migrations/134-discovered-jwks-uri-https.md` (Phase 134)

> **AN-4 — OIDC configuration completeness and audience binding are checked at
> startup.**
> *Enablement:* Always on (when the OIDC provider is composed).
> A token accepted without audience binding is a token issued for another
> relying party. The audience-binding validator and the configuration
> completeness validator both run in preflight.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/OidcAudienceBindingValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/OidcConfigCompletenessValidator.fs` ·
> `src/AuthProviders/Oidc/OidcAuthProvider.Jwt.fs` (signature, issuer,
> audience, and expiry validation) ·
> `src/AuthProviders/Oidc/OidcAuthValidator.fs` ·
> `src/AuthProviders/OidcClient/OidcIdTokenValidator.fs` ·
> `src/ToolUp.Platform.Tests/Contracts/IAuthProviderContract.fs`

> **AN-5 — The session credential is held in a server-set `HttpOnly` cookie, not
> in JavaScript-readable storage.**
> *Enablement:* Default on.
> Prior to this control the client mirrored the bearer token into
> `localStorage` and a script-readable cookie, which makes any cross-site
> scripting defect a credential-theft defect. The token is now set server-side
> as `HttpOnly`.
> **Evidence:** `src/ToolUp.Platform.Server/Server/AuthSessionHandler.fs` ·
> `docs/migrations/133-httponly-auth-cookie.md` (Phase 133) ·
> `src/AuthProviders/Oidc/OidcSsrSignIn.fs` (the server-side SSR sign-in sets
> the same cookie `HttpOnly`, `SameSite=Lax`, Phase 987; its `Max-Age` is the
> token's remaining life, and composing it mounts the reflection routes so the
> SPA replaces it server-side rather than being shadowed by it, Phase 1047) ·
> `src/ToolUp.Platform.Client/Client/UserSession.fs` (`authCookieCarries`: a
> script write an `HttpOnly` cookie shadows is re-sent through the server) ·
> `src/AuthProviders/ToolUp.AuthProviders.Tests/StreamAuthBothSignInsTests.fs` ·
> `docs/migrations/1047-stream-auth-both-sign-ins.md` (Phase 1047)

> **AN-6 — State-changing API requests from session-bearing subjects carry a
> synchroniser CSRF token, and an internet-facing authenticated deployment
> cannot leave the check off by accident.**
> *Enablement:* Default on; refusal at startup for the internet-facing shape.
> `CsrfMiddleware` mints a cryptographically sealed, session-bound token,
> requires it on every state-changing `/api/*` request, and fixed-time-compares
> it; a `SameSite=Strict` cookie is set alongside as independent defence in
> depth. The
> carve-out for anonymous and claim-bearer routes is derived **per route** from
> the surface requirement registry, not from a prefix list, so it cannot widen
> accidentally when a route is added under a "loose" prefix. The preflight
> finding for a missing CSRF configuration on an authenticated internet-facing
> deployment was escalated from warning to error, with a typed opt-out for the
> genuinely-internal case.
> **Evidence:** `src/ToolUp.Platform.Server/Server/CsrfMiddleware.fs` ·
> `src/ToolUp.Platform.Server/Server/CsrfHardeningValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/CsrfDefaultModeValidator.fs` ·
> `docs/migrations/129-secure-by-default-request-edge.md` (Phase 129c/129d) ·
> `../../SECURITY.md` (§"CSRF synchroniser token — client request-guard", which
> states the threat model and the guard's deliberate narrowness)

> **AN-7 — A response-header security floor is stamped on every response.**
> *Enablement:* Always on (the floor); strict policy is default-on-configurable.
> A baseline of security headers is emitted unconditionally. The stricter
> posture (`StrictSecurityHeaders`) adds Content-Security-Policy, HSTS,
> `X-Frame-Options`, `X-Content-Type-Options`, and `Referrer-Policy`, and a
> validator reports the gap when the deployment shape warrants it. Per-request
> nonce and per-content hash CSP sources are available for deployments running a
> strict CSP over their own server-rendered inline content.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/SecurityHeadersMiddleware.fs` ·
> `src/ToolUp.Platform.Server/Server/SecurityHeaders.fs` ·
> `src/ToolUp.Platform.Server/Server/SecurityHeadersValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/CspMiddleware.fs` ·
> `src/ToolUp.Platform.Server/Server/ICspContributor.fs` (the contributor
> extension point) ·
> `src/ToolUp.Platform.Server/Server/SecurityHardening.fs` (folds every
> contributor plus the `'self'` baseline into one policy at compose time, so a
> component cannot widen the policy at request time) ·
> `docs/migrations/129-secure-by-default-request-edge.md` (Phase 129d) ·
> `docs/migrations/156-csp-nonce-hash.md` (Phase 156)

> **AN-8 — A CORS policy combining credentials with a wildcard origin refuses to
> boot, and the refusal survives the preflight-skip escape hatch.**
> *Enablement:* Always on. No opt-out.
> `AllowCredentials = true` together with `"*"` in the origin list is refused
> before the CORS policy is registered. The validator implements
> `ISecurityClassValidator`, so `SkipPreflight` does not suppress it.
> **Evidence:** `src/ToolUp.Platform.Server/Server/CorsConfigValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/Compose/ComposeRuntimeServices.fs`
> (`assertCorsCredentialsCompatible`) ·
> `src/ToolUp.Platform.Tests/InProcess/CorsCredentialsWildcardBootTests.fs` ·
> Phase 462

> **AN-9 — PKCE enforcement and peer-JWT audience binding are load-bearing, not
> inert.**
> *Enablement:* Default on (both were present-but-unwired before this change).
> The OAuth credential flow enforces PKCE, and cross-deployment peer
> authentication binds the JWT audience to the local peer identity, so a token
> minted for one peer cannot be replayed against another.
> The PKCE gate is fail-closed and **shared**: a flow that declares
> `SupportsPkce` but reaches the callback with no stashed verifier is refused
> rather than exchanged, and since Phase 43.B that single gate serves both the
> data-source and the provider-profile connect paths.
> **Evidence:** `src/ToolUp.Platform.Server/Server/PeerBearerAuthMiddleware.fs` ·
> `src/ToolUp.Platform.Server/Server/PeerBearerConfigValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/OAuthFlowHandler.fs` (`exchangeCode` — the
> shared fail-closed PKCE gate) ·
> `src/ToolUp.Platform.Tests/Contracts/IPeerBearerAuthContract.fs` ·
> `src/ToolUp.Platform.Tests/Contracts/IOAuthCredentialFlowContract.fs` ·
> `docs/migrations/130-pkce-and-peer-audience.md` (Phase 130; gate shared across
> both correlation families by Phase 43.B)

> **AN-10 — Responses reached via a share-link token suppress referrer and
> caching.**
> *Enablement:* Always on (when the share-token surface is composed).
> A share token is a bearer secret that frequently travels in a URL. Every
> response reached via one is stamped `Referrer-Policy: no-referrer` and
> `Cache-Control: no-store`, blunting leakage through the `Referer` header,
> browser history, and intermediary caches. Per-route overrides are preserved.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/ShareTokenAuthMiddleware.fs` ·
> `docs/migrations/136-share-link-token-leak-hardening.md` (Phase 136 part 1)

> **AN-11 — The share-token signing key is an operator-managed secret, and a
> production-shaped deployment refuses to boot on an unprovisioned one.**
> *Enablement:* Always on (the refusal); key provisioning is operator work.
> The store signs tokens with an HMAC-SHA256 key from `ISecretStore`. If absent
> it generates one — a development convenience, not a production posture,
> because a key the operator never set is invisible to backup and rotation
> governance and, across replicas, is decided by a first-write race. A
> security-class preflight validator **refuses startup** when the share-token
> surface is live, the deployment is production- or multi-instance-shaped, and
> the key is still absent; `ServerConfig.RiskAcknowledgements.AcceptEphemeralShareTokenKey`
> (`TOOLUP_ACCEPT_EPHEMERAL_SHARE_TOKEN_KEY=1`) downgrades the refusal to a
> `Warning` that names the flag rather than going silent. A key the SDK minted
> is marked as such (`share_token_signing_key_origin`), so an unmanaged key
> already in force is reported for as long as it holds rather than only on the
> boot that created it; and the auto-generate path re-reads the store inside a
> generation gate and adopts the persisted value, so replicas converge on one
> key instead of racing.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/ShareTokenSigningKeyProvenanceValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/ShareTokenStore.fs` (§"Signing-key
> resolution") ·
> `src/ToolUp.Platform.Tests/Contracts/IShareTokenStoreContract.fs` ·
> `src/ToolUp.Platform.Tests/InProcess/ShareTokenSigningKeyGovernanceTests.fs` ·
> `DEPLOYMENT.md` (§"Share-token signing key — an operator-managed secret") ·
> `docs/platform/security.md` (§"Share-token signing key is an operator-managed
> secret" — includes the rotation procedure and its intended blast radius)

> **AN-12 — A departing team member's outstanding share tokens can be revoked
> automatically on membership removal.**
> *Enablement:* Opt-in (a store decorator).
> The decorator revokes a leaver's outstanding tokens on a membership-removed
> event, closing the "ex-employee's links stay live" gap. `ListByIssuer` on the
> store lets an audit surface enumerate live tokens per issuer for forensic
> review.
> **Evidence:**
> `src/ShareTokenStoreDecorators/RevokeOnIssuerRemoved/RevokeOnIssuerRemovedStore.fs` ·
> `src/ShareTokenStoreDecorators/RevokeOnIssuerRemoved/README.md` ·
> `docs/platform/security.md` (§"Public landing + team SaaS + share links")

> **AN-13 — Anonymous-session migration lifts only a session the caller is
> proven to own.**
> *Enablement:* The lift itself is opt-in (active only where a real session
> migrator is composed); the ownership proof it rests on is always on wherever
> an anonymous surface is declared — see [TI-1c](#1-tenant-isolation).
> When an anonymous visitor signs in, their prior anonymous work can be lifted
> into the authenticated account. The middleware identifies the source session
> from the sealed binding cookie rather than from any request header, so there
> is no self-asserted value on the path into the migrator; per-user locking
> prevents a double-migration race. A deployment on the default no-op migrator
> performs no lift.
> **Evidence:**
> `src/ToolUp.Platform.Core/Shared/Interfaces/IAnonymousSessionMigrator.fs` ·
> `src/ToolUp.Platform.Server/Server/AnonymousSessionMigrationMiddleware.fs` ·
> `src/ToolUp.Platform.Server/Server/AnonymousSessionBinding.fs`
> (`boundSessionId`) ·
> `src/ToolUp.Platform.Tests/InProcess/AnonymousSessionBindingTests.fs`
> (migration arm) ·
> `docs/migrations/135-anonymous-session-binding.md` (Phase 135) ·
> `docs/migrations/337-signed-anonymous-session-binding.md` (Phase 337)

> **AN-14 — A passkey registration enrols a credential only for an identity the
> server has proved, and the request never chooses an existing one.**
> *Enablement:* Always on (when the passkey provider is composed). User
> verification is default on and lowered only with a named reason.
> Enrolling a passkey mints a session for the identity it enrols, so the
> identity is decided server-side. A signed-in session enrols for itself, with
> the session's email and never the body's. Without a session, an invitation
> is redeemed by the secret its link carries: the token is validated
> (signature, expiry, revocation, use limit), one use is consumed atomically at
> completion before the member is added with the invited role, and the
> identity is minted by the server. A bootstrap or open-registration request
> may propose a new user id only: an id that already holds a passkey, is a
> platform admin or is a member of any team is refused at `register/begin` and
> checked again before the credential is persisted. The bootstrap token is
> spent on its first successful use; the consumed marker is a create-only blob
> in the `_platform` container of the deployment's blob store, so every replica
> sharing that store sees it and exactly one of two racing ceremonies wins, and
> a store without conditional writes refuses the bootstrap path. Registration
> and sign-in demand user verification unless the deployment configures a
> lower requirement with a reason (`UserVerificationWaiver`); a blank reason
> waives nothing.
> **Evidence:**
> `src/AuthProviders/Passkey/PasskeyRegistrationPolicy.fs` (`resolveIdentity`,
> `admitEnrolment`) ·
> `src/AuthProviders/Passkey/PasskeyHost.fs` (`lookupsOf`) ·
> `src/AuthProviders/Passkey/PasskeyStores.fs` (`ConsumeBootstrap`) ·
> `src/AuthProviders/Passkey/PasskeyCeremony.fs` (`userVerificationOf`) ·
> `src/ToolUp.Platform.Server/Server/Teams/TeamInvitationHandler.fs`
> (`validateInviteToken`, `redeemInviteForNewPrincipal`) ·
> `src/AuthProviders/ToolUp.AuthProviders.Tests/PasskeyRegistrationGateTests.fs` ·
> `docs/migrations/1285-passkey-registration-proves-who-is-enrolling.md`
> (Phase 1285)

> **AN-15 — A team invite link admits no more members than its use limit.**
> *Enablement:* Always on (wherever the team invitation surface is composed).
> Every path that adds a team member from an invite link — a signed-in caller
> accepting it, and a passkey enrolment redeeming it — consumes one use of the
> link first and adds the member only when the consume succeeded. The consume
> is the share-token store's atomic increment, so of any number of concurrent
> redemptions exactly the use limit succeed, whatever the timing. A consume
> that fails, whether the link is spent or the store cannot write, adds nobody;
> there is no check-then-mark fallback. A caller who is already a member is
> answered as before and consumes no use. If the add fails after a successful
> consume, the use stays spent: the store has no rollback, and a link spent
> without a member fails closed. The shipped store, `BlobShareTokenStore`,
> makes the increment conditional on the claim's ETag across replicas on every
> shipped blob backend (local, Azure, S3, GCS); over a third-party backend
> without conditional writes it is atomic within one process only.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/Teams/TeamInvitationHandler.fs`
> (`admitThroughLink`, `AcceptInvite`) ·
> `src/ToolUp.Platform.Server/Server/IShareTokenStore.fs` (`MarkUsed`) ·
> `src/ToolUp.Platform.Server/Server/ShareTokenStore.fs` (`MarkUsed`) ·
> `src/ToolUp.Platform.Tests/Contracts/IShareTokenStoreContract.fs`
> (`MarkUsed is atomic`) ·
> `src/ToolUp.Platform.Tests/InProcess/TeamInvitationTests.fs`
> (concurrent redemptions, already-member, failed consume, failed add)
> (Phase 1362)

> **AN-16 — A revoked session is refused however its token arrives.**
> *Enablement:* Active wherever a session registry is composed
> (`ServerConfig.Stores.SessionRegistry`).
> The provider that validates a token stamps it on the request: the token's
> `jti`, or a SHA-256 of it, and whether it came in a header or a cookie, never
> the token itself. The revocation check derives the session from that stamp
> and reads no header or cookie of its own, so a token is one session whether it
> arrives as a bearer header or in the `HttpOnly` session cookie, and when both
> are present the session is the one the provider accepted. A revoked token is
> refused by either carrier, and a sign-in that keeps its token in the cookie
> is recorded, listed and revocable. The check runs on every route a principal
> is resolved on: the API and its event streams, the diagnostics routes, and
> page routes (server-rendered pages, the application shell, media and the
> sign-in routes). Refusing a cookie-carried session also expires the cookie,
> so the browser is signed out rather than refused until the token expires.
> The OIDC, GitHub, StaticJwt and passkey providers stamp; a provider that
> does not records no sessions and has none refused.
> **Evidence:**
> `src/ToolUp.Platform.Core/Shared/Interfaces/IAuthProvider.fs`
> (`AcceptedCredential`) ·
> `src/ToolUp.Platform.Server/Server/SessionRevocationMiddleware.fs` ·
> `src/ToolUp.Platform.Server/Auth/SessionIdentity.fs`
> (`SessionIdentity.accept`, `SessionIdentity.ofAccepted`) ·
> `src/ToolUp.Platform.Server/Auth/StaticJwtAuthProvider.fs` ·
> `src/AuthProviders/Oidc/OidcAuthProvider.fs` ·
> `src/AuthProviders/GitHub/GitHubAuthProvider.fs` ·
> `src/ToolUp.Platform.Tests/SessionRevocationCookieTests.fs` (header,
> cookie and both present; page routes; StaticJwt and passkey) ·
> `docs/migrations/1293-session-revocation-reads-the-credential-the-provider-accepted.md`
> (Phase 1293)

> **AN-17 — A link or source bound from data carries only a safe scheme.**
> *Enablement:* Always on in the SDK's renderers.
> A value a renderer binds to an `href` or a `src` from data goes through
> `ToolUp.Platform.SafeUrl`. A value with no scheme (a relative reference, an
> anchor, a query) is admitted; a value with a scheme is admitted only when the
> scheme is `http`, `https`, `mailto` or `tel`. Whitespace and control characters
> are dropped and the scheme is compared lower-cased, so `java	script:` is read
> as `javascript:`. Any other scheme (`javascript:`, `vbscript:`, `data:`) renders
> inert: the link is not bound. The server-rendered narrative HTML, the client
> narrative and chat-markdown renderers and the hosted-content sanitizer apply the
> one check, so the server and the browser decide identically.
> **Evidence:**
> `src/ToolUp.Platform.Core/Shared/SafeUrl.fs` ·
> `src/ToolUp.Platform.Core/Shared/NarrativeHtml.fs` ·
> `src/ToolUp.Platform.Core/Shared/Types/HostContentSanitizer.fs` ·
> `src/ToolUp.Platform.Tests/SafeUrlTests.fs` ·
> `docs/migrations/1316-a-rendered-link-carries-only-a-safe-scheme.md`
> (Phase 1316)

> **AN-18 — A client never opens stored bytes under an active content type in
> the app origin.**
> *Enablement:* Always on.
> A `blob:` URL is same-origin with the application, so bytes a user uploaded
> and opened through one run with the application's authority if their content
> type is active (`text/html`, `image/svg+xml`, `application/xhtml+xml`, ...).
> The knowledge-base client opens an inline original in a tab only when its
> content type is on a passive allow-list (PDF, the Office OpenXml types,
> plain text, CSV, Markdown and the raster image types), the same constants the
> server's extension map emits; any other type is re-typed
> `application/octet-stream` and delivered as a download, never a navigation.
> A server-minted signed URL is opened as it is: it is not in the app origin.
> **Evidence:**
> `src/ToolUp.KnowledgeBase.Core/Shared/SharedTypes.fs`
> (`OriginalContentType`, `OriginalDisposition.forContentType`) ·
> `src/ToolUp.KnowledgeBase.Client/Client/ClientModel.fs` (`openOriginal`) ·
> `src/ToolUp.KnowledgeBase.Server/Server/OriginalSourceResolver.fs`
> (`contentTypeFor`) ·
> `src/ToolUp.Platform.Tests/InProcess/KnowledgeOriginalRetrievalTests.fs`
> (`dispositionTests`: passive opens, active, unknown, empty and null
> download) (follow-up of Phase 1316)

---

## 3. Authorisation

The design position is that authorisation is a property of the **dispatcher**,
not of handler bodies. A handler that forgets to check is the defect class this
section eliminates structurally.

> **AZ-1 — Every API method must carry exactly one authorisation classification,
> or the server refuses to start.**
> *Enablement:* Always on, for every record-shaped API type.
> Each method on an API record declares its access requirement by attribute —
> `[<RequiresRole "...">]`, `[<RequiresClaim "...">]`, `[<TenantScoped>]`,
> `[<AllowAnonymous>]`, or `[<PublicEndpoint>]`. A startup classifier walks
> every registered API record; an unclassified method produces a refusal naming
> the record and the offending field, and the process does not start. The
> classifier is armed for every record type including internal and private ones,
> so an unannotated record cannot slip past by being invisible to reflection
> defaults.
> This is the rule that converts "the module author remembered the guard" into a
> property the deployment cannot ship without.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/AuthAttributes.fs` (the
> tier-shared attribute definitions consumers annotate with) ·
> `src/ToolUp.Platform.Server/Server/Remoting/Auth.fs` (`AuthClassifier`, the
> server-tier attribute originals, and `unclassifiedException`) ·
> `src/ToolUp.Platform.Server/Server/Remoting/Giraffe/GiraffeAdapter.fs` (the
> startup refusal site) · `src/ToolUp.Platform.Server/Server/Api.fs` (`Api.make`
> arms the classifier) ·
> `src/ToolUp.Platform.Tests/InProcess/AuthorizationTests.fs` ·
> `docs/migrations/69d-authorization-metadata.md` (Phase 69d)

> **AZ-2 — Authorisation fails closed. An unclassified or unmatched method
> denies; it never falls through to allow.**
> *Enablement:* Always on.
> The runtime resolution of an unclassified method is `Deny`, not a permissive
> default — belt and braces behind AZ-1's startup refusal. A single
> classification map is pinned across API registrations so two registrations
> cannot disagree, and an unresolvable entry is treated as unclassified, i.e.
> denied. The property is covered by a dedicated adversarial test suite and a
> contract pack an external implementation can run against itself.
> The same holds where the authorisation STATE is read: a team member's
> permission document that cannot be read (a `PermissionStoreError`, or any
> other fault after the middleware's first stamp) refuses the request with a 503
> and an `AuthScopeResolutionFailed` audit row. The request's principal is
> stamped ONCE, after every grant was read; a request without one has no access
> context, and a handler serves it under `AccessContext.unresolved`, which grants
> no module, no role and no scope. The module gate refuses such a request with
> its own 403 refusal, as it refuses a caller the module is not open to, and the
> served-API answer names no module API for it. The principal is read through the
> request's own scope on every host: `IServerHost.Invoke`, which the serverless
> host adapters drive, runs each call in a request scope of the app's container
> with the context accessor reading the call's context, as a Kestrel request
> does, so no scoped service is resolved from the root provider on a request
> path. Module permissions are a closed type:
> `Unrestricted` is stated only where module RBAC does not apply (a team that
> never configured permissions, decided in the permission store; a subject in
> no team; a named system or scope-carrying context), and `Restricted Map.empty`
> grants nothing, so an absent or empty permission value never reads as every
> module. The principal is the ONE request item that carries identity, scope
> and grants: every reader reads it through `AccessContext.ofItems` and its
> accessors, and a machine principal is named by its account
> (`AccessContext.callerId`), never "anonymous". `VerifyAccessFallbacks` (a
> `VerifyAll` leg) refuses the retired fallback, an `Unrestricted` stated
> anywhere else, and a retired request item key reintroduced.
> **Evidence:** `src/ToolUp.Platform.Server/Server/Remoting/Auth.fs` ·
> `src/ToolUp.Platform.Server/Server/RemotingHelpers.fs` ·
> `src/ToolUp.Platform.Server/Server/Middleware.fs` (`ScopeResolutionMiddleware`,
> `principalOf`, the post-stamp refusal) ·
> `src/ToolUp.Platform.Core/Shared/Types/AccessContext.fs` (`ModulePermissions`,
> `tryResolve`, `unresolved`, `system`, `carrying`) ·
> `src/ToolUp.Platform.Server/Server/Compose/ComposeScopeResolver.fs` (the scoped
> factory yields no context without a principal) ·
> `src/ToolUp.Platform.Server/Server/IServerHost.fs` (`invokeInRequestScope`) ·
> `src/ToolUp.Platform.Tests/InProcess/GuardedApiNoPrincipalTests.fs` (the gate
> refuses a request whose principal was never stamped) ·
> `src/Hosts/ToolUp.Hosts.Tests/ServerlessRequestScopeTests.fs` (each serverless
> adapter, in Production and Development) ·
> `src/ToolUp.Platform.Server/Server/Scope/PermissionStore.fs`
> (`modulePermissionsFor`) · `Build.fs` (`VerifyAccessFallbacks`) ·
> `src/ToolUp.Platform.Tests/InProcess/AccessContextFactoryTests.fs` ·
> `src/ToolUp.Platform.Tests/Contracts/FailClosedContract.fs` ·
> `src/ToolUp.Platform.Tests/InProcess/AdversarialFailClosedTests.fs` ·
> `src/ToolUp.Platform.Tests/InProcess/ScopeResolutionFailClosedTests.fs` ·
> `src/ToolUp.Platform.Tests/InProcess/PermissionStoreFailClosedTests.fs` ·
> `docs/migrations/132-fail-closed-authz-defaults.md` (Phase 132) ·
> `docs/migrations/1299-a-serverless-invocation-has-a-request-scope.md`

> **AZ-3 — Every API route is gated against a declared surface requirement, and
> the default requirement excludes anonymous subjects.**
> *Enablement:* Always on.
> `SurfaceEnforcementMiddleware` gates every `/api/*` route against its declared
> `SurfaceRequirement`. A module that declares nothing inherits the default,
> which admits authenticated users and team members only. Exposing a route to
> anonymous callers is therefore an explicit declaration a reviewer can grep
> for, never an omission.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/SurfaceEnforcementMiddleware.fs` ·
> `src/ToolUp.Platform.Core/Shared/Types/SurfaceRequirement.fs` ·
> `src/ToolUp.Platform.Core/Shared/Types/SurfaceProfile.fs` ·
> `src/ToolUp.Platform.Tests/InProcess/AuthorizationSurfaceTests.fs` ·
> `docs/platform/surfaces.md`

> **AZ-4 — A composition whose declared surfaces and declared route requirements
> are incoherent refuses to start.**
> *Enablement:* Always on.
> Ten coherence rules are checked at startup: empty or duplicated surface
> declarations, a module requirement unreachable under the declared surfaces, a
> per-route override that can never match, an authenticated surface with no auth
> provider, and share-token dependencies declared without their substrate. Four
> are errors that stop the boot; six are warnings.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/SurfaceCoherenceValidator.fs` ·
> `docs/platform/security.md` (§"Validator coverage as a hardening lever")

> **AZ-5 — Module authorisation runs through a single choke point; modules do not
> check permissions themselves, and the platform's own Owner/Admin write gates
> decide through one function that names every subject kind.**
> *Enablement:* Default on (applied by the module-registration helper); the write
> gate is always on.
> The permission model is three-layered: a deployment-wide platform role, a
> per-team role (`Owner` / `Admin` / `Member`), and a per-team-per-module
> permission with an explicit implication hierarchy declared in one place. Module
> API handlers are wrapped by the permission-guarded API helper, which resolves
> the caller's permissions before invoking the function, and refuses the call
> when it cannot resolve them, on every host the SDK ships an adapter for. This is the only
> sanctioned authorisation choke point in module code — modules do not check
> permissions themselves, and the wrap is applied by the module-registration
> helper rather than by each module author remembering it.
> The platform's own configuration-style APIs are not module code, and they do
> check: configuration, user schemas, feature flags, index maintenance, data
> migrations, module visibility, scheduled jobs, data sources, model execution,
> form authoring and AI settings each guard their writes in the handler. Each
> asks one function, `WriteGate.require`, which matches every subject kind by
> name, so a new kind does not compile until it has a verdict. The verdicts:
> "An authenticated user owns their personal scope and may write to it; a
> service account needs a declared permission; a claim bearer is refused." A
> team member writes when its role on the team is `Owner` or `Admin`; a service
> account (a claim bearer whose claim is a service-account claim) writes when
> its declared permissions grant `Write` on the surface the gate names
> (`WriteGate.Surface`, `_platform.<surface>`); any other claim bearer is
> refused; "a publication reader ... is refused: it has no scope to own"; an
> anonymous session holds no persistent scope, so the handlers whose store
> needs one refuse it where they resolve the scope.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/Types/PermissionTypes.fs`
> (the permission values and `ModulePermission.implies`) ·
> `src/ToolUp.Platform.Core/Shared/Types/RoleTypes.fs` and
> `src/ToolUp.Platform.Core/Shared/Types/TeamRoles.fs` (the role predicates,
> shared between server and browser tiers so the two cannot disagree) ·
> `src/ToolUp.Platform.Server/Server/Scope/PermissionStore.fs` ·
> `src/ToolUp.Platform.Server/Server/Teams/TeamManagement.fs` ·
> `src/ToolUp.Platform.Server/Server/RemotingHelpers.fs`
> (the module-access gate `ServerModule.withGuardedApi` installs) ·
> `src/ToolUp.Platform.Tests/InProcess/GuardedApiRefusalStatusTests.fs`
> (the gate's refusals answer 403 through the real pipeline) ·
> `src/ToolUp.Platform.Tests/InProcess/GuardedApiNoPrincipalTests.fs`
> (a request with no principal is refused, a permitted one served) ·
> `src/Hosts/ToolUp.Hosts.Tests/ServerlessRequestScopeTests.fs` (the gate on the
> Lambda, Azure Functions and Google Cloud Functions adapters: a member without
> the module's permission, and a module whose grant policy finds no live grant,
> are refused 403) ·
> `src/ToolUp.Platform.Server/Server/MaintenanceApiHandler.fs`
> (`WriteGate.require`, the verdict per subject kind) ·
> `src/ToolUp.Platform.Tests/WriteGateSubjectKindTests.fs`
> (each handler's write path, once per subject kind) ·
> `src/ToolUp.Platform.Tests/Contracts/IPermissionStoreContract.fs` ·
> `docs/platform/auth.md` (§"Permissions + roles")

> **AZ-6 — Platform-administrator paths are gated by role, and emergency token
> access is constant-time compared.**
> *Enablement:* Always on.
> Administrative operations — assigning administrators, destroying encryption
> keys, writing to platform-owned stores — gate on the platform-administrator
> role. The emergency administrative token path uses constant-time comparison. A
> multi-instance coherence validator checks the administrative configuration is
> consistent across replicas.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/PlatformAdminAuthorizationMiddleware.fs` ·
> `src/ToolUp.Platform.Server/Server/AdminTokenValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/MultiInstanceAdminCoherenceValidator.fs` ·
> `docs/migrations/567-admin-area-separate-surface.md`

> **AZ-7 — The authorisation surface is emitted as a machine-readable manifest and
> diffed against a committed baseline in CI.**
> *Enablement:* Always on in the SDK's own CI; opt-in emission for a deployment.
> The manifest enumerates every externally reachable entry point across four
> seams — route prefixes, exact route overrides, API record fields, and AI tool
> plus event-handler registrations — each with its normalised requirement and a
> three-valued classification. It reads the same classifier the runtime uses, so
> the manifest and the enforcement cannot drift apart. A delta report separates
> `Weakened` from `Strengthened` changes and produces a severity verdict.
> For a reviewer this is the single most useful artefact in the repository: it is
> the answer to "enumerate every anonymously reachable endpoint", computed rather
> than asserted.
> **Evidence:** `src/ToolUp.Platform.Server/Server/AuthorizationSurface.fs` ·
> `composition-baselines/authorization-surface-baseline.json` ·
> `src/ToolUp.Platform.Tests/Composition/CompositionBaselineTests.fs` ·
> `docs/migrations/438-authorization-surface.md` (Phase 438)

> **AZ-8 — Action authorisation is default-deny by contract, and an
> implementation is forbidden from failing open.**
> *Enablement:* Opt-in (the seam); default-deny is a property of the contract
> wherever it is composed.
> Host-mediated and AI-originated actions can be gated by an action authoriser
> keyed on a typed action descriptor and access context. The contract is
> explicit that an implementation must **not** throw — an unavailable permission
> store resolves to `Deny`, never to "allow because the check errored", which is
> the classic fail-open defect. The shipped implementation resolves against the
> permission store and denies any descriptor naming a scope other than the
> caller's. Denials are audited.
> **Evidence:**
> `src/ToolUp.Platform.Core/Shared/Types/ActionAuthorization.fs` (the
> default-deny contract and the must-not-throw rule) ·
> `src/ToolUp.Platform.Server/Server/Scope/PermissionStoreActionAuthorizer.fs` ·
> `src/ToolUp.Platform.Server/Server/Scope/HostActionAuditHook.fs` ·
> `src/ToolUp.Platform.Tests/Contracts/IActionAuthorizerContract.fs` ·
> `docs/platform/action-authorizer.md` ·
> `docs/migrations/113-action-authorizer.md`

> **AZ-9 — Field-level classification can redact classified values before they
> leave the server, layered on top of role-based access.**
> *Enablement:* Opt-in.
> Where role-level access is too coarse — a caller may see a record but not one
> of its fields — a classification gate resolves each field to `Allow` or
> `Redact` against the caller's context, using a pluggable field classifier. It
> composes with, rather than replaces, the permission model, and it is the
> mechanism that keeps classified values out of a model prompt
> ([§8](#8-ai-safety)).
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/Classification/ClassificationGate.fs` ·
> `src/ToolUp.Platform.Server/Server/Classification/IFieldClassifier.fs` ·
> `src/ToolUp.Platform.Server/Server/Classification/DefaultFieldClassifier.fs` ·
> `src/ToolUp.AI.Server/Server/AIToolRegistry.fs` (`gateToolResult`, the door to a model)

> **AZ-10 — A companion's effect, determinism, and distribution posture can be
> declared as typed data and enforced by a default-deny gate.**
> *Enablement:* Opt-in (the gate); the descriptor's identity value is a no-op, so
> an undeclared component changes nothing.
> Each companion may declare a capability descriptor on three orthogonal axes.
> The composition capability gate permits an invocation only when the declared
> capability is within the permitted envelope, and every denial is observable.
> The descriptor makes the file-header prose about "dev-only" versus
> "distributed-ready" machine-checkable rather than advisory.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/CompanionCapability.fs` ·
> `src/ToolUp.Platform.Server/Server/CompositionCapabilityGate.fs` ·
> `src/ToolUp.Platform.Tests/InProcess/CompositionCapabilityGateTests.fs` ·
> `docs/migrations/282-companion-capability.md` ·
> `docs/migrations/300-composition-capability-sandbox.md`

> **AZ-11 — A publication reader is confined to the publications whose readers
> it holds; it is never an app user.**
> *Enablement:* Opt-in (`ClaimMapping.PublicationReaders`); with it empty no
> principal is ever a publication reader. The OIDC provider refuses to build
> over a non-empty `PublicationReaders` with an empty `RequiredRoles`, because
> without a member rule no reader could be told apart from a member.
> A principal the member rule (`RequiredRoles`) refuses but a
> publication-reader role admits is admitted as a `PublicationReader`, and
> resolves to its own subject (`Subject.PublicationReader`) ahead of the
> deployment's Surfaces: its admission does not depend on which subject shapes
> the app serves (a team-only deployment admits its readers exactly as an
> individual one does), and nothing else widens — an app member in no team is
> still unsupported under team-only Surfaces. The reader holds no scope of its
> own: no `user-<id>`, team or session container is derived for it, and module
> access, configuration, flag and viewer scopes give it nothing. Surface
> enforcement refuses it `403 publication_reader_not_admitted` on EVERY `/api`
> route, including routes open to anonymous callers (the anonymous-only `/api/`
> bridge, the query-param SSE routes) — a narrowing of Phase 996, which let it
> through those, because such a handler would derive a scope from the reader's
> id; the page gate refuses it every page audience but
> `Public` and the `Publication` pages naming one of its roles; search refuses
> it; its sign-in consumes no pending team invite. A `Publication` page admits
> its named readers and nobody else, with no bypass for app members or platform
> administrators, and reads the publishing scope's content on the reader's
> behalf without handing the reader that scope. **Since Phase 1107 a reader
> role is held either as a provider-asserted role or as an explicit in-platform
> grant** (`PublicationReaderGrant`: one principal, one publishing scope, one
> reader role the scope's publications declare, never a wildcard), made and
> revoked only by an Owner or Admin of the publishing team, each change audited
> (`PublicationReaderGranted` / `PublicationReaderRevoked`) under that team. A
> grant is read only by the `Publication` audience of its own scope, per
> request (a revocation bites at the next one), and is never implied by team
> membership, module permissions or the platform-admin role; a principal the
> member rule refuses who holds a grant is admitted as a `PublicationReader`
> and confined exactly as above. Every publication page
> decision, and every page decision for a reader, is audited with the reader,
> the publishing scope and the page; the narrative read re-checks disclosure at
> the narrative-publication surface and withholds a narrative citing a fact
> that is no longer disclosable. A reader's sign-in is audited once per session
> window as `PublicationReaderSignedIn` under `_platform` (the reader, the roles
> it was admitted with, the time), never as a member's login.
> **A deployment may opt in to Team Management admitting people**
> (`ClaimMapping.AdmitTeamMembers`, `TOOLUP_OIDC_ADMIT_TEAM_MEMBERS`; off by
> default). The member rule is then met by a team membership or by a live pending
> invite to the token's email, as well as by `RequiredRoles`, so a team Owner or
> Admin can make an app member with no directory change. It wins over a reader
> role, and such a principal claims its invite and is a member, not a reader. The
> tenant rule still binds, the provider refuses to build over an empty
> `AllowedTenants` because an invite is matched on an email claim the issuer
> asserts, and a store that cannot be read admits nobody. With the setting off,
> everything above is unchanged.
> **Every refusal of a reader, page or `/api`, is audited.** A page refusal is
> written with the page decisions above. An `/api` refusal writes one
> `SurfaceDenied` row under `_platform` per refusal: subject kind
> `publication-reader`, the reader's id, the method, the path (never the query
> string), the denial code `publication_reader_not_admitted`, the route class it
> was refused on (`RouteClass`: `sse`, `upload`, `assistant`,
> `team-management`, `anonymous-open`, `module` or `api`) and the roles it was
> admitted with (`ReaderRoles`). No request body, query string or header value
> reaches the row; a multipart body is recognised as an upload by its declared
> media type, and only the class name is recorded. The publishing scope is not
> recorded on an `/api` refusal, because it is never known there: the reader
> holds no scope, and an `/api` route names none. The same refusal also feeds
> the default `IAuthAuditHook`, which writes a coalesced `AuthorizationDenied`
> row: the first refusal per route per reader in a 60-second window, then one
> summary row whose `DedupCount` is the number it suppressed, so a probe yields
> bounded volume with an accurate total. A failed audit write never changes the
> response: the refusal is still `403`, and the failure is logged. The two
> reader fields are absent on every other subject's row, which stays
> byte-identical to its earlier form.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/Interfaces/IAuthProvider.fs`
> (`PrincipalAdmission`) · `src/ToolUp.Platform.Core/Shared/Types/AuthConfig.fs`
> (`ClaimMapping.PublicationReaders`, `validatePublicationReaders`) ·
> `src/AuthProviders/Oidc/OidcAuthProvider.fs` (`applyAdmission`, the build
> refusal) · `src/ToolUp.Platform.Server/Server/SurfaceEnforcementMiddleware.fs`
> (`evaluateAdmitted`, `isPublicationReader`, `ReaderRouteClass`, the refusal
> audit) · `src/ToolUp.Platform.Core/Shared/Audit/AccessAuditPayloads.fs`
> (`SurfaceDeniedPayload.RouteClass` / `ReaderRoles`) ·
> `src/ToolUp.Platform.Server/Server/AuditLog.fs` (the `SurfaceDenied` codec) ·
> `src/ToolUp.Platform.Server/Server/AuthAuditHook.fs` (the coalescing window) ·
> `src/ToolUp.PublicRendering/Server/AudienceGate.fs` ·
> `src/ToolUp.PublicRendering/Server/PublicationReads.fs` ·
> `src/ToolUp.Platform.Core/Shared/Types/Subject.fs` (`PublicationReader`) ·
> `src/ToolUp.Platform.Core/Shared/Interfaces/ISubjectResolver.fs`
> (`SubjectResolution.publicationReader`, step 1b) ·
> `src/ToolUp.Platform.Server/Server/Middleware.fs`
> (`StorageScopeDerivation.tryFromSubject`, the reader sign-in audit) ·
> `src/ToolUp.Platform.Tests/InProcess/GatedSsrTests.fs` (§7, run under six
> Surfaces lists; the anonymous-open routes; the reader sign-in row; the reader
> subject's empty scope; Phase 1006's refusal rows per route class, their
> coalescing, a member's row and a failing audit sink) ·
> `src/ToolUp.Platform.Tests/Contracts/ISubjectResolverContract.fs` (step 1b;
> the teamless-member pin) ·
> `docs/migrations/996-publication-audience.md` (Phase 996) ·
> `docs/migrations/1002-publication-reader-subject.md` (Phase 1002) ·
> `docs/migrations/1006-reader-refusal-audit.md` (Phase 1006) ·
> `src/ToolUp.Platform.Server/Server/Scope/PublicationReaderGrantStore.fs` ·
> `src/ToolUp.Platform.Server/Server/PublicationReaderApiHandler.fs` (the
> Owner/Admin gate, the declared-role check, the grant audit) ·
> `src/ToolUp.Platform.Core/Shared/Types/AccessContext.fs`
> (`PublicationGrants`) · `src/AuthProviders/Oidc/OidcAuthProvider.fs`
> (`applyAdmissionWithGrant`) · `GatedSsrTests.fs` (Phase 1107's grant truth
> table, admission, confinement and revocation) ·
> `docs/migrations/1107-publication-readers-granted-in-platform.md` (Phase 1107)

> **AZ-12 — With no disclosure gate composed, a published page, a scheduled
> report and a rendered report withhold every fact their narrative cites.**
> *Enablement:* Always on.
> The doors this rule covers carry narrative text out of the deployment: a
> published page's narrative read, a scheduled report's e-mail digest, and report
> rendering — the report API in every format, the reporting AI tool in the turn
> and as a background render, and a scheduled report's file. Each consults the one
> `IFactDisclosureGate` at its own egress surface and withholds each fact the
> gate denies. A deployment that composes no gate has nothing that can clear a
> fact, so each door fails closed: every fact the narrative cites is withheld
> under the policy ref `no-disclosure-gate`
> (`FactDisclosureVerdict.NoDisclosureGateRef`, the one marker each of them
> names). A page withholds the whole narrative and audits the withholding; a
> digest and a rendered report replace each figure with the policy-naming marker,
> a chart citing a withheld fact keeps none of its plotted values in any of them,
> and a rendered report lists each withheld fact (id and policy, never the value)
> in a "Withheld values" section. A background render's values are withheld
> before they are queued, so its persisted payload carries no cited figure. A
> narrative citing no fact, and a report value that is not a narrative, are
> served as before. The rule is about fact citations; it says nothing of how
> another citation kind is judged.
> **Evidence:**
> `src/ToolUp.Platform.Core/Shared/Types/VectorKnowledgeTypes.fs`
> (`FactDisclosureVerdict.NoDisclosureGateRef`) ·
> `src/ToolUp.Platform.Core/Shared/NarrativeFacts.fs` (`redactElement`, what a
> figure and a chart keep) ·
> `src/ToolUp.Platform.Tests/InProcess/NarrativeDoorConsistencyTests.fs` (no
> value of a withheld chart leaves by any door) ·
> `src/ToolUp.PublicRendering/Server/PublicationReads.fs` (`PublicationRead.read`) ·
> `src/ToolUp.Reporting.Server/ReportSubscriptionJobHandler.fs`
> (`SubscriptionDigest`, the report file's render) ·
> `src/ToolUp.Reporting.Server/ReportApiHandler.fs` (`exportDoor`, the one
> withholding routine both arms run) ·
> `src/ToolUp.Reporting.Server/ReportingAITools.fs` (`discloseForJob`, and the
> job's render over already-disclosed values) ·
> `src/ToolUp.Platform.Tests/InProcess/FactPublicationTests.fs` (the page read
> with no gate; the one marker) ·
> `src/ToolUp.Reporting.Tests/InProcess/NarrativeEgressTests.fs` (the digest, the
> report file and the report API with no gate) ·
> `src/ToolUp.Platform.Tests/InProcess/ReportingAIToolsTests.fs` (the AI tool in
> the turn and as a job, with no gate and with a gate that clears a figure) ·
> `docs/migrations/1586-publication-reads-fail-closed-and-taint-rekey.md` (Phase 1586) ·
> `docs/migrations/1642-report-rendering-withholds-with-no-disclosure-gate.md` (Phase 1642)

> **AZ-13 — A tenant's webhook cannot make the server connect to an internal
> address: not by its URL, not by a redirect, and not by changing its DNS after
> the URL was checked.**
> *Enablement:* Default on wherever webhooks are enabled. An operator weakens it
> only by naming a host in `ServerConfig.SecurityPosture.WebhookUrlAllowedHosts`,
> which exempts exactly that host.
> A webhook URL is checked when it is registered and again before each delivery:
> it must be absolute http(s), and every address its host resolves to must be
> public. Delivery then runs on a transport that follows no redirect (a
> receiver's 3xx is recorded as its answer) and whose connect step resolves the
> host itself, classifies every address it may connect to, and connects only to
> those, so a name repointed at an internal address between the check and the
> connection is refused at the socket. Both steps ask one classifier
> (`AddressClass`), which refuses loopback, private (RFC 1918), carrier-grade NAT
> shared (`100.64.0.0/10`), link-local, cloud instance-metadata, unique-local and
> site-local IPv6, multicast, broadcast, reserved and documentation ranges, and
> the IPv6 transition tunnels, and which judges an IPv4 address carried in IPv6
> (mapped, or under the well-known NAT64 prefix) as the IPv4 address it carries.
> A refusal names the class of address and the host the tenant supplied, never a
> resolved address, so it cannot be used to map internal DNS; the address goes to
> the operator's log. A failed delivery reads the response headers and at most
> 1,028 bytes of the body, for the delivery log's 256-character excerpt.
> *Not covered:* a deployment that sends webhooks through a forward proxy
> (`HTTP_PROXY`, `HTTPS_PROXY`) connects to its proxy, and the proxy resolves the
> receiver's name; only the URL check stands in front of a proxied delivery.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/AddressClassifier.fs` (`AddressClass`) ·
> `src/ToolUp.Platform.Server/Server/WebhookUrlValidator.fs` (`check`,
> `deliveryHandler`) ·
> `src/ToolUp.Platform.Server/Server/WebhookDispatcher.fs` (`readExcerpt`, the
> re-check before each delivery and test fire) ·
> `src/ToolUp.Platform.Server/Server/WebhookApiHandler.fs` (the check at
> registration) ·
> `src/ToolUp.Platform.Server/Server/Compose/ComposeJobs.fs`
> (`buildWebhookSubsystem`, which builds the delivery client on the transport) ·
> `src/ToolUp.Platform.Tests/InProcess/WebhookDeliveryPinTests.fs` (each attack
> against a real loopback listener that must see no connection: a redirect, a
> rebound name, an IPv4-mapped literal, a name with one private answer among
> several; and a 256 MiB error body) ·
> `docs/migrations/1319-webhook-delivery-connects-only-to-the-address-it-validated.md` (Phase 1319)

> **AZ-14 — A redirect cannot carry a platform client past the egress policy,
> and a Web Push send goes only to a public https push service.**
> *Enablement:* Default on. The egress policy itself is the deployment's
> (`EgressEnforcement.install`); with none installed every hop is permitted, and
> the hops are still followed under the rules below.
> A client built by `PlatformHttpClient` (or the named `IHttpClientFactory`
> client) does not let its primary handler follow redirects: at its first request
> the egress handler switches a following `HttpClientHandler` or
> `SocketsHttpHandler` to handing redirects back and follows them itself, up to
> the primary's own redirect limit. Each hop is asked of the installed policy and
> the route's grant exactly as the first request is; a refused hop raises
> `EgressDeniedException` and writes an `EgressDenied` audit row naming the
> origin, and nothing is sent to it. A hop drops `Authorization`; a hop to
> another origin keeps only content-neutral headers (`Accept*`, `Cache-Control`,
> `Pragma`, `User-Agent`), so an API key, a cookie or a signature is not carried
> to the origin a redirect named; a primary configured with credentials is not
> led to another origin at all. A downgrade from https to http and a target that
> is not http(s) are not followed. A primary that already refuses redirects is
> left alone and its caller sees the 3xx (the Knowledge Base URL import walks
> its own redirects that way, re-gating each against its ingestion allow-list).
> A following primary that has already sent a request of its own cannot be
> taken over, and the client refuses rather than follow below the policy.
> The Web Push sink judges a subscription's endpoint before it encrypts
> anything: an absolute https URL whose host resolves only to public addresses
> (the `AddressClass` classifier of AZ-13), refused otherwise as a permanent
> failure naming the class, never the address. The send runs on the platform
> client, so the egress policy (a deployment's declared push-service origins)
> judges it, over the webhook delivery transport of AZ-13, which re-classifies
> every address at connect and follows no redirect.
> *Not covered:* clients that do not reach the egress handler at all. In this
> release those are the `new HttpClient` sites of the HashiCorp Vault and GCP
> Secret Manager stores, the Stripe client, the Whisper and Azure Speech
> providers, the Entra and Google directory providers and the Google directory
> validator, the OAuth refresh-token and public form-submission clients built at
> compose, the webhook delivery client (which has AZ-13's guard instead), and the
> HTML-to-PDF renderer's asset client (which re-checks each hop against its
> content policy); and every vendor SDK that brings its own transport (the AWS,
> Azure and Google Cloud SDK clients of the storage, secrets, key-management,
> signing and data-source companions, and the Snowflake driver). SMTP and
> PostgreSQL connections are not HTTP and are outside this policy by design.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/EgressPolicyHandler.fs` (`EgressRedirects`,
> `EgressPolicyHandler`, `PlatformHttpClient`) ·
> `src/ToolUp.Platform.Tests/InProcess/EgressPolicyTests.fs` (a redirect to an
> unlisted origin over a real loopback transport that must see no connection; a
> shared primary; a credentialed primary; a primary that already sent; and per
> hop a relative and a protocol-relative `Location`, a 307 carrying a body, the
> method rewrites, a downgrade and non-http targets, headers carried to another
> origin, a loop, and the synchronous path) ·
> `src/NotificationChannels/Push/WebPush/WebPushNotificationSink.fs`
> (`judgeEndpoint`, the sink's platform client) ·
> `src/NotificationChannels/ToolUp.NotificationChannels.Tests/WebPushNotificationSinkTests.fs`
> (http, loopback, a name resolving to loopback, private, link-local, metadata
> and IPv6 local endpoints refused with a listener that must see no connection;
> a public endpoint refused by a deny-all egress policy) ·
> `docs/migrations/1320-the-egress-policy-judges-every-hop-and-every-outbound-client.md` (Phase 1320)

> **AZ-15 — A team administrator cannot use a service account to reach what
> their own permissions withhold.**
> *Enablement:* Always on wherever service accounts are enabled
> (`ServerConfig.Stores.ServiceAccounts`, off by default); there is no setting
> that weakens it.
> A service account's token acts with the permissions its account declares. An
> `Owner` or `Admin` of a team may therefore create an account, replace its
> permissions, mint a token on it or re-enable it only when they hold every
> permission concerned: the set the call names when creating or replacing, the
> set the account already declares when minting or re-enabling. The whole set is
> judged, not the change. A caller holds what the team granted them, under the
> `Read` / `Write` / `Admin` hierarchy, and a team that never configured
> permissions restricts nobody. A platform write surface (`WriteGate.Surface`)
> that the caller's own permissions do not name is held at `Write`, which the
> team role confers, and never at `Admin`. Every other name is a module name,
> compared exactly, so a variant in case or spacing is a module the caller does
> not hold. Anything not held is refused with HTTP 403, naming the permission and
> the module, and nothing is stored.
> *Not bounded:* a platform administrator, whom module permissions do not
> restrict, though in a team they still need the `Owner` or `Admin` role; a user
> in their own personal scope, which they own outright; and disabling an account
> or revoking a token, which grant nothing.
> *Not covered:* the check and the mint or re-enable are two steps, so if another
> administrator widens the account between them, the caller's mint or re-enable
> applies to the wider set. A write surface declared outside `WriteGate.Surface`
> (`_platform.forms`, `_platform.ai_settings` and `_scheduling` in this release)
> is treated as a module name: an administrator restricted by module permissions
> must hold it explicitly to grant it, even where their team role lets them write
> to it.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/ServiceAccountApiHandler.fs` (`notHeldBy`,
> `authorisedToGrant`, `authorisedToUse`, `answerRefusal`) ·
> `src/ToolUp.Platform.Server/Server/Compose/BuildRouteHandlers.fs`
> (`serviceAccountApiHandler`, the mount that answers the refusal 403) ·
> `src/ToolUp.Platform.Server/Server/MaintenanceApiHandler.fs`
> (`WriteGate.Surface`) ·
> `src/ToolUp.Platform.Core/Shared/Types/AccessContext.fs`
> (`ModulePermissions.grants`, `hasPermission`) ·
> `src/ToolUp.Platform.Tests/InProcess/ServiceAccountApiHandlerTests.fs` (what a
> caller holds against what is declared, for each of the four calls over the real
> store; the personal scope; an empty permission list; and the 403 through the
> composed router)

---

## 4. Encryption

> **EN-1 — HTTPS redirection and forwarded-header trust are explicit
> configuration, validated at startup.**
> *Enablement:* Default on (forwarded-header trust); operator-set (HTTPS
> redirection).
> Behind a TLS-terminating proxy, forwarded-header trust is what lets secure
> cookie scoping and absolute-URL construction see the originating scheme. A
> validator checks the setting against the deployment shape, because getting it
> wrong silently degrades both cookie security and the anonymous rate-limit
> partition.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/ForwardedHeadersTrustValidator.fs` ·
> `docs/platform/auth.md` (§"Hardening checklist for production")
>
> *Transport encryption itself is terminated by the deployment's infrastructure —
> see [§10](#10-out-of-scope-and-known-limitations).*

> **EN-2 — Application-tier envelope encryption at rest is available for every
> blob-backed store, transparently.**
> *Enablement:* Opt-in (a storage decorator).
> The decorator wraps any `IBlobStorage` and applies AES-256-GCM envelope
> encryption. The envelope is `[Magic:4][KeyIdLen:1][KeyId:N][Nonce:12][Tag:16]
> [Ciphertext:M]`, using the BCL `AesGcm` primitive: a 256-bit key, a 12-byte
> nonce, and a 16-byte AEAD authentication tag. The envelope is opaque to the
> underlying storage, so the control composes with, rather than replaces,
> bucket-level or provider-managed encryption.
> **Evidence:** `src/ToolUp.Platform.Server/Server/EncryptedBlobStorage.fs` ·
> `src/ToolUp.Platform.Core/Shared/EncryptionTypes.fs` ·
> `src/ToolUp.Platform.Server/Server/Compose/ComposeEncryption.fs` (applies the
> decorator to the resolved storage so every downstream store inherits it —
> a store cannot opt out by construction) ·
> `docs/platform/storage.md` (§"Encryption at rest (application-level)")

> **EN-3 — Per-tenant key resolution supports cryptographic erasure
> (crypto-shred), gated by the platform-administrator role.**
> *Enablement:* Opt-in (select the per-scope key resolver).
> With the per-scope resolver, each tenant's data is encrypted under its own key.
> Destroying that key makes the tenant's data unreadable — the key id in the
> envelope no longer resolves — which is materially faster and more complete than
> walking and deleting every object. **Timing is stated precisely rather than as
> "immediate": the erasure is complete on the replica serving the request when the
> call returns, and completes across the remaining replicas at minute grain.** A
> destroy broadcasts a key-destroyed envelope over the notification channel so
> every other replica drops its cached copy of the key; the propagation window is
> the configured channel companion's fanout latency. **Channel wiring is optional
> on a single replica and required on more than one, and the difference is
> enforced rather than documented:** a deployment that *declares* more than one
> replica — in configuration or through the environment; either counts — is
> **refused at startup** when the broadcast cannot reach a sibling, whether
> because the resolver was never wired to a channel or because the wired channel
> is the in-process default that cannot cross a process boundary. A deployment
> whose *shape* implies several replicas without declaring a count is warned
> rather than refused, because a single-replica multi-tenant deployment is
> legitimate and its fanout is correctly a no-op. The administrative endpoint
> is role-gated, and four audit events fire — key creation, rotation, destruction,
> and one destruction-acknowledgement per replica that drops the key, so the trail
> evidences fleet-wide erasure rather than only the replica that served the
> request. Each carries the acting user, the target scope, and a server-side
> timestamp.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/PerScopeKeyResolver.fs` (one key per
> scope, persisted through `ISecretStore`) ·
> `src/ToolUp.Platform.Server/Server/SingleKeyResolver.fs` (the platform-wide
> alternative, for deployments where per-tenant shred is not a requirement) ·
> `src/ToolUp.Platform.Server/Server/IBlobEncryptionKeyResolver.fs` ·
> `src/ToolUp.Platform.Server/Server/EncryptionAdminHandler.fs` ·
> `src/ToolUp.Platform.Server/Server/Lifecycle/EncryptionKeyProvisionLifecycle.fs`
> and `src/ToolUp.Platform.Server/Server/Lifecycle/EncryptionKeyLifecycle.fs`
> (mint on tenant provision, shred on deprovision) ·
> `src/ToolUp.Platform.Server/Server/PerScopeKeyResolverDistributedValidator.fs`
> (refuses a declared scale-out deployment whose shred cannot reach a sibling —
> either unwired or on an in-process channel — because shred must invalidate
> every replica's key cache; the declaration is read from
> `ServerConfig.MultiInstance.ReplicaCount` as well as `TOOLUP_REPLICA_COUNT`, so configuring
> the count in code cannot bypass the refusal) ·
> `src/ToolUp.Platform.Server/Server/KeyDestroyAckCoverageValidator.fs` (warns
> when the same combination appears in a multi-tenant shape that has not declared
> its replica count — the case the refusal above cannot see) ·
> `src/ToolUp.Platform.Core/Shared/EncryptionTypes.fs` (the key-destroyed
> broadcast envelope) ·
> `docs/migrations/232-encryption-admin-token-hardening.md` ·
> `src/ToolUp.Platform/technical-guide/03-authentication-secrets-and-encryption.md`
> (§"Timing contract: minute-grain replica-fanout time, not instant") ·
> `docs/platform/storage.md` (§"Key resolvers")

> **EN-4 — Key custody can be delegated to an external KMS without changing the
> encryption seam.**
> *Enablement:* Opt-in (a companion package).
> Key resolution is an interface; KMS-backed resolvers ship as companions for the
> three major cloud key-management services, so a deployment that must hold keys
> outside the application does so without forking the storage layer.
> **Evidence:** `src/Encryption/AwsKms/AwsKmsKeyResolver.fs` ·
> `src/Encryption/AzureKeyVault/AzureKeyVaultKeyResolver.fs` ·
> `src/Encryption/GoogleCloudKms/GoogleCloudKmsKeyResolver.fs` ·
> `docs/migrations/22a-kms-encryption-resolvers.md`

> **EN-4b — Provider-side encryption-at-rest posture is probed at startup for
> each cloud storage backend.**
> *Enablement:* Always on (when the corresponding storage companion is
> composed).
> Each cloud storage companion ships its own preflight validator checking the
> bucket- or container-level at-rest posture, so a deployment that relies on
> provider-managed encryption is told at boot if the bucket does not actually
> have it.
> **Evidence:**
> `src/Storage/AwsS3Storage/AwsS3EncryptionAtRestValidator.fs` ·
> `src/Storage/AzureBlobStorage/AzureBlobEncryptionAtRestValidator.fs` ·
> `src/Storage/GoogleCloudStorage/GcsEncryptionAtRestValidator.fs` ·
> `src/ToolUp.Platform.Tests/Contracts/IBlobStorageContract.fs`

> **EN-5 — Credentials reach a companion through the secret store, are scoped,
> and are read per call so rotation needs no redeploy.**
> *Enablement:* Always on for the interface contract and the scope guarantee;
> the "never read environment variables directly" part is a **documented
> authoring rule verified by review, not by an analyzer** — see
> [§10 known limitations](#known-limitations-of-the-shipped-controls).
> Every credential-bearing companion takes `ISecretStore` through its
> construction function. The interface contract requires that a secret
> registered under one scope is **never** returned for another scope's lookup,
> and that callers pass a scope derived from a resolved storage scope rather
> than an arbitrary string — the same isolation boundary as
> [TI-1](#1-tenant-isolation), applied to secret material. Reads happen **per
> call**, not once at construction, so a rotated credential takes effect without
> a redeploy or a restart. Exactly one component in the SDK reads environment
> variables and turns them into secrets, which is what makes the rule auditable
> by grep rather than by inspection of every companion.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/Interfaces/ISecretStore.fs`
> (the scope-isolation contract, stated normatively in the interface) ·
> `src/ToolUp.Platform.Server/Server/Infra/EnvironmentSecretStore.fs` (the one
> sanctioned environment-variable reader) ·
> `src/ToolUp.Platform.Server/Server/Infra/EncryptedSecretStore.fs` (envelope
> encryption plus master-key rotation; what it refuses is EN-5b below) ·
> `src/ToolUp.Platform.Server/Server/Infra/ResilientSecretStore.fs` ·
> `src/ToolUp.Platform.Tests/Contracts/ISecretStoreContract.fs` ·
> `src/Secrets/AwsSecretsManager/` · `src/Secrets/AzureKeyVault/` ·
> `src/Secrets/GcpSecretManager/` · `src/Secrets/HashiCorpVault/` ·
> `src/ToolUp.Stripe.Webhook/WebhookSigner.fs` (`verifyWithFetcher` — the
> per-call-resolution seam for the Stripe webhook signing secret; the by-value
> `verify` is retained for callers whose secret genuinely is fixed for the
> process lifetime, and its header states that those need a restart) ·
> `docs/operations/credential-rotation.md` (the per-call provider seam, the
> change-detection cache shape, and the checklist for a new secret-bearing
> companion)

> **EN-5b — An encrypted secret that does not open is refused, and opens only
> for the scope and key it was written for.**
> *Enablement:* Opt-in (compose `EncryptedSecretStore` with a master key, as
> `SecretStore.fromEnv` does by default once `TOOLUP_SECRETS_MASTER_KEY` is set).
> Each secret is an AES-256-GCM envelope whose associated data is its scope and
> key, each length-prefixed. One that was altered, was encrypted under another
> master key, or was copied from another scope or key fails authentication, and
> the read raises an error naming the scope and key. The stored text is never
> returned in place of the secret, and the secret is never reported as absent, so
> a component that creates a missing key does not overwrite a damaged one. An
> envelope is also refused when no master key is configured. With a master key
> configured, a secret stored as plaintext is refused too, except one the process
> environment supplies, or where the deployment composes the store with
> `allowLegacyPlaintext` for a migration.
> *Limit (stated at 0.57.0):* envelopes written before 0.57.0 carry no associated
> data. They are still read, and until the master key is replaced a copy of one
> opens under any scope and key. `rotateScope` to a new key retires them.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/Infra/EncryptedSecretStore.fs` ·
> `src/ToolUp.Platform.Tests/InProcess/EncryptedSecretStoreTests.fs` (every
> single-bit alteration of both envelope versions, the copied envelope, the wrong
> and the missing master key) ·
> `docs/migrations/1505-encrypted-secret-store-fails-closed-and-binds-aad.md`

> **EN-6 — A deployment that would persist OAuth refresh tokens to a plaintext
> secret store refuses to start.**
> *Enablement:* Always on (a security-class validator).
> Registering an OAuth credential flow against a non-encrypting secret store in
> any non-anonymous deployment is an `Error`. The deployment refuses to start
> rather than silently persisting long-lived third-party credentials in
> cleartext.
> *Trust model (stated at 0.25.1, Phase 1001):* the store judged is the one the
> deployment COMPOSES — the app's own via `ServerApp.withSecretStore`, else the
> `FileSecretStore` default, after the resilience decorator, which forwards the
> inner store's declaration. Beside the master-key and `TOOLUP_SECRET_STORE`
> checks, a store that DECLARES `EncryptsAtRest` through
> `ISecretStoreAtRestPosture` passes. The declaration is taken at its word, as
> the `secret-store-at-rest-posture` validator already takes it: a custom store
> must declare it only when it is true, and that claim is the supplier's
> responsibility. The default and environment-switch paths are unchanged.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/OAuthSecretEncryptionModeValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/EncryptedSecretStoreModeValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/OAuthFlowValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/Infra/SecretStoreFromEnv.fs`
> (`declaresEncryptionAtRest`) ·
> `src/ToolUp.Platform.Server/Server/SDK.Server.fs` (`composeSecretStore`) ·
> `src/ToolUp.Platform.Tests/InProcess/ServerAppSecretStoreTests.fs` ·
> `docs/migrations/138-oauth-credential-at-rest.md` (Phase 138) ·
> `docs/migrations/1001-serverapp-secret-store.md` (Phase 1001)

> **EN-7 — Webhook signing secrets are held in the secret store, not in the
> subscription record, and a rotation propagates across instances without a
> restart.**
> *Enablement:* Always on for newly-created subscriptions; backward compatible
> on read. The cross-instance rotation broadcast is on once the registry is
> wired to a notification channel, which `compose` does automatically.
> Earlier versions persisted the signing secret in cleartext alongside the
> subscription. It now lives in `ISecretStore`, i.e. encrypted at rest wherever
> the composed store encrypts. A validator checks the webhook secret and URL
> configuration at startup.
> Rotation is resolved per delivery rather than cached by the dispatcher, but a
> **caching** secret store (the file-backed store memoises per scope with no
> expiry) would otherwise keep a rotated secret stale on every instance that did
> not perform the rotation — for the life of its process. A successful
> `RotateSecret` therefore publishes a reference-only invalidation envelope on
> the reserved platform notification topic, and every other instance drops its
> cached secret material for that scope. Convergence is bounded by the
> configured channel's fanout latency (minute-grain per that interface's
> precision contract), not unbounded. On more than one instance the broadcast
> needs a distributed channel companion to leave the publishing process; a
> rotation performed with no channel wired is counted and the first is logged at
> security class, because the symptom otherwise presents as a receiver rejecting
> genuine deliveries as forged rather than as stale configuration.
> **Evidence:** `src/ToolUp.Platform.Server/Server/WebhookSecretValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/WebhookUrlValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/WebhookRegistry.fs` (the rotation
> broadcast, the unwired-rotation accounting, and the eventual-consistency
> contract stated in the type's header) ·
> `src/ToolUp.Platform.Core/Shared/WebhookTypes.fs`
> (`WebhookSecretRotatedEnvelope` + the reserved notification key) ·
> `src/ToolUp.Platform.Core/Shared/Interfaces/ISecretStore.fs`
> (`ISecretCacheInvalidation`, the opt-in seam a caching store implements) ·
> `src/ToolUp.Platform.Server/Server/Compose/ComposeJobs.fs`
> (`wireWebhookRegistryToNotificationChannel`, incl. the degraded-capability
> entry on a subscribe failure) ·
> `src/ToolUp.Platform.Tests/InProcess/WebhookSecretRotationBroadcastTests.fs`
> (two instances over one channel, with the unwired case asserted as a control) ·
> `docs/migrations/6d-A-webhook-secret-at-rest.md` (Phase 6d.A)

> **EN-8 — Local on-disk secret material has its file permissions validated, and
> unencrypted local storage is surfaced.**
> *Enablement:* Always on.
> The development-shaped local secret file and local blob storage both carry
> preflight checks, so a deployment that reached production on a development
> substrate is told so at boot rather than discovered later.
> **Evidence:**
> `src/ToolUp.Platform.Server/Server/LocalSecretFilePermissionsValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/LocalStorageEncryptionValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/DataProtectionBackendValidator.fs`

---

## 5. Audit

> **AU-1 — Audit events are emitted by the SDK's own bookkeeping, not by
> application code choosing to record something.**
> *Enablement:* Always on.
> The audit log sits on top of the event store and records typed audit events
> under a reserved platform namespace (`_platform.audit`). The shipped families
> cover authentication and session, team and membership changes, authorization
> and platform-role grants, file operations, entity mutation, encryption-key and
> artefact-signing lifecycle, OAuth credential lifecycle, tenant provisioning and
> offboarding, notifications, audit-replication outcomes, knowledge-base access,
> model and dataset lifecycle, grounding and answer verification, peer and
> federation rounds, consent and classified-field access, and operational signals
> (health-state, config drift, rate limiting, compute budget). Each event carries
> the acting user, the affected user where different, the resource id, and a
> server-side timestamp. Job-scheduler and data-ingestion events are NOT audit
> events — they are domain events under their own source modules (`_platform.jobs`,
> `_platform.dataingestion`), so they neither pass the audit codec registry nor
> reach the audit sinks.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/Audit/AuditEnvelope.fs` (`IAuditLog`) ·
> `src/ToolUp.Platform.Core/Shared/AuditTypes.fs` (`AuditEvent`) · `src/ToolUp.Platform.Server/Server/AuditLog.fs` ·
> `docs/reference/audit-event-reference.md` (the generated, exhaustive inventory —
> projected from the union, gated by `AuditEventRegistryTests`) ·
> `docs/platform/events.md` (§"Audit log" — families and emission narrative)

> **AU-2 — An audit event type that is not decodable for external replication
> fails the build.**
> *Enablement:* Always on.
> Every audit case is decoded through a single codec registry shared between the
> on-platform audit trail and the external replication path. A reflection-based
> exhaustiveness test fails the build if a new audit case is added without a
> registry entry. This closes the failure mode where an external SIEM silently
> stops receiving a category of events because someone added a case and forgot
> the decoder. Unrecognised or malformed payloads land in a per-batch decode
> failure summary rather than advancing the cursor with no signal.
> **Evidence:** `src/ToolUp.Platform.Server/Server/AuditLog.fs` (the registry) ·
> `src/ToolUp.Platform.Tests/InProcess/AuditEventRegistryTests.fs` ·
> `docs/platform/events.md` (§"Exhaustive event coverage")

> **AU-3 — Dispatcher-emitted audit redacts by default: a field is excluded from
> the audit row unless it is explicitly marked safe.**
> *Enablement:* Opt-in per method; redaction is always on within it.
> A compliance-sensitive API method opts into audit with an attribute; the
> dispatcher then emits one uniform row after each successful invocation
> carrying the subject, correlation id, kind, and a **redacted** snapshot of the
> input. Fields are whitelisted individually; anything not whitelisted renders as
> a redaction marker. **Forgetting the attribute keeps personal data out of the
> audit row** — the failure mode is a less useful row, never a leaked one.
> Idempotent replays do not double-audit. The whitelist marker is recognised by
> **CLR type identity** over the two sanctioned attribute families, so an
> attribute that merely shares the marker's simple name cannot defeat redaction;
> a name collision refuses composition rather than being honoured or silently
> ignored.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/AuthAttributes.fs` ·
> `src/ToolUp.Platform.Server/Server/Remoting/Audit.fs` (the redaction switch and
> its marker family) ·
> `src/ToolUp.Platform.Server/Server/Remoting/Giraffe/GiraffeAdapter.fs` (the
> collision refusal site) · `src/ToolUp.Platform.Server/Server/Api.fs` ·
> `src/ToolUp.Platform.Tests/InProcess/AttributeRecognitionSweepTests.fs` ·
> `docs/migrations/69h-audit-annotation-sweep.md` (Phase 69h) ·
> `docs/migrations/727-attribute-recognition-sweep.md` (Phase 727)

> **AU-4 — The behaviour when an audit write fails is a declared policy, not an
> implementation accident.**
> *Enablement:* Default on as `LogAndContinue`; the stricter policies are
> operator-selected.
> Three policies: `LogAndContinue` (record the failure, let the action proceed),
> `RefuseAction` (fail the action — audit is a precondition), and
> `DegradeToFile` (write to a local fallback store and replay it when the
> primary recovers). A regime that requires audit to be a precondition of the
> action can have exactly that, and can evidence which policy is configured.
> The policy is decided at the seam and stated on the interface:
> `IAuditLog.Record` answers `Async<Result<unit, AuditWriteError>>` and never
> raises — `Error` under `RefuseAction` (`StoreUnavailable`, or
> `ChainHeadConflict` for a permission row), `Ok` under the other two — and
> every call site says what it does with the answer (`AuditRow.emit` to
> propagate, `AuditRow.orRefuse` where the site has no error channel,
> `AuditRow.bestEffort` where the row records a decision already taken), so no
> site swallows a refusal by accident. `Record` takes the typed `AuditScope` and
> the row's actor (`AuditSubject`: the request's principal, or the emitting
> component as `SystemAudit`), and the actor is persisted with the row — a
> replicated row names who it is attributed to, never a guess from its stream
> key. A component holds an `IAuditLog`, never an optional one; `NoOpAuditLog` is
> the value of a deployment with audit off.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/Audit/AuditEnvelope.fs`
> (`IAuditLog`, `AuditWriteError`, `AuditRow`) ·
> `src/ToolUp.Platform.Server/Server/AuditLog.fs` (`EventStoreAuditLog`, the
> seam) · `src/ToolUp.Platform.Tests/InProcess/AuditEmitTests.fs` (each mode
> pinned, a classified read refused under `RefuseAction`, and the actor round-trip) ·
> `src/ToolUp.Platform.Core/Shared/Config/RuntimeModes.fs`
> (`AuditFailurePolicy`) ·
> `src/ToolUp.Platform.Server/Server/AuditFallbackStore.fs` ·
> `src/ToolUp.Platform.Server/Server/AuditFallbackReplayService.fs` ·
> `src/ToolUp.Platform.Server/Server/AuditLogModeValidator.fs` ·
> `src/ToolUp.Platform.Server/Server/AuditLogHealthCheck.fs` · Phase 9t ·
> Phase 1062

> **AU-5 — Audit can be replicated to external sinks the deploying organisation
> does not control, with a stated delivery guarantee.**
> *Enablement:* Opt-in (compose one or more sinks).
> A live hook feeds each audit write into a per-sink bounded channel
> (sub-second in steady state), and a background catch-up sweep re-reads from a
> persisted per-sink-per-scope cursor to mop up anything the live path dropped
> across a restart or backpressure event. The delivery guarantee is stated
> plainly: **at-most-once in steady state, at-least-once across a restart**, so
> sinks are required by contract to be batch-idempotent. Six sinks ship —
> object-storage archives for three clouds (compatible with bucket-level
> write-once retention), plus Splunk HEC, Datadog Logs, and CEF.
> **Evidence:** `src/ToolUp.Platform.Server/Server/IAuditSink.fs` ·
> `src/ToolUp.Platform.Server/Server/AuditReplicator.fs` ·
> `src/ToolUp.Platform.Tests/Contracts/IAuditSinkContract.fs` ·
> `src/AuditSinks/S3Archive/` · `src/AuditSinks/AzureBlobArchive/` ·
> `src/AuditSinks/GcsArchive/` · `src/AuditSinks/SplunkHec/` ·
> `src/AuditSinks/DatadogLogs/` · `src/AuditSinks/Cef/` ·
> `docs/platform/events.md` (§"External audit replication")

> **AU-6 — Audit sampling, where used, is per subject kind and deterministic.**
> *Enablement:* Opt-in; the default keeps every event.
> A deployment serving high anonymous volume can sample the anonymous-subject
> events that exist only for forensic visibility while keeping full fidelity on
> the subject kinds that tie to an accountable identity. The sampling decision is
> deterministic per event id, so a replay produces an identical sampled set —
> a sampled trail is reproducible, not merely smaller.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/Types/AuditSampling.fs` ·
> `src/ToolUp.Platform.Server/Server/AuditReplicator.fs` ·
> `docs/platform/security.md` (§"Audit visibility per subject kind")

> **AU-7 — Audit envelopes carry the subject kind and a schema version.**
> *Enablement:* Always on (where replication is composed).
> The envelope carries a typed audit subject discriminating anonymous, user,
> team, and claim-bearer actors, the scope id, the occurrence timestamp, and the
> original event; sinks declare the schema version they consume. Downstream
> observability can therefore filter and attribute by actor class without
> parsing free text.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/AuditTypes.fs` ·
> `src/ToolUp.Platform.Server/Server/AuditReplicatorTypes.fs` ·
> `docs/platform/events.md`

> **AU-8 — A refused credential is audited with the class of its refusal, and
> with nothing the credential asserted.**
> *Enablement:* Always on (wherever the OIDC, GitHub, LDAP or static-JWT
> provider is composed).
> A credential any of the four bearer providers refuses falls back to the
> anonymous principal. The provider stamps the refusal's class on the request,
> on its lenient and its strict path alike: one of a closed vocabulary
> (`credential_expired`, `credential_signature_invalid`,
> `credential_malformed`, `credential_unknown_key`,
> `credential_algorithm_refused`, `credential_wrong_issuer`,
> `credential_wrong_audience`, `credential_not_yet_valid`,
> `credential_too_old`, `credential_no_expiry`, `credential_keys_unavailable`,
> `credential_claim_unusable`, `credential_not_admitted`,
> `credential_not_recognised`, `credential_issuer_unavailable`). The last two
> belong to an opaque credential only its issuer can check: GitHub refusing an
> access token, or the directory refusing a password, an unknown login name or
> one two entries answer to, is `credential_not_recognised`, one class for all
> of them, so the trail does not say which login names exist; an issuer that
> cannot be reached, or gives no usable answer, is
> `credential_issuer_unavailable`. An LDAP `Basic` header that does not decode,
> or carries an empty name or password, is `credential_malformed`. A request
> that presented no credential stamps nothing. When the `/api` gate refuses that
> anonymous principal, its `AuthorizationDenied` row carries the class as its
> verdict, in place of the plain denial code; when a gated page answers `401`,
> as a bare `401` or a sign-in redirect, it writes the same row. Both go through
> the default `IAuthAuditHook`, whose flood guard keys on route, subject and
> verdict, so an expired and a forged credential on one route are counted
> apart and a probe still yields bounded volume. Only a member of the
> vocabulary is read back from the request, so no token, claim value, key id or
> unverified subject reaches the row. A failed audit write never changes the
> response.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/Audit/AccessAuditPayloads.fs`
> (`CredentialRefusal`) · `src/AuthProviders/Oidc/OidcAuthProvider.fs`
> (`refusalClass`, `stampRefusal`) ·
> `src/AuthProviders/GitHub/GitHubAuthProvider.fs` (`validate`) ·
> `src/AuthProviders/LdapActiveDirectory/LdapAuthProvider.fs` (`validate`) ·
> `src/ToolUp.Platform.Server/Auth/StaticJwtAuthProvider.fs`
> (`validateToken`) ·
> `src/ToolUp.Platform.Server/Server/SurfaceEnforcementMiddleware.fs`
> (`emitAuthDenial`, `recordRefusedCredential`) ·
> `src/ToolUp.PublicRendering/Server/PublicPageHandler.fs` (the page `401`) ·
> `src/ToolUp.Platform.Server/Server/AuthAuditHook.fs` (the flood guard) ·
> `src/ToolUp.Platform.Tests/InProcess/GatedSsrTests.fs` ·
> `src/AuthProviders/ToolUp.AuthProviders.Tests/GitHubAuthProviderTests.fs`,
> `LdapAuthProviderTests.fs` and `AuthProviderTests.fs` (`RefusalAudit`, a
> row per class per provider)
> (Phase 1263, Phase 1465)

---

## 6. Data-subject rights

The persistence model is deliberately built for *"what happened"* — versioned
data objects, an append-only event store, lineage links, retained audit. Article
17 erasure is the opposite requirement. This section is the bridge, and it is
explicit about where the SDK's responsibility ends.

> **Responsibility boundary.** The SDK provides the *tools* — export and erasure
> across every store, opt-in, scope-isolated, auditable. The deploying
> organisation chooses the **policy** per its own legal review and accepts
> liability for that choice. The SDK cannot know a deployment's jurisdiction, its
> retention obligations, or whether a given request is legally valid.

> **DS-1 — The data-subject-request substrate is opt-in and costs nothing when
> unused.**
> *Enablement:* Opt-in.
> Disabled by default: nothing registered, no administrative module injected, no
> endpoint mounted.
> **Evidence:**
> `src/ToolUp.Platform.Core/Shared/Types/DataSubjectTypes.fs`
> (`DataSubjectRequestMode`) · `docs/platform/data-subject-requests.md`

> **DS-2 — The erasure policy is a typed, three-valued choice, and the per-store
> consequence of each is documented rather than emergent.**
> *Enablement:* Opt-in; the policy is the deployment's declared choice.
> `HardDelete` removes the record; `Tombstone` (the default) preserves shape,
> version chains, and lineage while redacting identifying content;
> `RetainPerCompliance` preserves the audit and event record where retention law
> overrides the erasure request. A published matrix states what each policy does
> to each of the eight shipped store families, including the two that
> **refuse** `RetainPerCompliance` erasure by design — the event store and the
> lineage projected from it, because those *are* the audit trail.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/Types/DataSubjectTypes.fs`
> (`ErasurePolicy`) · `src/ToolUp.Platform.Server/Server/EventStoreErasureHandler.fs` ·
> `src/ToolUp.Platform.Server/Server/DataObjectStoreErasureHandler.fs` ·
> `src/ToolUp.Platform.Server/Server/LineageStoreErasureHandler.fs` ·
> `src/ToolUp.Platform.Server/Server/ConfigStoreErasureHandler.fs` ·
> `src/ToolUp.Platform.Server/Server/FeatureFlagStoreErasureHandler.fs` ·
> `src/ToolUp.Platform.Server/Server/BlobStorageErasureHandler.fs` ·
> `src/ToolUp.Platform.Server/Server/VectorStoreErasureHandler.fs` ·
> `docs/platform/data-subject-requests.md` (§"Per-store behaviour matrix" and
> the policy choice tree)

> **DS-3 — Erasure is two-phase — preview, then confirm — and every stage is
> audited.**
> *Enablement:* Opt-in.
> The preview runs every handler without mutating anything and returns per-handler
> affected counts for administrative review; the confirm executes. The
> orchestrator emits request-started, preview-completed, erasure-completed, and
> erasure-failed audit events. A handler that refuses records the refusal and
> does **not** abort the run — the other stores still erase, and the refusal is
> on the record. A partial failure marks the run resumable.
> **Evidence:** `src/ToolUp.Platform.Server/Server/ErasurePipeline.fs` ·
> `src/ToolUp.Platform.Server/Server/DataSubjectRequestApiHandler.fs` ·
> `src/ToolUp.Platform.Server/Server/IDataExporter.fs` (`IErasureHandler`, whose
> `Preview` and `Erase` are separate members — the two phases are a property of
> the contract, not a convention of the caller) ·
> `src/ToolUp.Platform.Tests/Contracts/IDataSubjectRequestContract.fs` ·
> `src/ToolUp.Platform.DataSubject.Tests/` ·
> `docs/platform/data-subject-requests.md` (§"Two-phase commit + audit")

> **DS-4 — Erasure and export are scope-bounded, non-negotiably.**
> *Enablement:* Always on within the substrate.
> If a subject belongs to two tenants, erasing within the first never touches the
> second, even though the same user identifier exists in both. The bound is the
> same structural scope derivation as every other store operation
> ([TI-1](#1-tenant-isolation)) — one tenant's erasure request can never reach
> another tenant's data.
> **Evidence:** `src/ToolUp.Platform.Server/Server/ErasurePipeline.fs` ·
> `src/ToolUp.Platform.Server/Server/Scope/StorageScopeResolver.fs` ·
> `docs/platform/data-subject-requests.md` (§"Scope isolation (non-negotiable)")

> **DS-5 — Article 15 export produces deterministic bytes and is scope-isolated.**
> *Enablement:* Opt-in.
> Export streams a single archive assembled from every registered exporter,
> concatenated in a deterministic order, so two exports of unchanged data are
> byte-identical and can be checksummed. Long-running exports run through the job
> scheduler with a durable store and progress notification, rather than blocking
> a request.
> **Evidence:** `src/ToolUp.Platform.Core/Shared/Types/DataSubjectApiTypes.fs` ·
> `src/ToolUp.Platform.Server/Server/IDataExporter.fs` ·
> `src/ToolUp.Platform.Server/Server/DSRExportJobHandler.fs` and
> `src/ToolUp.Platform.Server/Server/DSRErasureJobHandler.fs` ·
> `src/ToolUp.Platform.Server/Server/IBackgroundExportStore.fs` and
> `src/ToolUp.Platform.Server/Server/BlobBackedBackgroundExportStore.fs` ·
> `src/ToolUp.Platform.Server/Server/ConversationExporter.fs` and
> `src/ToolUp.Platform.Server/Server/ConversationEraseHandler.fs` (AI
> conversation history participates in both export and erasure) ·
> `src/ToolUp.Platform.DataSubject.Tests/Contracts/IBackgroundExportStoreContract.fs` ·
> `docs/migrations/09h-A-background-export-store.md` (Phase 9h.A) ·
> `docs/platform/data-subject-requests.md` (§"Export (Article 15)")

> **DS-6 — The erasure orchestrator names no concrete store; participation is by
> registration.**
> *Enablement:* Always on within the substrate.
> Stores opt into data-subject handling through extension points. A deployment
> registers handlers for the stores it actually runs, and a custom store
> participates without any edit to the orchestrator or the composition root. The
> practical consequence for a reviewer: the store list is not a closed set the
> vendor must have anticipated.
> **Evidence:** `src/ToolUp.Platform.Server/Server/ErasurePipeline.fs` ·
> `src/ToolUp.Platform.Server/Server/IDataExporter.fs` (the two registration
> interfaces) ·
> `src/ToolUp.Platform.Server/Server/Lifecycle/DataSubjectRequestLifecycle.fs` ·
> `docs/platform/data-subject-requests.md` (§"Composition — the extension-point
> pattern")

---

## 7. Portability rules for infrastructure interfaces

These six rules are not obviously "security" rules, and a reviewer may be
tempted to skip them. They belong here for two reasons a compliance assessment
cares about: they are what makes a **second implementation** of any
infrastructure interface possible (so a deployment is not captive to one job
scheduler, one storage backend, one notification transport, one audit sink), and
several of them are directly load-bearing for correctness under failure —
statelessness across invocations, retry expressed as data, and an explicit
ordering contract are what keep an audit or erasure run correct when a process
restarts mid-flight.

Any infrastructure interface that could plausibly be implemented by a distributed
framework must satisfy all six.

| # | Rule | What it forbids |
|---|---|---|
| 1 | **Identity by value** | Returning or accepting live handles (actor references, grain references) instead of values a second implementation could produce |
| 2 | **Async at every boundary** | Synchronous or fire-and-forget signatures that no distributed implementation could honour |
| 3 | **Retry and supervision as data** | Callback-shaped failure parameters that leak one framework's semantics into the contract |
| 4 | **Stateless handlers between invocations** | In-memory state carried between calls — a handler must receive everything it needs as parameters, because a host may deactivate or restart it |
| 5 | **No cross-shard ordering promises** | Guaranteeing an ordering across scopes that a partitioned implementation cannot deliver |
| 6 | **Precision at the lower bound** | Implying a timing precision some implementations cannot honour; the contract declares its floor |

Two corollaries are enforced alongside them: **no framework-specific
serialisation attributes** on any type crossing the client/server boundary, and
**no vendor SDK inside the core packages** — every cloud or vendor integration
lives in a companion behind an SDK interface (Guiding Principle 1), which is
also what keeps the core's supply-chain surface small.

> *Enablement:* Always on. The rules are a review gate on the SDK's own
> interfaces, and each is backed by an executable contract pack that any external
> implementation can run against itself.
> **Evidence:** `docs/platform/portability-rules.md` (the normative statement,
> the two documented exceptions, and the conformance bar) ·
> `src/ToolUp.Platform.Tests/Contracts/` (89 packs, including
> `IJobSchedulerContract`, `IEventStoreContract`, `IBlobStorageContract`,
> `IModuleQueryBusContract`, `INotificationChannelContract`,
> `ITenantLifecycleContract`) ·
> `src/ToolUp.Platform.Tests/Contracts/ArchitectureFitness.fs` ·
> `docs/platform/data-subject-requests.md` (§"Portability" — every erasure method
> passes the same six-rule audit) ·
> `docs/operations/degraded-capabilities.md`

---

## 8. AI safety

This section is deliberately the most conservative in the document, because AI is
where a security artefact is most likely to over-claim. Read the enablement
labels closely, and read [§10](#10-out-of-scope-and-known-limitations) for what the
SDK explicitly does **not** enforce about model providers.

> **AI-1 — AI-driven UI control is not shipped, and tool dispatch has a single
> gate seam that is consulted before any tool call reaches the browser.**
> *Enablement:* Opt-in — **and the unconfigured default is permissive.** Read
> this rule's last paragraph.
> The agent loop consults the registered tool authoriser **before** emitting any
> client tool invocation. A denied call is never dispatched, the model is told
> the action was refused via a typed result, and the refusal is written to the
> event store as an auditable denial event carrying the tool name, reason, active
> module and page, and the task and conversation ids.
> **The SDK ships no implementation of this seam.** If no authoriser is
> registered, the consult resolves to *allow*. A deployment that exposes
> AI-driven UI control in production is expected to register a default-deny
> allowlist; this is stated here, and in the repository's `SECURITY.md`, because
> a reviewer must not read "there is a gate" as "the gate is closed by default".
> **Evidence:** `src/ToolUp.AI.Core/Shared/AITypes.fs`
> (`IClientToolAuthorizer`) ·
> `src/ToolUp.AI.Server/Server/AIAgentEngine.fs` (the pre-dispatch consult and
> the denial audit) ·
> `src/ToolUp.Platform.Tests/Contracts/IClientToolAuthorizerContract.fs` ·
> `src/ToolUp.Platform.Tests/Contracts/IClientToolDispatchContract.fs` ·
> `../../SECURITY.md` (§"AI-tool authorizer seam", which states the threat model
> and the permanently-denied reserved namespace) ·
> `docs/platform/README.md`

> **AI-1b — The model is only ever offered the tools valid for the caller's
> surface, and tool names and schemas are sanitised before reaching a provider.**
> *Enablement:* Always on (where the AI companion is composed).
> The tool registry applies a per-surface visibility gate, so a tool restricted
> to one surface is not merely refused when called — it is never presented to
> the model in the first place, which removes it from the model's option space
> rather than relying on a downstream refusal. Tool names and the JSON schema
> sent to the provider are escaped and sanitised at the registry boundary.
> **Evidence:** `src/ToolUp.AI.Server/Server/AIToolRegistry.fs`

> **AI-1c — Model-facing write paths refuse unscoped requests and bound their
> payload size.**
> *Enablement:* Always on (where the AI companion is composed).
> The fast-path ingestion endpoint refuses a request that carries no resolved
> scope rather than defaulting to a shared one, and bounds the accepted payload
> — explicitly to cap the blast radius of prompt-injection and
> conversation-history forgery attempts, not merely for throughput.
> **Evidence:** `src/ToolUp.AI.Server/Server/FastPathBeaconHandler.fs`

> **AI-2 — The tool gate is defence in depth, and never substitutes for
> authentication or authorisation.**
> *Enablement:* Always on (as a design constraint).
> Authentication, surface enforcement, scope resolution, and permission guards
> run independently downstream and **never** consult the tool authoriser's
> decision. A compromised or misconfigured authoriser therefore cannot widen a
> caller's data access; it can only affect which UI actions the model may
> propose.
> **Evidence:** `../../SECURITY.md` (§"AI-tool authorizer seam — threat model") ·
> `src/ToolUp.Platform.Server/Server/SurfaceEnforcementMiddleware.fs` ·
> `src/ToolUp.Platform.Server/Server/Remoting/Auth.fs`

> **AI-3 — AI provider credentials go through the secret store, and can be issued
> and revoked administratively without a redeploy.**
> *Enablement:* Opt-in for the administrative key store; the secret-store rule is
> always on ([EN-5](#4-encryption)).
> Provider keys resolve through the same per-call secret seam as every other
> credential. A platform-administrator-issued key store lets a key be rotated or
> revoked as a single administrative action rather than a configuration change and
> redeploy. A deployment may also resolve a per-subject key so the cost and the
> data-handling relationship sit with the calling organisation.
> **Evidence:** `src/ToolUp.AI.Core/Shared/IPlatformAIKeyStore.fs` ·
> `src/ToolUp.AI.Server/Server/BlobPlatformAIKeyStore.fs` ·
> `src/ToolUp.AI.Server/Server/PlatformAIKeysHandler.fs` ·
> `src/ToolUp.AI.Core/Shared/IAIProviderFactory.fs` ·
> `src/AIProviders/README.md` (every shipped provider resolves its key per call
> from the injected secret store, never from an environment variable) ·
> `src/ToolUp.Platform.Tests/Contracts/IPlatformAIKeyStoreContract.fs` ·
> `docs/platform/security.md` (§"AI-cost-ceiling considerations", which
> enumerates the five hardening postures in increasing order of operator effort)

> **AI-4 — AI streaming endpoints are subject to the same authentication model as
> every other endpoint, with an explicit validator for the streaming shape.**
> *Enablement:* Always on.
> Server-sent-event endpoints have a distinct identity lifecycle from ordinary
> request/response calls; a dedicated validator checks the streaming
> authentication mode at startup rather than leaving the difference implicit.
> **Evidence:** `src/ToolUp.Platform.Server/Server/SseAuthModeValidator.fs` ·
> `docs/migrations/117-sse-identity-lifecycle.md` ·
> `docs/platform/sse-deployment.md`

> **AI-5 — The AI wire format has a published conformance corpus.**
> *Enablement:* Always on.
> The wire format between the AI tiers is specified and backed by a shared
> conformance corpus executed on both the .NET and the browser-compiled sides, so
> a divergence between the two is a test failure rather than a runtime surprise.
> **Evidence:** `src/ToolUp.AI.Wire/` ·
> `src/ToolUp.AI.Wire.Conformance/Shared/ConformanceSuite.fs` ·
> `src/ToolUp.AI.Wire.Conformance/Shared/Corpus.fs` ·
> `src/ToolUp.AI.Wire.Conformance/README.md` ·
> `src/ToolUp.AI.Wire.Conformance/PORTABILITY.md`

> **AI-6 — The default module surface requirement excludes anonymous subjects, so
> exposing AI to unauthenticated callers is an explicit act.**
> *Enablement:* Always on.
> The default requirement admits authenticated users and team members only. A
> deployment that wants anonymous AI access must declare the looser requirement
> — which is the design intent, because anonymous AI access is a cost-asymmetric
> surface (the caller pays nothing; the deployment pays per token).
> **Evidence:** `src/ToolUp.Platform.Server/Server/SurfaceEnforcementMiddleware.fs` ·
> `docs/platform/security.md` (§"AI-cost-ceiling considerations")

---

## 9. Supply chain

Two questions sit behind this section, and they are different from each other.
The first is what a consumer can verify about the packages this project
publishes. The second is what stands behind the *native* code a deployment ends
up executing in-process, which is the sharpest supply-chain question the SDK
touches: a native library is not constrained by anything in §1–§8 — it runs with
the full authority of the process, and no type, validator or gate in this
document reaches it.

The section is deliberately narrow. It does not claim a dependency-review
process, a vulnerability-scanning posture, or anything about the upstream
projects themselves. What it states is what is *enforced*.

> **SC-1 — Every published package carries a signed build-provenance attestation
> and a software bill of materials.**
> *Enablement:* Always on for the released channel.
> Publication runs from a tag through a workflow that mints a signed in-toto
> build-provenance statement per pushed package, binding it to the source commit
> and the build environment, and emits a CycloneDX SBOM per package on the same
> path. Authentication to the registry is short-lived and OIDC-derived rather
> than a stored key. A consumer verifies a package against the attestation with
> `gh attestation verify <nupkg> --repo <owner>/<repo>`, which is a check on the
> artefact they actually downloaded rather than a claim in this document.
> **Evidence:** `.github/workflows/publish-nuget.yml` (the attestation and SBOM
> steps, and the trusted-publishing exchange) ·
> `docs/migrations/182-release-sbom-provenance-attestation.md` ·
> `docs/migrations/216-module-sbom-in-stamp-manifest.md` (the module-binding
> stamp manifest, which carries the same information for a composed deployment's
> own modules)

> **SC-2 — No package in this repository vendors a native binary.**
> *Enablement:* Always on. Structural, and checkable by a reviewer in one
> command.
> Nothing in the tracked source tree is a `.dll`, `.so` or `.dylib`:
> `git ls-files | grep -E '\.(dll|so|dylib)$'` returns nothing at the tag under
> review. The one companion with a native dependency — the Tesseract OCR
> provider — declares no foreign-function bindings of its own and takes its
> engine from a published upstream package pinned centrally, so the review
> surface for a native-contract change is that pinned version rather than a
> local binding file, and its integrity rests on the upstream package's own
> signature. **This repository records no digest of its own for it**, which is
> stated because the alternative reading — that a pinned version implies a
> recorded hash — is the kind of assumption this document exists to remove.
> **Evidence:** `src/OcrProviders/Tesseract/README.md` (§"Native dependency",
> which states that integrity posture in the same terms) ·
> `src/OcrProviders/Tesseract/ToolUp.OcrProviders.Tesseract.fsproj` ·
> `Directory.Packages.props` (the central pin) ·
> `CLAUDE.md` (§"Native-dependency companions (P/Invoke)")

> **SC-3 — A companion that *does* vendor a native binary pins it by digest, and
> the pin is enforced by a build failure rather than by convention.**
> *Enablement:* Always on in the companions that vendor native artefacts —
> enforced in each companion's own repository. An authoring requirement here;
> see the scope note below, which is the part a reviewer should read.
> Each such companion carries a provenance manifest declaring every native
> artefact it ships — upstream repository, tag, commit, licence, SHA-256, size —
> and its build hashes the bytes on disk and **fails** when they do not match,
> naming the artefact, the recorded digest and the actual one. Three further
> failures close the ways the record could quietly stop being true: a declared
> artefact that has gone missing, a provenance document that no longer states the
> digest the manifest records, and a native binary that no declaration covers at
> all. That last one is what keeps the manifest from recording only what somebody
> remembered to record.
> Where a companion *builds* its native dependency from pinned upstream source
> rather than vendoring bytes — two toolchains compiling one tag do not produce
> one binary, so no digest recorded in the repository could be true anywhere else
> — the pin is the upstream tag, held in a file the build script reads, and the
> build fails when that file and the manifest disagree. The distinction is
> stated in each companion's provenance document rather than smoothed over,
> because a digest pin and a source pin are different claims.
> **Scope — the enforcement is not in this repository.** These companions ship
> as their own packages from their own repositories, so this document cannot
> cite a repository-relative path for the mechanism, and a rule whose evidence a
> reviewer cannot resolve here would be worth less than the sentence saying so.
> The two questions to put to any native companion, this project's or anyone
> else's: *show me the provenance manifest*, and *show me one byte of the
> vendored artefact changing and the build going red*. Both are answerable for
> the companions this project ships.
> **Evidence:** `CLAUDE.md` (§"Native-dependency companions (P/Invoke)" — the
> normative authoring rule, including the RID-vendoring, narrow-shim and
> LGPL-boundary requirements this one sits beside) ·
> [§10](#10-out-of-scope-and-known-limitations) (the corresponding limitation)

**What a pin does not claim, in either form.** A digest detects substitution
*after* the moment of recording: it says nothing about the supply chain upstream
of that moment, and an upstream release that was itself compromised and then
pinned faithfully is pinned faithfully. A source pin says only that the bytes
came from a named tag built by a named script. And neither bounds what the
native code does once loaded — there is no sandbox, no separate process and no
capability restriction between a vendored native library and the rest of the
application. Pinning answers *which* native code runs, and nothing else.

---

## 10. Out of scope and known limitations

Everything in this section is deliberate. A control listed here is **not**
enforced by the SDK, and a reviewer should direct the corresponding question to
the deployment operator, the infrastructure provider, or the identity provider —
not to the SDK.

### Not the SDK's responsibility

| Area | Why, and who owns it |
|---|---|
| **Certification and attestation** (SOC 2, ISO 27001, HIPAA, PCI DSS) | These attest to an organisation's controls over a system, not to a library. Ask the vendor of the deployed product. |
| **Model-provider data handling** — whether a provider trains on submitted content, its retention window, its sub-processors | Governed by the operator's contract with the model provider. The SDK routes requests to a provider the operator chose and credentialed; it has no ability to constrain what that provider does with the payload, and **this document makes no claim about it**. Where a zero-retention or no-training commitment is required, it must come from the provider agreement. See [AI-3](#8-ai-safety) for the bring-your-own-key posture that moves that relationship to the calling organisation. |
| **Transport-layer security** — TLS termination, cipher suites, certificate lifecycle, HSTS preload registration | The deployment's ingress, load balancer, or platform host. The SDK exposes HTTPS redirection and forwarded-header trust ([EN-1](#4-encryption)) and nothing below that. |
| **Network controls** — segmentation, WAF, DDoS mitigation, IP allowlisting, egress filtering | Infrastructure layer. The SDK's part ends at the listen address: since 0.26.0 an unconfigured server binds loopback `127.0.0.1`, all interfaces is an explicit deployment setting (`SERVER_BIND_ADDRESS`), and a container or Kubernetes pod left on the loopback default refuses to start (`src/ToolUp.Platform.Server/Server/ServerBinding.fs`, Phase 1000). |
| **Identity-provider security** — password policy, MFA enrolment and enforcement, session revocation at the IdP, account recovery, directory lifecycle | The identity provider. The SDK consumes tokens and validates their signature, issuer, and audience ([AN-3](#2-authentication), [AN-4](#2-authentication)); it does not implement authentication itself. |
| **Storage-layer encryption and immutability** — provider-managed keys, bucket-level encryption, write-once retention locks | The storage provider. The SDK's application-tier envelope encryption ([EN-2](#4-encryption)) composes *with* these rather than replacing them, and the object-storage audit archives are designed to sit inside a write-once bucket. |
| **Availability, backup, and disaster recovery** — RPO/RTO, backup schedules, restore testing | The deployment operator. |
| **Bot management** — CAPTCHA, proof of work, device attestation | Not provided. For an anonymous-facing deployment this is operator-owned middleware running ahead of the handler; rate limiting ([TI-3](#1-tenant-isolation)) is a partial substitute, not an equivalent. |
| **Anonymous AI cost control** | Explicitly operator-owned. The documentation enumerates five postures in increasing order of effort; the SDK provides none of them as a default. |
| **Application-code defects in consumer modules** — injection, path traversal, unsafe deserialisation, or business-logic flaws inside a deployment's own module code | The deployment's own code review. The SDK's structural controls constrain *where* a module can read and *whether* it may be called; they cannot make an incorrect handler correct. |
| **Legal determination of a data-subject request** — validity, jurisdiction, lawful basis, retention obligations, identity verification of the requester | The deploying organisation, per its own legal review. The SDK executes a policy; it does not choose one. |

### Known limitations of the shipped controls

Stated plainly so a reviewer does not have to discover them:

- **Erasure matching is declared-precision, not schema-aware.** Except where
  noted, "names the subject" means a substring match of the subject's identifier
  within a record, because the SDK has no schema knowledge of a deployment's own
  module payloads. A deployment storing an identifier in a transformed or
  tokenised form must register its own erasure handler.
  (`docs/platform/data-subject-requests.md`, §"Per-store behaviour matrix")
- **Lineage tombstoning is whole-payload, not field-level.** Under `Tombstone`,
  a lineage link's payload is tombstoned as a whole, which drops the edge from
  traversal. Field-level erasure — where the edge survives with tombstoned
  identifiers — is a tracked follow-up, not shipped.
- **Audit replication is at-least-once across a restart.** Steady state is
  at-most-once, but the catch-up sweep may re-deliver after a restart where the
  cursor had not advanced. Sinks are required by contract to be
  batch-idempotent; a custom sink that ignores this will duplicate rows.
  ([AU-5](#5-audit))
- **Deployments that ran audit replication on a pre-registry SDK version have
  incomplete external trails for that window.** The on-platform audit trail is
  unaffected. A documented backfill procedure exists.
  (`docs/platform/events.md`, backfill note)
- **A team-partitioned rate-limit budget is shared by the whole team.** Sizing a
  team policy against per-user expectations and then watching one busy member
  exhaust it for the others is the predictable failure mode.
  ([TI-3](#1-tenant-isolation))
- **Anonymous rate-limit partitioning depends on correct proxy trust
  configuration.** Behind a proxy with forwarded-header trust misconfigured,
  every anonymous caller collapses into one partition. The failure mode is denial
  of service against legitimate anonymous users, not a bypass — but it is a
  failure mode. ([EN-1](#4-encryption))
- **A share token is a bearer credential.** Possession authorises access to the
  bound resource for the declared lifetime and use limit. The deployment has no
  signal that the bearer is the intended recipient; the mitigations are short
  lifetimes, use limits, leak-suppressing response headers
  ([AN-10](#2-authentication)), and issuer-scoped revocation
  ([AN-12](#2-authentication)).
- **Rotating the share-token signing key invalidates every outstanding token.**
  This is the intended effect, and it is the mechanism for revoking all live
  tokens at once — but it is not a no-impact rotation.
  ([AN-11](#2-authentication))
- **The AI tool gate is permissive when unconfigured.** Restated here because it
  is the single most important caveat in [§8](#8-ai-safety).
- **"Companions never read environment variables directly" is an authoring rule
  verified by review, not by a compiler check.** The interface shape makes the
  correct path the easy one, and exactly one component in the SDK reads
  environment variables as secrets — so a violation is detectable by search —
  but there is no analyzer that fails the build on a companion that reads
  configuration directly. The rule is stated normatively in
  `docs/platform/auth.md`, `docs/ai/extending.md`, `docs/rag/extending.md`, and
  `docs/platform/events.md`. ([EN-5](#4-encryption))
- **A secret encrypted before 0.57.0 is not bound to its scope and key.** It is
  still read, and someone who can write to the store can copy it to another scope
  or key and have it accepted there, until the master key is replaced.
  ([EN-5b](#4-encryption))
- **The classification gate is a server-side redaction layer, not a data
  classifier.** It enforces a classification decision; deciding *which* fields
  are sensitive is the deployment's own field classifier to implement.
  ([AZ-9](#3-authorisation))
- **Native-artefact pinning is enforced in each native companion's own
  repository, not in this one.** [SC-3](#9-supply-chain) is a real
  build-failing mechanism, but its evidence is not resolvable at this
  repository's tag, so a reviewer assessing a deployment that composes a native
  companion has to ask that companion for it — the manifest, and a byte changing
  and the build going red. Nothing in this repository would detect a native
  companion that stopped enforcing its pin.
- **A pin identifies which native code runs; it does not contain it.** There is
  no sandbox, no separate process and no capability restriction between a native
  library loaded through a companion and the rest of the application. A defect in
  that library is a defect in the deployment, and no digest changes that.
  ([SC-3](#9-supply-chain))
- **Without a member rule, every principal the identity provider admits is an
  app user.** A signed-in principal that belongs to no team resolves to an
  individual-user subject, which the strict default route requirement
  (`userOrTeam`) admits — so it reaches every `/api` route that declares nothing
  narrower, team creation's route included (where the team-creation policy is
  then the only refusal). Restricting an issuer that serves more people than the
  application's users therefore needs `ClaimMapping.RequiredRoles`; a
  publication audience requires it. ([AZ-11](#3-authorisation);
  `src/ToolUp.Platform.Tests/InProcess/GatedSsrTests.fs`, "recorded posture")
- **The SDK is pre-1.0.** A minor version bump may carry a breaking change and
  may therefore change a rule. See
  [Ruleset versioning](README.md#ruleset-versioning).

---

## How to apply this to a deployment

A reviewer assessing a *product* built on this SDK is assessing the composition,
not the SDK alone. Four questions extract most of what this document cannot tell
you on its own:

1. **Which SDK version?** Then read the ruleset stamped for that version. Rules
   change; a claim quoted from the wrong version is not a claim.
2. **Which opt-in controls are composed?** Every rule labelled *Opt-in* above is
   a direct question: encryption at rest and which key resolver; audit
   replication and to which sinks; the audit failure policy; the data-subject
   substrate and which erasure policy; the AI tool authoriser.
3. **Which preflight findings does the deployment accept?** Several controls can
   be downgraded from error to warning by a named, greppable configuration flag —
   the rate-limit acceptance, the header-auth acceptance, the CSRF opt-out. Ask
   for the list of accepted findings; it is short, explicit, and it is the real
   deviation register.
4. **What does the deployment's authorisation-surface manifest contain?** This is
   the strongest single artefact: a computed enumeration of every reachable
   endpoint and its authorisation requirement, with anonymous-reachable entries
   called out by name. ([AZ-7](#3-authorisation))

---

## Reporting an error in this document

An unsupported rule, an evidence path that does not resolve, or a rule whose
guarantee is weaker than stated is a **defect**, not a documentation nit. Report
it through the process in [`SECURITY.md`](../../SECURITY.md).

Versioning policy, the canonical URL convention, and the maintenance cadence that
keeps the evidence pointers honest are documented in
[`README.md`](README.md) alongside this file.
