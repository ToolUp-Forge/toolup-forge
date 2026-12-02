module ToolUp.Platform.Compose.ComposeConfigValidators

open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.BlobEncryption
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Files

// ─── compose phase: first-party config + health validators ───────────
//
// First-party config validators. `ConfigValidatorAggregator` (called
// near end-of-compose) walks every `AddSingleton<IConfigValidator>`
// registration, runs each in parallel, and aborts startup if any
// returns `Error`. Registration order is preserved (it determines the
// order messages appear in the preflight summary) — expressed as one
// call per validator via `addConfigValidator` rather than ~25 near-
// identical four-line `AddSingleton` blocks.
//
// Sequencing around the one interleaved health-check registration is
// kept exact: the audit-chain durability probe sits BETWEEN
// `AuditLogModeValidator` and `EncryptedSecretStoreModeValidator` —
// preserve that ordering or the dev report's interleave changes.
//
// Extracted from `compose` for the per-concern subdivision (Phase 15e
// follow-up). Takes the exact substrate values the inline definition
// captured and registers in the same order. Zero behaviour change.

/// Register the first-party `IConfigValidator` set plus the one
/// interleaved audit-chain durability `IHealthCheck`. Order is
/// load-bearing — preserves the inline `compose` body exactly.
///
/// `secretStorePreflightTimeout` is the secret-store probe's budget, chosen
/// by `compose` through `ConfigValidator.secretStorePreflightTimeout`
/// (Phase 1038: a supplied, network-backed store gets a cold-read budget).
let registerFirstPartyConfigValidators
    (services: IServiceCollection)
    (config: ServerConfig)
    (resolvedBlobStorage: IBlobStorage)
    (secretStore: Secrets.ISecretStore)
    (secretStorePreflightTimeout: System.TimeSpan)
    (auth: IAuthProvider)
    (auditLog: IAuditLog)
    (eventStore: IEventStore)
    (encryptionKeyResolver: IBlobEncryptionKeyResolver option)
    (configValidators: ConfigValidation.IConfigValidator list)
    : unit =

    let addConfigValidator (v: #ConfigValidation.IConfigValidator) =
        services.AddSingleton<ConfigValidation.IConfigValidator>(v :> ConfigValidation.IConfigValidator)
        |> ignore

    // Registered first, deliberately: a mistyped variable name is the
    // cause of whatever the value-level validators below go on to report,
    // so its message should be the one the operator reads first. Prepending
    // leaves every existing relative order — including the interleaved
    // health check — exactly as it was.
    addConfigValidator (UnknownConfigKeyValidator.validator ()) // Phase 695 — warn (refuse under TOOLUP_STRICT_CONFIG) on set TOOLUP_* variables that name no config key the SDK reads

    addConfigValidator (EscapeHatchTokenValidator.validator ()) // Phase 1051 — warn on a TOOLUP_ACCEPT_* value that is not a recognised boolean token (it reads as false, so its refusal still stands; this row names the typo)

    addConfigValidator (TraceCategoriesValidator.validator config) // Phase 9m.C — warn on TOOLUP_TRACE_CATEGORIES values no composed emission site declared (the guard above sees key NAMES, so a misspelt VALUE inside a correctly-named key is outside its quantifier); Ok when nothing is configured or nothing registered

    addConfigValidator (ConfigValidator.BlobStorageValidator(resolvedBlobStorage)) // blob storage reachable
    addConfigValidator (BlobStorageSelectionValidator.BlobStorageSelectionValidator(resolvedBlobStorage)) // refuse cloud-declared backend that silently fell back to LocalFileStorage
    addConfigValidator (ConfigValidator.SecretStoreValidator(secretStore, secretStorePreflightTimeout)) // secret store reachable; a supplied (network-backed) store gets the cold-read budget (Phase 1038)
    addConfigValidator (OidcConfigCompletenessValidator.OidcConfigCompletenessValidator()) // refuse auth=oidc with unset issuer; ordered before HeaderAuth so its message lands earlier
    addConfigValidator (OidcAudienceBindingValidator.OidcAudienceBindingValidator(config)) // refuse auth=oidc with unbound audience in authenticated modes (token-reuse; escape hatch)
    addConfigValidator (OidcClaimMappingAdvisoryValidator.OidcClaimMappingAdvisoryValidator()) // announce a configured OIDC claim mapping (identity source changed; fail-closed) — advisory only, never refuses
    addConfigValidator (HeaderAuthProviderModeValidator.HeaderAuthProviderModeValidator(config, auth)) // refuse HeaderAuthProvider in authenticated modes (mTLS escape hatch)
    addConfigValidator (InviteEmailCapabilityValidator.InviteEmailCapabilityValidator(config, services)) // Phase 247 — warn team invite-by-email surface mounted in an auth mode with no IUserDirectory (emails silently never send; acknowledgement knob)
    addConfigValidator (AutoBootstrapDevAdminModeValidator.AutoBootstrapDevAdminModeValidator(config)) // warn (Error on internet-facing) AutoBootstrapDevAdmin left set in an auth-requiring mode (first sign-in becomes Platform Admin)
    addConfigValidator (CsrfDefaultModeValidator.CsrfDefaultModeValidator(config)) // warn cookie auth (SseAuthMode=CookieRequired) without server-side CSRF (NoSecurityHardening)
    addConfigValidator (AuditLogModeValidator.AuditLogModeValidator(config)) // warn authenticated mode + FeatureMode.Disabled
    addConfigValidator (ServiceStatusBoardDepsValidator.ServiceStatusBoardDepsValidator(config)) // warn ServiceStatusBoard composes only disabled substrates (Phase 9p.A)

    // Audit chain durability probe (health check, kept interleaved here
    // exactly as before so IHealthCheck registration order is unchanged).
    // Writes a marker via IEventStore under _platform.audit_health, reads
    // back. NoOpAuditLog deployments report Healthy (configured off, not
    // broken).
    services.AddSingleton<HealthChecks.IHealthCheck>(
        AuditLogHealthCheck.AuditLogHealthCheck(auditLog, eventStore) :> HealthChecks.IHealthCheck
    )
    |> ignore

    addConfigValidator (EncryptedSecretStoreModeValidator.EncryptedSecretStoreModeValidator(config, secretStore)) // refuse plaintext secrets in authenticated modes (KMS/FDE escape hatch)

    addConfigValidator (SecretStoreAtRestPostureValidator.SecretStoreAtRestPostureValidator(config, secretStore)) // Phase 457 — refuse an auth-requiring deployment whose COMPOSED store does not encrypt at rest, whatever the store; the validator above reads only the master-key env var, so a raw FileSecretStore passed it while writing plaintext (acknowledgement: TOOLUP_ACCEPT_PLAINTEXT_SECRETS)
    addConfigValidator (JobSchedulerInstanceValidator.JobSchedulerInstanceValidator(config, services = services)) // refuse InProcessJobScheduler in multi-instance deployments unless a shared IDistributedLock is composed
    addConfigValidator (DeployPlaneDepsValidator.DeployPlaneDepsValidator(config, services)) // warn SingleNodeDeployPlane with IJobScheduler / IEntityStore / IContainerScheduler unregistered (else first-request 500 when the affected service resolves)
    addConfigValidator (SignedExportDepsValidator.SignedExportDepsValidator(config, services)) // Phase 162 — refuse DataSubjectRequests SignExports=true with no IExportEnvelopeSigner composed
    addConfigValidator (ModelExecutionDepsValidator.ModelExecutionDepsValidator(config, services)) // Phase 728 — warn ModelExecution = FeatureMode.Enabled with no IModelRegistry composed (else first-request SubstrateDisabled on every outcome read)
    addConfigValidator (PublicBaseUrlFormatValidator.PublicBaseUrlFormatValidator(config)) // warn PublicBaseUrl set to a non-absolute-http(s) URL (breaks sitemap loc / canonical / share-token redirects)
    addConfigValidator (NotificationChannelInstanceValidator.NotificationChannelInstanceValidator(config)) // warn in-memory notification channel under multi-instance
    addConfigValidator (MultiInstanceAdminCoherenceValidator.MultiInstanceAdminCoherenceValidator(config)) // Phase 236 — warn in-process admin subsystems (admin store / permission store / webhook dispatcher / DSR preview cache) under multi-instance
    addConfigValidator (RateLimitModeValidator.RateLimitModeValidator(config)) // warn internet-facing authenticated deployment with no rate-limiting
    addConfigValidator (RateLimitModeValidator.AdAnalyticsRateLimitValidator(config)) // warn anonymous ad-analytics ingest enabled without an IRateLimitStore
    addConfigValidator (RateLimitConfigValidator.RateLimitConfigValidator(config)) // range-check ServerConfig.RateLimit (out-of-range = cannot serve)
    addConfigValidator (RateLimiterInstanceValidator.RateLimiterInstanceValidator(config)) // warn in-process/in-memory rate limiters under multi-instance (effective limit is N×)
    addConfigValidator (SessionFileStoreInstanceValidator.SessionFileStoreInstanceValidator(config)) // warn in-memory SessionFileStore under multi-instance + persistent surface (per-replica dictionaries drift from the shared store)
    addConfigValidator (IdempotencyStoreInstanceValidator.IdempotencyStoreInstanceValidator(config, services)) // warn DI-registered in-memory InMemoryIdempotencyStore under multi-instance (per-instance cache lost across replicas → handler re-execution; steer to distributed BlobIdempotencyStore / CAS backend)
    addConfigValidator (SseAuthModeValidator.SseAuthModeValidator(config)) // refuse SseAuthMode = QueryParamFallback in authenticated modes
    addConfigValidator (SecurityHeadersValidator.SecurityHeadersValidator(config)) // warn internet-facing auth-mode deployment with no security headers
    addConfigValidator (SecurityHeadersValidator.CspNonceCacheValidator(services)) // Phase 156 — warn nonce CSP source mode composed with a registered IRenderCache (stale-nonce-on-cache-hit)
    addConfigValidator (StaticPathBehaviourValidator.StaticPathBehaviourValidator(config)) // warn dev StaticPathBehaviour in a production-shaped deployment
    addConfigValidator (PeerBearerConfigValidator.PeerBearerConfigValidator(config, secretStore)) // warn PeerRoutePrefixes set but no peer bearer secrets seeded
    addConfigValidator (MaxRequestBodyBytesValidator.MaxRequestBodyBytesValidator(config)) // warn high request-body cap + no rate-limit (memory-DoS surface)
    addConfigValidator (IntConfigKeyValidator.IntConfigKeyValidator()) // Phase 465 — refuse any registered IntKey whose resolved value is not a number, or is outside the range the key declares (the readers otherwise discard it and run on the default)
    addConfigValidator (ConfigPlaceholderValidator.ConfigPlaceholderValidator()) // refuse any registered key whose resolved value still begins with a provisioning placeholder or an unresolved host reference, naming the key and never the value
    addConfigValidator (EventStoreRetentionValidator.EventStoreRetentionValidator(config)) // Phase 465 (absorbing 9m.C Gap 4) — warn PersistentBlobBacked with neither MaxAge nor MaxCountPerScope in a production/multi-instance shape (acknowledgement: TOOLUP_ACCEPT_UNLIMITED_EVENT_RETENTION)
    addConfigValidator (CorsConfigValidator.CorsConfigValidator(config)) // refuse AllowCredentials + wildcard-origin CORS
    addConfigValidator (ForwardedHeadersTrustValidator.ForwardedHeadersTrustValidator(config)) // Phase 325 — refuse unscoped TrustForwardedHeaders (empty TrustedProxyCidrs, no escape hatch) in auth modes; warn anonymous-only; refuse malformed CIDRs
    addConfigValidator (CsrfHardeningValidator.CsrfHardeningValidator(config)) // warn hardening + PublicBaseUrl: split-origin SPA must call CsrfClient.setApiOrigin
    addConfigValidator (LocalSecretFilePermissionsValidator.LocalSecretFilePermissionsValidator()) // probe working-dir secret files for permissive Unix modes
    addConfigValidator (LocalStorageEncryptionValidator.LocalFileStorageEncryptionAtRestValidator(resolvedBlobStorage)) // warn local blob storage that is not encrypted-at-rest
    addConfigValidator (AdminTokenValidator.AdminTokenValidator(encryptionKeyResolver)) // warn crypto-shred admin endpoint mounted but TOOLUP_ADMIN_TOKEN unset

    addConfigValidator (
        PerScopeKeyResolverDistributedValidator.PerScopeKeyResolverDistributedValidator(
            config,
            encryptionKeyResolver,
            services
        )
    ) // refuse per-scope key resolver with an unwired or in-process channel under declared multi-instance (Phase 458 — the replica count now reads ServerConfig.MultiInstance.ReplicaCount as well as TOOLUP_REPLICA_COUNT, and the channel is probed from DI as well as the env var)

    addConfigValidator (KeyDestroyAckCoverageValidator.KeyDestroyAckCoverageValidator(config, services)) // Phase 22b — warn per-scope key resolver + in-proc channel in a Team/MultiTeam shape (crypto-shred fanout reaches no sibling replica; the Error arm above only fires when the replica count is declared)

    addConfigValidator (WebhookSecretRotationFanoutValidator.WebhookSecretRotationFanoutValidator(config, services)) // Phase 464 tail — refuse a webhook registry that is unwired, or wired to an in-process channel, under declared multi-instance (a rotated signing secret then never reaches siblings, which keep signing with the superseded value; the compose step only reported a THROWN subscribe). Same shape and same helpers as the 458 crypto-shred gate above.

    addConfigValidator (
        ShareTokenSigningKeyProvenanceValidator.ShareTokenSigningKeyProvenanceValidator(config, secretStore)
    ) // warn share-token signing key would auto-generate (unmanaged) in a production/multi-instance share-token deployment (Wave 19; self-gates to Ok otherwise)

    addConfigValidator (DataProtectionBackendValidator.DataProtectionBackendValidator(resolvedBlobStorage)) // Phase 329 — refuse a misconfigured/unreachable DataProtection key-ring backend (silent ephemeral-key boot → cross-replica CSRF seal failure); security-class

    addConfigValidator (DataObjectOrphanSweep.DataObjectOrphanSweepConfiguredValidator(config, services)) // Phase 7c — warn when a persistent deployment composes no data-object orphan sweep (Save writes content before metadata, so a crash between them strands objects/_content/{hash}.data forever — invisible to subject erasure), or composes one that JobScheduler = NoJobScheduler can never fire

    addConfigValidator (BackupCoordinator.BackupTargetConfiguredValidator(config, services)) // Phase 445 — refuse Backup = BackupEnabled with no IBackupTarget registered (the coordinator would fail by name at first resolution, which is a request-path surprise rather than a preflight one); warn a declared snapshot / drill cron under JobScheduler = NoJobScheduler (the job can never fire)

    addConfigValidator (DirectAddIdentityProofValidator.DirectAddIdentityProofValidator(config, services)) // Phase 549 — refuse DirectAddIdentityProof = RequireDirectoryProof with no IUserDirectory composed (a proof gate with nothing to consult refuses every direct add)

    addConfigValidator (EventStoreChainValidator.validator eventStore) // Phase 9u — refuse a miswired IEventStore decorator chain (position conflict, out-of-declared-order pair, audit replication composed outside webhook dispatch, or a cyclic InnerStore). Structural-class: it reads already-resident in-process objects, so SkipPreflight — the emergency lever for external probes whose dependency may be down — must not wave through a composition whose hooks silently drop events

    // Companion-contributed `IConfigValidator` instances (OIDC, Redis,
    // SMTP), wired through `ServerApp.withConfigValidator`. Registered
    // after the first-party set so their preflight messages follow.
    configValidators |> List.iter addConfigValidator