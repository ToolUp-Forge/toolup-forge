# forge's composition profile — conformance statement

forge publishes its own composition profile, `server-app-host`, in [`spec/`](../../spec/README.md) at the root of this
repository. It is a vocabulary profile of the
[App-composition wire specification](https://github.com/Fuaran-Build/fuaran-app-composition-specification) (format <!-- OSS-BOUNDARY-EXEMPT: the org and repository slug locate the public, Apache-2.0 App-composition specification this profile conforms to. -->
version 1), which registers it and names `spec/` as its home. forge is the evaluator Fuaran app compositions reduce
to, and the profile is the vocabulary such a composition carries when forge evaluates it: the base hosts, capability
layers, companion slots and settings forge composes, registered as found on forge's surface.

## Which profile version this release satisfies

**This release of forge satisfies `server-app-host` 8.28**, the version in `spec/composition-profile.md`, its
registry and its fixture manifest. The profile is versioned with the surface it describes, so the version a forge
release satisfies is the one in that release's own `spec/` folder. Pin a profile version, not a forge commit; a
profile version moves only when its vocabulary does (§P1 of the profile).

7.0 is the version at which the profile moved here from the specification's home, at 6.8. Nothing normative changed
with the move. 7.1 lets a page and a layout declare content: files of the author's own, each pinned by the hash of its
bytes, that the document is inlined into or served beside (§P3.18 of the profile). It is additive: a 7.0 composition
is valid at 7.1 with the same verdict. What it asks of a composition, and of an evaluator that reduces one:
[`docs/migrations/1235-declared-content.md`](../migrations/1235-declared-content.md). 7.2 lets a client shell declare
browser history (§P3.1, §P2.23): the optional `browserHistory` member, whose one token `hash` reduces to
`ClientConfig.Shell.BrowserHistory = FeatureMode.Enabled`. It is additive too: a composition without the member encodes byte for byte
as before, and an evaluator that reduces one with it writes the setting into the client entry it generates. 7.3 lets a
grounded narrative be triggered by a fact moving beyond a tolerance (§P3.4, §P4.24): the optional `triggers` member,
which reduces to `FactsComposeOptions.ToleranceTriggers`. It is additive as well: a composition without the member encodes
byte for byte as before. What it asks of a composition, and of an evaluator that reduces one:
[`docs/migrations/1255-tolerance-trigger.md`](../migrations/1255-tolerance-trigger.md). 7.4 lets a subscription principal
name its user from a deployment setting (§P3.13, §P4.82, §P4.83): the `userIdSetting` member, the alternative to `userId`,
which reduces to the `DeclaredPrincipal` a literal reduces to, with the setting's value as its `UserId`. It is additive:
a composition with a literal encodes byte for byte as before and means what it did. An evaluator that reduces the new
form declares the setting in its environment contract and refuses the start when the setting gives no user that
resolves. It is distinct from a publication's reading principal, as §P3.13 states.

7.5 lets a unit declare a dataset model over its fact tables, and views over it (§P3.19, §P2.24, §P2.25,
§P4.84–§P4.88): the `datasetModel` node, which reduces to `ServerModule.declareDatasetModel` and
`ServerModule.declareViews` on the unit it names. Its declaration rules are the ones forge's own fact-table preflight
runs (`FactTablePreflight.datasetModelDefects`), and §P4.88 is the check `ViewRegistry.register` runs over each view. It
is additive: a composition without the node encodes byte for byte as before. What it asks of a composition, and of an
evaluator that reduces one: [`docs/migrations/1348-dataset-model-and-views.md`](../migrations/1348-dataset-model-and-views.md).

7.6 lets a client shell declare the Administration area (§P3.1, §P2.26): the optional `adminArea` member, whose one token
`separate` reduces to `ClientConfig.Chrome.AdminArea = ChromeFill.On()`. It is additive: a composition without the member
encodes byte for byte as before, and an evaluator that reduces one with it writes the setting into the client entry it
generates. The member says nothing about who administers, which stays the deployment's roles.

7.7 lets a standing subscription's email carry a digest (§P3.14): the optional `digest` member reduces to
`StandingReportSubscription.Digest` (`ReportDigest`: its `sections`, `maxCharacters` and `further`, each further entry a
`ReportDigestNarrative` naming a registered producer), and the `email` surface token (§P2.9, §P2.17) to
`FactEgressSurface.FactEmail`. §P4.89 and §P4.90 are the checks `ReportSubscription.validateDigest` makes at create, update
and startup, against the sections a producer declares (`ReportProducer.withSections`). It is additive: a composition
without the member encodes byte for byte as before, and its subscriptions send the email they sent. What it asks of a
deployment: [`docs/migrations/1248-scheduled-email-digest.md`](../migrations/1248-scheduled-email-digest.md).

7.8 lets a composition declare a stored page (§P3.20, §P4.91, §P4.92): the `storedPage` node, which reduces to the page
store (`PageDocumentStoreCompose.withPageDocumentStore`), the page request resolvers
(`PresentationCompose.withPageRequests`) and the demand that arms their cache's change signal
(`FactTableChangeSignal.demand`), with the two routes those steps mount. Its `pageId` is the `PageRef` the store keys the
page by, its `seed` names the application's function whose result is offered to `IPageDocumentStore.Seed` once at
start-up (since 7.14, by the system actor of the seed-at-start step), and its `signingKeySetting` names the setting the deployment's own signing reads;
forge holds nothing for that key, since the store keeps the signed read-set as an opaque sidecar it never reads. It is
additive: a composition without the node encodes byte for byte as before, and no `ToolUp.*` package surface moves.

7.9 lets a composition declare its knowledge collections (§P3.21, §P4.93–§P4.95): the `knowledgeCollection` node, which
reduces to `AICompose.withCollections` in `ToolUp.KnowledgeBase.Server`. A collection's declared files are verified
against their content hashes when the application is composed and ingested once at start, under the tag
`collection-<id>`; its upload source is the users' own documents; and its audience, in §P2.7's vocabulary, is applied to
every retrieval through the `IRetrievalAdmission` the RAG tier wraps its composed pipeline with. It is additive: a
composition without the node encodes byte for byte as before and retrieves as before. What it asks of a deployment:
[`docs/migrations/1377-knowledge-collections.md`](../migrations/1377-knowledge-collections.md).

Each start answers from the files its composition declares, and from no others. When a composition replaces a declared
file's bytes, or drops the file, the next start serves the earlier document to nobody. A file moved to another
collection is served under the new one alone, and bytes two collections declared stay served under the one that still
declares them. Nothing is deleted: the earlier document keeps its record, its original and its indexed chunks, so a
citation of it resolves as superseded, and declaring the same bytes again serves it without a second ingestion. What is
served is decided per instance, from its own composition: in a rolling deployment an instance still running the earlier
composition keeps answering with the files that one declares. A composition that declares no collection at all scopes no
retrieval, so removing the last one leaves every document already ingested retrievable.

7.10 lets a grounded narrative instantiate a template its unit publishes (§P3.4, §P4.96, §P4.97): the optional
`template` member, `<moduleId>/<templateId>`. The template's prompt and section plan are the unit's, resolved against
the version of the unit the application composes; the narrative's own `prompt` and `sections`, when given, re-word the
template and never move a section, which is `GroundedNarrativeDefinition.reword` in `ToolUp.Platform.Server`. Everything
else is the deployment's. The reduction expands the template into the same `GroundedNarrativeDefinition` forge runs
today, so no `ToolUp.*` package surface moves, and a composition naming no template encodes byte for byte as before.
What it asks of a composition: [`docs/migrations/1378-narrative-template.md`](../migrations/1378-narrative-template.md).

7.11 lets a grounded narrative cite knowledge for context (§P3.4, §P4.98, §P4.99): the optional `knowledgeReads`
member, the ids of the collections the narrative reads, each a declared collection with files whose audience admits the
narrative's readers. It reduces to `AICompose.withKnowledgeReads` in `ToolUp.KnowledgeBase.Server`, which gives the run
the `read_knowledge` tool over those collections' declared files; a passage the narrative cites is a `knowledge:`
reference the grounding gate resolves through the kind `AICompose.withCollections` registers, and a figure whose only
citation is one is refused (`KnowledgeGroundsNoFigure`). A composition without the member encodes byte for byte as
before, and its narratives run as before. What it asks of a composition:
[`docs/migrations/1379-knowledge-citations.md`](../migrations/1379-knowledge-citations.md).

7.12 rules on a stored page whose signing key the deployment does not supply (§P4.100): a host refuses a start when the
setting a `storedPage` names has no value or a blank one, under `stored-page-key-unsupplied`, naming the page id and the
setting and never the value. It is a start-time rule, as §P4.83 is, so its vector states the environment it starts
under, and the stored-page round-trip vector now states the one that supplies its key. No composition's verdict changes
and no `ToolUp.*` package surface moves: the check is the application root's, run once at start (`Hosting.atStart`).

