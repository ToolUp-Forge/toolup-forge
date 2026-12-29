# Remoting handler shapes

Whether each remoting method can be written as plan-then-perform: read, decide, then perform writes it could have
named before it began. There are 353 methods in 60 contracts, counted from
[`composition-baselines/route-census-baseline.json`](../../composition-baselines/route-census-baseline.json)
(see [the route census](route-census.md)). Read from source at `07728e422`.

| Answer | Methods |
|---|---:|
| Fits as it stands | 298 |
| Fits once its compute is re-expressed or registered as a host function | 41 |
| Does not fit | 14 |
| Writes a model may call (marked †) | 63 |

## Method

Each answer comes from one rule applied to what the handler's dependencies reach, not from a judgement per method.
The handler was read where the rule needed it (each "does not fit" and each host-function row).

1. **Does not fit** when the handler calls a system outside the process (an AI provider, an outbound HTTP request,
   a health probe or validator that reaches a backend, a mail or delivery sink whose outcome it records, a model
   scorer that may be an outside service) and its response or a later write depends on the answer.
2. **Fits once its compute is a host function** when it calls nothing outside but its decision needs compute beyond
   reading and comparing stored values: a renderer, an aggregation or analyser, slot search or conflict detection, a
   migration transform, an extraction and chunking pipeline, a merge, a module's query handler. The compute is named
   in brackets.
3. **Fits as it stands** otherwise: it reads platform stores, decides, and writes to platform stores or enqueues a
   job or notification without waiting on its outcome. A pure read fits.

**Writes a model may call** are the writes (a method whose name does not begin with a read verb such as `Get`,
`List`, `Query`, `Export` or `Render`) that fit under rule 2 or 3, carry no role requirement in the baseline, and do
not delete, revoke, reset, archive, cancel, clear, restore, rotate or rebuild anything, mint a credential or identity,
issue or grant access, change a permission, a membership or a platform setting, dispatch, schedule, provision,
disconnect, apply a workflow transition or close a survey, or start an ingestion, migration, export or upload. The
rule is a list of verb prefixes, so a new method is classed by its name until someone reads it.

## Methods

