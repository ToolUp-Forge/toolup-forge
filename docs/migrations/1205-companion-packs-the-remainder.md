# The companion packs, the remainder

> **Valid as of SDK 0.55.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** the repository's test layout only. Seventeen new `*.Tests` projects (`IsPackable=false`), one gate-manifest
row each, and no packable surface change. Four server-tier parts, the client
tier, the facts server and two companions grant internals to the new test assemblies, as they already did to the earlier ones. No consumer action is needed.

**Affected:** anyone adding or editing a companion's tests, or a core test that used to reach for a companion. It
finishes [`1197-companion-test-packs.md`](1197-companion-test-packs.md), whose census listed the files that page left.

After it, no source under `src/ToolUp.Platform.Tests/` opens a companion's namespace, and no Platform pack references a
companion project. `Platform.PublicApi` is the one exception. It builds every packable project to render its public
surface, with `ReferenceOutputAssembly="false"`, and compiles against none of them. The rule for new tests is in
[`testing-conventions.md`](../platform/testing-conventions.md#a-companions-tests-live-in-its-own-pack).

## The census

Every file under `src/ToolUp.Platform.Tests/` that reached a companion assembly on the tree this work started from,
found by compiling the packs without those references. A family is a non-core group of `version-groups.json`. **Test
sites** is a source scan of the file as it was: the number of test constructors written in it. A file whose cases come
from a contract shows fewer sites than cases. The exact counts are in the last table.

The destination says one of three things:

- **moved**: the whole file is a companion's own test.
- **split**: the companion's cases went to the named pack, and the core's cases stay.
- **stays**: every case is the core's. What the companion supplied now comes from the fake.

A pack named in the table is the gate row of that name; its project is in the table after the next one. "The fake" is what
the core's cases use where the companion was. "Shared" is a harness file with no cases that both packs compile.

| File (under `src/ToolUp.Platform.Tests/`) | Family reached | Test sites | Destination | The fake |
|---|---|---|---|---|
| `Contracts/IDataSubjectRequestContract.fs` | `vector-stores` | 38 | split: the HNSW bindings to `VectorStores` (`VectorStoreBindingTests`, over the new `Contracts/IVectorStoreErasureContract.fs`) | none needed: the contract binds the in-memory store |
| `Contracts/IExternalApiConnectorContract.fs` | `data-sources` | 50 | moved to `DataSources` (`Contracts/`): the kit it holds is written over that family's own types | — |
| `Contracts/IModelEvaluationMetricsContract.fs` | `model-providers` | 3 | split: the reference provider's binding to `ModelProviders` (`ReferenceProviderContractTests`); the laws stay, because the core's dataset evaluation binds them | none needed |
| `Contracts/IModelEvaluationPlanMetricsContract.fs` | `model-providers` | 8 | moved to `ModelProviders` (`Contracts/`): the reference provider is its one implementation | — |
| `Contracts/IModelFitProviderContract.fs` | `model-providers` | 16 | moved to `ModelProviders` (`Contracts/`): the reference provider is its one implementation here | — |
| `Contracts/IModelScoreProviderContract.fs` | `model-providers` | 5 | split: the reference provider's binding to `ModelProviders`; the laws stay, because the core's own score providers bind them | none needed |
| `Contracts/IModelScorerContract.fs` | `model-providers` | 27 | moved to `ModelProviders` (`Contracts/`): the reference scorer is its one implementation | — |
| `InProcess/AICrossModuleAuditTests.fs` | `audit-sinks` | 34 | split: each shipped sink's rendering of a cross-module read to `AuditSinks` (`CrossModuleReadSinkTests`) | none needed: the core half reads the event itself |
| `InProcess/AIProviderHealthTests.fs` | `ai-providers` | 0 | moved to `AIProviders` | — |
| `InProcess/AuditCallSiteFireAndForgetTests.fs` | `ai-providers` | 6 | stays | the made-up vendor of `Support/ProviderOAuthTestSupport.fs` |
| `InProcess/AuditEventRegistryTests.fs` | `auth-providers` | 20 | split: the typed passkey codec to `AuthProviders` (`PasskeyAuditKindTests`) | the passkey kinds are read from their stored rows (`Support/AuditWireCorpus.fs`) |
| `InProcess/AuthProviderTests.fs` | `auth-providers` | 86 | split: the OIDC provider's cases to `AuthProviders` (`OidcAuthProviderTests`); the header and static-JWT providers are the core's own and stay | none needed: the token minter and the refusal rows are shared (`InProcess/AuthProviderHarness.fs`) |
| `InProcess/CertificateIssuanceTransparencyTests.fs` | `audit-sinks` | 8 | split: the case that drops a row from a chained ledger to `AuditSinks` (`CertificateIssuanceLedgerTests`) | none needed: an audit log whose integrity is unknown, and one from elsewhere, are the core's twins |
| `InProcess/CompositionProfileSurfaceTests.fs` | `ai-providers` | 61 | split: the self-hosted provider's profile to `AIProviders` (`SelfHostedProfileTests`); the Postgres builders' bindings to `FactStores` and `KnowledgeStores.Postgres` (`CompositionProfileBindingTests` in each) | none needed: the profile's readers are shared (`Support/CompositionProfileDocument.fs`) |
| `InProcess/ComputeBudgetTests.fs` | `model-providers` | 44 | stays | `Support/FakeFitProvider.fs` |
| `InProcess/ContentScannerTests.fs` | `content-scanners` | 13 | split: the ClamAV protocol and its live arm to `ContentScanners` (`ClamAvContentScannerTests`) | the file's own fake scanner |
| `InProcess/CrossIndexErasureConformanceTests.fs` | `sparse-indices` | 24 | split: the Postgres binding to `SparseIndices` (`PostgresErasureConformanceTests`), over the new `Contracts/CrossIndexErasureContract.fs` | none needed: the contract binds the in-memory BM25 index |
| `InProcess/DatadogReadbackClientTests.fs` (compiled by `Platform.Remoting`) | `observability` | 22 | moved to `Observability` | — |
| `InProcess/DelegateDailyHistoryTests.fs` | `fact-stores` | 41 | split: the Postgres row reads and the measured weekly read to `FactStores` (`DelegateDailyHistoryPostgresTests`) | the in-memory blob store (`InProcess/DelegateHistoryHarness.fs`, shared) |
| `InProcess/DelegateFactTests.fs` | `fact-stores` | 107 | split: the migration task and the live arms to `FactStores` (`DelegateFactPostgresTests`) | the in-memory blob store (`InProcess/DelegateFactHarness.fs`, shared) |
| `InProcess/DeliveredEgressTests.fs` | `hosts`, `media` | 54 | moved to `Hosts`: every case drives the delivered-egress adapter | — |
| `InProcess/DeployPlaneTests.fs` | `container-schedulers` | 16 | split: the Docker scheduler's binding and its wire cases to `ContainerSchedulers` (`DockerLocalContainerSchedulerTests`) | the in-memory scheduler double the file already held |
| `InProcess/DeploymentVerificationReportTests.fs` | `audit-sinks` | 78 | split: the chained ledger as evidence to `AuditSinks` (`DeploymentLedgerEvidenceTests`) | none needed: the report's own cases read a stated finding |
| `InProcess/DirectoryRoleApiGrantTests.fs` | `auth-providers` | 19 | split: the OIDC claim mapping to `AuthProviders` (`DirectoryRoleMappingTests`) | `Support/FakeSignIn.fs`, over the shared `InProcess/DirectoryRoleHarness.fs` |
| `InProcess/DurableIngestionQueueTests.fs` | `ingestion-queues` | 18 | split: the Redis binding to `IngestionQueues` (`RedisIngestionQueueStoreTests`), over the new `Contracts/IIngestionQueueStoreContract.fs` | none needed: the contract binds the in-memory reference store |
| `InProcess/EdgeCacheTests.fs` | `hosts`, `media` | 83 | split: the edge-cache adapters to `Hosts` (`EdgeCacheAdapterTests`); the media library's edge declarations to `Media` (`MediaEdgeCacheTests`) | none needed: the seam's cases use a recording cache |
| `InProcess/EntraDirectoryAudienceTests.fs` (compiled by `Platform.Remoting`) | `auth-providers` | 5 | moved to `AuthProviders` | — |
| `InProcess/ExperimentSubstrateTests.fs` (compiled by `Platform.Remoting`) | `experiments` | 7 | moved to `Experiments` | — |
| `InProcess/ExternalApiConnectorBindingTests.fs` | `data-sources` | 1 | moved to `DataSources` | — |
| `InProcess/FederatedIdentitySanitisationTests.fs` | `auth-providers` | 11 | split: the claim-mapping parity cases to `AuthProviders` (`FederatedClaimMappingTests`) | none needed: the peer-identity half is the core's own (`InProcess/FederatedIdentityFixtures.fs`, shared) |
| `InProcess/GatedSsrTests.fs` | `auth-providers` | 88 | split: the cases that sign a reader in through OIDC to `AuthProviders` (`GatedSsrSignInTests`) | `Support/FakeSignIn.fs`, over the shared `InProcess/GatedSsrHarness.fs` |
| `InProcess/GitHubAppFlowTests.fs` | `data-sources` | 6 | moved to `DataSources` | — |
| `InProcess/GitHubAuthProviderTests.fs` | `auth-providers` | 29 | moved to `AuthProviders` | — |
| `InProcess/GoogleAnalyticsTests.fs` | `data-sources` | 40 | moved to `DataSources` (`GoogleAnalyticsConnectorTests`) | — |
| `InProcess/GoogleDirectoryTests.fs` (compiled by `Platform.Remoting`) | `auth-providers` | 27 | moved to `AuthProviders` | — |
| `InProcess/GoogleIdentityCompanionTests.fs` (compiled by `Platform.Scope`) | `auth-providers` | 13 | moved to `AuthProviders` | — |
| `InProcess/GroundedAnswerChainJoinTests.fs` | `audit-sinks` | 11 | stays | `Support/FakeAuditLedger.fs` |
| `InProcess/GroundedNarrativeTests.fs` | `ai-providers` | 122 | split: the Claude adapter's reply cap to `AIProviders` (`ClaudeEffortTests`) | none needed |
| `InProcess/GroundingSigningConvergenceTests.fs` | `audit-sinks` | 9 | stays | `Support/FakeAuditLedger.fs` |
| `InProcess/HnswFidelityTests.fs` | `vector-stores`, `embedding-providers` | 7 | moved to `VectorStores`, with its fixture loader `Support/MixedDimFixture.fs` | — |
| `InProcess/HnswVectorStoreTests.fs` | `vector-stores` | 16 | moved to `VectorStores` | — |
| `InProcess/HttpBodyBindingTests.fs` | `auth-providers` | 17 | split: the passkey ceremony pair to `AuthProviders` (`PasskeyBodyBindingTests`) | a record of the file's own; the harness is shared (`InProcess/HttpBodyBindingHarness.fs`) |
| `InProcess/HttpTransportBindingTests.fs` | `data-sources` | 0 | split: the rate-budgeted transport's binding to `DataSources` (`OutboundRateBudgetTransportTests`) | none needed |
| `InProcess/IngestionBackpressureTests.fs` | `embedding-providers` | 29 | split: the OpenAI embedder's retry cases to `EmbeddingProviders` (`OpenAIEmbeddingFaultTests`); it reached that assembly through a transitive reference | none needed |
| `InProcess/KnowledgeScopeResetAuditTests.fs` | `embedding-providers` | 4 | stays | `Support/FakeEmbedders.fs` |
| `InProcess/LdapAuthProviderTests.fs` | `auth-providers` | 36 | moved to `AuthProviders` | — |
| `InProcess/LocalEmbeddingScopeTests.fs` | `embedding-providers` | 38 | moved to `EmbeddingProviders` | — |
| `InProcess/MockOidcServer.fs` | `auth-providers` | 1 | moved to `AuthProviders`: the mock issuer those cases sign in through | — |
| `InProcess/ModelEvaluationTests.fs` | `model-providers` | 34 | moved to `ModelProviders` | — |
| `InProcess/ModelExecutionApiTests.fs` | `model-providers` | 14 | moved to `ModelProviders` | — |
| `InProcess/ModelFitBatchTests.fs` | `model-providers` | 6 | moved to `ModelProviders` | — |
| `InProcess/ModelledFactStoreTests.fs` | `fact-stores` | 17 | split: the Postgres binding to `FactStores` (`ModelledFactStorePostgresTests`) | the blob store (`InProcess/ModelledFactComposition.fs`, shared) |
| `InProcess/OcrProviderTests.fs` | `ocr-providers` | 37 | split: the Tesseract cases to `OcrProviders` (`TesseractOcrProviderTests`) | the file's own stub recogniser; the scans are shared (`Support/ScannedDocuments.fs`) |
| `InProcess/OidcAdmissionTests.fs` | `auth-providers` | 11 | moved to `AuthProviders` | — |
| `InProcess/OidcAuthValidatorTimeoutTests.fs` | `auth-providers` | 7 | moved to `AuthProviders` | — |
| `InProcess/OidcBearerStrategyTests.fs` | `auth-providers` | 44 | moved to `AuthProviders` | — |
| `InProcess/OidcClassifyTokenTests.fs` (compiled by `Platform.Remoting`) | `auth-providers` | 13 | moved to `AuthProviders` | — |
| `InProcess/OidcCoherenceValidatorTests.fs` (compiled by `Platform.Remoting`) | `auth-providers` | 42 | moved to `AuthProviders` | — |
| `InProcess/OidcDiagnoseTests.fs` (compiled by `Platform.Remoting`) | `auth-providers` | 14 | moved to `AuthProviders` | — |
| `InProcess/OidcJwksTtlTests.fs` | `auth-providers` | 11 | moved to `AuthProviders` | — |
| `InProcess/OidcPresetsTests.fs` (compiled by `Platform.Remoting`) | `auth-providers` | 54 | moved to `AuthProviders` | — |
| `InProcess/OidcRefreshPlanTests.fs` (compiled by `Platform.Remoting`) | `auth-providers` | 31 | moved to `AuthProviders` | — |
| `InProcess/OidcSecondaryFlowTests.fs` (compiled by `Platform.Remoting`) | `auth-providers` | 23 | moved to `AuthProviders` | — |
| `InProcess/OidcSignInContractTests.fs` | `auth-providers` | 37 | moved to `AuthProviders` | — |
| `InProcess/OidcSignInSpaPrecedenceTests.fs` | `auth-providers` | 2 | moved to `AuthProviders` | — |
| `InProcess/OidcStateMachineTests.fs` (compiled by `Platform.Remoting`) | `auth-providers` | 24 | moved to `AuthProviders` | — |
| `InProcess/OidcTracerTests.fs` (compiled by `Platform.Remoting`) | `auth-providers` | 12 | moved to `AuthProviders` | — |
| `InProcess/OtelActivitySinkTests.fs` | `metrics` | 0 | moved to `Metrics` | — |
| `InProcess/ParquetDatasetCodecTests.fs` | `data-sources` | 29 | moved to `DataSources` | — |
| `InProcess/PasskeyAuthProviderTests.fs` | `auth-providers` | 16 | moved to `AuthProviders` | — |
| `InProcess/PasskeyRegistrationGateTests.fs` | `auth-providers` | 16 | moved to `AuthProviders` | — |
| `InProcess/PgvectorVectorStoreTests.fs` | `vector-stores` | 82 | moved to `VectorStores` | — |
| `InProcess/PostgresFactStoreTests.fs` | `fact-stores` | 107 | moved to `FactStores` | — |
| `InProcess/PostgresFullTextIndexTests.fs` | `sparse-indices`, `vector-stores` | 18 | moved to `SparseIndices` | — |
| `InProcess/ProviderExceptionTests.fs` | `auth-providers`, `data-sources`, `embedding-providers`, `notification-channels`, `rate-limit` | 16 | split by family; see the next table | the faults are shared (`Support/ProviderFaults.fs`) |
| `InProcess/ProviderOAuthFlowTests.fs` | `ai-providers` | 8 | split: the shipped flows to `AIProviders` (`ProviderOAuthFlowTests`) | a made-up vendor (`Support/ProviderOAuthTestSupport.fs`) |
| `InProcess/PublicRenderingTests.fs` | `auth-providers` | 122 | split: the OIDC co-host cases to `AuthProviders` (`PublicRenderingSignInTests`) | `Support/FakeSignIn.fs`, over the shared `InProcess/PublicRenderingHarness.fs` |
| `InProcess/RedisEmbeddingCacheTests.fs` | `embedding-caches` | 48 | split: the Redis cache to `EmbeddingCaches`; the composition seam stays, as `InProcess/EmbeddingCacheSeamTests.fs` | `Support/EmbeddingCacheComposition.fs` |
| `InProcess/ReportSubscriptionScopeTests.fs` | `job-schedulers` | 37 | split: the Quartz binding to `JobSchedulers` (`QuartzScopeReissueTests`) | none needed: the in-process scheduler is the core's own |
| `InProcess/RevokeOnIssuerRemovedTests.fs` | `share-token-store-decorators` | 5 | moved to `ShareTokenStoreDecorators` | — |
| `InProcess/ScimProvisioningTests.fs` | `auth-providers` | 103 | moved to `AuthProviders` | — |
| `InProcess/ScopedSnapshotIndexTests.fs` | `vector-stores` | 27 | split: the HNSW binding to `VectorStores` (`VectorStoreBindingTests`), over the new `Contracts/ScopedSnapshotStoreContract.fs` | none needed: the contract binds the in-memory stores |
| `InProcess/SparseIndexCompositionTests.fs` | `sparse-indices`, `vector-stores` | 48 | split: the HNSW replica cases to `VectorStores` (`VectorStoreBindingTests`); the Postgres index's locality to `SparseIndices` | a shared index declared in the case |
| `InProcess/TelemetrySinkTests.fs` (compiled by `Platform.Infra`) | `telemetry-sinks` | 13 | split: the GA4 arm to `TelemetrySinks` (`Ga4TelemetrySinkTests`) | none needed: the no-op and recording sinks are the core's own |
| `InProcess/ThreatLensRegressionSuite.fs` | `auth-providers` | 36 | split: lens 1, the bearer-token validator, to `AuthProviders` (`OidcThreatLensTests`) | none needed |
| `InProcess/WorkflowEngineTests.fs` (compiled by `Platform.Remoting`) | `workflow` | 6 | moved to `Workflow` | — |
| `JobApiHandlerNamespaceTests.fs` | `calendar`, `data-sources`, `model-providers` | 33 | split: the declared-delivery job to `DataSources` (`DeclaredDeliveryJobTests`); the calendar renewal job to `Scheduling` (`CalendarRenewalJobTests`) | `Support/FakeFitProvider.fs`, over the shared `Support/JobApiHarness.fs` |
| `RAG/SparseAnalyzerContract.fs` | `sparse-indices` | 22 | moved to `SparseIndices` | — |
| `SessionRevocationCookieTests.fs` | `auth-providers` | 14 | split: the OIDC and GitHub sign-ins to `AuthProviders` (`SessionRevocationProviderTests`) | `Support/FakeSignIn.fs`, over the shared `InProcess/SessionRevocationHarness.fs` |

### `ProviderExceptionTests`, case by case

| Cases | Went to |
|---|---|
| the shared unwrap (5), and `ProviderOAuthFlow.httpPost` (1) | stay: both are the core's own code |
| GitHub sign-in: `getUser`, `getPrimaryEmail`, `checkOrgMembership`, `exchangeCode` (4) | `AuthProviders`, `GitHubFaultTests` |
| `GitHubAppFlow` and `GoogleOAuthFlow` (2) | `DataSources`, `ProviderFaultTests` |
| the OpenAI embedder's transient attempt (1) | `EmbeddingProviders`, `OpenAIEmbeddingFaultTests` |
| the Meta readiness probe (1) | `NotificationChannels`, `MetaCloudHealthFaultTests` |
| the Azure Table store's 404 and 409 (2) | `RateLimit`, `AzureTableRateLimitStoreTests` |

## The packs

Every contract below is source-linked from `src/ToolUp.Platform.Tests/Contracts/`, except where the pack holds it because
its family has the only implementation. Counts exclude each pack's three registration-guard cases and include its
Pending cases.

| Pack | Project | Hosts | Cases | Live arms (Pending without the variable) |
|---|---|---|---|---|
| `AIProviders` (existing) | `src/ToolUp.AIProviders.Tests/` | the provider probes and the OAuth flows, over `IHealthCheckContract` and `IProviderOAuthFlowContract` | 147 to 199 | as before |
| `DataSources` (existing) | `src/ToolUp.DataSources.Tests/` | `IExternalApiConnectorContract` (its own) over every connector; `IHttpTransportContract` over the rate-budgeted transport | 686 to 883 | as before |
| `Scheduling` (existing) | `src/ToolUp.Scheduling.Tests/` | the calendar renewal job | 236 to 250 | as before |
| `Hosts` (existing) | `src/Hosts/ToolUp.Hosts.Tests/` | `IEdgeCacheContract` over the shipped adapters | 114 to 190 | as before |
| `Media` (existing) | `src/Media/ToolUp.Media.Tests/` | the media library's edge declarations | 172 to 184 | as before |
| `AuditSinks` (existing) | `src/AuditSinks/ToolUp.AuditSinks.Tests/` | the ledger as evidence, over the shipped sinks | 109 to 119 | as before |
| `JobSchedulers` (existing) | `src/JobSchedulers/ToolUp.JobSchedulers.Tests/` | `IJobScopeReissueContract` over Quartz | 116 to 120 | as before |
| `EmbeddingProviders` (existing) | `src/EmbeddingProviders/ToolUp.EmbeddingProviders.Tests/` | `IEmbeddingProviderCallOverrideContract` over the OpenAI provider | 33 to 73 | as before |
| `NotificationChannels` (existing) | `src/NotificationChannels/ToolUp.NotificationChannels.Tests/` | one fault case | 101 to 102 | as before |
| `KnowledgeStores.Postgres` (existing) | `src/KnowledgeStores/Postgres.Tests/` | its composition-profile builders | 49 to 50 | as before |
| `ContainerSchedulers` | `src/ContainerSchedulers/ToolUp.ContainerSchedulers.Tests/` | `IContainerSchedulerContract` over the local Docker scheduler | 7 | none: Pending without a reachable Docker engine |
| `Experiments` | `src/ToolUp.Experiments.Tests/` | none: the cases are the family's own | 9 | none |
| `Workflow` | `src/ToolUp.Workflow.Tests/` | none: the cases are the family's own | 8 | none |
| `Metrics` | `src/Metrics/ToolUp.Metrics.Tests/` | `IActivitySinkContract` over OpenTelemetry | 8 | none |
| `Observability` | `src/Observability/ToolUp.Observability.Tests/` | none: the Datadog readback client's own cases | 28 | none |
| `TelemetrySinks` | `src/TelemetrySinks/ToolUp.TelemetrySinks.Tests/` | `ITelemetrySinkContract` over GA4 | 4 | `TOOLUP_GA4_MEASUREMENT_ID`, `TOOLUP_GA4_API_SECRET` |
| `ShareTokenStoreDecorators` | `src/ShareTokenStoreDecorators/ToolUp.ShareTokenStoreDecorators.Tests/` | none: the decorator's own cases | 7 | none |
| `RateLimit` | `src/RateLimit/ToolUp.RateLimit.Tests/` | `IRateLimitStoreContract` over Redis and Azure Table | 6 | `TOOLUP_REDIS_CONNECTION`, `TOOLUP_AZURE_STORAGE_CONNECTION_STRING` |
| `ContentScanners` | `src/ContentScanners/ToolUp.ContentScanners.Tests/` | none: the ClamAV scanner's own cases | 6 | `TOOLUP_CLAMAV_HOST` |
| `OcrProviders` | `src/OcrProviders/ToolUp.OcrProviders.Tests/` | none: the Tesseract provider's own cases | 12 | `TOOLUP_TESSDATA` |
| `IngestionQueues` | `src/IngestionQueues/ToolUp.IngestionQueues.Tests/` | `IIngestionQueueStoreContract` over Redis | 3 | `TOOLUP_REDIS_CONNECTION` |
| `EmbeddingCaches` | `src/EmbeddingCaches/ToolUp.EmbeddingCaches.Tests/` | none: the Redis cache's own cases | 30 | `TOOLUP_REDIS_CONNECTION` |
| `ModelProviders` | `src/ModelProviders/ToolUp.ModelProviders.Tests/` | five model contracts over the reference providers, three of them its own | 100 | none |
| `VectorStores` | `src/VectorStores/ToolUp.VectorStores.Tests/` | `IVectorStoreContract` and `IVectorStoreBatchContract` over both stores; `IVectorStoreErasureContract` and `ScopedSnapshotStoreContract` over HNSW | 102 | `TOOLUP_PGVECTOR_CONNECTION_STRING` |
| `SparseIndices` | `src/SparseIndices/ToolUp.SparseIndices.Tests/` | `ISparseIndexContract`, its batch and lifecycle packs and `CrossIndexErasureContract` over Postgres; the analyzer contract (its own) over Snowball and CJK | 38 | `TOOLUP_PG_FULLTEXT_CONNECTION_STRING` |
| `FactStores` | `src/FactStores/ToolUp.FactStores.Tests/` | the fact store, modelled-fact, table-writer, orphan-sweep, taint-index and row-read contracts over Postgres | 63 | `TOOLUP_TEST_POSTGRES` |
| `AuthProviders` | `src/AuthProviders/ToolUp.AuthProviders.Tests/` | `IAuthProviderContract` and `IAudienceDirectoryContract` over the shipped providers | 691 | none |

**Eight families are here that the earlier list did not name as waiting.** `fact-stores`, `sparse-indices`,
`ingestion-queues`, `embedding-caches`, `content-scanners` and `ocr-providers` were in the earlier census as files that
stay; `observability` and `telemetry-sinks` were compiled by a part pack, so that census did not see them all. Each has
cases of its own, so each has a pack.

**Two model contracts are the Platform pack's.** `IModelEvaluationMetricsContract` and `IModelScoreProviderContract` keep
their laws under `Contracts/`, because the core has implementations of its own to bind. The other three moved, because
the reference provider is their one implementation.

## Families with no pack

`cloud`, `encryption`, `rerankers` and `voice-providers` (which has `ToolUp.Voice.Tests`) have no case that was in a
Platform pack, so nothing moved for them. `calendar` has no pack of its own; its one job case is in `Scheduling`, which
already holds the calendar cases.

## The case count

Counted by `--list-tests` over every pack of the gate manifest, before and after, by case label.

| | Cases, registration guards excluded |
|---|---|
| Before | 23,063 |
| After | 23,088 |

Nothing was lost. Every case label of the earlier tree is present, 22 of them under a new path: a case that left a list
of the Platform pack no longer carries that list's name. The 25 that are new are the twins and bindings this change
needed:

- 11 in the Platform pack: the seven session-revocation cases, the two publication-reader cases and the
  directory-role case over the fake sign-in, and the dropped ledger record over the fake ledger.
- 14 in companion packs: the four erasure cases HNSW now binds, its locality and the Postgres index's, the two Pending
  rate-limit arms, the two composition-profile bindings, the two passkey audit cases, the rotated ledger head, and the
  Claude adapter's reply cap.

## Beside the packs

- The `postgres-live` CI job runs the `FactStores`, `VectorStores` and `SparseIndices` packs. Its floors are unchanged.
- `src/ToolUp.Platform.Tests/ToolUp.Platform.Tests.fsproj` no longer names the packages the companions' cases used
  (`HNSW`, `MailKit`, `OpenFeature`, `StackExchange.Redis`, `WebPush` and the `Pkcs` lift).
- The Platform row in `GateManifest.fs` no longer declares the live backends' variables.
- One transitive reference remains: `ToolUp.RAG.StaticCorpus.Build` references the OpenAI embedding provider, so its
  assembly still reaches the Platform pack's output. No test source uses it.

**Rollback:** revert the commits. Each family is one commit.