7.13 lets a grounded narrative serve a family of pages, one per address (§P3.4, §P4.23): `address` names the
application's function that computes, when a run starts, the address its narrative is published under, and
`pageCapture` names the capture of the narrative's `page` route whose value selects it. On forge they reduce to
`GroundedNarrativeDefinition.withAddress` and `ServedNarrative.Capture`; a request for an address nothing was published
under answers as a missing page to an admitted reader, and is refused as on any page to a reader the audience refuses.
A page's `id` reaches its layout (§P3.3), as `DeclaredPage.Id`, read with `DeclaredPages.idOf`. A composition carrying
neither member reads as before. What it asks of a deployment:
[`docs/migrations/1260-narrative-by-route-capture.md`](../migrations/1260-narrative-by-route-capture.md).

7.14 states what a host does with a stored page's seed at start (§P3.20): a stored page also reduces to the
seed-at-start step, `PageDocumentStoreCompose.withPageSeeds`, composed after `withPageDocumentStore` with every stored
page and the function its `seed` names. When the host starts, the step offers each seed once to
`IPageDocumentStore.Seed`, as the system actor `system:page-seed-at-start` under the platform scope, which forge mints
itself and which no composition names; the start waits for it. A page with no stored seed is seeded once, a start never
re-seeds one, and a stored seed differing from the one offered is reported (`Diverged`, a warning) and kept; each
outcome is recorded on `PageSeedReport`, and a store refusal fails the start (`PageSeedRefused`). No member, rule or
refusal class is added, so no composition's verdict changes. What it asks of a deployment:
[`docs/migrations/1456-stored-page-seed-at-start.md`](../migrations/1456-stored-page-seed-at-start.md).

7.15 registers the answer gate (§P3.22, §P2.28, §P4.101, §P4.102): the `answerGate` node, whose `mode` is `off`,
`annotate` or `strict`, and which reduces to `AICompose.withNumericFidelityGate` in `ToolUp.AI.Server`, given the
`AnswerGateMode` case the mode names (`AnswerGateOff`, `AnswerGateAnnotate`, `AnswerGateStrict`). A composition carrying
no `answerGate` means `off`, which composes nothing. The node stands only over the `ai` or `rag` layer
(`answer-gate-without-ai`), and a mode that verifies only over a fact tier (`answer-gate-without-tier`), because the gate
matches each figure against the facts a turn read and has nothing to match without one; a mode outside the vocabulary is
`token-unregistered`. It is additive: a composition without the node encodes byte for byte as before, its assistant
answers as before, and no `ToolUp.*` package surface moves.

7.16 lets a schedule name its time zone (§P3.4, §P3.8, §P3.14, §P4.49, §P4.103): the OPTIONAL member `timeZone` beside a
`standingSubscription`'s `schedule`, a `scheduledPull`'s `cadence` and a `groundedNarrative`'s `cadence`, an IANA zone
id such as `Europe/London`. The schedule is read on that zone's wall clock, a local time a clock change skips or repeats
firing once; without the member it is read in UTC, as before. A subscription's zone reduces to
`StandingReportSubscription.TimeZone` in `ToolUp.Reporting.Core` and a pull's to the `timeZone` of
`DataSourceDelivery.ScheduledPull` in `ToolUp.Platform.Server.Infra`; each registers its job on a `ZonedCronTrigger`.
forge realises no narrative cadence, so a narrative's zone is the profile's alone. A zone the database does not name is
`schedule-zone-unknown`, for all three, and forge answers the question with `CronExpression.tryScheduleZone`, so a host
whose time-zone data lacks the zone refuses it at startup too; a zone on a watch is `delivery-member-unfit` and on a
narrative without a cadence `narrative-malformed`. The profile change is additive: a composition naming no zone keeps
its verdict and every job it registers. What it asks of a deployment:
[`docs/migrations/1247-zoned-cron-schedules.md`](../migrations/1247-zoned-cron-schedules.md).

7.17 lets a subscription be addressed to an audience (§P3.14, §P4.48, §P4.104, §P4.105): the OPTIONAL member `audience`,
a reader role a `publication` page of the composition names in its `readers`, in place of `recipients`, and beside it the
OPTIONAL `operationalRecipients`, the identities told when a run fails. The audience reduces to
`StandingReportSubscription.Audience` (a `SubscriptionAudience` in `ToolUp.Reporting.Core`), whose role forge reads at
each send through the composed `IAudienceDirectory` and the role's reader grants, delivering to each member with an
address it lends the address book for that send and stores nowhere; the operational recipients reduce to its
`OperationalRecipientUserIds`. A subscription carrying both `recipients` and `audience` is `subscription-addressed-twice`
and one carrying neither `subscription-recipients-empty`; an audience no publication names is
`subscription-audience-undeclared`, which forge also answers at startup for a role it maps to no directory group or a
deployment composing no directory; operational recipients anywhere but beside an audience, or an empty list of them, are
`subscription-operational-recipients-unfit`. A composition naming no audience keeps its verdict and every subscription
it starts. What it asks of a deployment:
[`docs/migrations/1249-subscription-audience.md`](../migrations/1249-subscription-audience.md).

7.18 lets a composition declare its forecasts (§P2.29, §P3.23, §P4.106 to §P4.109): the node kind `forecasts`, at most
one, whose `declarations` are the forecasts a grounded report and the assistant may state, each fitted by the host from
a series of facts and never computed by a model, beside an OPTIONAL `calendar` naming the `referenceData` dataset whose
rows are the calendar features a fitted method reads, and an OPTIONAL `keepAsFacts`. The node reduces to two fields of
the `FactsComposeOptions` record `FactsCompose.withOptions` composes the fact tier with, in `ToolUp.Facts.Server`:
`NarrativeForecasts`, what `NarrativeForecasts.declareWithCalendar` returns over the calendar and the declarations (or
`NarrativeForecasts.declare` without a calendar), and `ForecastFacts`, which `keepAsFacts` sets. Each declaration object
is a `ForecastDeclaration` member for field, its counts and decimals written as strings because the core's numbers are
integers. A metric no declared fact table carries is `forecast-metric-undeclared`, which also holds a composition with
forecasts to a fact tier; a fitted method without a calendar, or a calendar over a dataset that is not one, is
`forecast-calendar-unresolved`; a name declared twice is `forecast-name-duplicate`; and anything forge's own declaration
refuses is `forecast-malformed`, decided by the composition before a host starts. A calendar's rows are the dataset's
bytes, so a fault in one is refused when the host starts. A forecast scored from a model line is not declarable and has
no token. It is additive: a composition without the node encodes byte for byte as before, declares no forecast as
before, and no `ToolUp.*` package surface moves.

7.19 registers cross-module navigation and the narrative learning opt-in (§P3.17, §P3.24, §P4.74, §P4.110 to §P4.112).
The assistant-control node gains the OPTIONAL member `navigation`, the units whose pages an assistant may open from
anywhere in the client: without it a unit entry's `pages` is consulted only while the user is in that unit. It is one
list on the node, not a per-entry `fromAnywhere` switch, so a unit entry keeps its shape. forge holds no field for an
allowlist, which a reduction enforces through seams that are given the active module: the client's direct-path resolver
(`FastPathBridge.setResolver`) and the authorizer of an assistant's client-resident tool calls
(`IClientToolAuthorizer.Authorize`). forge's triage addresses a navigation to the active module's own targets, so a
move into another unit is resolved directly or takes the ordinary path. A listed unit no entry grants `pages` is
`ui-control-navigation-ungranted`, and an empty or repeating list `ui-control-allow-malformed`. The new node kind
`narrativeLearning`, at most one, turns on the learning loop over a composition's grounded narratives, with an OPTIONAL
`window` (5 when absent, at most 50) and `threshold` (3 when absent, at most the window); it is one node rather than a
member of each narrative because forge runs one loop over all of them under one policy. It reduces to
`NarrativeOffenceLearning.compose` in `ToolUp.AI.Server`, given the `NarrativeLearningPolicy` its members make over
`NarrativeLearningPolicy.defaults`; proposals are decided in the wording admin
(`NarrativePromptHandler.withPromptAdmin`), which the node does not compose. A loop beside no narrative is
`narrative-learning-without-narrative`, and a window or threshold out of range `narrative-learning-malformed`. It is
additive: a composition carrying neither encodes byte for byte as before, and no `ToolUp.*` package surface moves.