| Contract | Methods | Fits as it stands | Fits once its compute is a host function | Does not fit, and why |
|---|---:|---|---|---|
| `AIAssistantApi` | 8 | DeleteConversation, GetAvailableTools, GetConversation, GetTaskStatus, ListConversations, ListConversationsPage, SetConversationOverride † | — | SubmitMessage (calls the AI provider and acts on its reply: its tool calls and the stored turn) |
| `AISettingsApi` | 9 | DeleteInstance, GetMyConfig, GetPlatformDescriptors, ListAvailable, SaveInstance †, SetActive †, SetPlatformModelOverride, SetPlatformProviderOverride | — | TestConnection (sends a provider request and reports its answer) |
| `AIStreamingApi` | 1 | — | — | StreamChatV2 (streams the AI provider's reply and acts on its tool calls) |
| `AccessibilityApi` | 1 | GetAccessibleModules | — | — |
| `DataCatalogApi` | 1 | GetDataCatalog | — | — |
| `FileManagementApi` | 8 | DeleteFile, GetFileContent, GetSessionInfo, ListFiles, ResetDataStore | ReprocessFile † (file parsing), RetryIngestion † (file parsing), UploadFile (file parsing) | — |
| `IAlgorithmCatalogApi` | 3 | GetAlgorithm, ListAlgorithms, ListByKind | — | — |
| `IAssetApi` | 4 | DeleteAsset, GetAsset, ListAssets | GetDerivative (derivative renderer) | — |
| `IAuditViewApi` | 3 | ListEventTypes, Query | ExportCsv (CSV rendering) | — |
| `ICompositionInspectorApi` | 6 | GetComposition, GetDisclosure, GetProvenance, GetRules, GetSurfaces | ExportPanel (panel rendering) | — |
| `IConfigApi` | 5 | ClearModuleConfig, GetAllModuleConfigs, GetModuleConfig, ListModules, SaveModuleConfig † | — | — |
| `IContentAdminApi` | 6 | GetPage, ListPages, ListRevisions, RestoreRevision, SavePage, SetStatus | — | — |
| `IConversionApi` | 7 | DeleteConversion, GetConversions, ListConversionRecords, ListConversions, RecordConversion †, SaveConversion † | ValidateConversion (conversion validation) | — |
| `IDataIngestionApi` | 10 | BeginOAuth, DeleteDataSource, Disconnect, GetCredentialStatus, GetDataSource, GetTokenStatus, ListDataSources, ListRecentRuns, SaveDataSource †, TriggerRefresh | — | — |
| `IDataMigrationApi` | 4 | ListAllStatuses, ListDataTypes, ListStatuses | TriggerMigration (data migrators) | — |
| `IDataSubjectRequestApi` | 8 | CancelExport, ConfirmErasure, DownloadExport, DownloadSignedExport, GetExportStatus, PreviewErasure, RequestExportAsync | RequestExport (export assembly) | — |
| `IDeploymentReadinessApi` | 1 | — | GetReadinessReport (readiness checks) | — |
| `IDeploymentVerificationApi` | 1 | — | GetVerificationReport (verifiers) | — |
| `IExternalContactApi` | 8 | CreateContact †, DeleteContact, GetContact, ListContacts, RecordInbound †, RecordOptIn †, UpdateContact †, WithdrawOptIn † | — | — |
| `IFactBrowseApi` | 11 | GetFact, GetTable, GetTableAsOf, ListRuns, ListTables, QueryCoverage, QueryRows, QuerySeries, QuerySeriesColumns, QuerySlice | GetRunMovers (mover computation) | — |
| `IFeatureFlagApi` | 5 | ClearOverride, GetOverrides, GetResolvedFlags, ListDeclared, SetOverride † | — | — |
| `IFormApi` | 16 | ApplyTransition, CloseSurvey, DeleteSchema, GetSchema, GetSubmission, IssueTokens, ListPossibleTransitions, ListSchemas, ListSchemasOverview, ListSubmissions, SaveSchema †, Submit †, UpdateDraft † | GetAggregations (analysers), RebuildAnalyserOutputs (analysers) | DispatchInvitationsByEmail (hands each invitation to the mail sink and records each outcome) |
| `IHealthMonitorApi` | 5 | GetAIDenialRollup, GetDegradedCapabilities, GetJobSchedulerTelemetry, GetPreflightSnapshot | — | GetCurrentHealth (runs the registered health probes, which reach outside systems) |
| `IHomeOverviewApi` | 4 | GetOverview, GetPinning, RecordVisit †, SetPinned † | — | — |
| `IMediaApi` | 8 | AbortUpload, AppendChunk, BeginUpload, DeleteMedia, GetMedia, GetSignedUrl, ListMedia | CommitUpload (media probe and transcode) | — |
| `IModuleQueryBusApi` | 1 | — | Ask (module query handler) | — |
| `IModuleVisibilityApi` | 5 | ClearProfile, GetProfile, GetResolvedVisibility, ListRegisteredModules, SetProfile † | — | — |
| `INotificationPreferenceApi` | 2 | GetMyPreferences, SaveMyPreferences † | — | — |
| `IOfflineSyncApi` | 3 | FetchCurrent | Apply † (merge), ApplyBatch † (merge) | — |
| `IPipelineBlockApi` | 1 | — | Evaluate (pipeline block evaluation) | — |
| `IPlatformKnowledgeApi` | 4 | DeletePlatformDocument, ListPlatformDocuments | PromoteTeamDocumentToPlatform (extraction and chunking), UploadPlatformDocument (extraction and chunking) | — |
| `IPlatformTenantApi` | 13 | CancelScheduledDeprovision, DeprovisionTenant, DeprovisionTenantAsync, DeprovisionTenantConfirmed, GetLifecycleSummary, GetScheduledDeprovision, ListPrincipals, PreviewDeprovision, ProvisionTenant, RequestDeprovisionToken, ScheduleDeprovision | DeprovisionTenantSync (cascade over every store), ExportThenDeprovision (export assembly) | — |
| `IPresenceApi` | 7 | AcquireLock †, Heartbeat †, Leave †, LockHolder, ReleaseLock †, RenewLock †, Roster | — | — |
| `IProvenanceQueryApi` | 4 | GetCaps, GetChain, GetEdges, GetNode | — | — |
| `IProviderProfileApi` | 8 | ClearRoute, GetHealth, GetProfile, RecordVerification †, RemoveEntry, SaveEntry †, SetFallback †, SetRoute † | — | — |
| `IPublicFormApi` | 2 | GetSchemaByToken, SubmitWithToken † | — | — |
| `IPublicationReaderApi` | 3 | GrantReader, ListReaders, RevokeReader | — | — |
| `IReportApi` | 4 | DeleteTemplate, ListTemplates, SaveTemplate † | Render (renderer) | — |
| `IReportSubscriptionApi` | 7 | CreateSubscription †, DeleteSubscription, ListProducers, ListSubscriptions, SetSubscriptionEnabled †, UpdateSubscription † | — | RunSubscriptionNow (renders and delivers through the delivery sink, recording the outcome) |
| `ISchedulingApi` | 15 | AddAvailabilityException †, Cancel, GetBooking, GetResource, ListAvailabilityExceptions, ListBookings, ListResources, MarkNoShow †, RegisterResource †, RemoveAvailabilityException | Book † (conflict detection), DetectConflicts (conflict detection), ExpandRecurrence (recurrence expansion), FindAvailableSlots (slot search), Reschedule † (conflict detection) | — |
| `IServiceAccountApi` | 7 | CreateAccount, ListAccounts, ListTokens, MintToken, RevokeToken, SetAccountPermissions, SetAccountStatus | — | — |
| `IServiceStatusBoardApi` | 7 | GetSnapshot, RefreshJobQueue, RefreshRateLimit | RefreshDrift (drift comparison) | RefreshHealth (runs the registered health probes, which reach outside systems), RefreshPreflight (runs the preflight validators, which probe their backends), RefreshSmokeTest (runs the smoke test against the composed backends) |
| `ISessionApi` | 4 | ListMySessions, RevokeAllForUser, RevokeAllMySessions, RevokeSession | — | — |
| `ITeamInviteApi` | 9 | AcceptInvite, CheckMyInvites, IssueInvite, IssuePendingInviteByEmail, ListPendingInvites, ListPendingInvitesByEmail, ListRecentlyExpiredInvites, RevokeInvite, RevokePendingInviteByEmail | — | — |
| `IUsageQueryApi` | 3 | Query | Aggregate (aggregation), ExportCsv (CSV rendering) | — |
| `IUserDirectoryApi` | 2 | ResolveUsers, SearchUsers | — | — |
| `IUserSchemaApi` | 7 | DeleteSchema, GetSchema, GetSchemaHistory, GetSchemaVersion, ListSchemas, SaveSchema † | MigrateSchema (schema migration transform) | — |
| `IWebhookApi` | 8 | CreateSubscription †, DeleteSubscription, GetSubscription, ListDeliveries, ListSubscriptions, RotateSecret, UpdateStatus † | — | TestFire (sends an outbound HTTP request and records its response) |
| `JobApi` | 8 | Cancel, Disable †, Enable †, GetJob, GetRecentRuns, ListJobs, Schedule, TriggerOnce | — | — |
| `KnowledgeApi` | 18 | DeleteDocument, GetAIContext, GetDocumentVersions, GetDocuments, GetOriginalDelivery, GetOriginalDocument, GetScopeUsage, GetStatus, RefreshAIContext †, ResetIndex, SetAIContext †, SetDocumentTags † | AddNote † (extraction and chunking), GetSuggestedQuestions (question heuristic), ImportBatch (extraction and chunking), IngestNarrative (extraction and chunking), UpdateNote † (extraction and chunking), UploadDocument (extraction and chunking) | — |
| `MaintenanceApi` | 2 | — | RebuildEventIndexes (index rebuild), RebuildJobIndexes (index rebuild) | — |
| `ModelExecutionApi` | 7 | GetOutcome, QueryOutcomes, ResolveDatasetVersion, ResolveLatestDatasetVersion, SubmitFit †, SubmitFitBatch † | — | RequestScore (calls the composed model scorer, which may be an outside compute service, and returns its answer) |
| `NarrativePromptApi` | 9 | ApproveProposal †, DismissProposal †, GetNarrative, ListNarratives, ListProposals, ListVersions, ResetPrompt, SavePrompt † | — | Regenerate (asks the AI provider for a new narrative and stores what it returns) |
| `PermissionApi` | 4 | GetTeamPermissions, SetMemberPermissions, SetModuleExposure, SetTeamDefaults | — | — |
| `PlatformAIKeysApi` | 10 | DeletePlatformKey, DeleteTeamKey, ListPlatformDescriptors, ListPlatformKeyStatuses, ListTeamKeyStatuses, ListTeams, SetPlatformKey, SetTeamKey | — | TestPlatformKey (sends a provider request with the key and reports its answer), TestTeamKey (sends a provider request with the key and reports its answer) |
| `PlatformAdminApi` | 6 | AssignPlatformAdmin, GetPlatformKnowledgeBase, IsPlatformAdmin, ListPlatformAdmins, RevokePlatformAdmin, SetPlatformKnowledgeBase | — | — |
| `PlatformInfoApi` | 1 | GetPlatformInfo | — | — |
| `TeamApi` | 15 | AddTeamMember, ArchiveTeam, ChangeMemberRole, CreateTeam †, CreateTeamWithOwner †, DeleteTeamHard, GetActiveTeam, GetMyTeams, GetTeamCreationPolicy, GetTeamMembers, ListAllTeams, RemoveTeamMember, RestoreTeam, SetActiveTeam †, TransferOwnership | — | — |
| `TeamConversationVisibilityApi` | 2 | GetConversationVisibility, SetConversationVisibility † | — | — |
| `TeamOutputVisibilityApi` | 2 | GetOutputVisibility, SetOutputVisibility † | — | — |
