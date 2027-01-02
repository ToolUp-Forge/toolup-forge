# forge composition profile

This folder publishes **forge's composition profile**, `server-app-host` 8.28: the vocabulary a composition carries when
forge is the evaluator it reduces to. It is a profile of the
[App-composition wire specification](https://github.com/Fuaran-Build/fuaran-app-composition-specification), format
version 1, which registers it in its §8.5 and names this folder as its home. forge is the evaluator Fuaran app
compositions reduce to; the specification defines the neutral document, and this profile says what its slots mean
for forge.

| File | What it is |
|---|---|
| [`composition-profile.md`](composition-profile.md) | The profile: token vocabularies (§P2), profile-only node kinds (§P3), composition rules (§P4), conformance (§P6), forward coupling (§P7), the facet declaration (§P8) and the environment profile (§P9). Normative. |
| [`registry.json`](registry.json) | The same profile as data, for §P2, §P3 and §P8: every member's type and presence in the closed grammar of §P3.0, so a tool checks a composition's members without reading prose. Normative, and held to the document by the gate. |
| [`environment-profile.json`](environment-profile.json) | The environment profile of §P9 as data, in the environment-contract format the specification publishes: every setting the host reads, with its rule and whether it is a secret, the dependency each selection demands, and the checks the host answers. Normative, and held to the document, to forge's configuration keys and to the host's start-up flags by the gate. |
| [`fixtures/manifest.json`](fixtures/manifest.json) | The enumeration of the profile's vectors with their digests, the facet declaration, and the pin of the specification's own facet-family vectors for this profile. |
| [`fixtures/profile-server-app-host/`](fixtures/profile-server-app-host) | The profile's vectors: its tokens, its profile-only kinds and its rules, each a whole composition. Synthetic: none is a captured application. A vector that declares content carries the files it declares under `declared-content/`, named by its manifest entry's `contentRoot` (§P6), and one whose narrative names a template states the template bodies its units publish in the entry's `templates` (§P6). |
| [`fixtures/core/`](fixtures/core) | Copies of the specification's vectors this profile is certified against, pinned by commit and digest. The specification remains their home. |
| [`surface-binding.json`](surface-binding.json) | forge's binding of each registered token to the type, field or builder it reduces to, and the parts of forge's composable surface the profile deliberately does not register. Not part of the wire format. |

## How it is checked

The profile's gate is `CompositionProfileSurfaceTests` in the Platform test pack, which `verify.ps1` runs. It fails
when the document and the registry disagree, when a fixture does not match its recorded digest, when §P8 declares a
facet value no pinned specification vector demonstrates (or a pinned vector demonstrates one it does not declare),
when a vector's settings contradict the registered grammars, when a member's type or presence is outside §P3.0's
grammar or an accepted vector's members are outside it, when the registry and forge's reflected composable
surface disagree, and when the environment profile's data disagrees with §P9, with forge's configuration keys or with
the flags the host declares. A forge change that moves that surface therefore changes this folder in the same commit. The
conformance statement is [`docs/platform/composition-profile.md`](../docs/platform/composition-profile.md).

## Versioning

The profile version moves independently of forge's package versions and of the specification's format version: it
moves when the vocabulary moves (§P1). Pin a profile version, not a forge commit. 7.0 is the version at which the
profile moved here; nothing normative changed with the move. 7.1 added declared content on pages and layouts.
7.2 added browser history on the client shell. 7.3 added tolerance triggers on a grounded narrative. 7.4 lets a
subscription principal name its user from a deployment setting. 7.5 lets a unit declare a dataset model over its fact
tables, and views over it. 7.6 lets a client shell declare the Administration area. 7.7 lets a standing
subscription's email carry a digest of its narrative, every figure in it checked at the `email` surface. 7.8 lets a
composition declare a stored page: a page the application seeds once, serves folded per reader and signs. 7.9 lets a
composition declare its knowledge collections: what its knowledge base answers from, and who may retrieve from each.
7.10 lets a grounded narrative name a template its unit publishes, re-wording it rather than restating it. 7.11 lets a
grounded narrative read declared knowledge collections and cite a passage to say why a figure moved, never as a figure.
7.12 has a host refuse a start that leaves a stored page's signing-key setting unset or blank.
7.13 lets a grounded narrative serve one page per address, by a route capture, and gives a layout its page's id.
7.14 states that a host offers each stored page's seed once at start, and keeps a stored seed that differs.
7.15 lets a composition turn on the answer gate, which checks each figure its assistant states against the facts the
turn read, in one of the modes `off`, `annotate` and `strict`.
7.16 lets a subscription's schedule, a pull's cadence and a narrative's cadence each name the IANA time zone whose
wall clock it is read on, and refuses a zone the time-zone database does not name.
7.17 lets a subscription be addressed to an audience, a reader role a publication names, whose members a host reads
from its directory at each send, and to operational recipients told of a failed run in its place.
7.18 lets a composition declare the forecasts its reports and its assistant may state, each fitted from a series of
facts, and the calendar features a fitted forecast reads, from a reference dataset the composition declares.
7.19 lets an assistant open a listed unit's pages from anywhere in the client, and lets a composition turn on the loop
that learns from the claims its narratives' publication check refuses and proposes wording changes for approval.
8.0 states every member's type and presence in a closed grammar and names every object a member holds as a shape; a
composition valid at 7.19 is valid at 8.0, and a reader of the registry reads the new form (§P1).
8.1 states that a forecast sums an additive metric published at a finer grain into each declared period, complete
periods only, where its series holds no fact at its own grain.
8.2 lets a tolerance trigger ask about a derived figure: a metric summed to a level of its table's hierarchy, or the
ratio of two metrics, cell by cell or each summed to a level.
8.3 lets a grounded narrative cite a passage of a document its users uploaded, pinned by the content hash its upload
recorded: a narrative may read an `uploads` collection.
8.4 lets a composition hold a declared fact table as delegate facts: rows the host keeps, with one fact-tier record per
column pointing at them, and only the rows a read returns minted as facts.
8.5 lets a composition declare a declassification routine: an operation, from a closed vocabulary whose one token is
`forecast`, whose output a host may disclose although its inputs are restricted under a taint-propagating policy, for
the parties and the versions the routine names.
8.6 lets a declassification routine declare its budget: the crossings each contributing party may make through it in
an epoch, the epoch the count refills on, and whether a denied disclosure is charged. A routine with no budget is not
counted, as before.
8.7 lets a composition keep published model outputs in a store of their own, never the fact tier's, and give its
assistant tools that read them with their provenance, run mode and uncertainty. A composition with no such node keeps
no modelled store, as before.
8.8 publishes the environment profile (§P9): what a deployment of a host must be given and how the host is asked
whether it has it. No composition changes.
8.9 adds the key a host signs its grounding certificates with to the environment profile, judged by the
`validate-config` check: unset is admitted in a local loopback run only. No composition changes.
8.10 lets a subscription addressed to an audience name its operational recipients by a setting
(`operationalRecipientsSetting`), the alternative to listing them. Every 8.9 composition is unchanged.
8.11 restates the environment profile in format 0.2 of the environment contract: carrying settings, conditional
requiredness, the shared cache, two new slot demands, the settings a composition names, where each JSON document starts,
and the start refusal, as data. No composition changes.
8.12 lets one grounded narrative run be served on several pages (`pages`), each in its own form: its latest narrative,
the narrative published under an address, and one narrative by its stored id. Every 8.11 composition is unchanged.
8.13 lets a standing subscription name the page its report is read at (`page`): its narrative's latest page, or its
permalink page, linked by the stored id of the narrative each delivery announces. Every 8.12 composition is unchanged.
8.14 has the host's checks report what it does with a setting's value: `validate-config` reports a setting outside its
rule as an error, `print-config` marks it and names the default that replaces a token the host does not recognise, and
a refused start ends with code 78 on every operating system. No composition changes.
8.15 has a JSON check print its document and nothing else at every log level, the start-up logging on the error
stream, and adds the `health` check, which asks a running host whether it is ready. No composition changes.
8.16 lets a composition select the signer of its grounding certificates (`artefactSigner`), over a fact tier and once.
It carries no key: a local run signs with a development key and any other names its key in a setting, or does not
start. Every 8.15 composition is unchanged.
8.17 lets a composition declare a signed start (`signedStart`): its host refuses to start unless what runs is what was
sealed, under a profile, at a lowest level, trusting one or two keys named by fingerprint. The deploy record, binding
and keys are the deployment's, never the composition's. `TOOLUP_ACCEPT_UNSEALED_START` lets a local loopback run start
with no record, and refuses any other start. Every 8.16 composition is unchanged.
8.18 lets an `authenticated` knowledge collection name the publication readers who may see it cited (`citedTo`), each
a reader role with the publishing scope it is read for. A narrative citing it may serve a `publication` page only when
every reader of the page is named for the page's scope, and naming a reader admits it to no retrieval. Every 8.17
composition is unchanged.
8.19 lets a host start with an email sink its deployment has not set up: with none of the sink's settings set it
starts, says mail is not configured, reports the sink degraded and refuses every email by naming the settings; a partly
set sink is still refused at start, by name. The environment profile's data changes four settings' `whenUnset` and
nothing else. Every 8.18 composition is unchanged.
8.20 lets a narrative's latest page list the run's recent narratives (`recent` on a `latest` entry of `pages`), at most
a bound from 1 to 50, newest first, each leading to its dated page or, failing one, its permalink page. The list is read
through the gates that decide the narrative the page serves, at the bound's cost, and lists nothing a reader may not
see. Every 8.19 composition is unchanged.
8.21 lets a deployment sign the PostgreSQL fact stores in with a credential its host renews, with no password anywhere:
`TOOLUP_FACT_STORE_SIGN_IN` selects `connection-string`, the default, or `renewed-credential`, and carries the relational
store's demand. No composition changes.
8.22 lets a deployment run the PostgreSQL fact stores with a database role that holds no schema rights:
`TOOLUP_FACT_STORE_SCHEMA` selects `auto-migrate`, the default, or `verify-only`, under which neither store changes the
schema, and carries the relational store's demand beside the sign-in. No composition changes.
8.23 lets a composition declare a model its deployment hosts itself (`selfHostedModel`, on an `aiProvider` selection):
the server's address or the setting that carries it, the model's name, the SHA-256 digest of its weights, and the
secret its key is held under, named and never valued. Such a composition demands no inference service, composes no
other model provider and carries no funding; its host calls the declared address only and refuses an answer from
another model. Every 8.22 composition is unchanged.
8.24 lets a deployment turn on live composition hot-swap with `TOOLUP_COMPOSITION_HOT_SWAP`, off by default. No
composition changes.
8.25 registers `ToolUp.KnowledgeStores.Postgres` in the composition and environment profile: the `knowledgeStore`
companion slot (`IKnowledgeCatalogStore`), the `KnowledgeStoreBackend` knob (`Blob` or `Postgres`), the
`TOOLUP_KNOWLEDGE_STORE_SCHEMA` and `TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE` settings, the PostgreSQL + `pgvector`
`relationalStore` demand selected by `knob:KnowledgeStoreBackend=Postgres`, and the Redis-free multi-replica rule
stating that `ToolUp.KnowledgeStores.Postgres` satisfies `ReplicaCount > 1` RAG and knowledge-base startup validators
on PostgreSQL alone with zero Redis dependency. Every 8.24 composition is unchanged.
8.26 lets a deployment address the SMTP sink's recipients in Bcc with `TOOLUP_SMTP_RECIPIENTS`, `to` by default, so no
recipient of a send reads another's address. No composition changes.
8.27 lets a `modelledFacts` node declare which run modes each surface admits as verified figures (`narrativeRunModes`,
`approvedOnly` by default, and `assistantRunModes`, `includingPreviews` by default): `promoted` and `frozen` are
approved outputs, `extendedPreview` and `refitPreview` are previews, an unapproved preview cited in a published
narrative is refused by name, and a verified preview figure in chat carries its run mode on the verdict and shows it on
the surface. Every 8.26 composition is valid at 8.27 under those defaults.
8.28 lets a `groundedNarrative` declare which reference kinds it may cite (`referenceKinds`, over the closed
vocabulary `fact`, `calc`, `fcst`, `view`, `knowledge` and `mfact`), reducing to
`GroundedNarrativeDefinition.withReferenceKinds`: omitting it leaves `GroundedNarrativeDefinition.defaultReferenceKinds`
in force (excluding `mfact`), a present `referenceKinds` list must be non-empty, distinct and include `fact`, naming
`mfact` without a `modelledFacts` node is refused under `narrative-modelled-facts-absent`, an unknown kind is refused
under `token-unregistered`, and an empty list, a repeated kind, or a list omitting `fact` is refused under
`narrative-malformed`. Every 8.27 composition keeps its bytes and its verdict at 8.28.

## Licence

Apache-2.0, as the rest of this repository — see [`LICENSE`](../LICENSE) and [`NOTICE.md`](../NOTICE.md). The files under
`fixtures/core/` are copies of Apache-2.0 vectors from the specification named above.