8.0 gives every member the registry lists a typed grammar (§P3.0), so the registry is one any tool can read without
parsing prose. A member's `type` and `presence` were sentences; each is now a form from a closed set the profile states
in three tables: a type is a scalar (`string`, `booleanString`, `countString`, `decimalString`, `citation`), a bounded
count or decimal, a token from a named vocabulary, an array, a map or a named shape; a presence is `required`,
`optional` (with the default an absent member means, where it has one), `oneOf` a set of members, or `when` a condition
over the node's other members holds. Each fault a member can carry, absent, unfit or a value outside its bounds, names
the refusal class it is refused as, at the member or on its node kind. The objects nested in a member (a forecast
declaration, its rounding and format, a calendar, a content entry, a page's facets) are no longer prose or a separate
list: they are the registry's `shapes`, named by the member path they stand at, so `forecasts.objects` and
`declaredContent.entry` are gone. It is a grammar of the profile's own rather than JSON Schema because the facts it
must state are the profile's: which refusal class a fault is, a presence that turns on another member's token, and a
member a reader meets but does not know, which the core specification says a reader must not refuse (core §9.3), so
the grammar ignores it rather than closing the node. It is major because a reader of the 7.19 registry that read
`type` or `presence` as text, or read `forecasts.objects` or `declaredContent.entry`, must read the forms and `shapes`
instead; no composition's verdict changes and no `ToolUp.*` package surface moves. Restating the members found where
the prose and the vectors had parted, and the profile's tables now say what the vectors already held: a data
delivery's members by its mode, an AI funding's `keyEnv` by its policy, a placeholder's `hint` and `columns` by its
kind, a subscription's recipients and an allow list never empty, and a digest's `maxCharacters` a count from 1 to
100000.

8.1 states that a forecast whose series holds no fact at its declared grain sums an additive metric published at a finer
grain the declared one holds a whole number of (§P2.29.2), complete periods only, and refuses by name a series it cannot
read so; forge's `forecast` tool does this
([`docs/migrations/1497-forecast-reads-a-finer-grain.md`](../migrations/1497-forecast-reads-a-finer-grain.md)). It is
additive: no composition's verdict changes and a series holding a fact at its own grain is read as before.

8.2 gives a tolerance trigger two optional members, `level` and `denominator` (§P3.4), so it asks about the figure a
reader sees: the metric summed to a level of the table's hierarchy, or the ratio of two of the table's metrics, cell
by cell or each summed to the level. Both reduce to `ToleranceTrigger.Figure`
([`docs/migrations/1533-derived-figure-triggers.md`](../migrations/1533-derived-figure-triggers.md)). It is additive: a
composition without either member encodes as before, with the same verdict.

8.3 lets a grounded narrative cite a document its users uploaded (§P3.4, §P4.98): a narrative's `knowledgeReads` may
name an `uploads` collection, and a passage of an uploaded document is cited pinned by the content hash its upload
recorded, `knowledge:<collection id>/<document id>@<version>~<content hash>#<locator>`, current only while a live upload
of the scope the narrative runs in holds those bytes. §P4.99 judges the collection's audience as it judges a files
collection's. It reduces to the same `AICompose.withKnowledgeReads`
([`docs/migrations/1529-citable-uploads.md`](../migrations/1529-citable-uploads.md)). It adds no member: a composition
valid at 8.2 keeps its verdict, and one refused at 8.2 only because a narrative read an uploads collection is admitted.

8.4 lets a composition hold a declared fact table as delegate facts (§P3.25, §P4.113, §P4.114): the `delegateFacts`
node, whose one member `tables` lists declared tables, each as a delegated-table object naming the table's `id` by
`table`. An element is an object so that a later setting of one table's is a member added to it, not a retype of the
list. A named table is kept as rows, the fact tier holds one record per column that points at it, and only the rows a
read returns become facts ([fact-tables.md](fact-tables.md#delegate-facts--a-population-held-as-a-pointer-to-a-table)).
The node reduces to `FactsComposeOptions.DelegateFacts`, each element's `table` in order, on the options
`FactsCompose.withOptions` composes the fact tier with, so a composition declaring a table delegated and an application
root naming it in that field compose the same bindings, store and writer. This composition delegates `daily-trade` and
holds `daily-margin`, which its unit also declares, one fact per cell as before:

```json
{ "kind": "delegateFacts", "tables": [{ "table": "daily-trade" }], "id": "delegate-facts", "children": [] }
```

It is a node of its own, not a member of the fact-table object: that object is the core specification's (core §5.4), and
the profile adds members only to its own node kinds. A `table` naming one no unit declares is
`delegate-facts-table-undeclared`, and forge refuses that start at its fact-table preflight, naming the table; an empty
list, a blank `table`, a table named twice, an element that is not an object and an object carrying no `table` are
`delegate-facts-malformed`. A member the object does not list is ignored, as any unknown member is. It is additive: a
composition carrying no `delegateFacts` holds every table as before and encodes byte for byte as it did, with the same
verdict.

8.5 lets a composition declare a declassification routine (§P3.26, §P2.30, §P4.115–§P4.118): the
`declassificationRoutine` node, which names an operation from a closed vocabulary, why the operation is safe, the
contributing parties that accept it and the versions of the operation it clears. Until 8.5 a fact derived from one
restricted under a `taintPropagating` policy stayed governed by that policy in every composed host, so a composition
that restricted a forecast's inputs could never release the forecast. A declared routine releases a derived fact, or a
figure computed and never stored, from what it inherits where it clears every policy inherited: a party-scoped policy
only when the routine names the party, and only at a version the routine names when it names any. The one operation is `forecast`, the
forecast operation (`NarrativeForecasts.FactOperationId`), whose version is a declaration's `<name>@<version>`. The
general pipeline evaluation is not registered: its version is the evaluator's, so a routine for it would clear every
pipeline a caller composes. The routines reduce, with the declared policies, to one `DisclosureTaintConfig`
(`DisclosureTaintConfig.ofLists`), each node one `DeclassificationRoutine`. It is additive: a composition that declares
no routine encodes byte for byte as before and is decided exactly as before, and no `ToolUp.*` package surface moves.

8.6 lets a declassification routine declare its budget (§P3.26, §P2.31, §P2.32, §P4.119): an optional `budget` member
holding `countedCrossings`, the crossings each contributing party may be charged for in one epoch, from 1; `epoch`, when
the count starts again (`perpetual`, the default, `daily` or `monthly`); and `withholdCharge`, whether a disclosure the
gate denies is charged (`charged`, the default, or `free`). Until 8.6 a host charged nothing for a crossing through a
routine a composition declared, because forge charges a crossing only where a budget is declared for the routine's
operation. A host registers each budget with the gate's budget configuration, reserves a crossing before the verdict and
settles it after, and denies on an exhausted ceiling and on a ledger it cannot read. The ledger is the host's: one kept in
a process bounds crossings per process, and a host that claims the ceiling across restarts or replicas accounts through
a durable one. Each budget reduces to one `DeclassificationBudget` (`DeclassificationBudget.countedCrossings`,
`withEpoch`, `withWithholdCharge`), gathered by `DeclassificationBudgetConfig.create` into
`FactsComposeOptions.DeclassificationBudgets`. No epsilon charge is offered: it needs a named noise mechanism, which the
profile has no vocabulary for. It is additive: a routine that declares no budget is decided exactly as at 8.5, and no
`ToolUp.*` package surface moves.

8.7 lets a composition keep published model outputs and give its assistant a read of them (§P3.27, §P2.33, §P4.120,
§P4.121): the `modelledFacts` node, a leaf of the root and at most one per composition, whose `backend` says which store
keeps the records (`blob`, the default, or `postgres`) and whose `assistantTools` says whether the assistant may read them
(absent for `"false"`).

```json
{ "kind": "modelledFacts", "backend": "postgres", "assistantTools": "true", "id": "modelled-facts", "children": [] }
```

The node reduces to `FactsCompose.withModelledFactStore`, and a `postgres` backend besides to
`PostgresModelledFactStoreCompose.withPostgresModelledFactStoreSignIn`, whose store replaces the blob one in either
order and signs in as `TOOLUP_FACT_STORE_SIGN_IN` selects.
`assistantTools` reduces to `FactsCompose.withModelledFactTools`, which declares `query_modelled_facts` and
`list_modelled_fact_models`: they read the modelled store and never the fact store, so an observed figure never comes back
from them, and each record they give carries its `mfact:` reference, the model's provenance, its run mode and its
uncertainty. Every record is judged for its reader by the fact tier's disclosure gate, so the tools stand only over the
`ai` or `rag` layer and a fact tier. The node is not a registered setting, because registering a setting key closes its
values, which the profile counts as breaking. It is additive: a composition carrying no `modelledFacts` keeps no modelled
store and encodes byte for byte as before.

8.8 publishes the profile's environment profile (§P9): what a deployment of a forge host must be given, and how the host
is asked whether it has it. It is written in the environment-contract format the specification publishes, and its data is
`spec/environment-profile.json`: every setting the host reads, with its form, its rule (for a setting whose value is one
of a closed set of tokens the host refuses to start without) and whether it is a secret, named by its slot and never by
a value; the dependency each companion slot or setting selection demands, by kind; and the checks the host answers, as
argument vectors for the application's own entry point. Nothing a composition carries changes.

So that each check can state what it prints, `--print-config` and `--validate-config` take a `--json` modifier beside
them, which prints the same answer as one JSON document on stdout instead of the text report, with the same exit code.
The text forms are unchanged. Start-up log lines a composition root writes before the mode runs still precede the
document on stdout: the document is indented, and begins at the first line that is exactly `{` and runs to the end
of stdout. It is ASCII throughout, every other character escaped.

```powershell
dotnet MyApp.Server.dll --print-config --json            # kind effectiveConfiguration; exits 0
dotnet MyApp.Server.dll --print-config --diff --json     # only the settings some layer supplied
dotnet MyApp.Server.dll --validate-config --json         # kind configValidation; exits 0 pass, 1 fail
```

`--print-config --json` prints `{"kind":"effectiveConfiguration","diffOnly":…,"manifest":…,"profile":…,"settings":[…]}`:
`manifest` (`path`, `sha256`) and `profile` (`name`, `selectedBy`) are null when none is loaded, and each setting carries
`name`, `category`, `secret`, `set`, `source` (`env`, `manifest`, `profile:<name>` or `default`) and, for a setting
that is not a secret only, `value`. **A secret carries no `value` member at all, set or not.** `--validate-config --json`
prints `{"kind":"configValidation","outcome":"pass"|"fail","counts":{"ok","warning","error"},"validators":[…],"profile":…}`,
each validator with `name`, `status` (`ok`, `warning` or `error`), `message` (null for `ok`) and `elapsedMs`, sorted by
name; under `--json` the run logs no line per validator. `--verify-deployment` already had a structured form,
`--describe --describe-section verification-report`, which the profile names as its own check.

8.9 adds `TOOLUP_GROUNDING_CERTIFICATE_SIGNING_KEY` to the environment profile: the key id of the `IArtefactSigner` a
host signs its grounding certificates with, as the signer's `KeyId` reports it (an `ISecretStore` key id for the
in-process signer, the key name or id of a key-management signer). Its rule is the first that names a check rather
than a token set, `{"check":"validate-config"}`, because whether it must be set depends on where the host runs. The fact
tier registers the validator, `grounding-certificate-signer`, so the boot preflight and `--validate-config` both run it:

| The host | Its fact tier signs with a composed signer, and the key is | Answer |
|---|---|---|
| a local loopback run | unset | ok: the development signer its composition provides stands |
| not a local loopback run | unset or blank | error, naming why and the remedy |
| any | set, and the composed signer reports another key | error, naming both keys |
| any | set to the key the signer reports, or no signer is composed | ok |

A host is not a local loopback run when it runs in a container (`DOTNET_RUNNING_IN_CONTAINER=true`) or a Kubernetes pod
(`KUBERNETES_SERVICE_HOST` set), declares more than one replica, binds its listener off loopback (`SERVER_BIND_ADDRESS`)
or has a public base URL. A signer registered by a factory is judged by its presence alone, since its key id is read
only from an instance. The composition root reads the setting through `ConfigResolution.tryValue` and builds its
signer over it; see [the migration page](../migrations/1585-grounding-certificate-signing-key.md).

8.10 lets a subscription addressed to an audience name its operational recipients by a setting (§P3.14, §P4.105,
§P4.122, §P9.5): the OPTIONAL member `operationalRecipientsSetting`, the alternative to `operationalRecipients`. An
evaluator reduces it to the same `SubscriptionAudience.OperationalRecipientUserIds`, reading the setting when the host
starts and splitting its value at commas, so forge's reporting packages do not change for it. Giving both forms is the
new class `subscription-operational-recipients-twice`; the setting beside no audience, or a name no environment can
hold, is `subscription-operational-recipients-unfit`. An absent or empty setting is a start-up finding naming the
subscription and the setting, never a refused start, and the subscription then records its failures on the run and the
audit trail only. The environment profile's data gains no setting, since the setting's name is the composition's. It is
additive: a composition without the member keeps its verdict and its meaning.

8.11 restates the environment profile in format 0.2 of the environment contract. The data now says, as members, what
8.10 said only in prose: the settings that carry each dependency (`carriedBy`); the issuer `TOOLUP_AUTH_MODE=oidc`
requires (`requiredWhen`, listing each letter case); a shared cache whenever `TOOLUP_DISTRIBUTED_LOCK` is `redis`
(`appliesWhen`); a model service for `aiProvider` and a delivery service for `transactionalSink`; the four settings a
composition names (`namedBy`, `operationalRecipientsSetting`'s among them); where each JSON check's document starts (`fromOpeningLine`); and exit code 134 as the
start the host refuses. No host behaviour changes. A reader of format 0.2 refuses the 0.1 data, so a tool that read 8.10
moves to 0.2 with it. Three things 0.2 still cannot say are stated in §P9 instead: a JSON check's document at the
default log level, which log lines precede; a configuration profile as a posture's value; and a slot whose dependency
depends on the implementation composed.

8.12 lets one grounded narrative run be served on several pages, each in its own form (§P3.4, §P2.34, §P4.23): the
OPTIONAL member `pages`, a set of entries each naming a `pageRef` and a form. A `latest` page serves the run's newest
narrative, as `page` alone does; a `dated` page serves the narrative published under the address its `capture` names,
as `pageCapture` does; and a `permalink` page serves the one narrative stored under the id its `capture` names, so a
report keeps an address after the next run. An evaluator reduces each entry to a `DeclaredPage` whose
`ServedNarrative.Capture` is absent, `NarrativeCapture.ByAddress` or `NarrativeCapture.ById` over the capture, so forge's
packages do not change for it. The single-page members keep their meaning, and a narrative carries them or the set,
never both. Three classes are new: two pages of one form (`narrative-page-form-twice`), a dated or permalink page with no
capture (`narrative-page-capture-absent`) and the set beside `page` (`narrative-pages-beside-page`); a latest page at a
captured route, a capture its page's route lacks and one page named twice stay `narrative-page-invalid`, and a dated
page on a run published under no address is `narrative-malformed`. It is additive: a composition without the member
keeps its verdict and its meaning.

8.13 lets a standing subscription name the page its report is read at (§P3.14, §P4.123): the OPTIONAL member `page`, a
page the narrative of the subscription's producer serves as its latest or by permalink. The delivered email links to it
under `ServerConfig.PublicBaseUrl`. An evaluator reduces a permalink page to `ReportProducer.withPermalink` over the
page's route and capture, which fills the capture on every run with the id the delivered narrative is stored under
(`ReportProducerRun.narrativeId`, noted by both grounded producers), so the link opens that narrative through the
permalink page's by-id read whatever is published after it; a latest page reduces to `ReportProducer.withReadAt` over
its route. The link rides the producer, so a subscription naming a page is given a producer registration of its own.
With no public base URL the email carries no link, the run's row names the setting, and the evaluator states a start-up
finding naming the subscription and the setting. One class is new: a page the producer's narrative does not serve, or
serves dated, is `subscription-page-undeclared`. Both reporting functions are additions; no record or union changes, and
a composition without the member keeps its verdict and its meaning.

8.14 changes no composition, only what the host's checks report (§P9.4, §P9.7). `--validate-config` reports a setting
outside its rule as an error naming the setting and its rule, and exits 1, where the host once refused it before the
check could answer; `--print-config` prints it, marked, and its JSON form gives each setting `outsideRule` and
`replacedBy`, the default the host uses in place of a token it does not recognise. A start that is not a check ends a
refusal with `ConfigResolver.StartRefusalExitCode`, 78, on every operating system, and the data's one start refusal
states it in place of 134. The migration note is
[`docs/migrations/1601-checks-report-ruled-settings.md`](../migrations/1601-checks-report-ruled-settings.md).

8.15 changes no composition either (§P9.4). A JSON check's standard output is its document and nothing else at every
log level: started for one, the entry point writes what it logs to its error stream
(`ConfigResolver.DocumentOutput`), and the data states `whole` where it stated `fromOpeningLine`. `--health` asks the
running host's readiness endpoint at the address its own settings bind and exits 0, 1, or 3 when no host answers; the
data states it as `health` and `health-json`, with `needs` `running`. The migration note is
[`docs/migrations/1713-json-checks-print-only-their-document.md`](../migrations/1713-json-checks-print-only-their-document.md).

8.16 lets a composition select the signer of its grounding certificates (§P2.3, §P4.124, §P4.125): the slot
`artefactSigner`, whose `impl` names one of forge's four signers, the in-process `DefaultArtefactSigner` or the AWS KMS,
Azure Key Vault or Google Cloud KMS signer, registered as the host's `IArtefactSigner` service. A composition carries no
key: a local loopback run with `TOOLUP_GROUNDING_CERTIFICATE_SIGNING_KEY` unset signs with an in-process development key
whichever signer is selected, and any other run names its key there and is refused at start without it. An evaluator
composes the in-process signer when the setting is unset and the selected signer over the named key otherwise, as an
instance, once. Two classes are new: a signer selected with no fact tier is `artefact-signer-without-tier`, and a second
signer is `artefact-signer-duplicate`. No runtime type changes, and a composition that selects no signer keeps its
verdict and its meaning. The migration note is
[`docs/migrations/1738-a-composition-selects-the-signer-of-its-grounding-certificates.md`](../migrations/1738-a-composition-selects-the-signer-of-its-grounding-certificates.md).

8.17 lets a composition declare a signed start (§P3.28): the node kind `signedStart`, at most one, whose host refuses to
start unless what runs is what was sealed. It names a `profile` (§P2.35, `standard` or `verified`), a `lowestLevel`
(§P2.36, `attributed`, `isolated-signer` or `runtime-quoted`) and `trustedKeys`, one or two keys named by fingerprint:
`sha256:` and the 64 lowercase hexadecimal digits of the digest of the key's SubjectPublicKeyInfo, never a key id. It
carries no policy: declaring it is a refusing start. The deploy record, the binding, the build transcript, a
retirement and the public keys are the deployment's to supply, and the composition carries none of them. The node
reduces to `BootVerificationPreflight.runWithRetirement` under `RefuseOnDrift`, the declared profile and the declared
level as `MinimumLevel`. Two classes are new: `signed-start-key-absent` and `signed-start-key-malformed`. One setting
is new, `TOOLUP_ACCEPT_UNSEALED_START`: in a local loopback run it lets a host with a signed start start with no
record, its verdict still `unsealed`; anywhere else a host given it refuses to start (`unsealed-start`), whether or
not its composition declares a signed start; the check judges every address the listener binds, `ASPNETCORE_URLS` and
`Kestrel:Endpoints` included. `BootVerificationPreflight.mayStartUnsealed` answers from the configuration alone whether
a run with no record may start unsealed, so an evaluator serves only a host whose start-up check passed, and
`ServerBinding.notLocalLoopback` is the one loopback line both it and the signer guard draw. A composition that declares no signed start keeps its verdict and its meaning. The migration note is
[`docs/migrations/1737-a-composition-declares-a-signed-start.md`](../migrations/1737-a-composition-declares-a-signed-start.md).

8.18 lets an `authenticated` knowledge collection name the publication readers who may see it cited (§P3.21, §P4.94,
§P4.99): the optional member `citedTo`, an array of `{ "publishingScope", "reader" }`, each a NAME, only beside
`authenticated` and only on a collection with no `uploads` source. A narrative reading such a collection may serve
`publication` pages only when the collection names every reader of every page for that page's publishing scope; a
`public` page, an email digest and a surface that leaves the deployment stay refused. The scope is named beside the role
because one role can read two scopes' publications. Naming a reader admits it to no retrieval. The member reduces to
`AICompose.withCitedTo`, and the `knowledge` citation kind withholds a passage of an `Authenticated` collection from a
reader the host admits only by a publication unless the collection names it. No class is added, and a composition
valid at 8.17 keeps its bytes, its verdict and its meaning. §P2.7 now says that a publication's reader need not be an
app user, and may be one. The migration note is
[`docs/migrations/1741-a-collection-names-the-publication-readers-who-may-see-it-cited.md`](../migrations/1741-a-collection-names-the-publication-readers-who-may-see-it-cited.md).

8.19 lets a host start with an email sink its deployment has not set up (§P9.2). Each email sink reads its settings
through a setup: `SmtpSetup.fromEnv` and `SendGridSetup.fromEnv` answer `Configured` or, when none of the sink's
settings is set, `Unconfigured`, and refuse a partly set sink or an unreadable port at start, naming each setting.
`SmtpNotificationSink.ofSetup`, `SmtpHealth.ofSetup` and `SmtpValidator.ofSetup` (and the SendGrid three) turn an
unconfigured setup into a sink that refuses every email as a `PermanentFailure` naming the settings, a `Degraded`
probe and one start-up warning. The environment profile's data changes the `whenUnset` of four settings and nothing
else; no member, token or class is added, and a composition valid at 8.18 keeps its bytes, its verdict and its meaning.
The migration note is
[`docs/migrations/1750-a-mail-sink-a-deployment-has-not-set-up-does-not-stop-the-host.md`](../migrations/1750-a-mail-sink-a-deployment-has-not-set-up-does-not-stop-the-host.md).

8.20 lets a narrative's latest page list the run's recent narratives (§P3.4's `recent`, a count from 1 to 50 on a
`latest` entry of `pages`). On forge it is `ServedNarrative.Listing`, a `NarrativeListing` whose `Bound` is the count and
whose body is given the list as `ListedNarrative` values: each the path of the page that serves it, the address it was
published under and when, newest first, each address once. The list is read through the gates that decide the
narrative the page serves, in the scope that read is made in, a publication page's list recorded in its publishing
scope's audit trail as `PublicationNarrativesListed`; a reader the audience refuses is read nothing. The read asks for
the bound's number and widens only while superseded addresses leave it short, never past four times the bound.
`DeclaredPages.shapeRefusals` refuses what §P4.128 refuses. A composition valid at 8.19 carries no `recent`, keeps its
bytes, its verdict and its meaning, and a page declaring no list is served as before. The migration note is
[`docs/migrations/1751-a-latest-page-lists-its-producers-recent-narratives.md`](../migrations/1751-a-latest-page-lists-its-producers-recent-narratives.md).

8.21 lets a deployment sign the PostgreSQL fact stores in with a credential its host renews (§P9.2). A `Postgres`
`FactStoreBackend` now reduces to `PostgresFactStoreCompose.withPostgresFactStoreSignIn`, and a `postgres` modelled
store to `PostgresModelledFactStoreCompose.withPostgresModelledFactStoreSignIn`, each given the connection string and
the `PostgresSignIn` that `PostgresSignIn.fromSetting` reads from `TOOLUP_FACT_STORE_SIGN_IN`: `connection-string`, the
default, signs in as the connection string says, as the earlier builders do; `renewed-credential` signs in with the
`PostgresRenewedCredential` the composition root supplies, the function that obtains a credential with its renewal and
failure intervals. The environment profile's data adds that setting and names it as the `relationalStore` demand's
`carriedBy`; no member, token or class is added, and a composition valid at 8.20 keeps its bytes, its verdict and its
meaning. The migration note is
[`docs/migrations/1752-the-postgresql-fact-stores-sign-in-with-a-credential-the-host-renews.md`](../migrations/1752-the-postgresql-fact-stores-sign-in-with-a-credential-the-host-renews.md).

8.22 lets a deployment set the PostgreSQL fact stores' schema mode (§P9.2). The same two builders read
`TOOLUP_FACT_STORE_SCHEMA` through `PostgresFactSchemaMode.fromSetting` as each store is built: `auto-migrate`, the
default, migrates as before; `verify-only` checks the tables the deployment provisioned, refuses a missing one at start by
name and issues no statement that changes the schema, so the database role needs no schema rights. Unset, each store
keeps the mode its options name. The environment profile's data adds the setting and names it beside the sign-in as the
`relationalStore` demand's `carriedBy`; no member, token or class is added, and a composition valid at 8.21 keeps its
bytes, its verdict and its meaning. The migration note is
[`docs/migrations/1753-a-deployment-sets-the-postgresql-fact-stores-schema-mode.md`](../migrations/1753-a-deployment-sets-the-postgresql-fact-stores-schema-mode.md).

8.23 lets a composition declare a model its deployment hosts itself (§P3.29): the node kind `selfHostedModel`, a child of
an `aiProvider` selection, at most one, naming the server's `address` or the `addressSetting` that carries it, its
`model`, its `weights` as `sha256:` and the 64 lowercase hexadecimal digits of the digest of the weight files (of a
`sha256sum` listing of them where there are several), and optionally the `keySecret` its key is held under, named and
never valued, and its `abilities` (§P2.37). It reduces to `SelfHostedProvider.create` over the composed secret store and
the `SelfHostedSettings` the declaration gives, composed as the AI tier's one provider with
`DefaultAIProviderFactory.singleProvider` over `SelfHostedProvider.descriptor`, and `SelfHostedProviderHealth.create` as
its readiness probe: every model call goes to the declared address, through the egress policy, and an answer naming
another model is refused. Nine classes are new (§P4.129 to §P4.137), the last a start whose address setting gives no
address. Such a composition selects no selector with its model provider, so it demands no inference service, and the
address setting is a setting a composition names (§P9.5). What it does not prove is stated with it: nothing reads the
weights, and an absent key secret fails each call and the readiness probe rather than the start. A composition that
declares none keeps its bytes, its verdict, its demands and its meaning. The migration note is
[`docs/migrations/1743-a-composition-declares-a-model-it-hosts-itself.md`](../migrations/1743-a-composition-declares-a-model-it-hosts-itself.md).

8.24 lets a deployment turn on live composition hot-swap with `TOOLUP_COMPOSITION_HOT_SWAP`, off by default; no composition
changes.

8.25 registers `ToolUp.KnowledgeStores.Postgres` in the composition and environment profile (§P2.3, §P2.5, §P9.2, §P9.3):
the `knowledgeStore` companion slot (bound to `IKnowledgeCatalogStore`), the `KnowledgeStoreBackend` knob (`Blob` default
or `Postgres`, bound to `KnowledgeStoresCompose.withPostgresKnowledgeStores`), the protective settings
`TOOLUP_KNOWLEDGE_STORE_SCHEMA` (`auto-migrate` or `verify-only`) and `TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE`
(`halfvec` or `vector`), the PostgreSQL + `pgvector` `relationalStore` demand selected by
`knob:KnowledgeStoreBackend=Postgres`, and the Redis-free multi-replica rule stating that composing
`ToolUp.KnowledgeStores.Postgres` satisfies every `ReplicaCount > 1` RAG and knowledge-base startup validator on
PostgreSQL + `pgvector` alone with zero Redis dependency. Existing blob and split-Postgres deployments migrate into the
unified companion via `toolup kb migrate` (`--operator-task kb-migrate`). It is additive: a composition valid at 8.24
keeps its bytes, its verdict, its demands, and its meaning. The migration note is
[`docs/migrations/1632-toolup-kb-migrate-and-environment-profile.md`](../migrations/1632-toolup-kb-migrate-and-environment-profile.md).

8.26 lets a deployment keep the recipients of one email from reading each other's addresses (§P9.2):
`TOOLUP_SMTP_RECIPIENTS` is `to`, the default, or `bcc`, read into `SmtpSettings.RecipientLine`. No composition changes.
The migration note is
[`docs/migrations/1820-the-smtp-sink-addresses-a-runs-recipients-in-to-or-in-bcc.md`](../migrations/1820-the-smtp-sink-addresses-a-runs-recipients-in-to-or-in-bcc.md).

8.27 lets a `modelledFacts` node declare which run modes of a published model output each surface admits as a verified
figure (§P2.38, §P3.27): `narrativeRunModes` (default `approvedOnly`) and `assistantRunModes` (default
`includingPreviews`), reducing to `FactsCompose.withModelledRunModes` over `ModelledRunModePolicy`. `promoted` and
`frozen` are approved outputs; `extendedPreview` and `refitPreview` are previews, refused on published narratives under
`GroundingOffenceReason.UnapprovedModelledRunMode` unless `narrativeRunModes` is `includingPreviews`, and verified in
chat under `AdmissionClass.ModelledReference` with `ModelledPreviewBadge` showing preview run modes unless
`assistantRunModes` is `approvedOnly`. It is additive on the profile: every 8.26 composition keeps its bytes and its
verdict under the defaults. The migration note is
[`docs/migrations/1567-modelled-run-mode-per-surface.md`](../migrations/1567-modelled-run-mode-per-surface.md).

8.28 lets a `groundedNarrative` declare which reference kinds it may cite (§P2.39, §P3.4, §P4.24, §P4.138): optional
`referenceKinds` over the closed vocabulary `fact`, `calc`, `fcst`, `view`, `knowledge` and `mfact`, reducing to
`GroundedNarrativeDefinition.withReferenceKinds` (`ToolUp.Platform.Server`). Omitting it leaves
`GroundedNarrativeDefinition.defaultReferenceKinds` (`fact`, `calc`, `fcst`, `view`, `knowledge` — excluding `mfact`
and any custom `ICitableReferenceKind`) in force; when present, `referenceKinds` must be non-empty, distinct and
include `fact`, so listing all six tokens produces the same `ReferenceKinds` set as
`GroundedNarrativeDefinition.withCitableReferenceKinds [ ModelledFactCitation.ReferenceKind ]`. Naming `mfact` without
a `modelledFacts` node is refused as `narrative-modelled-facts-absent`, an unknown kind as `token-unregistered`, and an
empty list, repeated kind, or list omitting `fact` as `narrative-malformed`. It is additive on the profile: every 8.27
composition keeps its bytes and its verdict under the default. The migration note for the underlying narrative
declaration is [`docs/migrations/1776-narrative-reference-kinds.md`](../migrations/1776-narrative-reference-kinds.md).

## How the check works

`CompositionProfileSurfaceTests`, in the Platform test pack that `verify.ps1` runs, is the profile's §P7 gate. It is a
set of checks, each a pure function that returns the disagreements it finds:

| Check | What fails it |
|---|---|
| Fixtures | A vector that does not hash to the digest `spec/fixtures/manifest.json` records, a vector file the manifest does not list, or a profile version that differs between the document's header, its §P1 table, the registry, the manifest and the surface binding. The environment profile's data is held to the registry's version by its own check. |
| Document and registry | A token, argument-taking case, citation-bearing view, registered setting, value grammar, profile-only node kind, member of a node kind (in order), member of a named shape, inline form, serve prefix, refusal class or facet value that one rendering states and the other does not. Both directions. |
| Member grammar | A registry member whose `type` or `presence` is not a form §P3.0 admits, a form, condition or fault one of the document's grammar tables and the registry states and the other does not, a refusal class or rule a member names that the profile does not register, a shape no member holds, an accepted vector whose members a form refuses, a vector a form refuses as a class other than its own, a member a round-trip vector carries that its node kind does not list, or a way of breaking a form (a wrong scalar, a value out of bounds, a token outside its vocabulary, an empty list, a missing or unfit member, a `oneOf` broken) that no vector is refused for. |
| Setting grammars | A vector that must be accepted carrying a registered setting its grammar does not admit, a `knob-value-unregistered` vector carrying none, or a grammar no vector refuses under. |
| Declared content | A vector that declares content and names no `contentRoot`, a declared file under its `contentRoot` that is absent or does not hash to its `contentHash`, or a `content-hash-mismatch` vector whose files all match (so §P4.81 would test nothing). |
| Principals | A vector §P4.82 would refuse that does not say so, a `principal-user-malformed` vector whose principals each name one user, a `principal-setting-unresolved` vector whose environment gives work every user it reads (or that states none, or is not detected at the `runtime` layer), an accepted vector whose principal names a setting with no environment supplying it, or a way of failing either rule that no vector refuses. Forge executes these two rules over the vectors, as it does the setting grammars and declared content; the other §P4 rules are an evaluator's to run. |
| Digests | A vector §P4.89 or §P4.90 would refuse that does not say so, a `digest-malformed` or `digest-section-undeclared` vector whose digest meets its rule, either rule with no vector refused under it, or no accepted vector carrying a digest. Forge executes both rules over the vectors, as it does the principal rules. |
| Stored pages | A vector §P4.91, §P4.92 or §P4.100 would refuse that does not say so, a `stored-page-without-tier` or `stored-page-malformed` vector that meets its rule or also fails the other, a `stored-page-key-unsupplied` vector whose environment supplies every key (or that states none, is not detected at the `runtime` layer, or whose composition already fails §P4.91 or §P4.92), any of the three with no vector refused under it or not listed by the registry, an unsupplied or a blank key no vector refuses, or no accepted vector storing a page with the environment that starts it. Forge executes the three rules over the vectors, as it does the digest rules. |
| Knowledge collections | A vector §P4.93, §P4.94 or §P4.95 would refuse that does not say so, a vector refused under one of those classes that meets its rule or also fails another of the three, any of the three with no vector refused under it, no accepted vector declaring both a files collection and an upload collection, or none carrying a collection's `citedTo`. Forge executes the three rules over the vectors, as it does the stored-page rules. |
| Narrative templates | A vector §P4.96 or §P4.97 would refuse that does not say so, a vector refused under one of those classes that meets its rule or also fails the other or §P4.24's template clauses, either rule with no vector refused under it, no `narrative-malformed` vector failing those clauses, a vector whose narrative names a template and whose manifest entry states no `templates`, or no accepted vector carrying both a narrative wholly its template's and one re-wording its template. Forge executes the two rules and §P4.24's template clauses over the vectors, as it does the knowledge-collection rules, and reads a digest's narrative sections through its template (§P4.90). |
| Narrative knowledge | A vector §P4.98 or §P4.99 would refuse that does not say so, a vector refused under one of those classes that meets its rule or also fails the other or §P4.24's `knowledgeReads` clause, either rule with no vector refused under it, no `narrative-malformed` vector failing that clause, or no accepted vectors carrying a narrative reading an `authenticated` collection inside the deployment, one reading a `public` collection at a surface that leaves it, one reading none, one reading an `uploads` collection, and one reading an `authenticated` collection on a `publication` page. Forge executes both rules and the clause over the vectors, as it does the template rules, reading a narrative's readers from its surface, its pages' audiences and readers against the collection's `citedTo`, and any digest that emails it. |
| Narrative reference kinds | A vector §P2.39, §P4.24's `referenceKinds` clause or §P4.138 would refuse that does not say so, a vector refused under `narrative-modelled-facts-absent`, `token-unregistered` (on `referenceKinds`) or `narrative-malformed` (on `referenceKinds`) that meets its rule or fails another of the three (or commits more than one shape fault), any of the five faults (`narrative-modelled-facts-absent`, unknown token, empty list, repeated kind, missing `fact`) with no vector refused for it, `narrative-modelled-facts-absent` not listed by the registry, or no accepted vector carrying two narratives over one `modelledFacts` store (one naming `mfact` and one omitting `referenceKinds`). Forge executes all three checks over the vectors, reduces each narrative through `GroundedNarrativeDefinition.withReferenceKinds` (leaving `GroundedNarrativeDefinition.defaultReferenceKinds` when omitted), and asserts every 8.27 vector carries no `referenceKinds` and keeps its recorded bytes. |
| Narrative pages and addresses | A vector §P4.23 or §P4.24's `address` clause would refuse that does not say so, a vector refused under one of §P4.23's four classes that meets that rule, fails it under another of them or also fails the clause, a `narrative-malformed` vector that fails §P4.23, a fault §P4.23 names that no vector refused under its class exhibits, a fault of the clause (an address outside the grammar, a capture or a dated page beside no address) that no `narrative-malformed` vector exhibits, or no accepted vectors carrying a narrative that selects its page's narrative by a capture, one published under an address beside no page, and one served on a latest, a dated and a permalink page over one run. Forge executes §P4.23 and the clause over the vectors, as it does the knowledge rules, over every page a narrative serves in either form, and reduces each page to the `ServedNarrative.Capture` the surface binding gives its form. |
| Latest page lists | A vector §P4.128 would refuse beyond the member grammar that does not say so, a `narrative-page-recent-unlinked` or `narrative-page-recent-audience` vector that meets that rule or also fails the other, a `narrative-page-recent-unfit` or `narrative-page-recent-invalid` vector the member grammar finds no fault of its class in, any of the four with no vector refused under it or not listed by the registry, a registry `recent` that does not refuse its grammar faults under those classes or is not a count from 1 to `NarrativeListing.Ceiling`, a binding of `recent` that does not resolve to a member of `ServedNarrative` that is an option of `NarrativeListing`, or no accepted vector listing. A narrative §P4.23 refuses is not judged here. Forge executes the rule over the vectors, as it does §P4.23, and reduces each page to the `Bound` its listing carries. |
| Answer gates | A vector §P2.28, §P4.101 or §P4.102 would refuse that does not say so, a vector refused under one of those that meets it or also fails another of the three, an answer-gate vector refused as `token-unregistered` whose mode is registered, any of the three with no vector refused under it or either class not listed by the registry, or no accepted vector carrying a gate that verifies. Forge executes the mode vocabulary and both rules over the vectors, as it does the stored-page rules. |
| Signers | A vector §P4.124 or §P4.125 would refuse that does not say so, a vector refused under one of them that meets it or also fails the other, either with no vector refused under it or not listed by the registry, the `artefactSigner` token not registered, or no accepted vector selecting one signer. Only a selection under the root's `serverConfig` is judged: one anywhere else is `containment-invalid`. Forge executes both rules over the vectors, as it does the answer-gate rules. |
| Signed starts | A vector §P2.35, §P2.36, §P4.1's at-most-one, §P4.126 or §P4.127 would refuse that does not say so, a vector refused under one of them that meets it or also fails another, any of them with no vector refused under it, a class the registry does not list, or no accepted vector declaring a signed start that states every member over two keys. A fingerprint is `sha256:` and 64 lowercase hexadecimal digits; forge executes the rules over the vectors, as it does the signer rules. |
| Navigation | A vector §P4.110, or §P4.74's `navigation` clause, would refuse that does not say so, a vector refused under one of them, while carrying a `navigation`, that meets it or also fails the other, either with no vector refused under it, `ui-control-navigation-ungranted` not listed by the registry, or no accepted vector opening a unit from anywhere. Forge executes both rules over the vectors, as it does the answer-gate rules. |
| Declassification routines | A vector §P2.30–§P2.32 or §P4.115–§P4.119 would refuse that does not say so, a vector refused under one of those that meets it or also fails another, any of the six with no vector refused under it or a class not listed by the registry, or no accepted vector carrying a routine that names both a party and a version, or one declaring a budget with its epoch. Forge executes the three vocabularies and the five rules over the vectors, as it does the answer-gate rules, reading a routine's accepting scopes against the contributor scopes of the policies the composition's units declare. |
| Learning loops | A vector §P4.111 or §P4.112 would refuse that does not say so, a vector refused under one of them that meets it or also fails the other, either with no vector refused under it or not listed by the registry, or no accepted vector carrying a learning loop. Forge executes both rules over the vectors, as it does the answer-gate rules. |
| Delegate facts | A vector §P4.113 or §P4.114 would refuse that does not say so, a vector refused under one of them that meets it or also fails the other, either with no vector refused under it or not listed by the registry, or no accepted vector holding one declared table as delegate facts beside one it does not. Forge executes both rules over the vectors, as it does the learning-loop rules, and composes the accepted vector's declaration beside the coded option naming the same table to show the two register the same bindings, store and writer. |
| Schedule zones | A vector §P4.103, or the zone clauses of §P4.24 and §P4.57, would refuse that does not say so, a `schedule-zone-unknown` vector naming only known zones or whose zone also stands beside no schedule, a vector refused under a zone clause whose zone also fails §P4.103, any of the three kinds with no accepted vector naming a known zone or no vector refused for an unknown one, either clause with no vector placing a zone where it fails, or the class not listed by the registry. Forge executes the rule with its own resolver, `CronExpression.tryScheduleZone`, so a vector's zone is judged as a forge host would judge it at startup. |
| Facet declaration | A §P8 value no pinned specification vector for this profile demonstrates, or a pinned vector demonstrating a value §P8 does not honour (core §11.3), or a declaration missing an axis or a note (core §11.4). The vectors are the specification's own facet-family vectors, copied to `spec/fixtures/core/` and held to the digests the specification's manifest records at the pinned commit. Whether each vector's content exhibits what it claims is checked by the specification's own suite, where the vectors live. |
| Root bases | A duplicated `appRoot.base` token, or a pinned `vocabulary-unresolved` vector whose root names a base this profile registers (it would then resolve, and falsify nothing). The specification checks base ownership only where a vocabulary registry is published, which is here. |
| Environment profile | §P9's settings, dependency, check or posture table disagreeing with `spec/environment-profile.json`; the data's profile, format or version wrong; a configuration key the host reads that the data omits, or an entry naming one it does not read, or whose form or secret differs from the registry's; a rule missing where the host refuses a value outside a token set, or stated where it does not; a token a rule refuses that the host accepts, or a value it admits that the host refuses, judged by the host's own readers (`ServerConfig.fromEnv`, and `AuthProvider.fromEnv` in an authenticated deployment); a check argument that is no flag `StartupModes` declares or selects no start-up mode; a setting whose rule names a check that is not `--validate-config` alone, or stated required, or the set of such settings differing from `ConfigKeys.judgedByPosture`; the signer guard answering a host otherwise than §P9.2's rule states, or the fact tier not registering it exactly once; a condition (`requiredWhen`) the host does not refuse on, or a requirement on another setting's value the host enforces (found by setting each token of each ruled setting alone, through those readers and the `oidc-config-completeness` validator) that the data does not state; the shared lock's backend a shipped configuration profile selects without a `cache` demand under that value carried by the lock and what the profile requires, or a demand condition no shipped profile selects; §P9.5's table and the data's `namedBy` settings apart, or a registry member naming a setting (`keyEnv`, or a name ending in `Setting`) the data omits; a start refusal §P9.4 does not state or a check names; a setting stated by posture; or a selector of no §P9.1 form, or one the `environment-every-demand` vector does not select or the `environment-no-demand` vector does. |
| Composable surface | See below. |

### The surface check

The registry's tokens are wire spellings (`blobStorage`), not forge names (`IBlobStorage`), so
`spec/surface-binding.json` records what each registered token reduces to in forge. The check then holds both
directions:

- **Registry to forge.** Every registered base and layer resolves to the forge type or builder the binding names.
  Every registered slot names a forge companion interface: a public interface of `ToolUp.Platform.Core` or the server
  tier, or one the check admits by its assembly and its own name. One is admitted, `IArtefactSigner` in
  `ToolUp.ArtefactSigning`, which a signer is registered as and no field of `ServerApp` holds; another interface of
  that assembly bound to a slot fails the check. Every registered setting names a `ServerConfig` field, or a
  builder where forge has no field. Every value a setting registers under the `enum` grammar is a case of that
  field's union.
- **forge to registry.** Every slot `ComposableSurface.slots ()` reflects, every setting
  `ComposableSurface.configKnobs ()` reflects, and every case of a registered setting's field is either registered or
  named in the binding as deliberately unregistered, with its reason.

**Declared content.** Each `mode` the registry registers (`inline`, `serve`) is bound to what it reduces to: `inline`
to `PublicRenderingOptions.withLayout`, whose layout writes the element into its head, and `serve` to the
`ServerConfig.PublicPath` and `StaticPathBehaviour` fields that govern the static-files stage. The binding's serve
prefix must be the registry's, and the route by which a content security policy admits an inline element
(`ServerApp.withCspSourceMode`) must resolve.

**Browser history.** Each token of `clientShell.browserHistory` is bound to a case of the union behind
`ClientConfig.Shell.BrowserHistory`, and the binding names the case an absent member means. Every case of that union must be
one of the two, so a new mode fails the check until the profile registers it.

**The Administration area.** Each token of `clientShell.adminArea` is bound to a case of the union behind
`ClientConfig.Chrome.AdminArea`, and the binding names the case an absent member means. Every case of that union must be
one of the two, so a new mode fails the check until the profile registers it.

**The tolerance triggers.** `groundedNarrative.triggers` is bound to the builder it reduces to, and the builder must
resolve.

**A narrative's template.** `groundedNarrative.template` is bound to the builder its re-wordings reduce to,
`GroundedNarrativeDefinition.reword`, which must resolve.

**A narrative's knowledge.** `groundedNarrative.knowledgeReads` is bound to the builder it reduces to,
`AICompose.withKnowledgeReads`, which must resolve.

**A narrative's reference kinds.** `groundedNarrative.referenceKinds` is bound to
`GroundedNarrativeDefinition.withReferenceKinds`, `GroundedNarrativeDefinition.withCitableReferenceKinds`,
`GroundedNarrativeDefinition.ReferenceKinds`, `GroundedNarrativeDefinition.defaultReferenceKinds` (whose runtime set
must equal `defaultTokens`), every token of `groundedNarrative.referenceKinds` to its forge constant (verified to hold
that exact string), and `GroundingOffenceReason.UndeclaredReferenceKind`, each of which must resolve.

**A narrative's pages.** `groundedNarrative.pages` is bound to `DeclaredPage.Narrative`, which must resolve. Each token of
`groundedNarrative.pages.form` is bound either as the form that selects by no capture (`latest`, a `ServedNarrative`
whose `Capture` is absent) or to a case of `NarrativeCapture` (`dated` to `ByAddress`, `permalink` to `ById`), and every
case of that union must be a form's, so a new way of selecting a narrative fails the check until the profile registers
it. The check reduces the accepted vectors' narratives to the capture each page selects by, through that binding, and
holds a narrative in the single-page form to the capture its `page` and `pageCapture` gave before the set.

**A stored page.** Every member the registry gives `storedPage` is bound: `pageId` to `PageDocumentRoute.path` and `seed`
to `IPageDocumentStore.Seed`, each of which must resolve, and `signingKeySetting` to no forge member, with the reason
stated. The three compose steps and the two routes the kind reduces to must resolve too.

**A schedule's zone.** `standingSubscription.timeZone` is bound to `StandingReportSubscription.TimeZone` and
`dataDelivery.timeZone` to the `timeZone` of `DataSourceDelivery.ScheduledPull`, each of which must resolve. A narrative's
zone is bound to nothing: forge realises no narrative cadence.

**A subscription's audience.** `standingSubscription.audience` is bound to `StandingReportSubscription.Audience` and
`standingSubscription.operationalRecipients` and `standingSubscription.operationalRecipientsSetting` to
`SubscriptionAudience.OperationalRecipientUserIds`, and `standingSubscription.page` to `ReportProducer.withPermalink`,
each of which must resolve.

**The answer gate.** Each token of `answerGate.mode` is bound to a case of `AnswerGateMode`, and the binding names the
case a composition with no gate means, which must be the case `off` is bound to. Every case of that union must be one of
the two, so a new mode fails the check until the profile registers it. The compose step,
`AICompose.withNumericFidelityGate`, must resolve, be one §P3.22 names, and take that union as its first argument.

**A unit opened from anywhere.** The assistant-control node's `navigation` is bound to the seams its reduction fills:
each must resolve, be one §P3.17 names, and be given the active module under the parameter the binding names
(`IClientToolAuthorizer.Authorize`'s `activeModule`). The client's direct-path resolver is named there and in §P3.17 and
not resolved, because the check runs on the server and does not load the client's assembly.

**A narrative learning loop.** Each member the registry gives `narrativeLearning` is bound to a field of
`NarrativeLearningPolicy`, and every field of that record is a member's or named unregistered with its reason, so a field
forge adds fails the check until the profile registers it or says why not. What an absent member means, as the registry
states it, must be the value `NarrativeLearningPolicy.defaults` holds, and the window's bound the runs those defaults keep.
The compose step, `NarrativeOffenceLearning.compose`, must resolve, be one §P3.24 names, and take the policy first.

**Delegate facts.** `delegateFacts.tables` is bound to `FactsComposeOptions.DelegateFacts`, which must resolve and hold
the list of table ids the member's elements name. The compose step, `FactsCompose.withOptions`, must resolve, be one
§P3.25 names, and take the facts options first.

**A declassification routine.** Each member the registry gives `declassificationRoutine` is bound to a field of
`DeclassificationRoutine`, and every field of that record is a member's, so a field forge adds fails the check until the
profile registers it. Each operation token is bound to the member of forge's code that holds its operation id, and the
binding states the id: the check fails when a registered token is bound to nothing, when the member does not exist, or
when it holds an id other than the one stated. `forecast` is bound to `NarrativeForecasts.FactOperationId`. A fixed
operation id forge holds that the profile does not register, `PipelineTool.OperationId`, is named in the binding with its
reason and held to the same check. The builders, `DisclosureTaintConfig.ofLists` and `DisclosureTaintConfig.routineClears`,
must resolve.

**A routine's budget.** The `budget` member is bound to `FactsComposeOptions.DeclassificationBudgets`, and each member of
its shape to a field of `DeclassificationBudget`; every field of that record is a member's, the routine's
(`OperationId`) or named in the binding with the reason the profile does not let a composition set it (`NoiseMechanism`,
`ReservationTtl`). `countedCrossings` names the `DeclassificationCharge` case it builds, `CountedCrossings`, which must
hold one count, and every other case (`ChargedEpsilon`) is named with its reason. Each `epoch` token is bound to a case
of `BudgetEpoch` and each `withholdCharge` token to a case of `WithholdCharge`: the check fails on a registered token the
binding does not bind, on a token bound to no case, and on a case no token is bound to. The builders,
`DeclassificationBudget.countedCrossings`, `withEpoch`, `withWithholdCharge` and `DeclassificationBudgetConfig.create`,
must resolve.

**Modelled facts.** Each `backend` token is bound to the builder that composes its store, which must resolve and return
the application, and the binding's tokens are the registry's; the absent backend must be a registered token.
`assistantTools` is bound to `FactsCompose.withModelledFactTools` and the compose step to
`FactsCompose.withModelledFactStore`, each of which must resolve, take the application first and, for the step, be one
§P3.27 names.

**A signed start.** Every member the registry gives `signedStart` is bound. `profile` is bound to the cases of
`CompositionProfile` and `lowestLevel` to the cases of `VerificationLevel`, each with the case its absence means, which
must be the case its registered default is bound to; every case of each union must be a token's or that one, so a new
case fails the check until the profile registers it. `trustedKeys` is bound to `PublicKeyAnchor.fingerprint`, which must
answer a string for one key, and `PublicKeyArtefactVerifier.create`, which must build an `IArtefactVerifier` from a list
of those keys: a supplied key is admitted by its fingerprint, and the sealer verifies under the admitted keys only. The
binding names the policy
every declared start runs under, `BootVerificationPolicy.RefuseOnDrift`, which must be a case of that union; the
question a run with no record asks, `BootVerificationPreflight.mayStartUnsealed`, which must resolve and name a setting
the registry declares; and the compose step, `BootVerificationPreflight.runWithRetirement`, which must resolve, be one
§P3.28 names, and take `BootVerificationOptions` first.

**A knowledge collection.** Every member the registry gives `knowledgeCollection` is bound to a member of
`KnowledgeCollection`, a case of `KnowledgeCollectionAudience`, or, for `citedTo`, `AICompose.withCitedTo`, each of
which must resolve, and so must the compose step
(`AICompose.withCollections`) and the retrieval seam its audiences are applied through (`IRetrievalAdmission.Admit`,
`RetrievalAdmission.admitting`).

**A self-hosted model.** Every member the registry gives `selfHostedModel` is bound: `address`, `addressSetting`, `model`
and `keySecret` to the fields of `SelfHostedSettings` they set, and `weights` named unbound with its reason, since no
option takes it. Each `abilities` token is bound to a boolean field of `SelfHostedAbilities`, every field must be a
token's, and the absent list is bound to `SelfHostedAbilities.none`, so an ability the provider adds fails the check
until the profile registers it. The settings are held to `SelfHostedSettings.validate`, which the check runs over every
vector's declaration, and every case of `SelfHostedSettingError` is mapped to the class that refuses it. The compose
steps (`SelfHostedProvider.create`, `SelfHostedProvider.descriptor`, `DefaultAIProviderFactory.singleProvider`,
`SelfHostedProviderHealth.create`) must resolve and be ones §P3.29 names.

So a forge change that adds a companion slot, a composition-mode setting or a mode value fails the check until the
same change either registers it in the profile (a profile version event, §P7) or says in the binding why the profile
does not. Bases and layers are checked in the first direction only: forge's composable surface enumerates slots and
settings, and has no enumeration of composition roots to check against.

A last case plants a mismatch for each check and asserts it is reported, so none of them can pass by reading nothing.

## Conformance is a test-time property

No `ToolUp.*` package references the specification, the profile or its fixtures, and nothing in `spec/` is packed or
loaded at run time. forge composes and runs exactly as it would with no Fuaran component present. The profile is what
forge **claims** about its surface, and the check is how a forge build proves the claim before it ships.

## Running it

```powershell
dotnet build src/ToolUp.Platform.Tests/ToolUp.Platform.Tests.fsproj
dotnet src/ToolUp.Platform.Tests/bin/Debug/net10.0/ToolUp.Platform.Tests.dll --filter-test-list "Composition profile"
```
