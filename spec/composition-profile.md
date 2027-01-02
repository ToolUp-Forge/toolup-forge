# forge composition profile — `server-app-host`

**Profile version 8.28.** forge's evaluator profile of the **App-composition wire specification, format version 1**
(<https://github.com/Fuaran-Build/fuaran-app-composition-specification>, cited throughout as *core*). Sections §P1–§P9 are **normative** within this profile. §P0 and Appendix P-A
are not.

Registered under core §8.5, which names this repository as the profile's home. This document states the token
vocabularies, the profile-only node kinds and the composition rules for the evaluator whose surface it registers; it
changes nothing about the document, the canonical encoding or the core refusals (§P0.1).

## §P0. The profile's subject *(non-normative)*

`server-app-host` is the profile of **forge** — the ToolUp Platform SDK in this repository — as an evaluator that
reduces a composition to a **server-hosted application**: a base host process, capability layers applied over it,
named substrate seams bound to implementations, registered data types, referenced modules, and — optionally — a
bundled client served by a development-time toolchain during authoring. forge is the evaluator Fuaran app compositions
reduce to, and this document is the vocabulary such a composition carries when forge is its evaluator.

It is published and versioned by forge's owner, ToolUp Analytics Ltd, beside the surface it describes: a forge
release that changes its composable surface changes this profile in the same change, and the surface check (§P7)
fails a release in which the two disagree. Every token is registered **as found** on that surface rather than renamed,
because those tokens are wire bytes and renaming a shipped token is a breaking change with nothing to show for it.

The profile's identifier stays `server-app-host`. Gate records, placement claims and pinned references written
against 6.x read the same name at 7.0, and core §8.5 registers the profile under it. Another evaluator of the same
shape may implement this profile; one of a different shape registers a profile of its own.

### §P0.1 What this profile owes the core

Core §2.3 binds every evaluator profile, and this one states its obligations rather than leaving them implied. This
profile:

- changes **no encoding**: core §4's canonical encoding is the core's alone;
- **removes and re-shapes no core member** of any core node kind (core §5), and adds its own node kinds only as
  profile-only kinds (§P3, core §8.3);
- **weakens no refusal** core §9 marks `core`, and adds its own classes only as profile classes (§P4, core §9.2);
- registers **no vocabulary for an opaque slot** — `companionSelection.impl` (core §5.3, §5.4) stays opaque — and
  constrains the `value` of no `configKnob` whose `key` it does not register (§P2.5, core §5.8).

Each shape this profile fills in is the core's, cited by its section: the root (core §5.1), the host configuration
(core §5.2), seam bindings (core §5.3), referenced units (core §5.4), settings (core §5.8), versioned citations
(core §6), extension (core §7), token vocabularies, profile-only kinds and composition rules (core §8.2–§8.4), refusals
(core §9), versioning (core §10) and runtime facets (core §11, §12).

## §P1. Version and scope

| | |
|---|---|
| Profile identifier | `server-app-host` |
| Profile version | 8.28 |
| Profile kind | vocabulary (core §8.6) |
| Core | App-composition wire specification, format version 1 — <https://github.com/Fuaran-Build/fuaran-app-composition-specification> |
| Core version | 1 |
| Registry, as data | [`registry.json`](registry.json) |
| Environment profile, as data | [`environment-profile.json`](environment-profile.json) (§P9) |
| Vectors | [`fixtures/manifest.json`](fixtures/manifest.json) and the `fixtures/profile-server-app-host/` family it lists |
| Conformance families | Every `core`-scope family of the core's corpus, plus `profile-server-app-host` |
| Facet families (§11.2) | `kill-and-replay`, `partition-and-fold`, `attestation-quote`, `incremental-recompute` |

**The registry file is normative and is the machine-readable form of §P2–§P3 and §P8.** Where this prose and
the registry disagree, that is a defect in this document and neither is authoritative over the other
until it is fixed — the two are one artefact maintained in two renderings, and the gate compares them
(§P7).

The profile version moves independently of the core format version (core §10.3). It moves when this
vocabulary moves, which is far more often than the format does — precisely, when §P2–§P4 or a
refusal class changes, or a normative section is introduced (core §10.3's test). It does **not** move
when §P8's facet declaration widens: honouring a new axis or value changes what an implementation of
this profile MAY claim and nothing it MUST do. That is why 1.0 → 1.1 accompanied §P8's introduction
and the `concurrent-authorship-unsupported` refusal class, and why the `locality` and `recompute`
axes were honoured at 1.1 without moving it. 1.1 → 1.2 registered the **fact tier**: the `FactStore`
setting family (§P2.5), the grain vocabulary of a declared fact table (§P2.6), and the two rules that
say where a declared table is written (§P4.7, §P4.8) — additive throughout, because every composition
valid at 1.1 declares no fact table and sets no `FactStore` value outside the one it already could not.
1.2 → 1.3 registered the **knowledge-base layer**: the `knowledgeBase` token (§P2.2) and the rule that
says what it composes onto (§P4.9) — additive, because every composition valid at 1.2 carries no
`knowledgeBase` layer and so meets the new rule vacuously. 1.3 → 1.4 registered **published pages**:
the `publicRendering` layer token (§P2.2), the page-audience vocabulary (§P2.7), the `pageRef` node
kind (§P3.3) and its place in the containment table (§P4.1), and the three rules that say where a page
and the layer may stand (§P4.10–§P4.12) — additive, because every composition valid at 1.3 carries no
`publicRendering` layer and no `pageRef`, and so meets every new rule vacuously. 1.4 → 1.5 registered
the **fact store's backend**: the `FactStoreBackend` setting family (§P2.5) and the rule that says
where a non-default backend may stand (§P4.13) — additive, because every composition valid at 1.4 sets
no `FactStoreBackend` value, and so meets the new rule vacuously.

**1.5 → 2.0 is a BREAKING move, and the major number says so.** It registered the **fact tier's
definitions**: the closed vocabularies a fact table's `definition` and a unit's `metricDefinitions`
range over (§P2.8), and the rules that make a declared table one a host can declare and write
(§P4.14–§P4.20). §P4.15–§P4.20 constrain only the new core members, so a 1.x composition meets them
vacuously. **§P4.14 does not**: it requires every declared fact table to carry its `definition`, so a
1.x composition declaring a table by its references alone — the only way 1.2 to 1.5 could declare one —
is refused at 2.0 until it states the definition. The break is deliberate: a table named only by its
references cannot be declared to a host without the evaluator inventing its subject level, value
shapes, grain, cadence, history mode, disclosure and requirement, and an invented definition is a worse
outcome than a refusal. A 1.x document is still a well-formed **core** document — the core format did
not move (core §10.3), and every member added at 2.0 is an OPTIONAL core member a 1.x reader ignores
(core §9.3) — so what changes for its author is this profile's verdict, not whether the document
reads. A 1.x composition migrates by adding a `definition` to each declared table and registering the
metrics and subject hierarchies the definitions name (`metricDefinitions`, `subjectDefinitions`).

**2.0 → 2.1 registered grounded narratives, additively.** A grounded narrative is a model-written
report the host publishes only when every number in it is a reference to a recorded fact. 2.1 registers
the `groundedNarrative` node kind (§P3.4), the closed vocabulary of the surface a narrative is checked at
(§P2.9), its place in the containment table (§P4.1), and the four rules that say what it composes over
and what it may name (§P4.21–§P4.24). Every composition valid at 2.0 carries no `groundedNarrative`, and
so meets every new rule vacuously.

**2.1 → 2.2 registered who pays for model inference, additively.** A composition that binds the
`aiProvider` seam can now say whether the host pays for its model calls, each caller supplies their
own key, or both. 2.2 registers the `aiFunding` node kind (§P3.5), the closed vocabulary of its
policy (§P2.10), its place in the containment table — the one child an `aiProvider`
`companionSelection` may hold (§P4.1) — and the three rules that say what a funding composes over and
what it must name (§P4.25–§P4.27). Every composition valid at 2.1 carries no `aiFunding`, and so meets
every new rule vacuously.

**2.2 → 2.3 registered what a page says about itself, additively.** A `pageRef` may now carry its
title, the layout it is framed by and the type of each `{name}` capture in its route, and a `layoutRef`
may carry a typed-tree view. 2.3 registers the closed vocabulary of capture types (§P2.11), the four
OPTIONAL members (§P3.2, §P3.3), what a capture type and route precedence oblige an evaluator to do
when serving (§P3.3), and the three rules that say what those members may name (§P4.28–§P4.30). Every
composition valid at 2.2 carries none of the new members, and so meets every new rule vacuously.

**2.3 → 2.4 registered a publication audience, additively.** A page may now be published to named
readers who are not the application's users: 2.4 registers the `publication` audience token (§P2.7), its
two argument members `readers` and `publishingScope` (§P3.3), what serving such a page obliges (§P3.3),
and the rule that says what the two members may hold (§P4.31). Every composition valid at 2.3 carries no
`publication` audience, and so meets the new rule vacuously.

**2.4 → 3.0 is a BREAKING move, and the major number says so.** It registers **reference data**: the
`referenceData` node kind (§P3.6) — a dataset the composition declares by its source, the content hash of
its bytes and its typed columns, which a host verifies before it serves — the closed vocabulary of a
column's type (§P2.12), its place in the containment table (§P4.1), the rule that a declaration is one a
host can load (§P4.32), and the rule that a subject definition's `calendar` names a declared
`referenceData` node (§P4.33). §P4.32 constrains only the new kind, so a 2.x composition meets it
vacuously. **§P4.33 does not**: at 2.x a subject definition's `calendar` (core §5.4) was a tag nothing
had to declare, so a 2.x composition tagging a hierarchy with a calendar is refused at 3.0 until it
declares the dataset the tag names. The break is deliberate: a period counted in a calendar nobody
declared cannot be traced to anything, and a fact whose period labels trace to nothing is a weaker record
than a refusal. A 2.x document is still a well-formed **core** document — the core format did not move,
`referenceData` is a profile-only kind (§P3) and a subject definition's members are unchanged — so what
changes for its author is this profile's verdict, not whether the document reads. A 2.x composition
migrates by adding one `referenceData` node per distinct calendar its subject definitions name, with that
calendar as the node's `id`; a subject definition that names no calendar is untouched.

**3.0 → 3.1 registered what a unit owns and whether a model may reach it, additively.** A `moduleRef`
may now declare the entities its unit owns, each with a disclosure class and its classified fields, and
its exposure to the host's cross-unit AI surface (core §5.4's OPTIONAL `entities` and `aiExposure`).
3.1 registers the closed vocabularies a classified field's `level` and a unit's `aiExposure` range over
(§P2.13, §P2.14; an owned entity's disclosure `class` ranges over §P2.8.3), what an undeclared exposure
means and what serving obliges (§P3.7), the rule that a declaration is well formed and an entity has one
owning unit (§P4.34), and the rule that a unit owning an entity no model may see declares no exposure
that carries it to a model (§P4.35). Every composition valid at 3.0 carries neither member, and so meets
both rules vacuously. A route from a page, a store or a model-facing tool to one named entity is not
registered at 3.1; at 3.1 the unit is the granularity of the AI route, as it is for the host this
profile reduces to.

**3.1 → 3.2 registered how a data source's data arrives, additively.** It registers the `dataDelivery`
node kind (§P3.8) — a declaration that a `connectorRef`'s data is delivered by `upload` through a named
unit's own route — the closed vocabulary of its `mode` (§P2.15), its place in the containment table
(§P4.1), and four rules: what a delivery names is declared (§P4.36), a source is delivered one way
(§P4.37), an upload has a blob store to land in (§P4.38), and an upload arrives through a connector that
reads files (§P4.39). Each rule constrains only the new kind, and no rule requires a delivery, so every
composition valid at 3.1 meets all four vacuously and every `connectorRef` keeps its verdict. A scheduled
pull and a watched location are not registered: neither has a host composition to reduce to at this
version, and a mode a host cannot honour would be a declaration that reads as served and is not.

**3.2 → 3.3 registered the surfaces a restricted fact may reach, additively.** A `moduleRef` may now
declare the disclosure policies its unit owns (core §5.4's OPTIONAL `disclosurePolicies`): each names the
policy reference a `restricted` disclosure carries, a mode, and the egress surfaces at which a fact
classified under it may be disclosed. 3.3 registers the closed vocabularies a policy's `mode` and its
`permitSurfaces` range over (§P2.16, §P2.17), what a declared and an undeclared policy oblige (§P3.9), the
rule that a declaration is well formed and each policy reference is declared once in a composition
(§P4.40), and the rule that a grounded narrative does not publish at a surface every policy over a metric
it cites denies (§P4.41). A policy reference no unit declares is **not** refused: it keeps the
conservative reading, denied at every surface, so every composition valid at 3.2 — one restricting a
fact under a policy it never declares included — meets both rules. The surfaces are the host's egress
doors and nothing wider; "never on a public page" is expressed by not permitting `narrativePublication`,
which covers publication to a page, because no separate public-page door exists.

**3.3 → 3.4 registered the entities a surface reads, additively.** A page, a layout, a grounded narrative
and a model-readable store (a `vectorStore` or `embeddingProvider` selection) may now declare the owned
entities they read, each as a typed edge naming a unit and an entity it owns. 3.4 registers the
`entityReads` node kind (§P3.10), its place in the containment table — the one child each of those
surfaces may hold (§P4.1) — and three rules: a declaration is well formed (§P4.42), an edge names a
declared entity (§P4.43), and no surface reads an entity whose disclosure class is not `surfaceable`
(§P4.44). Each rule constrains only the new kind, and no rule requires an edge, so every composition valid
at 3.3 meets all three vacuously. The edges are the composition's own: a host enforces none of them at
this version, because none of the surfaces carries a read scope a host could hold it to, so the
composition is where an edge is checked. At 3.4 the AI route into a unit through the host's cross-unit AI
surface is still the unit's (§P4.35); an edge refines what one named surface reads, never what that
surface may reach.

**3.4 → 3.5 registered standing report subscriptions and the transactional sink, additively.** A
composition may now declare a report a model writes on a schedule and the host delivers to named
recipients out of band. 3.5 registers the `transactionalSink` seam (§P2.3) — out-of-band delivery to a
recipient (email, SMS, push, a messaging app), which is not `notificationChannel`'s publish-and-subscribe
transport — and four node kinds, each a leaf under `appRoot` (§P4.1): a `reportTemplate` (§P3.11), the
text a report is rendered into, with its typed placeholders; a `reportProducer` (§P3.12), which fills one
placeholder of a template with a grounded narrative's latest run; a `subscriptionPrincipal` (§P3.13), the
identity a subscription runs as; and a `standingSubscription` (§P3.14), which renders a producer's report
on a cron schedule and delivers it to its recipients. It registers the closed vocabularies a template's and
a subscription's `format`, a placeholder's `kind` and a column's `kind` range over (§P2.18–§P2.20), and
seven rules: a subscription's key is one a host can store under (§P4.45), what a subscription and a
producer name is declared (§P4.46), a producer fills a placeholder a narrative can fill and leaves no other
required (§P4.47), a subscription names a recipient (§P4.48), its schedule is a cron expression in the
registered grammar (§P4.49), the composition selects an email sink and a scheduler (§P4.50), and a
placeholder's members are those its kind carries (§P4.51). Each rule constrains only the new kinds and the
new seam, and no rule requires a reporting node, so every composition valid at 3.4 meets all seven
vacuously. The formats are text formats only: a declared template's body is text, and the host's default
renderers serve Markdown and HTML.

**3.5 → 3.6 registered the `pdf` report format, additively.** A template's and a subscription's `format`
may now be `pdf` (§P2.18): a template whose body is HTML written for print (page size, margins, page
breaks under print CSS), which the host fills exactly as it fills an `html` template and then prints to a
paginated PDF. The body is still text, so no member and no node kind moves. 3.6 adds one rule: a
subscription and the template it names agree on `pdf` — a `pdf` subscription names a `pdf` template and a
`pdf` template is subscribed to as `pdf` (§P4.52). No composition valid at 3.5 carries the token, so every
one meets the rule vacuously. Other binary formats (a word-processor document, a spreadsheet) stay
unregistered: their body is a vendor document's bytes, not text.

**3.6 → 3.7 registered the binary report formats `docx` and `xlsx`, additively.** A template's and a
subscription's `format` may now be `docx` (a word-processor document) or `xlsx` (a spreadsheet workbook)
(§P2.18). Their body is a vendor document's bytes, which no string holds, so `reportTemplate` gains a
second body form: a binary template carries `source` and `contentHash` — a file under the application's
root and the SHA-256 of its raw bytes, `referenceData`'s spelling (§P3.6) — in place of `body` (§P3.11).
A host verifies the file before it serves, as it verifies a reference dataset. 3.7 adds two rules — a
template's body is the form its format takes (§P4.53), and a binary body names a file a host can load
(§P4.54) — and widens one: a subscription and its template disagree only between `markdown` and `html`
(§P4.52). Every composition valid at 3.6 carries a text body in a text format, so it meets each rule as
before. A presentation (`pptx`) stays unregistered.

**3.7 → 4.0 is a BREAKING move, and the major number says so.** It registers six settings a composed
application runs on — `AuditLog`, `ShareTokenStore`, `TeamCreationPolicy`, `EventStore`,
`IncludePlatformDefaults` and `PublicBaseUrl` — and the **value grammars** a registered key is held to
(§P2.5). Until 3.7 a registered key's values were a closed list of names, which cannot state a retention
period, a boolean or an origin, so the registry now gives each registered key one grammar from a closed
set: `enum` (a list of names, which every key registered before 4.0 keeps with its values unchanged),
`retention`, `boolean` and `origin`. Registering a key closes its values, and that is the break: the six
keys were unregistered at 3.7, so any value on them was legitimate and carried no rule, and a 3.7-valid
composition carrying one of them with a value its grammar does not admit is refused at 4.0 as
`knob-value-unregistered`. **Nothing else changes for its author.** No node kind, member, token
vocabulary or other rule moved, and a composition carrying none of the six keys — or carrying them with
admissible values — is valid at 4.0 exactly as it was at 3.7. A 3.7 document is still a well-formed
**core** document: the core format did not move and a setting is still a `(key, value)` pair of strings,
so what changes is this profile's verdict, not whether the document reads. A 3.7 composition migrates by
re-spelling those six keys' values and nothing else: the conventional flag value `enabled` becomes
`EnabledAuditLog` or `EnabledShareTokenStore`, a team-creation value becomes `PlatformAdminOnly` or
`AnyAuthenticatedUser`, an event-store value becomes `InMemoryOnly` or a retention form (a named period
becomes `byAge:<n>d` with the period in days, and an unbounded one `unlimited`), a platform-defaults value
becomes `true` or `false`, and a public base URL loses any path and trailing slash. The break is
deliberate: a host that reads one of these settings has to know what its value means, and a value two
implementations read differently — `enabled` here and `yes` there, a URL with and without its trailing
slash — is a worse outcome than a refusal. Keeping `enabled` as a permanent alias was rejected, because an
alias registered to stay additive is a second spelling every later implementation inherits.

**4.0 → 5.0 is a BREAKING move, on the 4.0 rule.** It registers three more settings a composed
application runs on — `DataIngestion`, `DataSubjectRequests` and `EncryptedBlobStorage` — each under the
`enum` grammar (§P2.5.1), and it adds no grammar. The three keys were unregistered at 4.0, so any value on
them was legitimate and carried no rule, and a 4.0-valid composition carrying one of them with a value its
list does not hold is refused at 5.0 as `knob-value-unregistered`. One vector of this corpus migrates:
`profile-server-app-host/connector-host`, whose `DataIngestion` value `enabled` becomes
`EnabledDataIngestion`. **Nothing else changes for its author.** No node kind, member, token vocabulary,
grammar or other rule moved, and a composition carrying none of the three keys — or carrying them with
listed values — is valid at 5.0 exactly as it was at 4.0. A 4.0 composition migrates by re-spelling those
three keys' values and nothing else: the conventional flag value `enabled` becomes `EnabledDataIngestion`
on `DataIngestion` and `SingleKeyResolver` on `EncryptedBlobStorage`, and on `DataSubjectRequests` it
becomes the `sync:` value naming the erasure policy the author means (§P2.5). `DataSubjectRequests` is a
closed set of four spellings, so it is an `enum` rather than a grammar of its own: a grammar earns its
place where a value carries an open parameter, as a retention period does, and `sync:<policy>` ranges over
three names. `EncryptedBlobStorage` lists an explicit `NoEncryptedBlobStorage` first, because an `enum`'s
first value is its default and a composition that does not carry the key encrypts nothing. A value a later
version admits on one of the three — a request mode answered in the background, a second key arrangement —
is appended to the key's list, which is an additive move.

**5.0 → 6.0 is a BREAKING move, and the major number says so.** It adds one rule: a composition carrying a
`clientShell` declares the application's machine name, core §5.1's OPTIONAL `shortName` (§P4.55,
`short-name-required`). The member itself is the core's and is additive there — the format version did not
move, and a 5.0 reader meets it as an unknown member and ignores it (core §9.3). The rule is what breaks: a
5.0-valid composition with a `clientShell` and no `shortName` is refused at 6.0. Four vectors of this
corpus migrate by declaring one — `profile-server-app-host/client-shell`, `every-layer`,
`layered-client-app` and `connector-host` — and `reject-client-shell-unsupported-base` declares
one so that it exhibits its own class and no other. **Nothing else changes for its author.** No node kind,
token vocabulary, grammar or other rule moved, and a composition with no `clientShell` is valid at 6.0
exactly as it was at 5.0, with or without the member. A 5.0 composition migrates by adding a `shortName` to
its root and nothing else. The break is deliberate: an evaluator of this profile names the solution it
builds, the launcher that builds it and the bundled client after the application, and an application with
a client is always one somebody names; without a declared name every such evaluator invents one, from the
title (opaque copy), from the root's `id` (tree identity) or from a constant (one name for every
application), and two evaluators inventing differently is a worse outcome than a refusal. A composition
with no `clientShell` may leave the member out: what it reduces to is a host with nothing to name for a
person, and a profile that required a name nobody reads would be refusing for tidiness.

**6.0 → 6.1 states what an evaluator builds from the root's declared projects, additively.** Core §5.1 gained
the OPTIONAL `projects` member — the build units an application carries that no node produces — and 6.1 adds
one composition rule saying what an evaluator of this profile does with it: it builds each declared project
with the application, in the solution it names after the application (§P4.56). It adds no refusal class, no
token and no node kind: the member's shape, and its three refusals, are the core's. A composition that declares no
project meets the new rule vacuously and builds exactly what it built at 6.0.

**6.1 → 6.2 registers the two deliveries 3.2 deferred, additively.** §P2.15 gains `scheduledPull` and `watched`:
a source pulled on a cadence, and a source fed by whatever lands at a watched location, each run as a declared
`subscriptionPrincipal` (§P3.13), the one principal shape a composition declares for every kind of work that runs
as one. §P3.8 gains four OPTIONAL members — `principal`, `cadence`, `location` and `tables` — and its `module`
becomes OPTIONAL, since only an `upload` names a unit's route. §P4.36, §P4.38 and §P4.39 widen to the new modes,
and §P4.57–§P4.61 add five rules, each refusing at the composition what a host would otherwise refuse at startup:
a delivery carries exactly its mode's members, its principal can be resolved, a pull's cadence is a cron, a watched
location stays in the principal's scope, and a pull or a watch has a scheduler. Every 6.1 composition carries
`upload` deliveries only, each with its `module`, so it meets every rule as before.

**6.2 → 6.3 gives a grounded narrative a cadence, additively.** Until 6.3 a run was enqueued only by a change — a
fact of a metric it depends on, or a commit of a table it names — so a report wanted on a calendar (a briefing every
Monday morning) had no way to say so. §P3.4 gains two OPTIONAL members: `cadence`, a five-field cron expression on
which the host runs the narrative, and `runsAs`, the `subscriptionPrincipal` (§P3.13) whose scope a scheduled run
reads and publishes in, since a schedule has no request to resolve a scope from. §P4.22 widens to `runsAs`, §P4.24
requires the two together, and §P4.62–§P4.63 add two rules, each refusing at the composition what a host would
otherwise refuse at startup: the cadence is a cron, and the principal can be resolved. Every 6.2 composition carries
neither member, so it meets every rule as before.

**6.3 → 6.4 registers a fact browse, additively.** Until 6.4 a composition could select a fact tier and declare what
it writes, but had no way to say that the people it serves read it back: the host's direct reading of its fact base —
the declared tables, their runs, their rows a page at a time, and one metric's series over a period range, the
numbers a chart is drawn from — had no node to reduce to. 6.4 registers the `factBrowse` node kind (§P3.15), the
closed vocabulary of its `mount` (§P2.21), its place in the containment table — a leaf under `appRoot`, at most one
(§P4.1) — and four rules: a browse has a fact tier (§P4.64), its client module has a client to join (§P4.65), it is
well formed (§P4.66), and it does not stand over facts every declared policy denies at `browse` (§P4.67). Every 6.3
composition carries no `factBrowse`, and so meets every new rule vacuously.

**6.4 → 6.5 lets a client shell link its home page to published pages, additively.** Until 6.5 a composition could
publish pages (§P3.3) and carry a bundled client (§P3.1), but nothing connected the two: a reader who landed on the
client's home page reached a published page only by knowing its route. 6.5 gives `clientShell` its first kind member,
the OPTIONAL `home` (§P3.1) — an ordered list of entries, each naming a `pageRef` with a title and an optional
description — and four rules: an entry names a declared page (§P4.68), served at a literal route (§P4.69), whose
audience a user of the client can hold (§P4.70), and it is well formed (§P4.71). The member is omitted when a shell
declares no entry, so every 6.4 composition encodes byte for byte as before and meets every new rule vacuously.

**6.5 → 6.6 registers a house theme, additively.** Until 6.6 a composition could bundle a client and publish pages,
but had no way to say what they look like: a brand's colours, type and spacing reached a host only through an edit to
a file the host generates, which the next reduction overwrites. 6.6 registers the `theme` node kind (§P3.16) — a
declared, content-addressed theme manifest, the same shape as a reference dataset's file (§P3.6) — its place in the
containment table, a leaf under `appRoot`, at most one (§P4.1), and one rule: its `source` and `contentHash` are well
formed (§P4.72). Every 6.5 composition carries no `theme`, and so encodes byte for byte as before and meets the new
rule vacuously.

**6.6 → 6.7 lets a grounded narrative say that it may mark a conjecture, additively.** Until 6.7 whether a report
could state a hypothesis was decided by host code a composition never saw, so a reader of the attested composition
could not tell a report that may carry a labelled guess from one that carries only what the facts support. 6.7 gives
`groundedNarrative` the OPTIONAL `allowsConjecture` (§P3.4), the format's boolean string, written `"true"` when the
narrative may mark a conjecture and omitted when it may not. No rule is added. Every 6.6 composition carries no
`allowsConjecture`, and so encodes byte for byte as before and means what it meant: no conjecture.

**6.7 → 6.8 lets a composition say what an assistant may operate, additively.** Until 6.8 a composition could say
what a unit exposes for an assistant to read (§P3.7) and nothing about what the assistant may drive: which fields it
may set, which buttons it may press, which pages it may open. That allowlist was host code a reader of the attested
composition never saw, so what an assistant could change on a user's screen was not signed with what it could read.
6.8 registers the `uiControl` node kind (§P3.17) — the allowlist, and the switches for the paths a host resolves an
instruction on — its place in the containment table, a leaf under `appRoot`, at most one (§P4.1), and three rules:
it needs a client to operate (§P4.73), its allowlist is well formed and names only what the composition declares
(§P4.74), and a named triage provider is one the composition selects (§P4.75). Every 6.7 composition carries no
`uiControl`, and so encodes byte for byte as before and meets every new rule vacuously.

**6.8 → 7.0 moves the profile to its evaluator's owner, and nothing normative changes.** The document, its registry
and its vectors now live in the `spec/` folder of this repository, published by ToolUp Analytics Ltd under the
repository's Apache-2.0 licence, and §P0 names forge as the evaluator whose surface they register. The version is a
MAJOR for the new home, owner and subject, and for nothing else: every token vocabulary, node kind, composition rule,
refusal class, value grammar and facet value is what it was at 6.8, the registry's token content is unchanged, and a
composition valid at 6.8 is valid at 7.0 with the same verdict. Three things moved with the document. §P0.1 states the
core §2.3 obligations explicitly. §P7's gate is this repository's surface check, which also holds the registry against
forge's composable surface. And three vectors that had been captured from built applications are replaced by synthetic
vectors exercising the same tokens, kinds and rules — `layered-client-app`, `connector-host` and
`server-rendered-host` — and a module name the fact-tier vectors shared is renamed; the history above names vectors
by their 7.0 identifiers.

**7.0 → 7.1 lets a page and a layout declare content, additively.** Until 7.1 a page or layout author had no way to
say that a stylesheet or a script belongs to the document they write: the author of a page or a layout writes one
file, compiled into a project the reduction generates, so a resource or a content file of their own reached the host
only by an edit outside the composition, which the composition's record never showed.
7.1 gives `layoutRef` and `pageRef` the OPTIONAL `content` member (§P3.2, §P3.3): an ordered list of files, each
declared by its `source` and the `contentHash` of its bytes — the content-addressed spelling a reference dataset, a
binary template and a theme already use — and a `mode` from the closed vocabulary of §P2.22, `inline` (the bytes
enter the server-rendered document's head) or `serve` (the bytes are served beside it, under a prefix this profile
fixes). §P3.18 states what each mode obliges, the order the elements take, and what the declaration does not claim;
§P4.76–§P4.81 add six rules, each refusing at the composition, or at the reduction, what a host would otherwise
serve wrongly or not at all. Every 7.0 composition carries no `content`, so it encodes byte for byte as before and
meets every new rule vacuously.

**7.1 → 7.2 lets a client shell declare browser history, additively.** Until 7.2 a composition could not say that its
bundled client's views have browser history: the setting lives in the client's configuration, the client entry is
reduction output, and a hand edit to it is overwritten by the next reduction and never appears in the composition's
record. 7.2 gives `clientShell` the OPTIONAL `browserHistory` member (§P3.1), whose closed vocabulary (§P2.23) has the
one token `hash`. No composition rule is added: a token outside the vocabulary is `token-unregistered`, and "off" has
one spelling, the absent member. Every 7.1 composition carries no `browserHistory`, so it encodes byte for byte as
before and is valid at 7.2 with the same verdict.

**7.2 → 7.3 lets a grounded narrative be triggered by a fact moving beyond a tolerance, additively.** Until 7.3 a
composition could say that a run reacts to a metric's facts changing, to a table's commit or to a schedule, and could
not say "write this when the figure moves further than this": a narrative that is news only past a tolerance was
enqueued by module code the composition's record never showed. 7.3 gives `groundedNarrative` the OPTIONAL `triggers`
member (§P3.4), a list of standing questions, each naming a fact table, a metric, optionally the subjects, a comparison
and a tolerance, each held to its grammar. No refusal class is added: §P4.24 widens, so a trigger written wrongly or
naming a table or metric its composition does not declare is `narrative-malformed`, as is an empty list or one trigger
written twice. Every 7.2 composition carries no `triggers`, so it encodes byte for byte as before and meets the widened
rule vacuously.

**7.3 → 7.4 lets a subscription principal name its user from a deployment setting, additively.** Until 7.4 a
`subscriptionPrincipal` carried only a literal `userId`. A composition is carried across environments, so one literal
had to be a real user in every environment that starts it, or a deployment's identity had to be committed to the
composition. 7.4 gives `subscriptionPrincipal` the `userIdSetting` member (§P3.13), the alternative to `userId`,
exactly one of the two, naming a setting the deployment supplies and its environment contract (§P9.5) declares. What a consumer
gains is a composition that says which principal its work runs as and leaves which user that is, in this deployment,
to the deployment. Two refusal classes are added: `principal-user-malformed` (§P4.82) for a composition carrying both
members, neither, or a name a setting cannot have, and `principal-setting-unresolved` (§P4.83) for a start whose
deployment does not supply a user. §P4.58 and §P4.63 widen to the new form, and §P6 gives a vector the `environment` it
runs under. Every 7.3 composition carries `userId` and no `userIdSetting`, so it encodes byte for byte as before and is
valid at 7.4 with the same verdict; a literal means what it did.

**7.4 → 7.5 lets a unit declare a dataset model over its fact tables, and views over it, additively.** Until 7.5 a
composition could say which fact tables a unit writes and what each column holds, and nothing about how the tables
relate or what may be computed over them: a question across two tables had no declared join to follow, and a view a
unit published over its tables lived in the unit's body, where no composition could check it. 7.5 adds the node kind
`datasetModel` (§P3.19): the unit it describes, the tables it models, the relations a pipeline may join them along,
its measures with the metrics they publish, and its views — each an id, a version, a description, typed parameters,
described result columns and a pipeline in the `Fuaran.Compute` wire form. Its two closed vocabularies are a measure's
`aggregate` (§P2.24) and a view parameter's `type` (§P2.25), and its rules are §P4.84–§P4.88. A model decides the shape
and the cost of a read, never its disclosure: it declares no grant, and a host judges every cell a view reads as it
judges any other read. Every 7.4 composition carries no `datasetModel`, so it encodes byte for byte as before and is
valid at 7.5 with the same verdict.

**7.5 → 7.6 lets a client shell declare the Administration area, additively.** Until 7.6 a composition could not say that
its bundled client splits its sidebar into a product area and an administration area: the setting lives in the client's
configuration, the client entry is reduction output, and a hand edit to it is overwritten by the next reduction and never
appears in the composition's record. 7.6 gives `clientShell` the OPTIONAL `adminArea` member (§P3.1), whose closed
vocabulary (§P2.26) has the one token `separate`. No composition rule is added: a token outside the vocabulary is
`token-unregistered`, and "inline" has one spelling, the absent member. The member says nothing about who administers,
which stays the deployment's roles. Every 7.5 composition carries no `adminArea`, so it encodes byte for byte as before
and is valid at 7.6 with the same verdict.

**7.6 → 7.7 lets a standing subscription's email carry a digest, checked where it leaves, additively.** Until 7.7 a
subscription's email named where to read its report and carried nothing of it, so every reader had to open the report
to learn whether anything in it mattered. 7.7 gives `standingSubscription` the OPTIONAL `digest` member (§P3.14): the
sections of the producer's narrative the email carries, in order, a character cap, and further producers whose
narrative joins the email only when it has published since the subscription last delivered. It registers the `email`
egress surface (§P2.9, §P2.17), at which every figure a digest carries is checked, and which a disclosure policy that
does not name it denies. Two rules are added, each with its refusal class: a digest is well formed (§P4.89,
`digest-malformed`), and it names only sections its narrative declares (§P4.90, `digest-section-undeclared`); §P4.46
widens to the producers a digest names. Every 7.6 composition carries no `digest` and no policy naming `email`, so it
encodes byte for byte as before and is valid at 7.7 with the same verdict: a host gives an email no figure a policy
has not permitted there.

**7.7 → 7.8 registers a stored page, additively.** Until 7.8 a composition could not say that its application keeps a
page as a stored document: the page store, the resolvers that answer the page's requests and the routes that serve
both were composed in the application's root by hand, where no composition showed them. 7.8 adds the node kind
`storedPage` (§P3.20): the page as the host's page store keys it, the function in the application's own code that seeds
it, and the setting naming the key the deployment signs its read-set with. Two rules are added, each with its refusal
class: a stored page stands only over a fact tier (§P4.91, `stored-page-without-tier`), and it is one a host can store,
seed and sign (§P4.92, `stored-page-malformed`). Every 7.7 composition carries no `storedPage`, so it encodes byte for
byte as before and is valid at 7.8 with the same verdict.

**7.8 → 7.9 lets a composition declare its knowledge collections, additively.** Until 7.9 a composition carrying the
`knowledgeBase` layer (§P2.2) could not say what its knowledge base answers from: the layer named a capability with no
stated content, and retrieval ranged over whatever anyone had added. 7.9 adds the node kind `knowledgeCollection`
(§P3.21): a named body of documents, each source either files the composition pins by their content hashes or the
container the deployment's users upload to, and the audience that may retrieve from it, in §P2.7's vocabulary, which
gains the slot `knowledgeCollection.audience`. §P2.27 registers the kinds of source. Three rules are added, each with
its refusal class: a collection stands only over the knowledge-base layer (§P4.93, `knowledge-collection-without-layer`),
it is one a host can verify and scope (§P4.94, `knowledge-collection-malformed`), and the upload container is declared
once (§P4.95, `knowledge-collection-upload-duplicate`). Every 7.8 composition carries no `knowledgeCollection`, so it
encodes byte for byte as before and is valid at 7.9 with the same verdict, and a host retrieves for it exactly as before.

**7.9 → 7.10 lets a grounded narrative instantiate a template its unit publishes, additively.** Until 7.10 a
`groundedNarrative` carried its own `prompt` and section plan, so a unit could not ship the narratives it was written for:
every application composing it restated them, and a second deployment of the unit restated them again. 7.10 adds the
OPTIONAL member `template` to §P3.4: `<moduleId>/<templateId>`, naming a narrative template the narrative's own unit
publishes at the version the application composes. When it is present, `prompt` and `sections` are OPTIONAL, and each
one given re-words the template rather than replacing its structure; when it is absent, every rule reads as at 7.9.
Two rules are added, each with its refusal class: a template is its own unit's (§P4.96,
`narrative-template-foreign-module`), and it resolves, with every re-wording one it admits (§P4.97,
`narrative-template-unresolved`); §P4.21–§P4.24 are checked on the narrative the template expands to, and §P4.24 states
the member's grammar. Every 7.9 composition carries no `template`, so it encodes byte for byte as before and is valid at
7.10 with the same verdict.

**7.10 → 7.11 lets a grounded narrative cite knowledge for context, additively.** Until 7.11 a narrative could say
that a figure moved and never why, even where the reason was written down in a collection the composition declares
(§P3.21). 7.11 adds the OPTIONAL member `knowledgeReads` to §P3.4: the ids of the collections the narrative reads. A host
gives its run a way to read passages from those collections' declared files, and the narrative cites a passage it read
as a `knowledge:` reference, checked at publication like any other reference: current while the composition declares
the passage's bytes, and never a figure, so every number is still a reference to a fact. Two rules are added, each with
its refusal class: each collection a narrative reads is a declared one with files (§P4.98,
`narrative-knowledge-undeclared`), and its audience admits the readers the narrative reaches (§P4.99,
`narrative-knowledge-forbidden`); §P4.24 states the member's grammar. Every 7.10 composition carries no
`knowledgeReads`, so it encodes byte for byte as before and is valid at 7.11 with the same verdict, and a host runs its
narratives exactly as before.

**7.11 → 7.12 rules on a stored page whose signing key the deployment does not supply, additively.** Since 7.8 a
stored page's `signingKeySetting` has named a setting the deployment's environment contract (§P9.5) declares as required
(§P3.20), and the profile said nothing about a start whose deployment left it unset, so one host could start and serve
pages whose read-sets no key signs while another refused, under a class of its own. 7.12 adds one rule
with its refusal class: a host refuses a start when the setting a `storedPage` names has no value, or a blank one
(§P4.100, `stored-page-key-unsupplied`), naming the page and the setting and never a value. It is a start-time rule, as
§P4.83 is: no composition's verdict changes, so every 7.11 composition encodes byte for byte as before and is valid at
7.12 with the same verdict, and a deployment that supplies every key it was already required to starts as before.

**7.12 → 7.13 lets a narrative serve a family of pages, one per address, and says what a page's id is for,
additively.** Until 7.13 a narrative's `page` had a literal route and served the run's LATEST narrative (§P4.23), so a
page for "the report for the day in this address" could not be declared: an application read the narrative store from
the page's own body and inferred the day from what the report cited. 7.13 adds two OPTIONAL members to §P3.4: `address`
names the function in the application's own code that computes the address each run's narrative is published under,
when the run starts; and `pageCapture` names the capture of the `page`'s route whose value selects the narrative
published under that address. §P4.23 now admits a captured route exactly when `pageCapture` names one of its captures,
and §P4.24 states the members' grammar, under the classes they already had. §P3.3 now says a host makes a page's `id`
known to the layout that frames it, so a layout need not match routes to know which page it frames. Every 7.12
composition carries neither member, so it encodes byte for byte as before and is valid at 7.13 with the same verdict,
and a host runs its narratives and serves its pages as before.

**7.13 → 7.14 states what a host does with a stored page's seed at start, additively.** Since 7.8 a `storedPage`'s
`seed` has named the function producing the page's compiled default, and §P3.20 said a host offers it at start without
naming the step an evaluator reduces that to, so an evaluator modelling the kind could not say which part of the host
it relied on. 7.14 states the reduction (§P3.20): the host composes one seed-at-start step for every stored page the
composition declares, which offers each page's seed once when the host starts, as the host's own system actor, and the
start waits for it. It states the three behaviours an evaluator may rely on: a page with no stored seed is seeded once;
a start never re-seeds a page; and a stored seed that differs from the one offered is reported and kept. No member, rule
or refusal class is added, so every 7.13 composition encodes byte for byte as before and is valid at 7.14 with the same
verdict.

**7.14 → 7.15 registers the answer gate, additively.** Until 7.15 a composition could not say whether its assistant's
answers are checked: the host's answer gate, which checks each figure an answer states against the facts the turn
read, was composed in an application's root by hand, where no composition showed it, so an application whose
composition is a document answered unchecked whatever its deployment intended. 7.15 adds the node kind `answerGate`
(§P3.22), whose one member `mode` takes the closed vocabulary `off`, `annotate` and `strict` (§P2.28); a composition
carrying no `answerGate` means `off`. The gate is a node of its own and not a token on the `ai` layer, because a layer is
a bare token in `layers` (§P2.2) and carries no member; nor is it a member of `uiControl`, which says what an assistant
may operate in a client and needs one (§P4.73), where the gate checks answers wherever they are given. Two rules are
added, each with its refusal class: an answer gate stands only over model inference (§P4.101, `answer-gate-without-ai`),
and a mode that verifies stands only over a fact tier (§P4.102, `answer-gate-without-tier`); a mode outside the
vocabulary is `token-unregistered`. Every 7.14 composition carries no `answerGate`, so it encodes byte for byte as before
and is valid at 7.15 with the same verdict, and its assistant answers as before.

**7.15 → 7.16 lets a schedule name its time zone, additively.** Until 7.16 every cron expression the profile carries — a
subscription's `schedule`, a pull's `cadence` and a narrative's `cadence` — was read in UTC, so a report due at 07:00 on
a London wall clock arrived at 08:00 for half the year, and no composition could say otherwise. 7.16 adds the OPTIONAL
member `timeZone` beside each of the three: on `standingSubscription` (§P3.14), on a `scheduledPull` `dataDelivery`
(§P3.8) and on a `groundedNarrative` carrying a `cadence` (§P3.4). It names a zone of the IANA time-zone database, and
the schedule beside it is read on that zone's wall clock, a local time a clock change skips or repeats firing once
(§P4.49). One rule and one refusal class are added for all three: a zone the database does not name is refused
(§P4.103, `schedule-zone-unknown`). A zone on a delivery that is not a pull is `delivery-member-unfit` (§P4.57), and on a
narrative without a cadence `narrative-malformed` (§P4.24), under the classes they already had. Every 7.15 composition
carries no `timeZone`, so it encodes byte for byte as before and is valid at 7.16 with the same verdict, and each of its
schedules is still read in UTC.

**7.16 → 7.17 lets a subscription be addressed to an audience, additively.** Until 7.17 a `standingSubscription`
named its `recipients` as identities, so a report for a client's board was sent to whoever was on the board when the
composition was written, and a member who left kept receiving it until someone edited the list. 7.17 adds two OPTIONAL
members to §P3.14: `audience`, a reader role a `publication` page of the composition names in its `readers` (§P3.3), whose
current members a host reads from its directory at every send and reaches, recording none of their addresses; and
`operationalRecipients`, the identities told when such a subscription's run fails, so that a failure is never announced
to the audience. §P4.48 now holds a subscription to exactly one of `recipients` and `audience`: carrying neither is
`subscription-recipients-empty`, as an empty `recipients` always was, and carrying both is the new class
`subscription-addressed-twice`. Two rules and their classes are added: the audience is one a publication names
(§P4.104, `subscription-audience-undeclared`), and operational recipients stand only beside an audience, non-empty and
each named once (§P4.105, `subscription-operational-recipients-unfit`). Every 7.16 composition carries neither member,
so it encodes byte for byte as before and is valid at 7.17 with the same verdict; the one verdict that moves is a
subscription with no `recipients` member at all, a malformed node at 7.16, which 7.17 refuses as
`subscription-recipients-empty`.

**7.17 → 7.18 registers declared forecasts and the calendar features a fitted forecast reads, additively.** Until 7.18 a
composition could not say which forecasts its grounded reports may state: a host's declared forecasts were built in an
application's root by hand, where no composition showed them, so an application whose composition is a document could
declare none. 7.18 adds the node kind `forecasts` (§P3.23), at most one per composition (§P4.1). Its `declarations` are
the forecasts, each member of a declaration one field of the host's forecast declaration; its OPTIONAL `calendar` is the
one set of calendar features the fitted methods read, whose periods are the rows of a declared `referenceData` dataset
(§P3.6); and its OPTIONAL `keepAsFacts` says whether a forecast may be kept as facts, which it may not when the member is
absent. Six closed vocabularies are added (§P2.29): a declaration's method, the period grain a declaration and a calendar
are read in, the error measure, the rounding mode, the format and the scale; a token outside one is
`token-unregistered`. Four rules and their classes are added: every metric a declaration names is one a declared fact
table carries (§P4.106, `forecast-metric-undeclared`); a fitted declaration reads a calendar the node declares, over a
dataset that is one (§P4.107, `forecast-calendar-unresolved`); a name is declared once (§P4.108,
`forecast-name-duplicate`); and the node is one a host can declare (§P4.109, `forecast-malformed`). The forecasts are one
node, not one node per forecast, because a host holds one set of declared forecasts over at most one calendar, and a
calendar's periods are a dataset rather than node members, because weekly periods over several years are data a host
verifies by its hash as it verifies any other reference dataset. Every 7.17 composition carries no `forecasts`, so it
encodes byte for byte as before and is valid at 7.18 with the same verdict.

**7.18 → 7.19 registers cross-module navigation and the narrative learning opt-in, additively.** Until 7.19 a
`uiControl` unit entry's `pages` was consulted only while the user was in that unit, so an instruction to open another
unit's page, given from elsewhere in the client, was never resolved directly and always took a host's ordinary path; and
a host's learning loop over its grounded narratives, which counts the claims each run's publication check refused and
proposes a wording change for an operator to approve, was composed in an application's root by hand, where no
composition showed it. 7.19 adds two OPTIONAL declarations. `navigation`, a member of `uiControl` (§P3.17), lists the
units whose pages an assistant may open from anywhere in the client. It is one list on the node and not a
`fromAnywhere` switch on each unit entry, because where a grant is consulted is a property of the application's
navigation rather than of one unit's controls, and because a list on the node leaves the unit entry's shape as it was.
`narrativeLearning` (§P3.24), a node kind of its own, turns the learning loop on, with an OPTIONAL `window` and
`threshold` that re-tune it. It is one node for the composition and not a member of each `groundedNarrative`, because a
host runs one learning loop over all of its narratives under one policy, so a member on one narrative could neither turn
the loop on for that narrative alone nor give it a policy of its own; and it is a node rather than a token on the `ai`
layer, because a layer is a bare token (§P2.2) and carries no member. Three rules and their classes are added: a
navigation entry names a unit whose entry grants `pages` (§P4.110, `ui-control-navigation-ungranted`), a learning loop
stands only where a narrative is declared (§P4.111, `narrative-learning-without-narrative`), and a learning node is one
a host can run (§P4.112, `narrative-learning-malformed`); a `navigation` that is empty or names a unit twice is
`ui-control-allow-malformed` (§P4.74). Every 7.18 composition carries neither, so it encodes byte for byte as before and
is valid at 7.19 with the same verdict.

**7.19 → 8.0 gives every member a typed grammar, and the major number says so because the registry's form breaks.**
Until 8.0 a member's `type` and `presence` in the registry were prose ("array of home entry objects", "required without
template; optional beside it, a re-wording"), so a tool checking a composition's members had to read the tables and
mirror each shape by hand. 8.0 states both in the closed grammar of §P3.0, in the registry's `memberGrammar`, and names
every object a member holds as an entry of the registry's new `shapes`, by the path of the member that holds it. No
node kind, member, member order, token vocabulary, composition rule or refusal class moved, and a composition valid at
7.19 is valid at 8.0 with the same verdict: the grammar states what the tables and §P4 already said, and where the
registry's prose said less than the rules (a delivery's members by mode, a funding's `keyEnv` by policy, a placeholder's
`hint` and `columns` by kind, a forecast's `events` and `intervalLevel` by method), the grammar says what the rules and
the vectors do. The version is a MAJOR for the registry's readers, as 7.0 was for its home: **a reader of the 7.19
registry changes three things.** It reads `type` and `presence` as the forms of §P3.0, not as strings; it reads the
objects a `forecasts` node holds from `shapes` (`forecasts.declarations`, `forecasts.declarations.rounding`,
`forecasts.declarations.format`, `forecasts.calendar`) where it read `nodeKinds.forecasts.objects`; and it reads a
content entry from `shapes` (`layoutRef.content`, `pageRef.content`) where it read `declaredContent.entry`, which is
gone. A member's `refusedAs` and a kind's are new, and name the class a fault in it is refused under. A composition's
author changes nothing.

**8.0 → 8.1 states that a forecast sums an additive metric published at a finer grain, additively.** Until 8.1 a point
of a forecast's series was a fact whose period is exactly one period of the declaration's grain, so a forecast declared
at a coarser grain than its facts had no point, and a host refused every request for it. 8.1 states the summed case
(§P2.29.2): where a series holds no fact at the declaration's grain, a host reads each declared period as the sum of the
facts of the finer periods it spans, complete periods only, for a metric whose roll-up is `additive` (§P2.8.8) and a
finer grain the declaration's holds a whole number of, and refuses by name a series it cannot read so. No node kind,
member, token, composition rule or refusal class moves: a composition valid at 8.0 is valid at 8.1 with the same
verdict, and a series holding a fact at its declaration's own grain is read as it was.

**8.1 → 8.2 lets a tolerance trigger ask about a derived figure, additively.** Until 8.2 a trigger compared one scalar
metric cell by cell, so a question about a figure a reader sees (a metric summed by a level of the hierarchy, or a
ratio of two measures) fired on single cells the question never reads, and a ratio could not be asked at all. 8.2
gives the trigger object two OPTIONAL members (§P3.4): `level`, a level of the table's hierarchy above the table's own,
to which the metric is summed, and `denominator`, another scalar column of the table the metric is divided by, summed
to the same level when one is named. The level is named in the hierarchy's own vocabulary (§P3.4's `subjectDefinitions`
`levels`), and a sum is admitted only for a metric whose roll-up is `additive` (§P2.8.8). No refusal class is added:
§P4.24 widens, so a level the hierarchy does not have or that is not above the table's own, a denominator the table
does not carry as a scalar or equal to the metric, and a sum of a metric not declared additive are each
`narrative-malformed`. Every 8.1 composition carries neither member, so it encodes byte for byte as before and is valid
at 8.2 with the same verdict.

**8.2 → 8.3 lets a grounded narrative cite a document its users uploaded, additively.** Until 8.3 a narrative read
only collections with declared files (§P4.98), because a citation is sealed with the narrative and must name bytes a
reader can find again, and the composition pins no uploaded bytes. 8.3 moves that pin into the citation: a passage of an
uploaded document is cited with the content hash its upload recorded (§P3.4), and it is current only while a live
uploaded document of the scope the narrative runs in holds those bytes. §P4.98 now admits a read of any declared
collection, an `uploads` one included, and §P4.99 judges an `uploads` collection's audience exactly as a `files`
collection's. No node kind, member, token or refusal class is added: a composition valid at 8.2 is valid at 8.3 with
the same verdict, and one refused at 8.2 only because a narrative read an `uploads` collection is admitted.

**8.3 → 8.4 lets a composition hold a declared fact table as delegate facts, additively.** Until 8.4 a host wrote every
cell of every declared table as a fact, and a composition could not say otherwise: holding a large table as rows, with
the fact tier keeping one record per column that points at it, was chosen in an application's root by hand, where no
composition showed it. 8.4 adds the node kind `delegateFacts` (§P3.25), at most one per composition (§P4.1), whose
`tables` lists the declared tables a host holds that way, each as a delegated-table object naming it by `table`. An
element is an object rather than a bare string so that a later setting of one table's is a member added to it,
additively, not a retype of the list. It is a node of its own and not a member of the fact-table
object, because that object is the core's (core §5.4) and this profile re-shapes no core member (§P0.1); and it is one
node for the composition rather than one per unit, because how the fact tier holds a table is the host's choice, not a
fact about the unit's output, and a table's `id` already names it across the composition (§P4.8). Two rules and their
classes are added: every entry names a table some unit declares (§P4.113, `delegate-facts-table-undeclared`), and the
list is one a host can hold (§P4.114, `delegate-facts-malformed`). A composition carrying no `delegateFacts` holds every
table as before. Every 8.3 composition carries none, so it encodes byte for byte as before and is valid at 8.4 with the
same verdict and the same meaning.

**8.4 → 8.5 lets a composition declare a declassification routine, additively.** Until 8.5 a `taintPropagating`
policy (§P2.16) governed every fact derived from one classified under it with no way out a composition could state, so a
composition that restricted a forecast's inputs under such a policy could never release the forecast. 8.5 adds the
`declassificationRoutine` node kind (§P3.26), a child of `appRoot` and a leaf: the operation it declassifies, from the
closed vocabulary of §P2.30, whose one token is `forecast`; why the operation is safe; the contributing parties that
accept it; and the versions of the operation it clears. §P3.9 states what a host owes a routine: it registers each with
the gate beside the declared policies, and a derived fact is released from what it inherits where a declared routine
clears every policy it inherits. Four refusal classes are added, one per rule (§P4.115–§P4.118). It is additive: every 8.4 composition carries
no routine, so it encodes byte for byte as before and is valid at 8.5 with the same verdict, and its derived facts are
decided exactly as they were. The new classes refuse only a composition that carries the new kind.

**8.5 → 8.6 lets a declassification routine declare its budget, additively.** Until 8.6 a host charged nothing for a
crossing through a routine a composition declared, because a host charges a crossing only where a budget is declared
for the routine's operation, and a composition could declare none: a host composed from it released through the routine
without limit. 8.6 adds the optional `budget` member to `declassificationRoutine` (§P3.26), after `versions`: the
crossings each contributing party may make through the routine in an epoch, the epoch the count refills on, from the
closed vocabulary of §P2.31, and whether a denied disclosure is charged, from that of §P2.32. A routine carrying no
`budget` is decided exactly as at 8.5. §P3.26 states what a host owes a budget: it registers each with the gate's budget
configuration, reserves a crossing through a budgeted routine before the verdict and settles it after, and denies on an
exhausted ceiling and on a ledger it cannot read. One rule and its class are added: a budget states a ceiling of at least
one crossing (§P4.119, `declassification-routine-ceiling-invalid`). It is additive: every 8.5 composition carries no
`budget`, so it encodes byte for byte as before and is valid at 8.6 with the same verdict and the same meaning.

**8.6 → 8.7 lets a composition keep published model outputs and give its assistant a read of them, additively.** Until
8.7 a host could keep a model's published outputs only in a store an application's root composed by hand, where no
composition showed it, and its assistant had no read of them at all. 8.7 adds the node kind `modelledFacts` (§P3.27), a
child of `appRoot` and a leaf, at most one per composition (§P4.1): carried, the host keeps a modelled fact store beside
its fact tier. Its `backend`, from the closed vocabulary of §P2.33, says which store keeps the records, and its
`assistantTools` whether the host's assistant may read them through tools of their own, never through the tools that
read observed facts. They are members of a node rather than registered settings (§P2.5), because registering a key
closes its values, which is a breaking move under the 4.0 rule; a node kind no earlier composition carries is not. Two
rules and their classes are added, as §P4.101 and §P4.102 hold an answer gate: the tools compose over model inference
(§P4.120, `modelled-fact-tools-without-ai`) and over a fact tier, whose disclosure gate judges every record they read
(§P4.121, `modelled-fact-tools-without-tier`). It is additive: every 8.6 composition carries no `modelledFacts`, so it
encodes byte for byte as before and is valid at 8.7 with the same verdict and the same meaning.

**8.7 → 8.8 publishes the profile's environment profile, additively.** Until 8.8 several sections named the
deployment's environment contract and none said what it holds, so a reader was told a contract exists and could not
find out what a deployment must be given. 8.8 adds §P9, written in the environment-contract format the core publishes,
and its data, [`environment-profile.json`](environment-profile.json): every setting the host reads with its form, its
rule and whether it is a secret; the dependency each selection demands, by kind; the checks the host answers and what
each prints and exits with; the postures; and the states that are not faults. The host's `--print-config` and
`--validate-config` gain a `--json` form, so that the checks can say what they print; their text forms are unchanged.
No token, node kind, member or refusal class changes. It is additive: every 8.7 composition encodes byte for byte as
before and is valid at 8.8 with the same verdict and the same meaning.

**8.8 → 8.9 states the key a host signs its grounding certificates with, additively.** Until 8.9 a host that signed its
grounding certificates did so with whatever signer its application's root composed, and nothing a deployment was given
said which key that was, so a host could start outside development with no stated key and a verifier could not be told
which public key to trust. 8.9 adds the setting `TOOLUP_GROUNDING_CERTIFICATE_SIGNING_KEY` to §P9.2, the key id of the
signer, and the first rule of the environment profile that names a check rather than a token set: whether the setting
is required depends on where the host runs, so the `validate-config` check judges it (§P9.2, §P9.6). A local loopback
run may leave it unset and keeps the development signer its composition provides; outside one, a host whose fact tier
signs with a composed signer refuses to start without it, and in any run one whose named key is not its signer's. No
token, node kind, member or refusal class changes, and the environment profile's data gains one setting. It is
additive: every 8.8 composition encodes byte for byte as before and is valid at 8.9 with the same verdict and the same
meaning; a deployment whose fact tier signs outside a local loopback run supplies the setting.

**8.9 → 8.10 lets a subscription name its operational recipients by a setting, additively.** Until 8.10 a
`standingSubscription` addressed to an audience listed its `operationalRecipients` as identities, so who is told of a
failed run was fixed in the composition, and two deployments of one composition could tell different people only by
editing it. 8.10 adds the OPTIONAL member `operationalRecipientsSetting` to §P3.14, the name of a setting a host reads
those identities from when it starts, and states it among the settings a composition names (§P9.5). It stands only beside
`audience`, as the list does, under the class the list already had (§P4.105, `subscription-operational-recipients-unfit`),
and one rule and its class are added: a subscription gives its operational recipients one way, never both (§P4.122,
`subscription-operational-recipients-twice`). A setting the host finds absent or naming nobody is a start-up finding, not
a refusal: the run's failures are then recorded on the run and in the audit trail only, as for a subscription naming
none. The environment profile's data gains no setting, since the setting's name is the composition's. It is additive:
every 8.9 composition carries no `operationalRecipientsSetting`, so it encodes byte for byte as before and is valid at
8.10 with the same verdict and the same meaning.

**8.10 → 8.11 restates the environment profile in format 0.2, additively.** Until 8.11 §P9 was written in format 0.1 of
the environment contract, which had no member for much of what §P9 said, so the prose said it and a reader of the data
could not. 8.11 moves the data to format 0.2 and states those facts as members: the settings that carry each demand
(`carriedBy`, replacing §P9.3's "Carried by" column); the issuer a host requires under the OIDC auth mode
(`requiredWhen`, §P9.2), the one requirement on another setting's value the host enforces; the shared cache a
deployment needs when it sets the distributed lock to its shared backend (`appliesWhen`, §P9.3); the dependencies of
the `aiProvider` and `transactionalSink` slots, in the format's new kinds `inferenceService` and `sink`; the four
settings a composition names (`namedBy`, §P9.5); where each JSON check's document starts (§P9.4); and the exit code with
which a refused start ends (`startRefusals`, §P9.4). Three facts the format still cannot carry stay in the prose, said as
such: a JSON check's document at the default log level (§P9.4), a configuration profile as a posture's value (§P9.6),
and a dependency that depends on the implementation a slot composes (§P9.3). No token, node kind, member or refusal
class changes, and no host behaviour. It is additive: every 8.10 composition encodes byte for byte as before and is valid
at 8.11 with the same verdict and the same meaning. A reader of format 0.2 refuses 0.1 data, so a tool that read the
8.10 data moves to format 0.2 with it.

**8.11 → 8.12 lets one narrative run be served on several pages, each in its own form, additively.** Since 7.13 a
narrative served one `page`: its latest narrative at a literal route, or, with `pageCapture`, the narrative published
under the address a captured route names. A composition that adopted the addressed form lost the latest page, its
entry point, and none could give a report an address that outlives the next one. 8.12 adds the OPTIONAL member `pages` to
§P3.4, a set of entries each naming a `pageRef` and its form from the new closed vocabulary §P2.34: `latest`, the run's
newest narrative; `dated`, the narrative published under the address a capture names, exactly as `pageCapture` selects
it; and `permalink`, the one narrative stored under the id a capture names. §P4.23 is restated to hold every page a
narrative serves in either form, and three refusal classes are added: two pages of one form on one run
(`narrative-page-form-twice`), a dated or permalink page that names no capture (`narrative-page-capture-absent`), and
the set beside `page` (`narrative-pages-beside-page`). A latest page at a captured route, a capture its page's route
does not carry, and one page named by two narratives stay `narrative-page-invalid`; a dated page on a run published
under no address is `narrative-malformed` (§P4.24), as `pageCapture` without one is; and §P4.22 and §P4.99 read each page
of the set as they read `page`. Every 8.11 composition carries no `pages`, so it encodes byte for byte as before and is
valid at 8.12 with the same verdict and the same meaning, and a host serves its pages as before.

**8.12 → 8.13 lets a standing subscription name the page its report is read at, additively.** Until 8.13 a delivered
report said that it existed and, unless the host's own producer named a path, gave no way to open it: a composition
could not ask for the link. 8.13 adds the OPTIONAL member `page` to §P3.14, the `id` of a page the narrative of the
subscription's producer serves, and a host links the delivery to it under the deployment's `PublicBaseUrl` (§P2.5.4).
A permalink page is linked by the stored id of the narrative the delivery announces, so the link opens that narrative
whatever is published after it; a latest page is linked at its route. A deployment with no public base URL delivers no
link, and its host says so when it starts. One rule and its class are added: a subscription names only a page its
producer's narrative serves as its latest or by permalink (§P4.123, `subscription-page-undeclared`); a dated page is
refused there too, since a delivery carries no address to select it by. Every 8.12 composition carries no `page` on a
subscription, so it encodes byte for byte as before and is valid at 8.13 with the same verdict and the same meaning, and
a host delivers its subscriptions as before.

**8.13 → 8.14 has the host's checks report a setting outside its rule and a token it replaced.** Until 8.14 a setting
outside its rule (§P9.2) was refused while the host resolved its configuration, before any check answered, so
`validate-config` and `print-config` ended with the runtime's code for an unhandled error and reported nothing; and a
token setting holding a value the host does not recognise was reported only by the warning the host logs at start. At
8.14 `validate-config` reports each setting outside its rule as an error, naming the setting and its rule, and exits 1;
`print-config` prints it, marked, and exits 0, and its JSON form gives each setting `outsideRule` and `replacedBy`, the
default the host uses in place of an unrecognised token (§P9.4, §P9.7). A start that is not a check still refuses the
setting, and a refused start ends with the one code the data states, `78`, on every operating system, in place of
`134` on Linux and a code outside the format's range on Windows (§P9.4). No token, node kind, member or refusal class
changes: every 8.13 composition encodes byte for byte as before and is valid at 8.14 with the same verdict and the same
meaning. A reader of the data that keyed on `134` reads `78`, and a reader of `print-config-json` meets two members on
each setting.

**8.14 → 8.15 has every JSON check print its document whole, and adds a check that asks a running host.** Until 8.15
the entry point wrote what it logs as it starts to its standard output before a JSON check's document, so the data
stated `fromOpeningLine` and a reader at the default log level took a log line for the document. At 8.15 an entry point
started for a JSON check writes what it logs to its error stream, at every log level, and the data states `whole` for
`print-config-json`, `validate-config-json` and `verification-report-json`. The text forms are unchanged. Two checks are
added, `health` and `health-json` (`--health`, `--json`), the first the data states with `needs` `running`: each asks
the running host's readiness endpoint at the address its settings bind, and exits 0 when it answers ready, 1 when it
answers otherwise, and 3, `inconclusive`, when no host answers (§P9.4). No token, node kind, member or refusal class
changes: every 8.14 composition encodes byte for byte as before and is valid at 8.15 with the same verdict and the same
meaning. A reader that skipped log lines before a JSON check's document reads the document from the first line.

**8.15 → 8.16 lets a composition select the signer of its grounding certificates, additively.** Until 8.16 a host
signed its grounding certificates with whatever signer its application's root composed by hand, and the composition had
no word for it: a reader could not tell a host that signs from one that does not, and an evaluator could not compose the
signer for it. 8.16 registers the token `artefactSigner` in §P2.3, the host's detached signatures, by which its grounding
certificates are signed, and states which key a local run and a deployment each sign with and what an evaluator does
for both to hold (§P2.3). Two rules and their classes are added: a signer is selected only over a fact tier (§P4.124,
`artefact-signer-without-tier`), and at most once (§P4.125, `artefact-signer-duplicate`). The slot demands no dependency
(§P9.3). A composition never carries a key, a key id or a key address: the setting
`TOOLUP_GROUNDING_CERTIFICATE_SIGNING_KEY` carries the key, as it has since 8.9, and selecting a signer gives a deployment
no key. The environment profile's data gains no setting and no demand. It is additive: a composition valid at 8.15
selects no signer, since the token was unregistered there, so it encodes byte for byte as before and is valid at 8.16
with the same verdict and the same meaning, and its host signs, or does not, as before.

**8.16 → 8.17 lets a composition declare a signed start, additively, and adds one setting.** Until 8.17 a host that
refused to start unless what runs is what was sealed did so by a call its application's root made by hand, and the
composition had no word for it: a reader could not tell a host that checks from one that does not. 8.17 registers the
node kind `signedStart` (§P3.28), the closed vocabularies of its profile and its lowest level (§P2.35, §P2.36), and its
place in the containment table (§P4.1). Two rules and their classes are added: a signed start names the keys it trusts
(§P4.126, `signed-start-key-absent`), and names each by its fingerprint, once, and at most two (§P4.127,
`signed-start-key-malformed`). A composition never carries a deploy record, a composition binding, a build transcript,
a seal or a key: the deployment supplies each, and the data states no setting for them (§P3.28). One setting is added
to §P9.2, `TOOLUP_ACCEPT_UNSEALED_START`, judged by the `validate-config` check: it lets a host that declares a signed
start start with no sealed deploy record in a local loopback run only, and a host given it anywhere else refuses to
start, whether or not its composition declares a signed start (§P9.6). It is additive: a composition valid at 8.16
carries no `signedStart`, since the kind was unregistered there, so it encodes byte for byte as before and is valid at
8.17 with the same verdict and the same meaning, and a host not given the setting starts as before.

**8.17 → 8.18 lets a knowledge collection name the publication readers who may see it cited, additively.** Until 8.18
a narrative serving a `publication` page could read no `authenticated` collection (§P4.99): a publication's readers
need not be users of the application, and the one way to let them see a collection cited was to make it `public`. 8.18
registers one OPTIONAL member of `knowledgeCollection`, `citedTo` (§P3.21): the publication readers, each a reader role
and the publishing scope it is read for, to whom a passage of an `authenticated` collection may be cited. It admits
nobody to retrieve from the collection. §P4.99 admits such a collection on a narrative serving a `publication` page only
when the collection names every reader of every such page for that page's publishing scope; a `public` page, a digest
sent by email and a surface that leaves the deployment stay refused whatever it names. §P4.94 refuses the member beside
any other audience, on a collection holding the users' uploads, empty, or naming a reader twice or by something that is
not a NAME. No refusal class is added. A host withholds a passage of an `authenticated` collection from a reader it
admits only by a publication, at the page, unless the collection names that reader (§P3.21). §P2.7 is corrected: a
publication's reader need not be a user of the application, and may be one. It is additive: a composition valid at 8.17
carries no `citedTo`, since the member was unregistered there, so it encodes byte for byte as before and is valid at 8.18
with the same verdict and the same meaning.

**8.18 → 8.19 lets a host start with an email sink its deployment has not set up, additively.** Until 8.19 a host that
composed an email sink (§P4.50) read its settings at start and refused to start when one it sends with was unset, so a
composition declaring a `standingSubscription`, which must select one, could not run in a deployment not yet ready to
send mail. 8.19 states what a host that reads the sink's settings through its setup does (§P9.2): with none of the
sink's settings set it starts, states a start-up finding that mail is not configured, naming the settings it cannot
send without, reports the sink degraded through its health, and refuses every email by naming them, each refusal
recorded as a failed delivery and never as sent; with some of them set and one it cannot send without unset, or a port
it cannot read, it refuses to start, naming each, and nothing is defaulted. The data changes only the `whenUnset` of
`TOOLUP_SMTP_HOST`, `TOOLUP_SMTP_PORT`, `TOOLUP_SMTP_FROM` and `TOOLUP_SENDGRID_FROM`, each already optional; no member,
token, rule, refusal class or setting is added. It is additive: a composition valid at 8.18 encodes byte for byte as
before and is valid at 8.19 with the same verdict and the same meaning, a deployment that sets the mail settings starts
and sends as before, and the one start that changes is one 8.18 refused.

**8.19 → 8.20 lets a latest page list its run's recent narratives, additively.** Since 8.12 a run could be served at
its latest page, at a dated page per address and at a permalink page per stored id, but nothing led a reader from
today's report to yesterday's: the latest page was handed one narrative, and no read listed a run's narratives for a
reader. 8.20 registers one OPTIONAL member of a `latest` entry of §P3.4's `pages`, `recent`: the most narratives the
page lists, a count string from 1 to 50. A host gives the page's body the run's newest narratives, newest first, at most
that many, each by the page that serves it: the run's `dated` page at the address it was published under, or, where
the run has none, its `permalink` page at its stored id. The list is read through the audience and publication reads
that decide the narrative the page serves, in the scope that read is made in, with a read whose cost is that of the
bound, and a narrative a reader may not see is neither listed nor counted (§P3.4). §P4.128 adds four refusal classes:
`recent` on a `dated` or `permalink` entry (`narrative-page-recent-unfit`), a value that is not a count from 1 to 50
(`narrative-page-recent-invalid`), a run with no page its entries could lead to (`narrative-page-recent-unlinked`), and
a page they lead to whose audience is not the latest page's (`narrative-page-recent-audience`). It is additive: the
member was unregistered at 8.19, so a composition valid at 8.19 carries none, encodes byte for byte as before and is
valid at 8.20 with the same verdict and the same meaning, and a host serves its pages as before.

**8.20 → 8.21 lets a deployment sign the PostgreSQL fact stores in with a credential its host renews, additively.**
Until 8.21 a composition whose `FactStoreBackend` is `Postgres` (§P2.5), or whose `modelledFacts` names the `backend`
`postgres` (§P3.27), reached its database with the connection string its composition root supplies, so a database that
admits only a short-lived credential could be reached only with a stored password. 8.21 adds one setting to the
environment profile, `TOOLUP_FACT_STORE_SIGN_IN` (§P9.2), whose rule admits `connection-string`, the default, and
`renewed-credential`. Under the second the host signs both stores in with a credential its composition root obtains and
renews, refuses a connection string that carries a password beside it, and never signs in with a credential past its
renewal or with a password when a renewal fails. The setting carries the `relationalStore` demand (§P9.3). No member,
token, composition rule or refusal class is added. It is additive: a composition valid at 8.20 encodes byte for byte as
before and is valid at 8.21 with the same verdict and the same meaning, and a deployment that leaves the setting unset
signs in as before.

**8.21 → 8.22 lets a deployment set the PostgreSQL fact stores' schema mode, additively.** Until 8.22 a host that
composed a `Postgres` `FactStoreBackend` (§P2.5) or a `postgres` modelled store (§P3.27) with the default options
migrated the schema as each store started, so a deployment whose database role holds no right to change the schema could
not run them. 8.22 adds one setting to the environment profile, `TOOLUP_FACT_STORE_SCHEMA` (§P9.2), whose rule admits
`auto-migrate`, the default, and `verify-only`. Under the second both stores check that the tables the deployment
provisioned are present, refuse a missing one at start by name, and issue no statement that changes the schema. The
setting carries the `relationalStore` demand beside the sign-in (§P9.3). No member, token, composition rule or refusal
class is added. It is additive: a composition valid at 8.21 encodes byte for byte as before and is valid at 8.22 with the
same verdict and the same meaning, and a deployment that leaves the setting unset migrates as before.

**8.22 → 8.23 lets a composition declare a model its deployment hosts itself, additively, and refines one selector.**
Until 8.23 an `aiProvider` selection composed a provider that calls a model a third party runs, and a composition whose
deployment runs its own model server had no word for it: its contract demanded an outside inference service it does not
use. 8.23 registers the node kind `selfHostedModel` (§P3.29), a child of an `aiProvider` selection naming the server's
address, or the setting that carries it, the model's name, the digest of its weights, and optionally the secret the
server's key is held under and the abilities it is stated to have (§P2.37). Nine rules and their classes are added
(§P4.129 to §P4.137): a declaration under any other parent, a second declaration, an address or setting name a host
refuses, a model name it refuses, a malformed digest, a blank key name or a malformed list of abilities, another model
provider beside it, a funding beside it, and a start whose address setting gives the host no address. §P9.1's `slot:`
selector no longer selects an `aiProvider` selection that declares a self-hosted model, so such a composition demands no
inference service; one setting a composition names is added to §P9.5 for the address. It is additive: a composition
valid at 8.22 carries no `selfHostedModel`, since the kind was unregistered there, so it encodes byte for byte as before,
selects the selectors it selected, and is valid at 8.23 with the same verdict, the same demands and the same meaning.

**8.23 → 8.24 lets a deployment turn on live composition hot-swap, additively.** Until 8.24 a host refused every
swap of a composed component at run time, with no setting to allow it. 8.24 adds one setting to the environment profile,
`TOOLUP_COMPOSITION_HOT_SWAP` (§P9.2), whose rule admits `enabled`, `on`, `yes`, `disabled`, `no` and `off`; unset, it is
disabled. No member, token, composition rule or refusal class is added, and forge's two switches `CompositionHotSwap` and
`HealthStateTracking` join the settings the profile leaves unregistered. It is additive: a composition valid at 8.23 encodes
byte for byte as before and is valid at 8.24 with the same verdict and the same meaning.

**8.24 → 8.25 registers `ToolUp.KnowledgeStores.Postgres` in the composition and environment profile, additively.**
Until 8.25 a composition adopting the unified PostgreSQL + `pgvector` knowledge store had no registered companion slot,
backend knob, or environment-profile demand for it. 8.25 registers the `knowledgeStore` slot on `companionSelection.slot`
(§P2.3, bound to `IKnowledgeCatalogStore`), the `KnowledgeStoreBackend` knob on `configKnob.key` (§P2.5, `Blob` default
or `Postgres`), two protective settings in the environment profile — `TOOLUP_KNOWLEDGE_STORE_SCHEMA` (`auto-migrate` or
`verify-only`) and `TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE` (`halfvec` or `vector`) (§P9.2) — and a `relationalStore`
demand selected by `knob:KnowledgeStoreBackend=Postgres` carried by both settings (§P9.3), together with the Redis-free
multi-replica rule: composing `ToolUp.KnowledgeStores.Postgres` satisfies every `ReplicaCount > 1` RAG and knowledge-base
startup validator on PostgreSQL + `pgvector` alone, requiring no Redis cache or ingestion queue. No member, composition
rule, or refusal class is added. It is additive: a composition valid at 8.24 encodes byte for byte as before and is valid
at 8.25 with the same verdict and meaning.

**8.25 → 8.26 lets a deployment keep the recipients of one email from reading each other's addresses, additively.** Until
8.26 the `Smtp` sink of §P4.50 put every recipient of a send on the message's To line, with no setting to do otherwise.
8.26 adds one setting to the environment profile, `TOOLUP_SMTP_RECIPIENTS` (§P9.2), whose rule admits `to` and `bcc`;
unset, it is `to`, which addresses a message as before. No member, token, composition rule or refusal class is added. It
is additive: a composition valid at 8.25 encodes byte for byte as before and is valid at 8.26 with the same verdict and
the same meaning.

**8.26 → 8.27 lets a composition declare which run modes of a published model output each surface admits as a verified figure, additively.**
Until 8.27 a `modelledFacts` node (§P3.27) declared its backend and whether the assistant had its tools, without saying
whether a preview model output (`extendedPreview` or `refitPreview`) counted as verified on a published narrative or at
the chat answer gate. 8.27 adds two optional members on `modelledFacts` (§P3.27), `narrativeRunModes` (default
`approvedOnly`) and `assistantRunModes` (default `includingPreviews`), over one closed vocabulary (§P2.38,
`approvedOnly` and `includingPreviews`): `promoted` and `frozen` are approved outputs, admitted under both tokens, while
`extendedPreview` and `refitPreview` are previews, admitted only under `includingPreviews`. On narratives an unapproved
preview citation is refused under a named reason, and in chat a verified preview figure carries its run mode on the
verdict so the surface shows it. No composition rule or refusal class is added. It is additive: a composition valid at
8.26 encodes byte for byte as before and is valid at 8.27 under the two surface defaults.

**8.27 → 8.28 lets a grounded narrative declare which reference kinds it may cite, additively.** Until 8.28 a
`groundedNarrative` (§P3.4) could not state which reference kinds its publication check admits, so a composed
application could not opt one narrative into published model outputs (`mfact`) while keeping sibling narratives on the
default set without hand-written root code. 8.28 adds one optional member on `groundedNarrative` (§P3.4),
`referenceKinds`, over one closed vocabulary (§P2.39: `fact`, `calc`, `fcst`, `view`, `knowledge`, `mfact`), reducing
to `GroundedNarrativeDefinition.withReferenceKinds` (`ToolUp.Platform.Server`). When omitted, the definition states no
kinds and `GroundedNarrativeDefinition.defaultReferenceKinds` (`fact`, `calc`, `fcst`, `view`, `knowledge` — excluding
`mfact`) applies. When present, `referenceKinds` is non-empty, distinct, and must include `fact` (because every
grounded narrative always admits observed facts, so omitting `fact` would misstate the admitted set and spell the same
set a second way). One composition rule (§P4.138) and one refusal class (`narrative-modelled-facts-absent`) are added,
refusing a narrative that names `mfact` in a composition with no `modelledFacts` node; an unknown kind is
`token-unregistered` (§P2.39, §P3.0), and an empty list, a repeated kind, or a list omitting `fact` is
`narrative-malformed` (§P4.24). It is additive: every composition valid at 8.27 encodes byte for byte as before and is
valid at 8.28 with the same verdict and the same meaning.

## §P2. Token vocabularies

### §P2.1 `appRoot.base` — **closed**

| Token | Meaning |
|---|---|
| `serverApp` | A host that serves an application and bundles a client. |
| `publicRenderingServerApp` | A host that renders its surfaces server-side and bundles **no** client. |

A token outside this set is `token-unregistered`.

### §P2.2 `appRoot.layers` element — **closed**

| Token | Meaning |
|---|---|
| `ai` | Model-inference capability: binds the model-provider seam. |
| `rag` | Retrieval-augmented capability: `ai`, plus the embedding and vector-store seams. |
| `forms` | Form-definition and submission capability. |
| `peer` | Inter-deployment federation capability. |
| `extensions` | The host's own container-extension escape. |
| `knowledgeBase` | Document-ingestion capability: a knowledge base the model-inference tier answers from. Composes over `ai` (§P4.9). |
| `publicRendering` | Server-side rendering of published pages, stacked onto a `serverApp` host's own pipeline so one deployment serves its application and its pages (§P4.10). |

A token outside this set is `token-unregistered`.

### §P2.3 `companionSelection.slot` — **closed**

| Token | Seam |
|---|---|
| `aiProvider` | Model inference. |
| `embeddingProvider` | Text embedding. |
| `blobStorage` | Opaque object storage. |
| `authProvider` | Caller identity. |
| `notificationChannel` | Outbound notification delivery. |
| `vectorStore` | Vector retrieval. |
| `secretStore` | Secret material. |
| `auditSink` | Audit record emission. |
| `metricsSink` | Metric emission. |
| `jobScheduler` | Deferred and recurring work. |
| `dataSource` | External data retrieval. |
| `transactionalSink` | Out-of-band delivery of a message to a named recipient (email, SMS, push, a messaging app). Not `notificationChannel`, which is a publish-and-subscribe transport. |
| `artefactSigner` | The host's detached signatures, by which its grounding certificates are signed (8.16). |
| `knowledgeStore` | Unified knowledge-base catalog, narrative, chunk, queue, and embedding-cache store (8.25). |

A token outside this set is `token-unregistered`. `companionSelection.impl` is opaque and this
profile registers nothing for it (core §2.3).

**`artefactSigner`** says that the host signs its grounding certificates, and with which signer. Its `impl` is opaque,
as every slot's is. forge ships four signers, and each reduces to one builder: the in-process signer,
`DefaultArtefactSigner.create` in `ToolUp.ArtefactSigning`, which keeps its key pair in the composed secret store and
provisions it under its key id on first use (`ApplicationSigning.inProcess` describes it as a provider); and the three
key-management signers, `AwsKmsArtefactSigner.create` in `ToolUp.ArtefactSigning.AwsKms`,
`AzureKeyVaultArtefactSigner.create` in `ToolUp.ArtefactSigning.AzureKeyVault` and `GoogleCloudKmsArtefactSigner.create`
in `ToolUp.ArtefactSigning.GoogleCloudKms`, each over a key the service holds and never releases. The signer is
registered as the host's `IArtefactSigner` service. The fact tier's certificate issuer resolves it, and with none
composed refuses every certificate, as before; a fact tier's signed publication resolves the same service, so a
composition that selects a signer and publishes signed facts signs both with it. An `impl` naming no signer the
evaluator ships fails the build and is never refused on read (core §5.3). A signer stands only over a fact tier
(§P4.124), and a composition selects at most one (§P4.125).

**Which key.** A composition never carries a key, a key id or a key address, and **selecting a signer does not give a
deployment a key.** The key is the setting `TOOLUP_GROUNDING_CERTIFICATE_SIGNING_KEY` (§P9.2), as it has been since 8.9:

- A local loopback run that leaves the setting unset signs with an in-process development key, whichever signer the
  composition selects. It reaches no key-management service, and the key pair is provisioned in the composed secret
  store on first use.
- Any other run names its key in the setting, and **its start is refused without one**: a host whose fact tier signs
  with a composed signer does not start outside a local loopback run with the setting unset or blank. In any run, a
  host whose named key is not the key its signer reports does not start (§P9.2, §P9.6).

An evaluator does three things for both to hold. Where the setting is unset when the host starts, it composes the
in-process signer over a development key id of its own choosing in place of the signer `impl` names; where the setting
is set, it composes the signer `impl` names over the key the setting names, so that the signer reports that key. It
registers the signer as an instance, not through a factory, since forge's start-up check (`grounding-certificate-signer`)
compares the key a signer reports with the setting only for an instance and judges a factory's signer by its presence
alone. And it composes one signer. The check then refuses the in-process signer's start outside a local loopback run,
so a deployment that forgot the setting is refused rather than signing with a development key. forge's runtime makes no
substitution of its own: its check refuses a start, and the composition root decides which signer is composed.

**`aiProvider`** composes a provider that calls a model a third party runs, unless the selection declares a model its
deployment hosts itself (`selfHostedModel`, 8.23, §P3.29), in which case it composes forge's self-hosted provider for the
declared server and no other. The declaration decides which, not `impl`.

**`knowledgeStore`** selects the deployment's knowledge-base store (`IKnowledgeCatalogStore`). Its `impl` stays opaque,
as every slot's does. forge ships the blob default (`BlobKnowledgeCatalogStore` + `PersistentNarrativeStore` + in-process
RAG indexes) and the unified PostgreSQL + `pgvector` companion `ToolUp.KnowledgeStores.Postgres`
(`KnowledgeStoresCompose.withPostgresKnowledgeStores`, `withPostgresKnowledgeCatalog`, `withPostgresNarrativeStore`,
and `KnowledgeStoreMigrationCompose.withKbMigrateTask`), which replaces per-process vector/BM25 indexes, the in-process
ingestion queue, the in-process embedding cache, and blob catalog/narrative stores with one shared `NpgsqlDataSource` —
lifting every `ReplicaCount > 1` RAG and knowledge-base startup validator with zero Redis dependency. Existing blob and
split-Postgres deployments migrate into `ToolUp.KnowledgeStores.Postgres` via `toolup kb migrate` (`--operator-task
kb-migrate`), leaving raw uploaded binary originals in `IBlobStorage`.

### §P2.4 `moduleRef.view` — **closed**

| Token | Citation-bearing | Meaning |
|---|---|---|
| `bareFeliz` | No | The host's default client view technology. |
| `fuaranUI` | **Yes** | A typed-tree view, authored against a separately-specified UI contract. |
| `custom` | No | A view composed outside anything this composition types. |

`fuaranUI` is the profile's only citation-bearing token: a composition carrying it MUST carry a
`viewSpec` (core §5.4, §6). `bareFeliz` and `custom` MUST NOT carry one (`citation-unexpected`).

The asymmetry is deliberate and is a statement about what is knowable, not a convenience. A typed-tree
view is written against a contract that moves, so *which revision* is a question every such view
answers — badly, when it answers implicitly. The other two make no cross-specification claim at all,
so there is nothing for them to cite and an absent citation is a fact rather than a gap.

### §P2.5 `configKnob.key` — **open**, with a registered subset held to value grammars

The key space is **open**. A composition carries whatever settings its author needs, and enumerating
them would be specifying a host's configuration semantics in a wire document.

What this profile registers is the subset whose value it gives a meaning: settings that select between
composition modes, and settings a host of this profile reads and whose value two implementations must
read alike. Each registered key is held to exactly one **value grammar** from the closed set below, and a
registered key carrying a value its grammar does not admit is `knob-value-unregistered`. A value is
compared byte for byte: there is no case folding, trimming or other normalisation, so each admissible
value has exactly one spelling.

| Key | Grammar | Values |
|---|---|---|
| `ProcessProfile` | `enum` | `AllInOne`, `WebOnly`, `WorkerOnly` |
| `ConfigDriftDetection` | `enum` | `NoConfigDriftDetection`, `EnabledConfigDriftDetection` |
| `JobScheduler` | `enum` | `NoJobScheduler`, `InProcessJobScheduler` |
| `PeerSubstrate` | `enum` | `NoPeerSubstrate`, `EnabledPeerSubstrate` |
| `FactStore` | `enum` | `NoFactStore`, `EnabledFactStore` |
| `FactStoreBackend` | `enum` | `Blob`, `Postgres` |
| `KnowledgeStoreBackend` | `enum` | `Blob`, `Postgres` |
| `AuditLog` | `enum` | `NoAuditLog`, `EnabledAuditLog` |
| `ShareTokenStore` | `enum` | `NoShareTokenStore`, `EnabledShareTokenStore` |
| `TeamCreationPolicy` | `enum` | `PlatformAdminOnly`, `AnyAuthenticatedUser` |
| `EventStore` | `retention` | §P2.5.2 |
| `IncludePlatformDefaults` | `boolean` | §P2.5.3 |
| `PublicBaseUrl` | `origin` | §P2.5.4 |
| `DataIngestion` | `enum` | `NoDataIngestion`, `EnabledDataIngestion` |
| `DataSubjectRequests` | `enum` | `Disabled`, `sync:HardDelete`, `sync:Tombstone`, `sync:RetainPerCompliance` |
| `EncryptedBlobStorage` | `enum` | `NoEncryptedBlobStorage`, `SingleKeyResolver` |

**An unregistered key is legitimate and carries none of these rules** (core §8.2). It is a setting
the profile does not give a meaning, it is not refused, and an implementation preserves it exactly.
Flag-shaped settings conventionally carry the value `"enabled"`; nothing reads that on an unregistered
key, and no registered key admits it.

`configKnob.value` is opaque for an unregistered key and this profile registers nothing for it
(core §2.3, §5.8). A grammar is part of what recognising one key means (core §8.4): it constrains the value
of that key, and of no other.

#### §P2.5.1 `enum`

A value is exactly one of the names the key's row lists. The first name listed is the default: a
composition that does not carry the key is read as carrying it.

#### §P2.5.2 `retention`

Where the host's event log lives and how long it keeps an event. A value is exactly one of these forms:

| Form | Bound | Meaning |
|---|---|---|
| `InMemoryOnly` | — | The log is held in the host's process and does not survive a restart. The default. |
| `unlimited` | — | The log is persistent and keeps every event. |
| `ninetyDays` | — | The log is persistent and discards an event older than ninety days. |
| `byAge:<n>d` | 10675199 | The log is persistent and discards an event older than `<n>` days. |
| `byCount:<n>` | 2147483647 | The log is persistent and keeps the `<n>` most recent events. |

`<n>` is a positive decimal integer: one or more of the digits `0`–`9`, the first of which is not `0`,
and at most the form's bound. The bounds are the largest whole number of days a signed 64-bit count of
100-nanosecond ticks holds, and the largest signed 32-bit integer, so an implementation on either
representation holds every admissible value. Every form other than `InMemoryOnly` is persistent.

#### §P2.5.3 `boolean`

A value is exactly one of:

| Value |
|---|
| `true` |
| `false` |

#### §P2.5.4 `origin`

An absolute web origin: the scheme, host and port at which something is reached, and nothing else.

```
origin = scheme "://" host [ ":" port ]
host   = label *( "." label )        ; at most 253 characters
label  = 1 to 63 of a-z, 0-9 and "-", neither first nor last "-"
port   = a positive decimal integer with no leading zero, at most 65535,
         and not the scheme's default port
```

| Scheme | Default port |
|---|---|
| `http` | 80 |
| `https` | 443 |

So an origin carries no user information, no path — not even a lone trailing `/` — no query and no
fragment; its scheme and host are lowercase; and it states a port only when the port is not the scheme's
default. Each origin therefore has exactly one spelling. A host written as an address in the version 6
notation is not an origin under this grammar.

**What the six keys registered at 4.0 mean.** `AuditLog` selects whether the host keeps an audit trail
of the changes its users make. `ShareTokenStore` selects whether the host issues share tokens — signed,
revocable grants of access to one resource for a reader who need not be a user. `TeamCreationPolicy`
selects who may create a team: a platform administrator only, or any signed-in user. `EventStore` is the
retention of the host's event log (§P2.5.2). `IncludePlatformDefaults` selects whether the host composes
its own default modules beside the composition's; its default is `true`. `PublicBaseUrl` is the origin the
application's absolute links are built on; it has no default, and a composition that does not carry it
states no origin. Where a deployment's environment supplies or overrides a public origin, that is
deployment configuration the composition does not carry.

**What the three keys registered at 5.0 mean.** `DataIngestion` selects whether the host runs its
data-ingestion substrate: the ingestor that pulls records in from the data sources a deployment connects,
and the store of their configuration. Its default composes none.

`DataSubjectRequests` selects whether the host serves **data-subject requests** — a person's request to
export, or to erase, the personal data the application holds about them — and what erasure does.
`Disabled` serves none and is the default. A `sync:<policy>` value serves them, answering each request in
the call that makes it, and erases under `<policy>`:

| Policy | What erasure does |
|---|---|
| `HardDelete` | Removes each of the person's records entirely, breaking the history those records were part of. |
| `Tombstone` | Replaces each identifying field with a marker, keeping the record's shape and history, so the erasure itself stays discoverable. |
| `RetainPerCompliance` | Keeps every audit and event record a retention obligation requires, and redacts identifying content where it can. |

A request is authorised as the composition authenticates every other request the host serves.

`EncryptedBlobStorage` selects whether the host encrypts the blobs it stores, at rest, and under which key
arrangement. `NoEncryptedBlobStorage` stores them as written and is the default. `SingleKeyResolver`
encrypts every blob under one application-wide key that the host keeps in its secret store and creates on
first use. That store must outlive the deployment: losing the key leaves every encrypted blob unreadable.

`FactStore` selects the host's **fact tier** — a store of facts about subjects, which module-declared
fact tables (core §5.4) are written into. Its first value is the default, and the default composes
none: a composition that sets nothing has no fact tier, exactly as it had none before the key was
registered.

`FactStoreBackend` selects which store **backs** the fact tier `FactStore` composes: `Blob`, the
host's default store over its blob storage, or `Postgres`, a store over a relational database the
deployment provides. Its first value is the default, and a composition that sets nothing is backed
exactly as it was before the key was registered. Where the database is, and how the host reaches it,
is deployment configuration the composition does not carry.

### §P2.6 `moduleRef.factTables` grain element — **closed**

| Token | Meaning |
|---|---|
| `day` | One row per subject per calendar day. |
| `week` | One row per subject per week. |
| `month` | One row per subject per calendar month. |
| `quarter` | One row per subject per calendar quarter. |
| `year` | One row per subject per calendar year. |
| `snapshot` | One row per subject, describing its current state rather than a period. |

A token outside this set is `token-unregistered`. The calendar each grain is counted in is the
subject hierarchy's, which the composition does not carry; the grain says only which period a row
describes.

### §P2.7 `pageRef.audience` and `knowledgeCollection.audience` — **closed**

| Token | Who may read the page | Argument member |
|---|---|---|
| `public` | Anyone, an anonymous reader included. Such a page is discoverable: an evaluator may list it wherever it lists pages. | none |
| `authenticated` | Any reader the host's identity seam has identified. | none |
| `scope` | An identified reader holding at least one of the named roles. | `roles` |
| `client` | The one identified reader whose own scope is the named relationship. | `relationship` |
| `publication` | Only an identified reader holding at least one of the named reader roles, who reads the named publishing scope's content. A reader admitted only by such a page is admitted to nothing else the application serves; a user of the application who also holds a reader role keeps the rest of its access. | `readers`, `publishingScope` |

A token outside this set is `token-unregistered`. A page whose audience is anything but `public` is
**gated**, and a gated page is never discoverable: an evaluator that lists pages to anonymous readers
(an index, a feed, an export) does not list it. That is part of what the audience MEANS, which is why it
is stated here rather than left to each evaluator's enumeration surfaces.

`scope` names at least one role. An empty role set would be `authenticated` spelled a second way, and
a writer has one spelling for one meaning.

The same vocabulary says who may retrieve from a knowledge collection (7.9, §P3.21), each token read of the caller
whose turn retrieves as it is read here of a page's reader, with the same argument members.

`publication` (2.4) is for readers who need not be the application's users: a client's board, an
external group, the readers of one team's reports. A reader may also be a user: a user of the application who holds a
reader role reads the page and keeps the rest of its access, and a reader admitted only by a publication is confined to
it (§P3.3). Both of its members are NAMES, never identifiers. A
reader is a role name as the host's identity seam asserts it, so a directory group's identifier stays in
the deployment that maps it onto the role. The publishing scope is the composition's name for the scope
whose content the page reads, so the scope's identifier, which only a deployment knows, is bound there.
Unlike `scope`, holding an application role, a team membership or an administrative role admits nobody: a
`publication` page is read by the holders of its reader roles and by no one else.

### §P2.8 The fact tier's definitions — **closed**

The vocabularies a fact table's `definition` (core §5.4) and a unit's `metricDefinitions` range over.
Every slot below is closed: a token outside it is `token-unregistered`. A definition's `periodGrain`
ranges over §P2.6.

#### §P2.8.1 A column's `shape`

| Token | Every cell of the column is |
|---|---|
| `scalar` | A single decimal value. |
| `interval` | A low–high interval. |
| `distribution` | A named distribution of values. |
| `categorical` | A categorical label. |
| `series` | A reference to a stored series. |

A cell may always record that its value is absent; a shape constrains the values that are present.

#### §P2.8.2 A definition's `historyMode`

| Token | Across refreshes, the table |
|---|---|
| `appendByRun` | Keeps every committed refresh as a complete, attributable snapshot. |
| `replace` | Holds the latest values, rewriting a cell only when it changed. |

#### §P2.8.3 A disclosure's `class`

| Token | The cells are | `policy` |
|---|---|---|
| `surfaceable` | Admissible to an answer or an external door, subject to the composition's policy. | absent |
| `internal` | First-class inside computation and internal audit, and never an egress output. | absent |
| `restricted` | Governed by the named policy. | REQUIRED |

#### §P2.8.4 A definition's `requirement`

| Token | The table is |
|---|---|
| `required` | Part of the unit's output: the output is incomplete without it. |
| `optional` | Produced when the unit can; its absence is not a failure. |

#### §P2.8.5 A metric definition's `direction`

| Token | A movement is better when the value |
|---|---|
| `higherIsBetter` | Rises. |
| `lowerIsBetter` | Falls. |
| `neutral` | Has no natural polarity. |

#### §P2.8.6 A staleness object's `policy`

| Token | A value of the metric is fresh | `windowSeconds` |
|---|---|---|
| `freshFor` | For the window after it was recorded. | REQUIRED |
| `untilSuperseded` | Until a newer value supersedes it. | absent |
| `untilUpstreamChange` | Until an input it was computed from changes. | absent |

#### §P2.8.7 A metric definition's `recomputePolicy`

| Token | When an input of a recorded value changes, the host |
|---|---|
| `eager` | Recomputes it straight away. |
| `onQuery` | Recomputes it at the next read. |
| `manual` | Reports the change and recomputes nothing unbidden. |

Absent is the composition stating no policy, which a host reads as recomputing nothing unbidden.

#### §P2.8.8 A roll-up object's `kind`

| Token | Across one level of a hierarchy, the metric | `tolerance` |
|---|---|---|
| `additive` | Sums: a parent's value is its children's total, within the tolerance. | REQUIRED |
| `nonAdditive` | Does not sum (a ratio, an average, a share). | absent |

### §P2.9 `groundedNarrative.surface` — **closed**

The egress surface a grounded narrative is checked at before it is published: the door a fact's
disclosure stance is evaluated against for this narrative.

| Token | The surface |
|---|---|
| `retrieval` | Fact resolution into retrieval results or a prompt's context. |
| `toolResult` | A fact-reading tool returning facts to a model. |
| `narrativePublication` | Publishing a narrative that references facts to a surfaceable store. The surface a narrative is checked at unless the composition says otherwise. |
| `export` | A rendered document leaving the deployment. |
| `webhook` | An outbound fact-event payload. |
| `peerEgress` | An answer leaving the deployment across a federation seam. |
| `browse` | A reader browsing the fact base directly. |
| `teamPublication` | Publication into a team's shared space. |
| `email` | A figure in the body of a transactional email a host sends, such as a subscription's digest (7.7). |

A token outside this set is `token-unregistered`.

### §P2.10 `aiFunding.policy` — **closed**

Who pays for the model calls an `aiProvider` binding makes: the policy a host resolves each request's
provider under.

| Token | Who pays |
|---|---|
| `platformOnly` | The host. Every request is served by the host's own provider, on the host's key; a caller's own configuration is not consulted. |
| `permissiveWithPlatformFallback` | The caller where they have configured their own key, the host otherwise. |
| `strictBYOK` | The caller, always. A request whose caller has configured no key of their own is served by no provider; the host never pays. |

A token outside this set is `token-unregistered`.

### §P2.11 `pageRef.captures` value — **closed**

The type a page route's `{name}` capture declares. Each is a grammar over one path segment, free of
locale and culture.

| Token | A segment of this type is |
|---|---|
| `date` | An ISO 8601 calendar date `YYYY-MM-DD` that exists: four digits, `-`, two, `-`, two, naming a day of the proleptic Gregorian calendar from year 1. `2024-02-29` is one; `2023-02-29` and `2026-13-01` are not. |
| `slug` | One or more runs of lowercase ASCII letters and digits, joined by single `-`. No leading, trailing or doubled `-`. |
| `int` | An optional `-` then one or more ASCII digits, whose value is within the signed 32-bit range. No `+`, no point, no exponent; leading zeros are admitted. |

A token outside this set is `token-unregistered`.

### §P2.12 `referenceData.columns` type — **closed**

The type a reference dataset's column declares: how every cell of that column is read. Each is a grammar
over one field of the dialect (§P3.6), free of locale and culture.

| Token | A cell of this type is |
|---|---|
| `date` | An ISO 8601 calendar date `YYYY-MM-DD` that exists, by §P2.11's `date` grammar. |
| `integer` | An optional `-` then one or more ASCII digits, whose value is within the signed 64-bit range. No `+`, no point, no exponent; leading zeros are admitted. |
| `text` | Any field the dialect admits, the empty one included. |

A token outside this set is `token-unregistered`.

### §P2.13 `moduleRef.entities` field `level` — **closed**

The sensitivity of an owned entity's classified field (core §5.4). Ordered loosely from least to most
sensitive.

| Token | The field holds |
|---|---|
| `public` | Non-sensitive data, readable by anyone who can read the entity. |
| `confidential` | Internal or commercially confidential data that is not special-category data. |
| `financial` | Monetary or financial figures. |
| `regulatory` | Data attracting a specific compliance regime that is not itself personal data. |
| `pii` | Personally identifiable information, a pseudonymous identifier included. |
| `spi` | Special-category personal information. |

A token outside this set is `token-unregistered`. A level refuses nothing in a composition by itself: a
host carries every declared classification to the gates that act on a field when it is read and when it
leaves (§P3.7).

### §P2.14 `moduleRef.aiExposure` — **closed**

Whether a unit's data is reachable by a model through the host's cross-unit AI surface (core §5.4).

| Token | The unit is |
|---|---|
| `notQueryable` | Outside the AI surface: the surface lists none of its data and refuses every reach into it. |
| `queryable` | Inside the AI surface, for every caller the host's access control already admits to the unit. |

A token outside this set is `token-unregistered`. An absent `aiExposure` is `notQueryable` (§P3.7).

### §P2.15 `dataDelivery.mode` — **closed**

How a delivered source's data arrives (§P3.8).

| Token | The data arrives |
|---|---|
| `upload` | As a file a caller hands the named unit's own route, which stores it in the host's blob store and runs the host's ingestion over it. |
| `scheduledPull` | Pulled by the host, each listed table on the delivery's cadence, run as the delivery's principal (6.2). |
| `watched` | Ingested by the host once per object that lands at the delivery's location, a prefix inside the principal's own scope in the host's blob store, run as the delivery's principal (6.2). |

A token outside this set is `token-unregistered`.

### §P2.16 `moduleRef.disclosurePolicies` `mode` — **closed**

How a disclosure policy governs facts derived from the facts classified under it (§P3.9).

| Token | The policy |
|---|---|
| `plain` | Governs only the facts directly classified under it. |
| `taintPropagating` | Also governs every fact derived from one classified under it, until a declassification routine the composition declares (§P3.26) clears it. A derived fact no declared routine clears stays governed, so in a composition that declares no routine every derived fact does. |

A token outside this set is `token-unregistered`.

### §P2.17 `moduleRef.disclosurePolicies` `permitSurfaces` (element) — **closed**

The egress surfaces at which a fact classified under the policy may be disclosed directly. The set is
§P2.9's, read the same way:

| Token | The surface |
|---|---|
| `retrieval` | Fact resolution into retrieval results or a prompt's context. |
| `toolResult` | A fact-reading tool returning facts to a model. |
| `narrativePublication` | Publishing a narrative that references facts to a surfaceable store. The surface a narrative is checked at unless the composition says otherwise. |
| `export` | A rendered document leaving the deployment. |
| `webhook` | An outbound fact-event payload. |
| `peerEgress` | An answer leaving the deployment across a federation seam. |
| `browse` | A reader browsing the fact base directly. |
| `teamPublication` | Publication into a team's shared space. |
| `email` | A figure in the body of a transactional email a host sends, such as a subscription's digest (7.7). |

A token outside this set is `token-unregistered`. A surface absent from a policy's list is denied there;
the empty list is a sealed policy, denied at every surface. No surface means "a public page": publishing
to a page is `narrativePublication`. No surface implies another: a policy that permits `export` denies at
`email`, because permitting a document a reader downloads is not deciding to send its figures through a mail
provider, whose store sits outside the host's retention and audit controls.

### §P2.18 `reportTemplate.format` and `standingSubscription.format` — **closed**

The format a template's body is written in (§P3.11), and the format a subscription's report is rendered
to (§P3.14). The two slots range over one set.

| Token | The body is |
|---|---|
| `markdown` | Markdown text. |
| `html` | HTML text. |
| `pdf` | HTML text written for print, rendered to a paginated PDF (3.6). |
| `docx` | A word-processor document's bytes, in the Office Open XML WordprocessingML package (3.7). |
| `xlsx` | A spreadsheet workbook's bytes, in the Office Open XML SpreadsheetML package (3.7). |

A token outside this set is `token-unregistered`. `markdown`, `html` and `pdf` are the **text formats**: a
`pdf` template's body is HTML — filled exactly as an `html` template's is, then printed — so a PDF is a
rendering of a text body, not a body of its own. `docx` and `xlsx` are the **binary formats**: the body is
a vendor document's bytes, held as a content-addressed file (§P3.11), and a host fills each `{{key}}` token
in the document's own text. A host honouring a registered format composes a renderer for it; one that
cannot print, or cannot fill a word-processor document or a workbook, does not claim this profile version.

### §P2.19 `reportTemplate.placeholders` `kind` — **closed**

The kind of value a template's placeholder takes (§P3.11). What other members a placeholder carries
depends on its kind (§P4.51).

| Token | The placeholder takes |
|---|---|
| `text` | Prose. The one kind a producer fills with a narrative (§P4.47). |
| `number` | A number, rendered under the placeholder's OPTIONAL format hint. |
| `date` | A date, rendered under the placeholder's OPTIONAL format hint. |
| `image` | An image, whose MIME type is the placeholder's REQUIRED hint. |
| `table` | Rows of the placeholder's declared columns. |

A token outside this set is `token-unregistered`.

### §P2.20 `reportTemplate.placeholders` `columns` `kind` — **closed**

The kind of value a `table` placeholder's column takes. §P2.19's set less `table`: a table is never
nested in a table.

| Token | The column takes |
|---|---|
| `text` | Prose. |
| `number` | A number, rendered under the column's OPTIONAL format hint. |
| `date` | A date, rendered under the column's OPTIONAL format hint. |
| `image` | An image, whose MIME type is the column's REQUIRED hint. |

A token outside this set — `table` included — is `token-unregistered`.

### §P2.21 `factBrowse.mount` — **closed**

Which halves of a fact browse a host mounts (§P3.15).

| Token | The host mounts |
|---|---|
| `serverOnly` | The browse surface on the server and nothing in the client: a view of the application's own reads it. |

A token outside this set is `token-unregistered`. An absent `mount` is the surface and the client module that
browses it, together. A client module without the surface is not registered: it would call routes nothing serves.

### §P2.22 `pageRef.content` and `layoutRef.content` `mode` — **closed**

How a content entry's bytes reach the document a page or layout renders (7.1, §P3.18). The two slots range over one
set.

| Token | The bytes |
|---|---|
| `inline` | Enter the server-rendered document's head as an element of its own — a `<style>` for a `.css` file, a `<script>` for a `.js` one. No other file has an inline form (§P4.78). |
| `serve` | Are written to the host's public directory at `_declared/<node id>/<file name>` and served at that path; the document links a `.css` file and loads a `.js` one from there, and any other file is the page's own to reference. |

A token outside this set is `token-unregistered`.

### §P2.23 `clientShell.browserHistory` — **closed**

Whether the bundled client's views have browser history (7.2, §P3.1).

| Token | The bundled client |
|---|---|
| `hash` | Gives each view a URL in the fragment, adds a history entry per navigation, moves between views on Back and Forward, and restores the view a reloaded URL names. |

A token outside this set is `token-unregistered`. No token means "none": a client with no browser history is a shell
without the member.

### §P2.24 `datasetModel.measures.aggregate` — **closed**

The aggregate a measure takes over its column (7.5, §P3.19): the `Fuaran.Compute` aggregate of the same spelling.

| Token | The measure is |
|---|---|
| `sum` | The column's total. |
| `mean` | Its arithmetic mean. |
| `min` | Its least value. |
| `max` | Its greatest value. |
| `count` | How many rows carry a value. |
| `median` | Its median. |
| `stddev` | Its standard deviation. |
| `first` | Its first value, in row order. |
| `last` | Its last value, in row order. |
| `countDistinct` | How many distinct values it holds. |

A token outside this set is `token-unregistered`.

### §P2.25 `datasetModel.views.parameters.type` — **closed**

The type of a value a caller supplies to a view (7.5, §P3.19).

| Token | A call supplies |
|---|---|
| `string` | Text. |
| `integer` | A whole number. |
| `decimal` | A decimal number, held exactly. |
| `boolean` | `true` or `false`. |

A token outside this set is `token-unregistered`.

### §P2.26 `clientShell.adminArea` — **closed**

How the bundled client's sidebar presents its administration modules (7.6, §P3.1).

| Token | The bundled client |
|---|---|
| `separate` | Splits its sidebar into a product area and an administration area, and moves its built-in administration modules, led by the administration landing, into the second. |

A token outside this set is `token-unregistered`. No token means "inline": a client whose administration modules appear
as groups among the product's own is a shell without the member.

### §P2.27 `knowledgeCollection.sources.kind` — **closed**

Where a knowledge collection's documents come from (7.9, §P3.21).

| Token | The source | Argument member |
|---|---|---|
| `files` | Files the composition declares by path and content hash, which a host verifies before it serves and ingests once. | `files` |
| `uploads` | The container the deployment's users add documents to, under the host's ingestion and upload policy. | `container` |

A token outside this set is `token-unregistered`.

### §P2.28 `answerGate.mode` — **closed**

What a host does with the figures its assistant's answers state (7.15, §P3.22).

| Token | The host |
|---|---|
| `off` | Composes no answer gate: its assistant answers as one with no gate. A composition carrying no `answerGate` means this token. |
| `annotate` | Checks each figure an answer states against the facts the turn read, reports the verdict with the answer, and delivers the answer whole with a note naming the figures it could not verify. |
| `strict` | Checks as `annotate` does, and withholds each sentence carrying a figure it could not verify behind a flag that says why. |

A token outside this set is `token-unregistered`.

### §P2.29 A forecast declaration's vocabularies — **closed**

The vocabularies a `forecasts` node's declarations and its calendar range over (7.18, §P3.23). Every slot below is
closed: a token outside it is `token-unregistered`.

#### §P2.29.1 A declaration's `method`

| Token | The forecast is fitted as | Reads the calendar |
|---|---|---|
| `linearTrend` | `y = a + b·t` over the period index `t`, by least squares in closed form. It states no prediction interval and reads no event. | no |
| `linearTrendSeasonal` | The trend, a period-of-cycle indicator, the long-cycle flag and each event the declaration names, by least squares. It may state a prediction interval. | yes |
| `linearTrendWithEvents` | The trend and each event the declaration names, at least one, by least squares. It may state a prediction interval. | yes |

A method that reads the calendar is **fitted**. A forecast a host scores from a model it keeps elsewhere is not a
declaration, and no token names it.

#### §P2.29.2 A declaration's `period` and a calendar's `period`

| Token | One period is | Its label |
|---|---|---|
| `day` | A UTC calendar day. | `YYYY-MM-DD`, a day that exists, such as `2026-08-03`. |
| `isoWeek` | An ISO 8601 week, from its Monday. | `YYYY-Www`: the ISO week-numbering year, `-W`, and the week, `01` to the year's last, `52` or `53`, such as `2026-W32`. |
| `month` | A calendar month. | `YYYY-MM`, the month `01` to `12`, such as `2026-08`. |
| `quarter` | A calendar quarter. | `YYYY-Qn`, `n` from `1` to `4`, such as `2026-Q3`. |
| `year` | A calendar year. | `YYYY`, such as `2026`. |

A label's year is from 1900 to 2199, and a label is written in its grain's own form only. A point of a forecast's series
is a fact whose period is exactly one period of the declaration's grain. This is not §P2.6's vocabulary: a fact table's
grain says which period a row describes in its hierarchy's calendar, and a forecast's says which periods its series is
read in.

**A point summed from a finer grain (8.1).** A series that holds no fact at the declaration's grain may be read from a
finer grain the declaration's holds a whole number of: a `day` makes up every other grain, a `month` a `quarter` and a
`year`, a `quarter` a `year`, and an `isoWeek` none, since a week is a part of no month, quarter or year. Where the
series' facts are at such a grain and its metric's roll-up is `additive` (§P2.8.8), a point is the sum of the facts of
every finer period it spans, read from the coarsest such grain the series holds. A period is summed only when each
finer period it spans has exactly one fact, a single number; anything less is a gap, never a partial sum, so a period
still open is never read as history. A host refuses such a series by name when its metric's roll-up is not `additive`
or is not declared, when its facts are at a finer grain the declaration's holds no whole number of, and when they are
at a coarser grain, since a period is never split. A series holding any fact at the declaration's own grain is read at
that grain alone, as it was before 8.1.

#### §P2.29.3 A declaration's `errorMeasure`

| Token | The backtest error is | Stated as |
|---|---|---|
| `mae` | The mean absolute error of the rolling one-period-ahead backtest, in the forecast's own format. | `MAE` |
| `mape` | The mean absolute percentage error of that backtest, as a percentage. A history holding a zero actual has none, and the forecast is refused when it runs. | `MAPE` |

#### §P2.29.4 A rounding object's `mode`

| Token | A value exactly halfway between two at the declared places goes to |
|---|---|
| `halfEven` | The one whose last digit is even. |
| `halfAwayFromZero` | The one further from zero. |

#### §P2.29.5 A format object's `kind`

| Token | A point is shown | Argument member |
|---|---|---|
| `number` | As a plain number. | none |
| `percent` | Multiplied by 100, with `%`. | none |
| `currency` | As an amount in the ISO 4217 currency its argument names. | `code` |
| `scaled` | Divided by its scale and shown with the scale's word, such as `1.2 million`. | `scale` |

#### §P2.29.6 A format object's `scale`

| Token | A point is shown in |
|---|---|
| `thousand` | Thousands. |
| `million` | Millions. |
| `billion` | Billions. |

### §P2.30 `declassificationRoutine.operation` — **closed**

The operation a declassification routine (8.5, §P3.26) declares safe to disclose the output of: one a host computes
itself, from facts, under a version the composition can name.

| Token | The operation |
|---|---|
| `forecast` | The forecast operation: every forecast figure a host computes from a series of facts, and every fact kept from one. For a declared forecast (§P3.23) its version is the declaration's `name` and `version` joined by `@`, such as `units-trend@1`. |

A token outside this set is `token-unregistered`. The set is closed because a routine is the one way out of a
`taintPropagating` policy (§P2.16), and a composition may name only an operation whose version says what it computed.
An operation a composition or a unit names for itself, such as a defined table's `producingOperation`, is not in it.
Neither is a host's general evaluation of a pipeline its assistant composes: its one version is the evaluator's, which
says nothing about what a pipeline computes, so a routine for it would clear every pipeline a caller composes,
including one that copies a restricted figure unchanged.

### §P2.31 `declassificationRoutine.budget.epoch` — **closed**

How often a routine's budget (8.6, §P3.26) refills: the epoch each contributing party's count of crossings is kept for.

| Token | The count is kept |
|---|---|
| `perpetual` | Once, and never refilled, so the ceiling bounds every crossing the party makes through the routine. The default. |
| `daily` | Afresh for each UTC calendar day. |
| `monthly` | Afresh for each UTC calendar month. |

A token outside this set is `token-unregistered`. A refilling epoch is a weakening a composition chooses knowingly:
only `perpetual` bounds what a party's data discloses through the routine over the whole deployment, and under the other
two a patient caller spends the ceiling again in the next epoch.

### §P2.32 `declassificationRoutine.budget.withholdCharge` — **closed**

Whether a disclosure a routine's budget (8.6, §P3.26) reserved for, and the gate then denied, is charged.

| Token | A denied disclosure |
|---|---|
| `charged` | Is charged as a released one is. The default. |
| `free` | Is not charged: its reservation is returned. |

A token outside this set is `token-unregistered`. `charged` is the default because a denial is not silence: it says that
a party's restriction survived, and a caller that may vary its question and read that answer free of charge has an
oracle the budget was declared to close. `free` re-opens it, and is a weakening a composition chooses knowingly.

### §P2.33 `modelledFacts.backend` — **closed**

Which store keeps a composition's published model outputs (8.7, §P3.27).

| Token | The records are kept in |
|---|---|
| `blob` | The host's default store over its blob storage, beside and never under the fact tier's records. The default. |
| `postgres` | A store over a relational database the deployment provides, in a table of its own and never the fact tier's. |

A token outside this set is `token-unregistered`. Where the database is, and how the host reaches it, is deployment
configuration the composition does not carry, as it is for the fact tier's backend (§P2.5).

### §P2.34 `groundedNarrative.pages.form` — **closed**

How a page a narrative declares in its `pages` selects the narrative it serves (8.12, §P3.4).

| Token | The page serves | Capture |
|---|---|---|
| `latest` | The newest narrative the run published, in the reader's scope, as `page` alone serves it. | absent |
| `dated` | The narrative the run published under the address equal to the capture's value, as `pageCapture` selects it (7.13). | REQUIRED |
| `permalink` | The one narrative of the run stored under the id equal to the capture's value, whatever the run published after it. | REQUIRED |

A token outside this set is `token-unregistered`.

### §P2.35 `signedStart.profile` — **closed**

Which composition profile a host with a signed start runs under (8.17, §P3.28).

| Token | The host |
|---|---|
| `standard` | Refuses to start on any verdict but an affirmative one, and composes nothing else differently. The default. |
| `verified` | As `standard`, and meets the verified composition profile's other demands besides: the capability gate and the seam grants are mandatory, and an isolated compute job a backend cannot honour is refused before it is submitted. |

A token outside this set is `token-unregistered`.

### §P2.36 `signedStart.lowestLevel` — **closed**

The lowest verification level a host with a signed start serves under (8.17, §P3.28). The levels are ordered, and each
includes the ones above it in the table.

| Token | The start stands on |
|---|---|
| `attributed` | A seal that attributes the deploy record to the holder of a trusted key, and nothing more. The default: every verified seal meets it. |
| `isolated-signer` | A deploy record whose sealed bytes declare that it was sealed by a key that never left an isolated signing environment. |
| `runtime-quoted` | A runtime quote covering the running binary. A record cannot carry one, since it is written before the binary runs; only a provider the host composes to observe the running process can establish it at start, and a host that composes none never reaches this level and refuses. |

A token outside this set is `token-unregistered`.

### §P2.37 `selfHostedModel.abilities` element — **closed**

What the model server a `selfHostedModel` declares is stated to do (8.23, §P3.29). Each is off unless the declaration
names it.

| Token | The server |
|---|---|
| `tools` | Takes tool definitions and answers with tool calls. |
| `vision` | Takes image input. |
| `constrainedAnswers` | Constrains an answer to the JSON Schema a call sends. Without it the schema rides the system prompt; either way the host checks the answer against it. |
| `streaming` | Streams its reply. Without it a call that asks for a stream is served whole. |

A token outside this set is `token-unregistered`.

### §P2.38 `modelledFacts.narrativeRunModes` and `modelledFacts.assistantRunModes` — **closed**

Which run modes of a published model output a surface admits as a verified figure (8.27, §P3.27). A record whose run
mode is `promoted` or `frozen` is an approved output; one whose run mode is `extendedPreview` or `refitPreview` is a
preview.

| Token | The surface admits |
|---|---|
| `approvedOnly` | Approved outputs (`promoted` and `frozen`) only; a preview figure (`extendedPreview` or `refitPreview`) is refused. The default for `narrativeRunModes`. |
| `includingPreviews` | Both approved outputs (`promoted` and `frozen`) and previews (`extendedPreview` and `refitPreview`). The default for `assistantRunModes`. |

A token outside this set is `token-unregistered`.

### §P2.39 `groundedNarrative.referenceKinds` element — **closed**

Which reference kinds a grounded narrative may cite (8.28, §P3.4).

| Token | Meaning |
|---|---|
| `fact` | Observed facts (`NarrativeCitation.FactKind`); every grounded narrative always admits `fact`. |
| `calc` | Authorised calculations derived over observed facts (`AuthorisedCalculation.ReferenceKind`). |
| `fcst` | Declared forecasts fitted from observed facts (`DeclaredForecast.ReferenceKind`). |
| `view` | Dataset view slices over observed facts (`ViewCitation.ReferenceKind`). |
| `knowledge` | Context-only knowledge passages (`NarrativeCitation.KnowledgeKind`); grounds no figure. |
| `mfact` | Published model outputs (`ModelledFactCitation.ReferenceKind`), held in the `modelledFacts` store (§P3.27). |

A token outside this set is `token-unregistered`.

## §P3. Profile-only node kinds

All of them are declared by this profile and none exists in the core (core §5.9). A `core` reader
encountering one refuses it as `node-kind-unknown`, which is correct (core §8.3).

### §P3.0 The member grammar (8.0)

Every member of every kind below, and of every object a member holds, states its **type** and its **presence** in a
closed grammar, in the registry's `nodeKinds` and `shapes`. The tables of §P3 are the same members in prose, in the
registry's order; the registry is the rendering a tool reads, so a composition's members are checked against this
profile without a person reading the tables. A member is `{ "name", "type", "presence" }`, in that order, and carries
`refusedAs` where a fault in it is refused under a class of its own. Every form is below and no other is admitted;
the registry's `memberGrammar` enumerates the same forms.

| Type | A member of this type is |
|---|---|
| `string` | a JSON string |
| `booleanString` | the format's boolean spelling, `"true"` or `"false"` (core §4.5) |
| `countString` | a count string (§P3.23), alone or as `{ "countString": { "min", "max" } }` with either bound inclusive and either omitted |
| `decimalString` | a decimal string (§P3.23), alone or as `{ "decimalString": { "above", "atMost", "below" } }`, each bound a decimal string and each omitted when not stated |
| `citation` | a citation object, held to core §6 |
| `token` | `{ "token": <vocabulary> }`: a token of the vocabulary the registry's `tokens` names; with `"only"`, one of the listed tokens |
| `array` | `{ "array": <type> }`: a JSON array of the type; with `"nonEmpty": true`, at least one element |
| `map` | `{ "map": <type> }`: a JSON object from names to the type; with `"nonEmpty": true`, at least one member |
| `shape` | `{ "shape": <name> }`: a JSON object whose members are the named entry of the registry's `shapes` |

| Presence | The member is |
|---|---|
| `required` | carried |
| `optional` | carried or not; as `{ "optional": { "default", "rule" } }`, an absent member reads as `default`, which a writer omits and a reader admits written, and `rule` names the composition rule that decides further when it is carried |
| `oneOf` | `{ "oneOf": [<names>] }`: exactly one of the named members is carried |
| `when` | `{ "when": <condition>, "then": <presence>, "else": <presence> }`: the presence the condition selects, where `absent` says the member is not carried |

| Condition | Holds when |
|---|---|
| `present` | `{ "present": <member> }`: the member is carried |
| `member` | `{ "member": <member>, "in": [<values>] }`: the member is carried and is one of the values |
| `all` | `{ "all": [<conditions>] }`: every condition holds |

A shape is named by the path of the member that holds it, as a token vocabulary is: `forecasts.declarations` is the
object each entry of a `forecasts` node's `declarations` is, and its `method` ranges over the vocabulary
`forecasts.declarations.method`. A condition over a member whose token is outside its vocabulary is not judged: that
member is `token-unregistered` and no more (§P6). A constraint the grammar does not state — a blank name, an entry named
twice, a reference to another node, a bound set by another member — is a composition rule's, in §P4, and a presence the
grammar cannot state names the rule that decides it (`forecasts.calendar`, §P4.107).

**Which class a fault is refused under.** A fault is one of three: **absent**, a member the presence requires and the
node does not carry, or none of a `oneOf`; **unfit**, a member carried where the presence says `absent`, or two of a
`oneOf`; and **value**, a member carried with a value outside its type. A token outside its vocabulary is
`token-unregistered` (§P6). Every other fault is refused under the `refusedAs` of the member, or of the nearest member
whose value holds it, or of its kind: a class, or `{ "absent", "unfit", "value" }` naming one per fault. A fault for which
none of them names a class is a malformed node, and this profile names no class for it.

**A member a kind does not list is an unknown member**, which a reader ignores and does not re-emit (core §9.3). It is
never refused: refusing one would break every reader on the next additive version. A round-trip vector therefore
carries no unknown member, since it would not survive the round trip.

**Why this grammar and not JSON Schema.** The core publishes JSON Schema for its own kinds, and states three things that
schema cannot express: member order, the canonical encoding and identity across the tree. Member order is the canonical
encoding's (core §4.2), so a member list here is ordered and a JSON Schema's properties are not. JSON Schema is also an
open vocabulary: a tool reading it must implement whatever construct a schema uses (`anyOf`, `if`/`then`,
`patternProperties`, `unevaluatedProperties`, `$dynamicRef`), while every member here has one of nine types and one of
four presences, so a tool maps each member to one field without a validator. A token names the registry's own
vocabulary, so a vocabulary has one rendering rather than one per schema that copies it; and a fault names the class it
is refused under, which a schema cannot say. A JSON Schema can be derived from the grammar mechanically, and not the
reverse.

### §P3.1 `clientShell`

| Member | Type | Presence |
|---|---|---|
| `home` | array of home entry objects | OPTIONAL (6.5); absent when the shell declares none, never empty |
| `browserHistory` | profile token (§P2.23) | OPTIONAL (7.2); absent when the client has none |
| `adminArea` | profile token (§P2.26) | OPTIONAL (7.6); absent when administration modules appear inline |

A home entry object:

| Member | Type | Presence |
|---|---|---|
| `page` | string — the `id` of a `pageRef` in the same composition | REQUIRED |
| `title` | string | REQUIRED |
| `description` | string | OPTIONAL |

The composition's client-side shell: the navigation surface and toolkit the bundled client is framed
by. It is a leaf. A composition carrying one declares the root's `shortName` (§P4.55).

`home` is what the client's home page links to (6.5): one entry per published page, in the composition's order, each
shown under its `title` with its `description` and leading to the page it names. The array carries the composition's
order (core §4.6), and a host shows the entries in it. An absent member is a shell whose home page links nothing of the
composition's own; an empty array is refused, because "declares none" has one spelling. An entry is a link and never an
access grant: a reader who follows it meets the page's own audience (§P3.3).

`browserHistory` says whether the bundled client's views have browser history (7.2). Under `hash` a host gives its
client what §P2.23 states. An absent member is a client whose active view lives in its own state, which neither reads
nor changes the URL, and it reduces as it did before 7.2. A view's URL is an address and never an access grant: a reader
who opens one meets the view's own guard.

`adminArea` says whether the bundled client presents administration apart from the product (7.6). Under `separate` a host
renders the product area by default; gives the area switcher only to a caller whom the administration groups' own role
predicates admit, so a caller they refuse sees the product area alone and no switcher; keeps the caller's active team
across a flip between the areas; and flips to the administration area when a deep link opens an administration route.
An absent member is a client whose administration modules are groups among the product's own, and it reduces as it did
before 7.6. The member says nothing about who administers: that stays the deployment's roles, and the area is a way of
presenting what those roles admit, never a grant. A switcher shown to a caller is a convenience and never an access grant:
a reader who opens an administration route meets the route's own guard.

### §P3.2 `layoutRef`

| Member | Type | Presence |
|---|---|---|
| `name` | string | REQUIRED |
| `view` | profile token (§P2.4), `fuaranUI` only | OPTIONAL |
| `viewSpec` | citation object (core §6) | OPTIONAL when `view` is present, per §P2.4; absent otherwise |
| `content` | array of content entry objects (§P3.18) | OPTIONAL (7.1); non-empty when present |

Names a server-side rendering layout the composition selects. `name` MUST be non-empty. Its one
admissible child is the `entityReads` naming what it reads (§P3.10, §P4.1).

A layout carrying `view` is a typed tree: its frame is a view written against the cited UI contract,
rendered on the server, and the page it frames is rendered within it. `view` is `fuaranUI` when present
— a layout is rendered before any client runs, and a view composed outside anything this composition
types is what an absent `view` already says — and any other token is a malformed node. An absent `view`
is a layout the deployment writes itself, exactly as before 2.3.

`content` is the layout's declared content (7.1): files of its author's own that enter the document of every page it
frames, inlined or served as §P3.18 obliges.

The value space is deliberately **not** registered: which layouts exist is a property of a particular
deployment's own content, not of the evaluator family, and a closed list here would go stale on
somebody else's schedule.

### §P3.3 `pageRef`

| Member | Type | Presence |
|---|---|---|
| `route` | string | REQUIRED |
| `audience` | profile token (§P2.7) | REQUIRED |
| `roles` | array of string | REQUIRED when `audience` is `scope`; absent otherwise |
| `relationship` | string | REQUIRED when `audience` is `client`; absent otherwise |
| `readers` | array of string | REQUIRED when `audience` is `publication`; absent otherwise |
| `publishingScope` | string | REQUIRED when `audience` is `publication`; absent otherwise |
| `view` | profile token (§P2.4) | REQUIRED |
| `viewSpec` | citation object (core §6) | OPTIONAL beside a citation-bearing `view`, absent beside any other, per §P2.4, exactly as on a `moduleRef` |
| `title` | string | OPTIONAL |
| `layout` | string | OPTIONAL |
| `captures` | object: capture name → profile token (§P2.11) | OPTIONAL; non-empty when present |
| `content` | array of content entry objects (§P3.18) | OPTIONAL (7.1); non-empty when present |

A page the composition **publishes**: rendered server-side and served at `route`, to the readers
`audience` names. Its one admissible child is the `entityReads` naming what it reads (§P3.10, §P4.1). A `layoutRef` names a template a page is framed by; a `pageRef` is the
content and who may read it.

`route` is a `/`-separated path with no leading or trailing `/`. A segment written `{name}` captures one
path segment, so one page may serve a family of paths; every other segment is literal. `audience` is
REQUIRED rather than defaulting: who may read a published page is the question an access rule asks of
it, and a composition that never answered would read exactly like one that answered `public`.

A member the audience token does not take — `roles` beside anything but `scope`, `relationship` beside
anything but `client`, `readers` or `publishingScope` beside anything but `publication` — makes the
document say two things, and is refused as a malformed node.

`title` is the page's title. `layout` is the `name` of the `layoutRef` the page is framed by; a page
naming none is framed by the first `layoutRef` the composition declares. `captures` declares the type
of each named capture, its members in the order written: a capture it does not name is an untyped
segment, and an empty `captures` object is a malformed node — "no typed capture" has one spelling, the
absent member. `content` is the page's declared content (7.1), inlined into its document or served beside it as
§P3.18 obliges, after the content of the layout that frames it.

**A page's `id` is known to its layout (7.13).** The host gives the layout that frames a page the page's `id`, beside
the path it was served at, so a layout that renders a page's declared content addresses the page by its identity and
never by matching its route again. On forge it is `DeclaredPage.Id`, read off the framed page with `DeclaredPages.idOf`.

**What serving a page obliges.** Two things, both stated here because an evaluator that left them to
its own route matching would serve pages the composition never declared:

- **A typed capture is a match condition.** A path whose segment at a typed capture is not of the
  declared type (§P2.11) is not served by that page: matching continues with the next page, and a path
  no declared page serves is served by whatever the host serves for an unknown path — never by a page
  rendered for a value that does not exist.
- **A literal route segment takes precedence over a capture.** Where two pages' routes have the same
  number of segments, the evaluator tries them so that, at the first segment where they differ, the one
  whose segment is literal is tried before the one whose segment captures; pages equal on that test are
  tried in declaration order. So `insights/latest` is served by its own page whatever order it is
  declared in beside `insights/{date}`, and the capture still serves every other segment.

**What serving a `publication` page obliges (2.4).** Three things, because each is what separates a
reader from an application user:

- **Only the readers are admitted.** A reader holding none of `readers` is refused, whatever else it
  holds — an application role, a team membership, an administrative role.
- **The page reads the publishing scope, never the reader's.** The content a `publication` page serves
  is the content of the scope `publishingScope` binds, read on the reader's behalf.
- **A reader admitted only by a publication is confined to it.** A reader the host admits because it
  holds a publication reader role, and for no other reason, is refused every other gated page and every
  other surface the application serves to an identified caller. It is served the `public` pages and the
  `publication` pages naming one of its roles, and nothing else.

### §P3.4 `groundedNarrative`

| Member | Type | Presence |
|---|---|---|
| `displayName` | string | REQUIRED |
| `moduleId` | string | REQUIRED |
| `template` | string | OPTIONAL (7.10); absent when the narrative carries its own prompt and section plan |
| `pageRoute` | string | OPTIONAL |
| `principal` | string | REQUIRED |
| `title` | string | REQUIRED |
| `prompt` | string | REQUIRED without `template`; OPTIONAL beside it (7.10), a re-wording |
| `dependsOnMetrics` | array of string | REQUIRED; may be empty |
| `sections` | array of section objects | REQUIRED without `template`; OPTIONAL beside it (7.10), re-wordings, never empty |
| `allowsConjecture` | the format's boolean string, `"true"` or `"false"` | OPTIONAL (6.7); omitted when `"false"` |
| `tags` | array of string | REQUIRED; may be empty |
| `surface` | profile token (§P2.9) | REQUIRED |
| `onCommit` | array of string | REQUIRED; may be empty |
| `page` | string | OPTIONAL |
| `address` | string | OPTIONAL (7.13); absent when the narrative is published under no address |
| `pageCapture` | string | OPTIONAL (7.13); carried only beside `page` and `address` |
| `pages` | array of page entry objects | OPTIONAL (8.12); absent beside `page` (§P4.23), never empty |
| `cadence` | string | OPTIONAL; carried exactly when `runsAs` is (6.3, §P4.24) |
| `timeZone` | string | OPTIONAL (7.16); carried only beside `cadence` (§P4.24); absent when the cadence is read in UTC |
| `runsAs` | string | OPTIONAL; carried exactly when `cadence` is (6.3, §P4.24) |
| `triggers` | array of trigger objects | OPTIONAL (7.3); absent when no tolerance enqueues the run, never empty |
| `knowledgeReads` | array of string | OPTIONAL (7.11); absent when the narrative reads no knowledge, never empty |
| `referenceKinds` | array of profile token (§P2.39) | OPTIONAL (8.28); absent when the narrative uses the default set, never empty, distinct, and must include `fact` (§P4.24) |

A section object is `{ "id": string, "heading": string, "guidance": string }`, all three REQUIRED, in
that order.

A page entry object (8.12), its members in this order:

| Member | Type | Presence |
|---|---|---|
| `page` | string | REQUIRED; the `id` of a declared `pageRef` (§P4.22) |
| `form` | profile token (§P2.34) | REQUIRED |
| `capture` | string | REQUIRED when `form` is `dated` or `permalink`; absent beside `latest` (§P4.23) |
| `recent` | count string | OPTIONAL (8.20) when `form` is `latest`, from 1 to 50; absent otherwise (§P4.128) |

A trigger object, its members in this order:

| Member | Type | Presence |
|---|---|---|
| `table` | string | REQUIRED; the `id` of a declared fact table (§P4.24) |
| `metric` | string | REQUIRED; a metric that table carries as a scalar (§P4.24) |
| `denominator` | string | OPTIONAL (8.2); a second metric that table carries as a scalar, never `metric` (§P4.24); absent for no ratio |
| `level` | string | OPTIONAL (8.2); a level of the table's hierarchy above the table's own (§P4.24); absent for the figure cell by cell |
| `subjects` | array of string | OPTIONAL; absent for every subject of the table, never empty |
| `comparison` | string | REQUIRED; `previousDelivery`, or `daysBefore:` and a day count |
| `tolerance` | string | REQUIRED; `absolute:` or `relative:` and a decimal |

A **grounded narrative run** the composition registers: a report a model writes from the facts the
host holds, published only if every numeric claim in it is a reference to a current fact that the
surface may disclose. The node's `id` is the run's stable key. Its one admissible child is the
`entityReads` naming the owned entities it reads (§P3.10, §P4.1).

- `displayName` names the run to an operator; `title` is the published narrative's title and each
  section's `heading` its heading — structure the composition authors, never the model. `prompt` is the
  instruction the model works from, and each section's `guidance` what that section's prose covers.
- `moduleId` is the `id` of the `moduleRef` the narrative is attributed to, and `principal` the identity
  the run reads facts and publishes as. `pageRoute` is a route within that unit the stored narrative is
  attributed to; it is provenance and serves nothing.
- `template`, when present, names a **narrative template** the unit publishes (7.10): `<moduleId>/<templateId>`, the
  narrative's own `moduleId`, a `/`, and the template's id within that unit (§P4.24 states the grammar, §P4.96 the
  unit). A template is the unit's, published with it and versioned with it: it holds a prompt and a section plan,
  each section an `id`, a `heading` and a `guidance`, exactly as a narrative carries them. Its body is not in the
  composition. An evaluator resolves the reference against the version of the unit the application composes, which it
  holds beside the composition, and refuses a template that unit version does not publish (§P4.97). The template is
  **expanded** into the narrative the host runs: its prompt and its section plan, re-worded by what the composition
  gives, and every other member the composition's own. A re-wording is the one override a template admits, and it
  moves wording, never structure:
  - `prompt`, when given, is the prompt the run works from in place of the template's;
  - `sections`, when given, lists the sections whose guidance the composition re-words, each in the template's
    grammar for a section: its `id` is one the template declares, its `heading` that section's heading as the
    template states it, and its `guidance` the text that replaces the template's. Every section the template
    declares stays, in the template's order, and one the composition does not list keeps the template's guidance.

  What stays the application's is everything a deployment decides: `displayName`, `principal`, `title`, the metrics
  and tables that enqueue the run, `tags`, `surface`, `page`, `pages`, `cadence`, `timeZone` and `runsAs`, `triggers` and
  `allowsConjecture`, and the narrative's children. Without `template`, `prompt` and `sections` are the narrative's own
  and every rule reads as before 7.10.
- `dependsOnMetrics` are the ids of the registered metrics the narrative is written from. A host
  re-runs the narrative when a fact of one of them changes under a resolved request scope. Empty means
  the run reacts to no fact change.
- `onCommit` are the ids of declared fact tables whose committed write enqueues the run, under the
  scope the commit was made in. A commit made off any resolved scope enqueues nothing: a run over an
  unresolved scope could cite nothing a reader cares about. Empty means no commit enqueues it.
- `page`, when present, is the `id` of a `pageRef` that serves the run's latest published narrative to
  the readers that page's audience admits, in each reader's own scope; with `pageCapture` (7.13), the narrative
  published under the address the request names instead.
- `address`, when present (7.13), names the function in the application's own code that computes the address each run's
  narrative is published under, in §P3.20's grammar for `seed`: a fully-qualified name the profile carries and does not
  resolve, so a name the application does not define fails the application's build. The host calls it when the run
  starts, under the run's scope and principal and before the model drafts anything, so a run that a later delivery
  overtakes keeps the address it started with; an address the function cannot compute, or a blank one, fails the run
  and publishes nothing. The address is the application's because which day a report is for is a decision about its
  data that no vocabulary can carry: a Monday briefing is addressed by its Monday, whatever day it is published.
- `pageCapture`, when present (7.13), is the name of a `{name}` capture of the `page`'s route (§P4.23). A request for
  that page serves the narrative the run published under the address equal to the capture's value: a value no run
  published under is served as a path no declared page serves is (§P3.3) to a reader the page's audience admits, and a
  reader the audience refuses is refused exactly as on a page at a literal route, so the answer never says whether
  something was published there. On forge it is `ServedNarrative.Capture`, read through the same publication read and
  audience gate as the latest narrative.
- `pages`, when present (8.12), is the set of pages the run is served on, each entry naming a `pageRef` by its `id` and
  the `form` (§P2.34) in which that page selects the narrative it serves. A `latest` page serves the run's newest
  narrative, as `page` alone does. A `dated` page serves the narrative the run published under the address equal to the
  value of its `capture`, a `{name}` capture of the page's route, exactly as `pageCapture` selects it. A `permalink` page
  serves the one narrative of the run stored under the id equal to that value, published with an address or without one,
  whatever the run published after it: the id is the one a host gives the narrative when it stores it, so a permalink
  outlives the next run, and an id another run's narrative is stored under, one stored in another scope and one naming
  nothing are all missing alike. Each page is served to the readers its own audience admits, in each reader's own scope,
  and answers a value that selects nothing, and a reader its audience refuses, as a `dated` page does. One run serves at
  most one page of each form (§P4.23). The set is the single-page members said another way: a narrative carries
  `page`, with `pageCapture` beside it, or `pages`, never both (§P4.23). Entries are kept in the order written, which
  carries no meaning, since each page is served at its own route. On forge each entry is a `DeclaredPage` whose
  `ServedNarrative.Capture` is absent for `latest`, `NarrativeCapture.ByAddress` over the capture for `dated`, and
  `NarrativeCapture.ById` over it for `permalink`.
- `recent`, when present on a `latest` entry (8.20), is the most narratives the page lists beside the one it serves: the
  run's newest, newest first, each by the path of the page that serves it, the address it was published under, if
  any, and when it was published, and nothing it says. The page an entry leads to is one whose route carries no
  capture but the entry's (§P4.128): the run's `dated` page where it is such a page, at the address the narrative was
  published under, and otherwise its `permalink` page, at its stored id. One address is listed once, for
  the newest narrative published under it, which is the one its `dated` page serves, and a narrative whose address or
  id that page's route does not admit is not listed. The list is read for a reader exactly where the narrative the
  page serves is read: in the reader's own scope once the page's audience admits the reader, or, for a `publication`
  page, under its publishing scope once its audience admits the reader (§P2.7), the read recorded in that scope's audit
  trail as the narrative read is, naming each page listed. A reader the audience refuses is listed nothing, and
  nothing is read for it. A narrative of another scope or of another run is never listed and never counted, so the
  list holds the bound's number whenever the reader's own scope holds that many, and its length, order and entries say
  nothing of what the reader may not see. The read costs
  what the bound does, however much the run has published: a host asks its store for the run's newest narratives, the
  bound's number, and asks again for a wider window only while superseded addresses leave the list short, never for
  more than four times the bound, so a run whose newest narratives mostly re-publish one address lists fewer. On forge
  it is `ServedNarrative.Listing`, a `NarrativeListing` whose `Bound` is the value, and the page's body is given the
  list as `ListedNarrative` values.
- `cadence`, when present, is a five-field cron expression (§P4.62) on each tick of which the host runs the
  narrative, as the `subscriptionPrincipal` named by `runsAs` (6.3): the run reads and publishes in the scope
  the host's resolver maps that principal to, exactly as a pull or a watch runs as one (§P3.8). A schedule has
  no request whose scope it could inherit, so a cadence without a principal names no scope to run in, and a
  principal without a cadence names nothing to run. A cadence is a trigger beside `dependsOnMetrics` and
  `onCommit`, never instead of them: a run may be scheduled and triggered by a change at once.
- `timeZone`, when present (7.16), names the zone whose wall clock the `cadence` is read on (§P4.49, §P4.103); without
  it the cadence is read in UTC, as before 7.16.
- `triggers`, when present, holds the standing questions a host asks when a unit of work moves a trigger's `table`
  (7.3): whether `metric`, in the newest period the table holds a fact of it for, has moved beyond `tolerance` against
  `comparison`, for any subject `subjects` selects. If so the host enqueues the run, under the scope that unit of work
  resolved, naming the subjects that moved; if not, it enqueues nothing and records no refusal. A unit of work enqueues
  the run at most once, however many of its triggers fire, naming every move. A trigger is a cause beside the others,
  never instead of them. Each one's grammar:

  - `comparison` is `previousDelivery`, the latest earlier period the table holds any fact of the metric for, or
    `daysBefore:<n>`, the period exactly `n` days before the newest, `n` a whole number from 1 to 3660 with no leading
    zero. When the table holds no such period there is nothing to compare, and nothing is enqueued.
  - `tolerance` is `absolute:<d>`, a move's size in the metric's own unit, or `relative:<d>`, that size over the
    magnitude of the compared figure, so `relative:0.1` is ten per cent. `<d>` is a non-negative decimal: digits with no
    leading zero but a lone `0`, optionally a point and more digits. A move is beyond the tolerance only when strictly
    greater, so `absolute:0` admits any move. Under `relative`, any move from a compared figure of zero is beyond the
    tolerance, and zero to zero is no move.
  - `subjects` are subject paths, each level joined by `>`, through `level` when the trigger names one. No entry is
    blank, and none appears twice. A subject with no fact at either period, or with a recorded absence at either, has
    not moved: an absence is never a zero.
  - `level` and `denominator` (8.2) name a derived figure in place of the metric as each cell states it. With `level`
    the figure is the metric summed to that level: one figure per subject at the level (the path through it, so every
    level above it is kept), the total of the table's cells beneath it, and a recorded absence in any of those cells is
    an absence of the total. With `denominator` the figure is the metric over the denominator, cell by cell, or each
    summed to `level` and the totals divided. A denominator that is zero, or absent at a period, gives no figure there:
    the subject has not moved, and a host says so where it says why nothing was compared. It never divides by it. The
    newest period is the newest the table holds a fact of `metric` for. A host tells the run it enqueues which figure
    moved, for which subject and between which periods; no one fact states a derived figure, so the run reads the
    cells it is derived from.
- `allowsConjecture`, when `"true"`, permits the run to state a hypothesis the facts do not establish (6.7). A host
  publishes such a statement only marked as a conjecture, distinct from the narrative's grounded prose, and the mark
  does not relax the publication check: a conjecture carries no number, and every number the narrative states
  elsewhere is still a reference to a current fact the surface may disclose. Absent, the run states only what its
  facts support and a host offers the model no way to mark a conjecture. Whether a report may carry a hypothesis is
  part of what it promises its readers, so it is the composition's to state and is attested with the rest of the
  node, never switched on by host code the composition does not show.

  The member has one written spelling for each meaning. A writer writes `"true"`, and omits the member when the
  narrative may not conjecture; it never writes `"false"`. A reader reads an absent member as `"false"`, and reads a
  present `"false"` — one of the two spellings §4.5 of the core admits for a boolean-valued member — as the same
  absence, so it re-encodes without the member. Any other spelling, a JSON literal among them, is refused as
  `boolean-spelling-invalid` (core §4.5).
- `knowledgeReads`, when present, names the knowledge collections the narrative reads (7.11): each entry the `id` of a
  declared `knowledgeCollection` (§P4.98) whose audience admits the readers the narrative reaches (§P4.99). A host
  gives the run a way to read passages from those collections' declared files and, for an `uploads` collection (8.3),
  from the documents uploaded to the scope the narrative runs in, and from nothing else; and the narrative may cite a
  passage it read to say why a figure moved, as a reference of the kind `knowledge`. A passage of a declared file is
  `knowledge:<collection id>/<document id>@<version>#<locator>`, the passage at `locator` in that version of the
  document. The publication check resolves such a reference as it resolves any declared reference: **current** while
  the composition declares the bytes of that version of the document, **superseded** when the document moved to a later
  version or the composition now declares other bytes for its file, naming the version that replaced it, **withheld**
  when the collection's audience does not admit the identity the narrative publishes as, and **unresolved** otherwise.
  A passage of an uploaded document (8.3) carries its own pin, since the composition pins no uploaded bytes:
  `knowledge:<collection id>/<document id>@<version>~<content hash>#<locator>`, the content hash being the 64
  lower-case hexadecimal digits of the SHA-256 of the raw bytes the upload recorded. It is **current** while a live
  uploaded document of that id, in the scope the narrative runs in, holds those bytes at that version; **superseded**
  when a later version of the document replaced them, naming that version with its content hash; **withheld** as
  above; and **unresolved** otherwise, a removed document included. Each source has one spelling: a reference to a
  `files` collection carries no content hash, and one to an `uploads` collection always does. A document a host keeps
  without the hash of its bytes, a note or a stored narrative, is not offered and not cited. A passage gives context and
  is never a figure: a number whose only citation is a `knowledge` reference is refused, and so is a chart drawing its
  values from one, however the reference resolves. Every number is still a reference to a current fact the surface may
  disclose. Absent, the run is given no way to read knowledge and its narrative cites none, exactly as before 7.11.

  On forge the member reduces to `AICompose.withKnowledgeReads` (`ToolUp.KnowledgeBase.Server`), which gives the run
  the tool `read_knowledge` over those collections; the `knowledge` reference kind is registered with the collections
  (§P3.21).
- `referenceKinds`, when present (8.28), names the reference kinds (§P2.39) the narrative may cite: never empty, each
  kind named once, and must include `fact` (§P4.24). A narrative that omits `referenceKinds` states no kinds, so
  forge's default (`GroundedNarrativeDefinition.defaultReferenceKinds` in `ToolUp.Platform.Server`: `fact`, `calc`,
  `fcst`, `view` and `knowledge`, excluding `mfact` and any custom `ICitableReferenceKind`) applies. When present, the
  member reduces to `GroundedNarrativeDefinition.withReferenceKinds` (`ToolUp.Platform.Server`), setting the exact
  reference kinds admitted. Because every grounded narrative always admits observed facts (`fact`), a present
  `referenceKinds` list must include `fact` so the wire list matches the admitted `ReferenceKinds` set one-to-one
  without spelling the same set two ways: listing all six tokens produces the same `ReferenceKinds` set as
  `GroundedNarrativeDefinition.withCitableReferenceKinds [ ModelledFactCitation.ReferenceKind ]`, while listing a
  narrower subset such as `["fact"]` excludes the omitted default kinds. The grounding gate refuses any citation whose
  kind is outside the narrative's admitted `ReferenceKinds` under `GroundingOffenceReason.UndeclaredReferenceKind`,
  and the runner withholds tools that yield only refused kinds. Naming `mfact` requires a `modelledFacts` node in the
  composition (§P4.138).

None of `dependsOnMetrics`, `onCommit` and `triggers` narrows what the run READS of the facts, and `knowledgeReads`
names knowledge, never facts. The model reads every fact its
scope holds through the host's fact-reading tools, under each fact's disclosure stance; a member that
claimed a narrower read would claim a restriction this profile cannot oblige a host to enforce.

An absent required array is a malformed node, and so is a non-string entry: "depends on no metric" is
written `[]`, one spelling for one meaning.

### §P3.5 `aiFunding`

| Member | Type | Presence |
|---|---|---|
| `policy` | profile token (§P2.10) | REQUIRED |
| `keyEnv` | string | REQUIRED under `platformOnly` and `permissiveWithPlatformFallback`; absent under `strictBYOK` (§P4.26) |

**Who pays** for the model inference the `companionSelection` holding it binds. It is the child of an
`aiProvider` selection and of nothing else (§P4.1), and a leaf. A selection that declares a model its deployment hosts
itself carries none (§P4.136).

- `policy` says who pays (§P2.10).
- `keyEnv`, when present, names the **environment variable** the host's own key is read from when the
  host starts — the entry a deployment's environment contract (§P9.5) declares. It names a place, never a
  value: no key is ever carried by a composition. A caller's own key is read from the composition's
  secret store, under the name that caller's provider configuration records, so no member names it.

`keyEnv` is absent exactly when the host never pays. Its presence beside a policy under which the host
pays is §P4.26's rule rather than this table's, because the two members are read together.

### §P3.6 `referenceData`

| Member | Type | Presence |
|---|---|---|
| `source` | string | REQUIRED |
| `contentHash` | string | REQUIRED |
| `columns` | array of column objects | REQUIRED; never empty (§P4.32) |

A column object is `{ "name": string, "type": profile token (§P2.12) }`, both REQUIRED, in that order.

A **reference dataset** the composition declares: authoritative tabular data the host loads, verifies and
reads, and never writes. The node's `id` is the dataset's identifier — the name a subject definition's
`calendar` gives it (§P4.33). It is a leaf.

- `source` is the dataset's file: a relative path under the application's root (§P4.32).
- `contentHash` is `sha256:` followed by the 64 lower-case hexadecimal digits of the SHA-256 of the
  file's **raw bytes** — before any decoding, so two files that differ in a byte order mark or a line
  separator are two datasets.
- `columns` are the dataset's columns, in order.

**The dialect.** The file is UTF-8 text, one record per line, lines separated by LF or CR LF, the last
line's separator optional. Lines BEFORE the header whose first character is `#` are comments: they are
hashed with the rest of the file and otherwise ignored, so a dataset can say where its bytes came from
inside the bytes the hash pins. The first line that is not a comment is the header: the column names, in
`columns` order, separated by `,`. Every further line is one record of one field per column, separated by
`,` — a `#` there is an ordinary character. There is no quoting, so no field carries a `,`, a `"` or a
line separator. A blank line is a record of one empty field.

**What serving obliges.** Before it serves anything, a host reads every declared dataset and refuses to
start when the file is absent, its bytes do not hash to `contentHash`, its header is not the declared
names in order, a record's field count is not the column count, or a cell does not read as its column's
type (§P2.12). A host never serves over a dataset other than the one the composition declares, so
replacing a dataset is a change to the composition — the file, and the hash that pins it — and to
nothing else.

### §P3.7 What a unit's owned entities and AI exposure oblige *(the `moduleRef` members of 3.1)*

`entities` and `aiExposure` are core `moduleRef` members (core §5.4); this section states what a host of
this profile does with them. An **absent `aiExposure` is `notQueryable`**: a unit reaches a model through
the host's cross-unit AI surface only when its composition says so, never as a side effect of being
composed. A host honours the declared exposure exactly: a `notQueryable` unit's data is listed to no model
and every reach into it is refused; a `queryable` unit's data is reachable, under the host's access
control, by every caller already admitted to the unit. A host carries every classified field to its read
and egress gates with the field's level, audit flag and key, and invents no classification the
composition does not state. A host that would let the AI surface reach a unit owning an entity whose
disclosure class is not `surfaceable` refuses to start, naming the unit and the entity; a composition
meeting §P4.35 never reduces to one.

### §P3.9 What a unit's disclosure policies oblige *(the `moduleRef` member of 3.3)*

`disclosurePolicies` is a core `moduleRef` member (core §5.4); this section states what a host of this
profile does with it. A host registers every declared policy with the gate that decides a fact's
disclosure at each egress surface, so a fact whose disclosure is `restricted` under a declared policy is
disclosed at exactly the surfaces that policy permits and denied at every other. A **`restricted` policy
reference no unit declares is denied at every surface**: an unrecognised policy never fails open, and a
host neither refuses the composition for it nor invents a stance for it. A policy's `contributorScope`
names the contributing party it belongs to, a data-provenance fact a caller can never assert; a host
carries it unchanged.

A host registers every declared `declassificationRoutine` (§P3.26) with the same gate, beside the declared policies. A
fact derived from one classified under a `taintPropagating` policy inherits that policy, and what it inherits no longer
withholds it where a declared routine clears every policy it inherits: the routine for the operation that derived it,
at a version the routine names (any version, when it names none). The routine clears a policy with no
`contributorScope`, and one with a `contributorScope` only when its `acceptingScopes` names that party, so one party's acceptance never releases
another's data. The same holds of a figure a host computes from facts and never stores, such as a forecast: it is
decided as a fact computed from the same facts by the same operation would be. A derived fact no declared routine
clears stays governed by every policy it inherits, so a composition that declares no routine is decided exactly as it
was before 8.5. A host registers no policy and no routine for a composition that selects no fact tier, because there
is no gate for either to govern.

### §P3.8 `dataDelivery`

| Member | Type | Presence |
|---|---|---|
| `source` | string | REQUIRED |
| `mode` | profile token (§P2.15) | REQUIRED |
| `module` | string | REQUIRED for an `upload`; absent for any other mode (6.2, §P4.57) |
| `principal` | string | REQUIRED for a `scheduledPull` and a `watched` delivery; absent for an `upload` (6.2, §P4.57) |
| `cadence` | string | REQUIRED for a `scheduledPull`; absent for any other mode (6.2, §P4.57) |
| `timeZone` | string | OPTIONAL (7.16) for a `scheduledPull`, absent when the cadence is read in UTC; absent for any other mode |
| `location` | string | REQUIRED for a `watched` delivery; absent for any other mode (6.2, §P4.57) |
| `tables` | array of string | REQUIRED for a `scheduledPull`, never empty; absent for any other mode (6.2, §P4.57) |

A **delivery**: how the data of the source named by `source` — the `id` of a `connectorRef` — arrives. An
`upload` names the `moduleRef` whose own route serves it in `module`. A `scheduledPull` and a `watched`
delivery are run by the host itself, as the `subscriptionPrincipal` named by `principal`: a pull reads each of
`tables` from the source on `cadence`, read on the wall clock of the zone `timeZone` names when it is present and in UTC
otherwise (7.16, §P4.49), and a watch ingests, once, each object that lands at `location` — a prefix
inside the principal's own scope in the host's blob store. A host seeds the source's configuration at the
principal's scope, so neither carries a scope of its own. It is a leaf.

The route is the unit's: it lives in the unit's body, which the composition carries opaquely, and a host
emits no endpoint for a delivery. What the declaration obliges is the composition the route needs — the
source configured for the host's ingestion and, for an `upload`, the blob store the file lands in and a
connector that reads it; for a pull or a watch, the principal, the scheduler it runs on and a connector the
host can run it through — which §P4.36–§P4.39 and §P4.57–§P4.61 check. A host that cannot honour a delivery's mode says so
rather than serving it as declared.

A delivery says how data arrives and nothing about what its arrival triggers: what a committed arrival
enqueues is stated by the node that consumes it, never by the delivery.

### §P3.10 `entityReads`

| Member | Type | Presence |
|---|---|---|
| `reads` | array of edge objects | REQUIRED; may be empty |

An edge object is `{ "module": string, "entity": string }`, both REQUIRED, in that order: `module` is the
`id` of a `moduleRef` and `entity` the `name` of an entity that unit owns (core §5.4's `entities`).

The **owned entities a surface reads**, as typed edges. It is the child of the surface it describes — a
`pageRef`, a `layoutRef`, a `groundedNarrative`, or a `companionSelection` whose `slot` is `vectorStore`
or `embeddingProvider` (§P4.1) — and a leaf. An empty `reads` declares that the surface reads no owned
entity, which is a real stance; the node's absence is the one spelling of "the surface says nothing about
what it reads", exactly as before 3.4.

**What it obliges.** An edge is checked by the composition (§P4.42–§P4.44) and honoured by the
composition's author: none of the surfaces it hangs from carries a read scope a host of this profile
could hold it to, so a host reads the node, enforces nothing from it, and invents no restriction it does
not state. A model-facing tool a unit's body registers states its edges in that body (the module
document's `reads`), where the composition meets the body rather than in this tree.

### §P3.11 `reportTemplate`

| Member | Type | Presence |
|---|---|---|
| `displayName` | string | REQUIRED |
| `format` | profile token (§P2.18) | REQUIRED |
| `body` | string | REQUIRED for a text body; absent for a binary one |
| `source` | string | REQUIRED for a binary body; absent for a text one (3.7) |
| `contentHash` | string | REQUIRED for a binary body; absent for a text one (3.7) |
| `placeholders` | array of placeholder objects | REQUIRED; may be empty |

A placeholder object is, in this order:

| Member | Type | Presence |
|---|---|---|
| `key` | string | REQUIRED |
| `displayName` | string | REQUIRED |
| `kind` | profile token (§P2.19) | REQUIRED |
| `hint` | string | REQUIRED on an `image` placeholder; OPTIONAL on a `number` or `date` one; absent otherwise (§P4.51) |
| `columns` | array of column objects | OPTIONAL on a `table` placeholder, never empty; absent otherwise (§P4.51) |
| `required` | the format's boolean string, `"true"` or `"false"` | REQUIRED |

A column object is `{ "key": string, "displayName": string, "kind": profile token (§P2.20), "hint":
string }`, in that order, the first three REQUIRED and `hint` OPTIONAL.

A **report template** the composition declares: the document a report is rendered into. The node's `id`
is the template's id. It is a leaf. Its body is written in `format` and holds each placeholder as a
`{{key}}` token; a host renders a report by substituting each placeholder's value for its token. A
`required` placeholder is one a render refuses to proceed without.

The body takes one of two forms, and a node carries exactly one of them; a node carrying both, or
neither, is a malformed node.

- A **text body** is `body`, the template's text.
- A **binary body** (3.7) is a file: `source`, a relative path under the application's root, and
  `contentHash`, `sha256:` followed by the 64 lower-case hexadecimal digits of the SHA-256 of the file's
  **raw bytes** — the spelling of a reference dataset's (§P3.6). Which form a template takes is its
  format's (§P4.53).

**What serving obliges, for a binary body.** Before it serves anything, a host reads every binary body a
standing subscription renders and refuses to start when the file is absent or its bytes do not hash to
`contentHash` — the check §P3.6 obliges of a reference dataset. A host never renders a template other than
the one the composition declares, so replacing a binary template is a change to the composition — the
file, and the hash that pins it — and to nothing else.

`placeholders` is written `[]` when the template declares none; its absence is a malformed node. A
placeholder that declares no column omits `columns`, and an empty `columns` array is a malformed node:
one spelling for one meaning. Which of `hint` and `columns` a placeholder carries is its kind's
(§P4.51).

### §P3.12 `reportProducer`

| Member | Type | Presence |
|---|---|---|
| `displayName` | string | REQUIRED |
| `narrative` | string | REQUIRED |
| `template` | string | REQUIRED |
| `placeholder` | string | REQUIRED |

A **report producer**: what fills a report. The node's `id` is the producer's key. It is a leaf.
`narrative` is the `id` of a `groundedNarrative` (§P3.4) whose latest run is the producer's value;
`template` is the `id` of the `reportTemplate` it renders into, and `placeholder` the `key` of the one
placeholder of that template the narrative fills (§P4.46, §P4.47).

The value is the narrative the run last **published**, read where its readers read it: a host does not run
the narrative to produce a report. Each publication is delivered once. When nothing has been published since
a subscription over the producer last delivered, or nothing has been published at all, the host delivers
nothing for that occurrence and records that it skipped and why; a skip is not a failure, so it is neither
retried nor announced.

### §P3.13 `subscriptionPrincipal`

| Member | Type | Presence |
|---|---|---|
| `userId` | string | exactly one of `userId` and `userIdSetting` (§P4.82) |
| `displayName` | string | REQUIRED |
| `userIdSetting` | string | exactly one of `userId` and `userIdSetting` (§P4.82; 7.4) |

A **subscription principal**: an identity declared work runs as — a standing subscription, a pull or a watch
(§P3.8), or a scheduled grounded narrative (§P3.4, 6.3). The node's `id` is the
principal's name. It is a leaf. `userId` is the identity a host's resolver maps to a scope; whether it
resolves, and to what, is the deployment's question, which a host answers at startup and not the
composition's.

`userIdSetting` names the **setting** that identity is read from when the host starts, for a composition carried across
environments that have no user in common (7.4). It names a place, never a value, as `keyEnv` does (§P3.5): a deployment's
environment contract (§P9.5) declares the entry, and no user id is carried by the composition. A host:

- reads the setting once, when it starts, and a change takes effect at the next start. Surrounding whitespace is not
  part of the value;
- then treats the principal exactly as it treats one whose `userId` is that value: the same resolver, the same scope,
  the same work. A literal and a setting holding the same user id are one user;
- refuses to start when the setting gives it no user that resolves (§P4.83), and never runs the work as nobody, under a
  default, or with the work left out;
- declares the setting in its environment contract (§P9.5) for every principal a standing subscription, a delivery or a
  narrative's `runsAs` names. A principal nothing names runs nothing, and its setting is not read.

Two principals may name one setting; they are then one user under two names.

**It is not the publication principal.** A `subscriptionPrincipal` says who declared work **runs as**. A publication's
reading principal (`FactPublication.withPublicationPrincipals`, `FactPublication.declaredPrincipal`) says who a
publishing scope's disclosure re-check **reads as**. They share a mechanism and nothing else: each is a setting read
through forge's configuration resolution, with surrounding whitespace dropped, and resolved through
`DeclaredPrincipalResolver`. The reading principal is keyed by publishing scope, is bound where the application is
composed and is declared by no node here; a publication triggered by a commit needs it and has no `runsAs` to borrow
(§P4.24); it is resolved per read and must resolve into that scope; and forge's answer to its failure is to withhold
each citation, named, at the read, where this principal's is to refuse the start. So neither substitutes for the
other and neither is inferred from the other. A `userIdSetting` declares no reading principal, a reading principal
declares no `subscriptionPrincipal`, and a deployment wanting one user in both roles supplies that user to both, which
it may do with one setting.

### §P3.14 `standingSubscription`

| Member | Type | Presence |
|---|---|---|
| `displayName` | string | REQUIRED |
| `producer` | string | REQUIRED |
| `template` | string | REQUIRED |
| `parameters` | array of parameter objects | OPTIONAL; non-empty when present |
| `schedule` | string | REQUIRED |
| `timeZone` | string | OPTIONAL (7.16); absent when the schedule is read in UTC |
| `principal` | string | REQUIRED |
| `recipients` | array of string | REQUIRED unless `audience` is present, never empty; absent beside `audience` (7.17, §P4.48) |
| `audience` | string | OPTIONAL (7.17); absent when the subscription names its recipients |
| `operationalRecipients` | array of string | OPTIONAL (7.17); carried only beside `audience`; non-empty when present |
| `operationalRecipientsSetting` | string | OPTIONAL (8.10); carried only beside `audience`, never beside `operationalRecipients` (§P4.105, §P4.122) |
| `format` | profile token (§P2.18) | REQUIRED |
| `digest` | digest object | OPTIONAL (7.7); absent when the email carries only where to read the report |
| `page` | string | OPTIONAL (8.13); absent when the delivery links to no page (§P4.123) |

A parameter object is `{ "name": string, "value": string }`, both REQUIRED, in that order.

A **standing report subscription**: a report rendered on a schedule and delivered to named recipients.
The node's `id` is the subscription's key (§P4.45). It is a leaf. On each tick of `schedule` (§P4.49) a
host runs the `reportProducer` named by `producer`, as the `subscriptionPrincipal` named by `principal`,
renders the `reportTemplate` named by `template` to `format`, and delivers the result as a transactional
message to each of `recipients` — identities, resolved to an address by the host — through the selected
`transactionalSink` (§P4.50). `parameters` are the named values the subscription binds for its run. `timeZone`,
when present (7.16), names the zone whose wall clock `schedule` is read on (§P4.49, §P4.103); a subscription without
one is read in UTC, as before 7.16.

`audience`, when present (7.17), addresses the subscription to the readers of a publication instead of to named
identities: it is a reader role a `publication` page of the composition names in its `readers` (§P3.3, §P4.104), and on
each tick the host reads that role's CURRENT members from its directory and delivers to each of them, so a reader who
leaves the role stops receiving and one who joins starts, with no edit to the composition. A host reads the members at
every send and keeps no list of them: a directory it cannot read sends nothing on that tick and the run fails, to be
retried, rather than reaching a list it read before; a role with no member sends nothing and the run says so. The
addresses it reads are used for that send only and are recorded nowhere; the run and its audit record carry the audience
and the number of readers reached. `operationalRecipients` (7.17) names the identities told when such a run fails, so
that a failure is never announced to the audience; a subscription naming none records its failure on the run and in the
audit trail only. A subscription to named `recipients` is told its failures as before 7.17.

`operationalRecipientsSetting` (8.10) names the **setting** those identities are read from when the host starts, instead
of listing them, so that two deployments of one composition can tell different people. It names a place, never a value,
as `userIdSetting` does (§P3.13): a deployment's environment contract declares the entry (§P9.5), and no identity is
carried by the composition. The value is the identities separated by `,`, each the form an entry of
`operationalRecipients` takes, with its surrounding whitespace dropped and a blank entry skipped. A host:

- reads the setting once, when it starts, and a change takes effect at the next start;
- then treats the subscription exactly as it treats one whose `operationalRecipients` lists those identities: the same
  identities are told of a failed run, through the same address book;
- states a start-up finding naming the subscription and the setting when the setting has no value or its value names
  nobody, and starts all the same: the subscription then names no operational recipient, so its failures are recorded on
  the run and in the audit trail only, and none is dropped unrecorded.

A subscription gives its operational recipients one way: by the list, by the setting, or not at all (§P4.122).

`page`, when present (8.13), is the `id` of the page the subscription's report is read at: a `pageRef` the
`groundedNarrative` its producer names (§P3.12) serves as its latest narrative, by its `page` without `pageCapture` or a
`latest` entry of its `pages`, or by permalink, a `permalink` entry of its `pages` (§P3.4, §P4.123). A host puts in each
delivery a link to that page under the deployment's `PublicBaseUrl` (§P2.5.4):

- a latest page is linked at its route, and opens the run's newest narrative;
- a permalink page is linked at its route with its capture filled by the id under which the narrative the delivery
  announces is stored, so the link opens that narrative whatever the run publishes after it, and never whatever is
  newest when the message is opened;
- with no public base URL the delivery carries no link, and a host never invents a host name. It states a start-up
  finding naming the subscription and the setting `PublicBaseUrl` when it starts, and starts all the same; the
  subscription then delivers as one naming no page does.

A subscription naming no page delivers exactly what it delivered before 8.13. A page changes where the delivery points,
never what the subscription reports, stores or skips.

A subscription binding no parameter omits `parameters`, and an empty `parameters` array is a malformed
node. A subscription carries exactly one of `recipients` and `audience` (§P4.48): one carrying both says two
things, and one carrying neither delivers to nobody, so each is refused there rather than read as the other. A
non-string entry of `recipients` or `operationalRecipients`, and an `audience` that is not a string, are malformed
nodes; an empty `recipients` array reads, and is refused by §P4.48 — "deliver to nobody" is a declaration error, not a
spelling.

A digest object, in this order:

| Member | Type | Presence |
|---|---|---|
| `sections` | array of string | REQUIRED; never empty |
| `maxCharacters` | count string | REQUIRED; from 1 to 100000 |
| `further` | array of further objects | OPTIONAL; absent when no further narrative joins the email, never empty |

A further object is `{ "producer": string, "subjectPrefix": string }`, `producer` REQUIRED and `subjectPrefix`
OPTIONAL, in that order.

`digest` is what the email carries beside where to read the report (7.7). Without it a host sends exactly the email it
sent before 7.7. With it a host:

- carries each section of the narrative the subscription's producer names (§P3.12) whose id `sections` lists, in the
  order listed. Prose, headings, lists, callouts and quotations leave as written; a table, a chart or component, media
  and nested layouts never leave, and each is replaced by one line pointing to the report. A section the published
  narrative does not carry, or that is left with nothing, is left out;
- checks every figure the digest would carry at the `email` surface (§P2.17), under the scope the subscription runs in
  and for its least-privileged recipient, and withholds a figure whose disclosure does not admit it exactly as at any
  other door: the figure is replaced by a statement naming the policy, never its value. A host whose deployment checks
  no disclosure withholds every figure that cites a fact. A figure that leaves carries no citation markup;
- keeps the digest's plain text within `maxCharacters` characters by ending it at the last whole element that fits, and
  then says that it was shortened. A figure is never cut;
- says, for a narrative published with claims withheld, that it was, and points to the report, carrying none of the
  claims;
- adds, for each `further` entry, the narrative its `producer` delivers, when that producer has delivered something
  other than it had when this subscription last delivered, and leaves it out otherwise. The first such narrative
  carrying a `subjectPrefix` leads the email's subject with it. No model is consulted on what to include: a further
  narrative is included because it is new, and for no other reason;
- calls no model. The digest is drawn from narrative already published.

A digest changes what an email carries and never what the subscription reports, stores or skips: an occurrence with
nothing new from the subscription's own producer sends nothing, whatever a further producer holds.

### §P3.15 `factBrowse`

| Member | Type | Presence |
|---|---|---|
| `mount` | profile token (§P2.21) | OPTIONAL |
| `label` | string | OPTIONAL; absent under `serverOnly` |
| `group` | string | OPTIONAL; absent under `serverOnly` |

A **fact browse**: the host's direct reading of its fact tier (§P2.5's `FactStore`), composed into the
application (6.4). A host mounts the browse surface on its server — the declared fact tables, each table's run
history, a table's rows a page at a time with one fact's provenance, and one metric's series over a subject branch
across a period range, the numbers a chart is drawn from — and, unless `mount` is `serverOnly`, adds to the bundled
client the module that browses it. It is a leaf, and a composition carries at most one (§P4.1).

`label` is the client module's name and `group` the navigation group it is filed under. Each is a display fact and
never an access gate, and an absent one leaves the host's own. A `group` no other unit is filed under is a group of
its own, not a defect: an application names its groups by filing modules in them. A `serverOnly` browse adds no
client module, so it carries neither member (§P4.66).

The two halves are one declaration because a client module without the surface calls routes nothing serves. The
surface without the module is a real composition — a view of the application's own reads the series to draw a
chart, and the navigation lists no tables — and is spelled `serverOnly`.

A host serves the surface only to callers its access control admits, and discloses each fact there exactly as the
fact's disclosure admits the `browse` surface (§P2.17, §P3.9). A declaration composes a reading; it never widens what
may be read.

### §P3.16 `theme`

| Member | Type | Presence |
|---|---|---|
| `source` | string | REQUIRED |
| `contentHash` | string | REQUIRED |

A **house theme** the composition declares (6.6): the presentation values — colours, type, spacing — every surface
the host renders takes, from one file. It is a leaf, and a composition carries at most one (§P4.1).

- `source` is the theme's file: a relative path under the application's root, in §P4.32's grammar.
- `contentHash` is `sha256:` followed by the 64 lower-case hexadecimal digits of the SHA-256 of the file's **raw
  bytes**, as §P3.6 states it for a dataset.

**The file.** A theme manifest: a JSON object whose `tokens` member is an object of groups, nested to any depth,
whose leaves are design tokens — each an object carrying a string `$value`. A token's name is the dotted path of
member names from `tokens` to the leaf (`tone.brand.fg`). Every other member of the manifest, and every other member
of a token, is the theme format's own and states nothing a host is obliged to apply.

**What applying obliges.** A host reads the declared theme when it reduces the composition, and refuses to reduce when
the file is absent, its bytes do not hash to `contentHash`, or it is not a theme manifest. It then applies each
declared token to every surface it renders — the bundled client and every page it renders on the server — so one
declaration styles them all. A token the manifest does not declare keeps the host's own value, so a theme states only
what differs. Which presentation value a token name governs is the host's vocabulary, not this profile's; a host
refuses a token name it governs no value for only where that name is inside a family it does style, since a misspelt
token there would otherwise be lost without a word. Replacing a theme is a change to the composition — the file and
the hash that pins it — and to nothing else, exactly as for a dataset (§P3.6).

The theme is a declaration and never a file an application author edits beside the host's output: the surfaces a host
generates read it, and a hand-written stylesheet reaches only the code that imports it.

### §P3.17 `uiControl`

| Member | Type | Presence |
|---|---|---|
| `fastPath` | the format's boolean string, `"true"` or `"false"` | REQUIRED |
| `triage` | the format's boolean string, `"true"` or `"false"` | OPTIONAL; omitted when `"false"` |
| `triageProvider` | string | OPTIONAL where `triage` is `"true"`; absent otherwise (§P4.74) |
| `caseBase` | the format's boolean string, `"true"` or `"false"` | OPTIONAL; omitted when `"false"` |
| `voice` | the format's boolean string, `"true"` or `"false"` | OPTIONAL; omitted when `"false"` |
| `allow` | array of allow entries | REQUIRED; never empty (§P4.74) |
| `navigation` | array of strings | OPTIONAL (7.19); absent when no unit's pages are opened from anywhere, never empty |

**What an assistant may operate** in the application's client (6.8): the allowlist of the controls an assistant may
drive on a user's behalf, and the switches for the ways a host may resolve an instruction to them. It is a leaf, and
a composition carries at most one (§P4.1). The allowlist is POLICY — it belongs with the composition and is attested
with it. The controls themselves are not: the views that render them declare them, and a composition names them by
identifier.

- `fastPath` — when `"true"`, a host resolves an instruction that names an allowed control to that control without a
  round trip to a model, and dispatches it in the client. When `"false"`, the allowlist still bounds what an
  assistant may drive, and every instruction takes the host's ordinary path.
- `triage`, when `"true"`, permits a host to consult a lower-cost model to resolve an instruction the direct path did
  not, before its ordinary path; `triageProvider` names the selection that serves it (§P4.75), and when it is absent
  the host's own provider for the turn serves. `triageProvider` is written only beside `triage` (§P4.74).
- `caseBase`, when `"true"`, permits a host to resolve an instruction from paraphrases it has learned or been given.
- `voice`, when `"true"`, offers the user a spoken instruction beside the typed one, resolved exactly as a typed one.

Each `allow` entry is an object of one of two shapes, its members in the order below:

| Member | Type | Presence |
|---|---|---|
| `tree` | string | REQUIRED in a tree entry |
| `affordances` | array of strings | REQUIRED in a tree entry |
| `navigate` | the format's boolean string | OPTIONAL in a tree entry; omitted when `"false"` |
| `module` | string | REQUIRED in a unit entry |
| `fields` | array of strings | REQUIRED in a unit entry |
| `buttons` | array of strings | REQUIRED in a unit entry |
| `pages` | the format's boolean string | OPTIONAL in a unit entry; omitted when `"false"` |

A **tree entry** names a rendered tree by identifier and the controls of it an assistant may operate, each by the
identifier its view derives for it; `navigate` permits the assistant to open the tree's own targets. A **unit entry**
names a `moduleRef` and, by name, the fields of it an assistant may set and the buttons it may press; `pages` permits
it to move between the unit's pages. An entry carrying both `tree` and `module`, or neither, is a malformed node.

`navigation`, when present (7.19), lists the units whose pages an assistant may open from anywhere in the client: each
entry is the `module` of a unit entry whose `pages` is `"true"` (§P4.110). Without it, a unit entry's `pages` is
consulted only while the user is in that unit, so an instruction to open one of its pages, given from another unit, is
resolved by neither a host's direct path nor its triage and takes the ordinary path. For a listed unit the grant is
consulted wherever the user is, so the same instruction may be resolved from any surface. The member widens where a
grant is consulted, never what is granted: a listed unit's fields and buttons are still consulted only while the user
is in it, a unit no entry grants `pages` cannot be listed, and a host's administrative surfaces stay refused. A writer
writes the member only when it lists a unit, and an empty list is refused (§P4.74), so "from its own unit only" has one
spelling, the member's absence.

**What it obliges.** A host enforces the allowlist as DEFAULT-DENY: a control no entry names is refused, a unit entry
grants exactly the fields and buttons it names and no other member of the unit, and the host's own administrative
surfaces are refused whatever an entry says. The host enforces it on every path by which an assistant reaches a
control — the resolution in the client and the assistant's own tool calls on the server alike — from this one
declaration, so the two cannot disagree. A switch a host does not implement is one it leaves off, and never one it
widens: a host that cannot resolve an instruction directly takes its ordinary path for every instruction, and the
allowlist still binds it.

**What `navigation` reduces to.** On forge the allowlist is enforced by code a reduction supplies, through seams that are
each given the module the user is in, and `navigation` is data that code consults: the resolver an application
installs for the client's direct path (`FastPathBridge.setResolver`, `ToolUp.AI.Client`), given the instruction with its
`ActiveModule`, and the authorizer of an assistant's client-resident tool calls (`IClientToolAuthorizer.Authorize`,
`ToolUp.AI.Core`), given the active module. Each resolves or admits a move to a page of a listed unit whatever the active
module is, and a move to a page of any other unit only while that unit is active. forge's triage addresses a navigation
to the active module's own targets, so it resolves no move into another unit; such an instruction takes the direct path
or the ordinary one, which is this section's rule for a switch a host does not implement.

### §P3.18 What declared content obliges *(the `content` member of §P3.2 and §P3.3)*

A `layoutRef` or a `pageRef` may declare **content** (7.1): files of the author's own that belong to the document the
node renders — a layout's stylesheet, a page's script, an image a page shows. The member is an array of content
entry objects in the order written. It is omitted when the node declares none, and an empty array is refused
(§P4.76), because "declares none" has one spelling. A content entry object is, in this order:

| Member | Type | Presence |
|---|---|---|
| `source` | string | REQUIRED |
| `contentHash` | string | REQUIRED |
| `mode` | profile token (§P2.22) | REQUIRED |

- `source` is the file: a relative path under the application's root, in §P4.32's grammar (§P4.77).
- `contentHash` is `sha256:` followed by the 64 lower-case hexadecimal digits of the SHA-256 of the file's **raw
  bytes**, as §P3.6 states it for a dataset (§P4.76).
- `mode` is how the bytes reach the document (§P2.22).

**The inline forms.** An `inline` entry's element is fixed by its source's extension, written in lower case:

| Extension | Element |
|---|---|
| `.css` | `<style>` |
| `.js` | `<script>` |

The element's content is the file's text, UTF-8, exactly as the file holds it: a host neither minifies, escapes nor
rewrites it. A file of any other extension has no inline form (§P4.78).

**The serve prefix.** A `serve` entry is written to the host's public directory at `_declared/<id>/<file name>` —
`<id>` the `id` of the node that declares it, `<file name>` the last segment of its `source` — and served at the path
`/_declared/<id>/<file name>`, each segment percent-encoded as a URL path segment. The prefix `_declared` is fixed by
this profile and reserved to declared content: a host writes nothing of its own under it and serves nothing else
there, and a composition that serves declared content routes no page under it (§P4.80). The document links a served
`.css` file with `<link rel="stylesheet">` and loads a served `.js` file with `<script src>`. For any other served
file, an image or a font, the host adds nothing to the document, and the page's own view references it at its path.
A served file's name carries an extension, which names the media type it is served with, and a node that serves
content has an `id` that is one path segment (§P4.76).

**What reducing obliges.** Before it writes anything, a host reads every declared file and refuses to reduce when a
file is absent or its bytes do not hash to `contentHash` (§P4.81): the check §P3.6 obliges of a reference dataset,
made where the files are read. A host never inlines or serves bytes other than the ones the composition declares, so
replacing a file is a change to the composition — the file, and the hash that pins it — and to nothing else.

**The order.** The elements of a page's document head stand in one order, so which stylesheet wins the cascade is the
composition's to say and not an accident of the host's:

1. the stylesheets the host itself carries into every document it renders on the server;
2. the content of the layout that frames the page, then the content of the page, each in the order written: an inline
   entry as its element, and a served `.css` or `.js` entry as its link or its script, in the same position;
3. the house theme's values (§P3.16), when the composition declares one.

So the theme overrides declared content, declared content overrides the host's own stylesheets, and a page's content
overrides its layout's. A layout's content enters the document of every page it frames.

**What the audience does not cover.** A host serves a served file before it routes any page and before it identifies
any reader, so the file is served to anyone who asks for its path, whatever the audience of the page that declares
it. A page's audience gates the page (§P3.3), never its served content; content that must be gated is inlined.

**The escape hatch.** Declared content is the bounded route by which an author's own bytes enter what the host
serves. It is stated in three parts so that an inventory of the stack's escape hatches can cite it:

- **What crosses.** Author-declared bytes, into a document the host renders on the server — a stylesheet or a script
  inlined in its head — or served beside it at a path this profile fixes. A declared script runs with the authority
  of the page it enters.
- **What mediates.** The content hash, checked against the file's raw bytes when the composition is reduced
  (§P4.81); the closed `mode` (§P2.22) and its two inline forms (§P4.78); the source grammar, which keeps every source
  under the application's root (§P4.77); and the fixed serve prefix, under which a host writes and routes nothing of
  its own (§P4.80).
- **What is not claimed.** Anything about the bytes' safety for the page they enter. The hash detects drift from what
  the composition declared and authenticates nobody: it says the bytes are the declared ones, not that they are
  benign. A host does not escape inlined text, so a sequence in it that closes its element ends the element early. A
  served file is not confidential (above). And under a content security policy that admits no inline element, an
  inlined element runs only where the deployment admits it, by a nonce or by the hash of its bytes; that admission is
  the deployment's configuration, not this declaration's.

### §P3.19 `datasetModel`

| Member | Type | Presence |
|---|---|---|
| `module` | string | REQUIRED |
| `tables` | array of strings | REQUIRED; never empty |
| `relations` | array of relation objects | OPTIONAL; absent when the model declares none, never empty |
| `measures` | array of measure objects | OPTIONAL; absent when the model declares none, never empty |
| `views` | array of view objects | OPTIONAL; absent when the unit declares none, never empty |

**A unit's dataset model** (7.5): what may be computed over the fact tables a `moduleRef` declares (core §5.4's
`factTables`). `module` is the `id` of that unit, and `tables` the `id`s of the fact tables it models, each one it
declares. The model restates nothing the tables say: a modelled table's columns are the table's, and their meaning is
the table's own `description` (core §5.4), so a table read with no model in mind is described exactly as one read
through it. A child of `appRoot` and a leaf; at most one per unit.

A **relation object** is `{ "name", "left", "right", "on" }`, all REQUIRED, in that order: the relation's name, the
`id`s of the two modelled tables it relates, and its key pairs, an array of `{ "left", "right" }` objects naming a
column of each table. A pipeline joins two tables only along a declared relation, on exactly its keys. A column is named
as a pipeline reads the table: by the table's metric `id` for a value, and by the host's names for the row's subject
and period, which the host states with its evaluator. Among the subject's columns is one per level of the table's
hierarchy, from the root down to the table's `level`, named by the level and holding the row's member at it, so two
tables whose hierarchy shares a level may be related on that level, and a level only one of them reaches is no key.

A **measure object** is `{ "name", "table", "column", "aggregate", "publishes" }`, all REQUIRED, in that order: the
measure's name, the modelled table and the metric column it aggregates, the aggregate (§P2.24), and the `id` of the
metric the measure publishes, which some `moduleRef` registers in its `metricDefinitions`.

A **view object** is `{ "id", "version", "description", "table", "parameters", "columns", "pipeline" }`, in that order,
every member REQUIRED but `parameters`, which is absent when the view takes none and never empty. `id` is the view's
identity (lower-case letters, digits and `_`, unique in the composition) and `version` its version; `description` says
what it answers; `table` is the modelled table its pipeline reads as its source. A parameter is
`{ "name", "type", "description", "required" }`, all REQUIRED: its name as the pipeline's `param` names it, its type
(§P2.25), what it means, and `"true"` or `"false"`. A column is `{ "name", "description" }`, both REQUIRED: a result
column, in result order, and what it holds. `pipeline` is a string: the view's pipeline in the `Fuaran.Compute` wire
form, a JSON array of steps.

**What it obliges.** A host checks every view's pipeline against the unit's model before it serves anything (§P4.88)
and refuses to start on one the model refuses. **A model decides the shape and the cost of a read, never its
disclosure**: it declares no grant, row policy or group floor, and a host judges every cell a view or a pipeline reads
as it judges any other read of the table, withholding through the lineage of the result. A host offers each view to an
assistant as one tool whose result names the view, its version and the hash of the pipeline it ran, and may let an
assistant's own pipelines join two modelled tables along a declared relation and along nothing else.

### §P3.20 `storedPage`

| Member | Type | Presence |
|---|---|---|
| `pageId` | string | REQUIRED (7.8) |
| `seed` | string | REQUIRED (7.8) |
| `signingKeySetting` | string | REQUIRED (7.8) |

**A stored page** (7.8): a page the host keeps as a stored document, seeds once from the application's own code,
serves to each reader folded for that reader, and whose read-set the deployment signs. The node's `id` is its identity
in the composition. A child of `appRoot` and a leaf; a composition may declare any number, no two naming one page
(§P4.92).

- `pageId` is the page as the host's page store keys it: `<module>/<page>`, two segments joined by one `/`. Each
  segment is 1 to 64 ASCII letters, digits, `-` and `_`, begins with a letter or a digit, and is none of the device
  names `CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9` and `LPT1`–`LPT9`, in any case. On forge it is the `PageRef`
  `{ Module; Page }` the page store keys the page's layers by, and the page is served at `/api/_pages/<module>/<page>`
  (`PageDocumentRoute`).
- `seed` names the function in the application's own code that produces the page's seed: its document and the
  read-set sidecar the deployment saves with it. It is a fully-qualified name of at least two segments joined by `.`,
  each an ASCII letter or `_` followed by ASCII letters, digits and `_`. The profile carries the name and does not
  resolve it: the reduction calls it from the root it generates, so a name the application does not define fails the
  application's build. When the host starts it calls the function once and offers what it returns to the page store as
  the platform layer's seed (on forge, `IPageDocumentStore.Seed`), as the host's own system actor, which no composition
  and no consumer supplies (7.14; see "What a start does with a seed" below). The seed is the author's because the
  page's compiled default is the application's content, which no vocabulary can carry.
- `signingKeySetting` names the **setting** that holds the key the deployment signs the page's read-set with. It names
  a place, never a value, in §P4.26's grammar for `keyEnv`, as `userIdSetting` does (§P3.13): the reduction declares the
  setting as required in the deployment's environment contract (§P9.5), and the composition carries no key; a start whose
  deployment leaves it without a value is refused (§P4.100). forge holds no
  member for it. Its page store keeps the signed read-set as the opaque sidecar saved with each layer, never reads it
  and never re-signs it, and serves it beside the reader's folded document, so a reader's host verifies the page
  against it.

**What it reduces to.** On forge a stored page composes the page store (`PageDocumentStoreCompose.withPageDocumentStore`,
which mounts the page route), the page request resolvers (`PresentationCompose.withPageRequests`, which mounts the
resolution route at `/api/_facts/page-requests`, `PageRequestRoute`), and with the resolvers the demand that arms the
fact-table change signal their cache is invalidated by (`FactTableChangeSignal.demand`), and, after the page store, the
seed-at-start step (`PageDocumentStoreCompose.withPageSeeds`, 7.14), declaring every stored page with the function its
`seed` names. Each step composes once, however many stored pages the composition declares. The resolvers answer a
page's requests from the fact tier, which is why a stored page stands only where one is composed (§P4.91).

**What a start does with a seed (7.14).** The seed-at-start step runs once each time the host starts, in every process
of the deployment, and the start waits for it. It offers each declared page's seed once, in declaration order, as the
host's system actor: on forge `system:page-seed-at-start` under the platform scope, both minted by forge itself, an
actor the page store admits to `Seed` and refuses every other write. Offering a page's compiled default is the
deployment's own act, like deploying its code, so no composition names a principal for it. An evaluator may rely on
three behaviours, and on nothing more:

- **Seeded once.** A page with no stored seed is seeded with the one offered (on forge, `Seeded`).
- **Never re-seeded at start.** A start never replaces a stored seed: a page whose stored seed is the one offered is
  recorded as already seeded and nothing is written (on forge, `AlreadySeeded`).
- **A differing stored seed is reported and kept.** A page whose stored seed differs from the one offered is reported,
  naming the page and both seeds' hashes, and the stored seed stands; the start goes on (on forge, `Diverged`, logged
  as a warning; a page whose stored document is detached from its seed is reported the same way, as `Detached`).
  Adopting the new seed is the operator's recorded act (on forge, `IPageDocumentStore.Reseed`), never a start's.

Every outcome is recorded where an operator reads it from the running deployment (on forge, the `PageSeedReport` the
step registers). A page store that refuses an offer fails the start, naming the page (on forge, `PageSeedRefused`).

### §P3.21 `knowledgeCollection`

| Member | Type | Presence |
|---|---|---|
| `displayName` | string | REQUIRED (7.9) |
| `description` | string | REQUIRED (7.9) |
| `sources` | array of source objects | REQUIRED (7.9); non-empty |
| `audience` | profile token (§P2.7) | REQUIRED (7.9) |
| `roles` | array of string | REQUIRED when `audience` is `scope`; absent otherwise |
| `relationship` | string | REQUIRED when `audience` is `client`; absent otherwise |
| `readers` | array of string | REQUIRED when `audience` is `publication`; absent otherwise |
| `publishingScope` | string | REQUIRED when `audience` is `publication`; absent otherwise |
| `citedTo` | array of cited-to objects | OPTIONAL (8.18) when `audience` is `authenticated`; absent otherwise, never empty |

A source object is `{ "kind": profile token (§P2.27), "files": array of file objects, "container": string }`, in that
order: `kind` REQUIRED, `files` REQUIRED when `kind` is `files` and absent otherwise, `container` REQUIRED when `kind` is
`uploads` and absent otherwise. A file object is `{ "source": string, "contentHash": string }`, both REQUIRED, in that
order: a reference dataset's spelling (§P3.6). A cited-to object (8.18) is `{ "publishingScope": string, "reader": string }`,
both REQUIRED, in that order.

**A knowledge collection** (7.9): a named body of documents the composition's knowledge base answers from, and who may
retrieve from it. The node's `id` is the collection's identity, and a host scopes retrieval by it. A child of `appRoot`
and a leaf; a composition may declare any number, over the `knowledgeBase` layer (§P4.93).

- `id` is 1 to 32 lower-case ASCII letters, digits and `-`, beginning with a letter or a digit (§P4.94): a name that is
  its own normal form wherever a host keeps it, so two collections can never be told apart by case alone.
- `displayName` is what a reader is shown the collection as, and `description` what the model is told it is for. Each
  carries a character other than white space.
- A `files` source names its files. Each file's `source` is a relative path under the application's root, in §P4.32's
  grammar, and its `contentHash` is `sha256:` followed by the 64 lower-case hexadecimal digits of the SHA-256 of the
  file's **raw bytes**, as §P3.6 states it for a dataset. Before it serves anything, a host reads every declared file
  and refuses to start when one is absent or its bytes do not hash to its `contentHash`, naming the collection, the path
  and both hashes. It ingests each file once, under the collection: a start that finds a file's bytes already ingested
  under the collection ingests nothing, so a restart ingests nothing twice. Replacing a file is a change to the
  composition, the file and the hash that pins it, exactly as for a dataset.
- An `uploads` source's `container` NAMES the container the deployment's users add documents to, under the host's
  existing ingestion and upload policy: a NAME as §P4.31 defines one. A host's upload path writes each caller's documents
  to one place, so a composition declares that container once (§P4.95).
- `audience` says who may retrieve from the collection, read of the caller whose turn retrieves as §P2.7 reads it of a
  page's reader. A member the audience token does not take makes the node say two things, as on a page (§P3.3), and is
  refused (§P4.94).
- `citedTo` (8.18) names the publication readers a passage of the collection may be cited to: each object one reader
  role, `reader`, and the publishing scope it is read for, `publishingScope`, each a NAME (§P4.31), compared exactly as
  written. It is the composition's word that the collection's owner lets those readers see what a narrative cites from
  it on a `publication` page of that scope (§P4.99). It admits nobody to retrieve from, list, open or search the
  collection: a reader admitted only by a publication is refused every door to the collection whatever it names
  (§P3.3). It stands only beside `authenticated` and only on a collection with no `uploads` source (§P4.94): a `public`
  collection needs no naming, one confined to roles, a relationship or a publication's readers is confined from a
  narrative's readers whatever it names, and the users' uploads arrive after the composition is written, so their
  owners never chose to show them to readers outside the application.

**Why a reader is named with its scope.** Two publications may name one role over two scopes: `board` reads scope
`north`'s reports on one page and scope `south`'s on another. A reader holds the role from its identity provider, which
asserts it for every scope, or by a grant in the platform, which names one scope. Had `citedTo` named the role alone, a
collection whose owner named `board` for `north`'s page would be cited on `south`'s page as well, to readers granted
`board` for `south` alone, whom the owner never named. So each object names the scope beside the role, and
`{ "publishingScope": "north", "reader": "board" }` admits `north`'s pages and no other.

**What a cited passage obliges.** A host serving a `publication` page judges each passage a narrative cites for the
page's reader. A reader the host admits only by a publication sees a passage of a `public` collection, and of an
`authenticated` one only where the collection's `citedTo` names, for the publishing scope the page reads, a reader role
it holds, as the page's own gate reads one (§P3.3); every other passage is withheld and named, never its text. A user
of the application who reads the page is judged by the collection's `audience`, as at every other door. The cited
passage is the page's: it carries no link, preview or download into the collection.

**What retrieval obliges.** A composition that declares no `knowledgeCollection` retrieves as a 7.8 one does. One that
declares at least one answers from the knowledge base's documents only through its collections: a declared file reaches
a caller its collection's audience admits, the users' own documents reach a caller an `uploads` collection's audience
admits, and a document no declared collection holds reaches nobody. A fact is not a document: what a turn may read of
one is its disclosure policy's to say (§P3.9), and no collection widens or narrows it. Content a host keeps outside any
composition, such as a corpus its operator curates and switches on at run time, is not the composition's to scope.

**What it reduces to.** On forge the collections reduce to `AICompose.withCollections` (`ToolUp.KnowledgeBase.Server`).
It verifies every declared file when the application is composed and refuses the start on a mismatch; at start it
ingests each file through the knowledge base's own upload path into the deployment-wide knowledge container, tagged
`collection-<id>` (`KnowledgeDocument.Tags`), idempotent on the content hash; and it registers the retrieval admission
(`IRetrievalAdmission`) the RAG tier wraps its composed pipeline with, which the knowledge base's own assistant tools
also honour. A collection's `citedTo` reduces to `AICompose.withCitedTo`, given the collection's id and one
`PublicationReaderGrant` per object, its scope the identifier the deployment binds the scope's name to: it refuses the
start on a naming no host could honour, and the `knowledge` citation kind judges a reader the host admits only by a
publication as the paragraph above states.

### §P3.22 `answerGate`

| Member | Type | Presence |
|---|---|---|
| `mode` | profile token (§P2.28) | REQUIRED (7.15) |

**The answer gate** (7.15): whether a host checks the figures its assistant's answers state against the facts the turn
read, and what it does with a figure it cannot verify. A child of `appRoot` and a leaf; a composition carries at most
one (§P4.1), only over model inference (§P4.101). A composition carrying none means `off`: its assistant answers exactly
as one with no gate. The node is there so that a composition can say otherwise, and so that one stating `off` says so
on the record.

- `mode` is one of §P2.28's tokens. `off` composes no gate. `annotate` and `strict` check every answer, each against
  the fact tier, so either stands only where one is composed (§P4.102).

**What it obliges.** Under `annotate` or `strict` a host checks every answer its assistant gives, after the answer is
written and before it reaches the user: it reads each figure the answer states and matches its value against the facts
the turn read, under the display rules the metric registry declares for them, never by comparing spellings. It reports
the verdict with the answer and records each figure it could not verify where an operator reads it. Under `annotate` the
answer is delivered whole, with a note naming those figures; under `strict` each sentence carrying one is withheld
behind a flag that says why, never rewritten silently. Which figures a mode admits with no fact behind them is the
gate's to state, not the composition's: the node chooses the mode and nothing more. Under `off`, or with no node, a host
answers exactly as one with no gate.

**What it reduces to.** On forge the node reduces to `AICompose.withNumericFidelityGate` (`ToolUp.AI.Server`), composed
after the model-inference tier and given the `AnswerGateMode` case its `mode` names: `off` is `AnswerGateOff`, `annotate`
`AnswerGateAnnotate` and `strict` `AnswerGateStrict`. `AnswerGateOff` composes nothing, so a composition stating `off`
and one carrying no node reduce alike.

### §P3.23 `forecasts`

| Member | Type | Presence |
|---|---|---|
| `declarations` | array of declaration objects | REQUIRED (7.18); never empty |
| `calendar` | calendar object | OPTIONAL (7.18); present beside a fitted declaration (§P4.107) |
| `keepAsFacts` | boolean string | OPTIONAL (7.18); omitted when false, and `"false"` written is refused (§P4.109) |

**The declared forecasts** (7.18): the forecasts a host's grounded reports and its assistant may state, each fitted by
the host from a series of facts and never computed by a model, and the calendar features the fitted ones read. A child
of `appRoot` and a leaf; a composition carries at most one (§P4.1). A composition carrying none declares no forecast, and
a forecast its reports state is refused as undeclared. `keepAsFacts`, `"true"`, lets the host's forecast tool keep a
forecast as computed facts of its series' metric, one per period ahead, with the write declared beside the read; a series
never reads a kept forecast back as history, and never fills a gap with one. Omitted, no forecast is kept, which
`"false"` would say again and is therefore not written.

A **declaration object** is one forecast. Its members are these, in this order:

| Member | Type | Presence |
|---|---|---|
| `name` | string | REQUIRED |
| `version` | count string | REQUIRED; from 1 |
| `method` | profile token (§P2.29.1) | REQUIRED |
| `metrics` | array of string | REQUIRED; never empty |
| `period` | profile token (§P2.29.2) | REQUIRED |
| `minimumHistory` | count string | REQUIRED; from 3 to 366 |
| `maximumHorizon` | count string | REQUIRED; from 1 |
| `maximumHorizonFraction` | decimal string | REQUIRED; above 0 and at most 1 |
| `structuralBreaks` | array of string | OPTIONAL; absent when the series declares no break, never empty |
| `errorMeasure` | profile token (§P2.29.3) | REQUIRED |
| `label` | string | REQUIRED |
| `rounding` | rounding object | REQUIRED |
| `format` | format object | REQUIRED |
| `events` | array of string | REQUIRED for `linearTrendWithEvents`; absent for `linearTrend`; otherwise OPTIONAL, absent when the forecast reads no event; never empty (§P4.109) |
| `intervalLevel` | decimal string | OPTIONAL, strictly between 0 and 1; absent for `linearTrend` and when the forecast states no interval (§P4.109) |

- `name` names the forecast, unique in the node (§P4.108): one or more ASCII letters, digits, `-` and `_`. `version` is
  the declaration's version, which the author raises whenever another member changes; every forecast stated under the
  old version is then refused as superseded.
- `method` is how the forecast is fitted (§P2.29.1), and `period` the grain its series is read in (§P2.29.2).
- `metrics` are the ids of the metrics a series may carry, each one a declared fact table carries (§P4.106). A series is
  one metric of one subject, named when the forecast is asked for.
- `minimumHistory` is the fewest periods of history a forecast is fitted over, every one of them present;
  `maximumHorizon` is the most periods ahead it reaches; and `maximumHorizonFraction` the most periods ahead as a fraction
  of the history's length. A horizon over either cap is refused when the forecast runs.
- `structuralBreaks` are the periods, labelled in the declaration's grain, at which the series is declared to break; a
  history whose window spans one is refused when the forecast runs.
- `errorMeasure` is how the backtest error every statement of the forecast carries is measured (§P2.29.3), and `label`
  the word every statement of it begins with, such as `Forecast`: one or more letters and spaces, at least one a letter.
- `rounding` is `{ "places", "mode" }`, both REQUIRED, in that order: the decimal places every point and the backtest
  error are rounded to, a count string from 0 to 10, and how a tie is broken (§P2.29.4).
- `format` is `{ "kind", "code", "scale" }`, in that order: `kind` REQUIRED (§P2.29.5); `code` REQUIRED when `kind` is
  `currency` and absent otherwise, three ASCII letters naming an ISO 4217 currency; `scale` REQUIRED when `kind` is
  `scaled` and absent otherwise (§P2.29.6).
- `events` are the calendar events a fitted method adds as terms, each one an event the calendar declares. A
  `linearTrend` declaration names none, and a `linearTrendWithEvents` one at least one.
- `intervalLevel` is the coverage of the prediction interval a fitted method states with every point, strictly between 0
  and 1 (`0.8` for an 80% interval). Without it a forecast states its backtest error and no interval, and so may be
  stated in a tool result or retrieved context only. A `linearTrend` declaration states none.

A **count string** is a whole number with no sign and no leading zero, such as `0`, `3` or `52`, no larger than
2147483647; a **decimal string** is one or more ASCII digits, then optionally `.` and one or more ASCII digits, with no
sign and no exponent, such as `0.8` or `1`. Each is a string because the core's numbers are integers (core §4.4) and a
host reads both forms as one.

A **calendar object** is `{ "period", "cycleLength", "dataset" }`, all REQUIRED, in that order: the grain every period
of the calendar is labelled in (§P2.29.2), which is the grain its fitted declarations are read in; the periods of one
cycle, a long cycle's extra period aside, as a count string from 2 (52 for a weekly year, 12 for a monthly one); and the
`id` of the `referenceData` node (§P3.6) whose rows are the calendar's periods. A node carries at most one calendar,
because a host reads every fitted forecast against one.

**The calendar's dataset.** Its `columns` are, in this order, `period` of type `text`, `periodIndex` of type `integer`,
`longCycle` of type `integer`, and then one column of type `integer` per event the calendar declares, named by the event:
one or more ASCII letters, digits, `-` and `_` (§P4.107). Each row is one period: its label in the calendar's grain,
given once; its position in its cycle, from 1 to `cycleLength`, which a seasonal forecast's period-of-cycle indicator
reads; `1` in `longCycle` when it is a long cycle's extra period (the 53rd week of a 53-week year), which keeps the
position the author maps it to and has a coefficient of its own, else `0`; and `1` in each event's column when the period
sets that event, else `0`. Calendar features are data, so a moveable event and a long cycle's extra period are declared
rows, and the years of a seasonal fit stay aligned.

**What it obliges.** A host offers its assistant one tool over the declarations, which takes a declaration's name, a
series and a horizon and never a number: the host reads the series through its disclosure check, fits, predicts and
backtests, and answers with a forecast reference. Its grounding check fits every forecast a narrative cites again, from
the facts the reference names as they are now, and refuses one stated otherwise, stated without its label, its period
and its backtest error, or, at a surface that publishes beyond the conversation, stated without an interval. A forecast
is always shown as a forecast. A `currency` declaration's metric is checked against the currency when the forecast runs,
because a metric's unit is a fact of the registry the host composes. What a host checks when the forecast runs, rather
than when it starts, is the host's to state and is not a refusal of the composition.

**What it reduces to.** On forge the node reduces to two fields of the one `FactsComposeOptions` record the
composition's fact tier is composed with, `FactsCompose.withOptions`, which composes them only over an enabled fact
store; §P4.106 and §P4.7 together hold a composition carrying the node to one. `NarrativeForecasts` is `Some` of what
`NarrativeForecasts.declareWithCalendar` returns over the calendar and the declarations when the node carries a
calendar, and of what `NarrativeForecasts.declare` returns over the declarations when it does not. `ForecastFacts` is
`true` exactly when `keepAsFacts` is `"true"`. Each declaration object reduces to one `ForecastDeclaration`, member for
field in the order above, the count strings and decimal strings read as numbers, an absent array as the empty list and an
absent `intervalLevel` as `None`; `rounding` to a `CalculationRounding` and `format` to the `CalculationFormat` case its
`kind` names, carrying its argument. The calendar reduces to one `ForecastCalendarFeatures`: `period` and `cycleLength`
to the fields of those names, the dataset's event columns, in column order, to `Events`, and each row, in row order, to
one `ForecastCalendarPeriod` whose `Events` are the event columns holding `1`. Nothing else enters either record, and a
host invents nothing for a member the composition does not carry. A refusal of either builder fails the start
(§P4.109).

### §P3.24 `narrativeLearning`

| Member | Type | Presence |
|---|---|---|
| `window` | count string | OPTIONAL (7.19); absent for 5 |
| `threshold` | count string | OPTIONAL (7.19); absent for 3 |

**The narrative learning loop** (7.19): whether a host learns from the claims the publication check refuses in its
grounded narratives' runs. A child of `appRoot` and a leaf; a composition carries at most one (§P4.1), and only beside a
`groundedNarrative` (§P4.111). A composition carrying none learns nothing: each narrative runs exactly as before 7.19,
and no refusal is counted and no proposal drafted. The node with no member is the opt-in on the host's own policy, and
its members re-tune that policy.

- `window` is how many of a narrative's latest runs under its current wording a refusal is counted over: a count string
  from 1 to 50, the runs a host keeps of each narrative. Absent, it is 5.
- `threshold` is how many runs of that window must refuse a class of claim for the class to recur: a count string from 1
  to the window in force. Absent, it is 3.

**What it obliges.** After every run of each grounded narrative the composition declares, a host records the classes of
claim the publication check refused, and it keeps at least the latest 50 runs of each narrative. When a class recurs
under a narrative's current wording, refused in at least `threshold` of its latest `window` runs, the host drafts a
change to the wording from the refused claims and holds it as a proposal for an operator to approve or decline. It never
applies a proposal itself, and drafts none for a class while one is open, or once one was decided, under that wording. A
changed wording starts its count afresh. A failure to learn never fails or alters a run: the narrative is published or
refused exactly as it would be without the node.

**What it reduces to.** On forge the node reduces to `NarrativeOffenceLearning.compose` (`ToolUp.AI.Server`), composed
after the grounded narratives (`GroundedNarratives.compose`) and given a `NarrativeLearningPolicy` whose `Window` and
`Threshold` are the members, an absent one taking the value `NarrativeLearningPolicy.defaults` holds, and whose other
fields, the evidence a proposal is drafted from, the runs kept and the longest proposed sentence, are the defaults'.
forge's proposals are approved or declined in the wording admin (`NarrativePromptHandler.withPromptAdmin`), which a
host composes beside the node and the node does not compose.

### §P3.25 `delegateFacts`

| Member | Type | Presence |
|---|---|---|
| `tables` | array of delegated-table objects | REQUIRED (8.4); never empty |

A delegated-table object is `{ "table": string }`, `table` REQUIRED: the `id` a unit declares the table under in
`factTables` (core §5.4, §P4.113). It is an object and not a bare string so that a later setting of one table's is a
member added to it, additively, rather than a retype of the list. An element that is not an object is a `value` fault
and an object carrying no `table` an `absent` one (§P3.0), each refused under the kind's class,
`delegate-facts-malformed`; a member the object does not list is an unknown member, ignored and never refused (core
§9.3).

**Delegate facts** (8.4): the declared fact tables a host holds as rows rather than as one fact per cell. A child of
`appRoot` and a leaf; a composition carries at most one (§P4.1). `tables` names each such table by its `table`, in the
composition's own order. A composition carrying no
`delegateFacts` holds every declared table as one fact per cell, exactly as before 8.4, and so does a table the node
does not name.

**What it obliges.** A host keeps a named table's committed rows itself, and its fact tier holds one record per column
of the table that points at the table's current run. The unit writes the table exactly as it would write any other, and
a reader of the fact tier asks for its facts exactly as for any other: a read of a named table's metric is answered from
the table's rows, and only the rows a read returns become facts, each born with the disclosure its column or its table
declares and judged at every surface like any other fact. Delegation moves where a table's cells are kept and never what
may be read: a declaration composes a holding, and it never widens a disclosure, an audience or a grant.

**What it reduces to.** On forge the node reduces to `FactsComposeOptions.DelegateFacts` (`ToolUp.Facts.Server`), the
`table` of each element of `tables` in order, on the one options record the fact tier is composed with (`FactsCompose.withOptions`). It
binds each named table to the delegate destination and decorates the composed fact store and table writer, so the
composition's declared tables are held exactly as an application root naming the same tables in that field holds them.

### §P3.26 `declassificationRoutine`

| Member | Type | Presence |
|---|---|---|
| `operation` | profile token (§P2.30) | REQUIRED (8.5) |
| `rationale` | string | REQUIRED (8.5) |
| `acceptingScopes` | array of string | OPTIONAL (8.5); absent when the routine accepts no contributing party; never empty |
| `versions` | array of string | OPTIONAL (8.5); absent when the routine clears every version; never empty |
| `budget` | budget object | OPTIONAL (8.6); absent when the routine's crossings are not counted |

A budget object is the shape `declassificationRoutine.budget`:

| Member | Type | Presence |
|---|---|---|
| `countedCrossings` | count string | REQUIRED; from 1 (§P4.119) |
| `epoch` | profile token (§P2.31) | OPTIONAL; absent reads `perpetual` |
| `withholdCharge` | profile token (§P2.32) | OPTIONAL; absent reads `charged` |

**A declassification routine** (8.5): an operation whose output a host may disclose although the facts it was computed
from are restricted under a `taintPropagating` policy (§P2.16), because the operation is an information-losing
transform the composition's author has reviewed. A child of `appRoot` and a leaf; a composition may declare any number,
one per operation (§P4.115). A composition carrying none declassifies nothing: every derived fact stays governed by the
policies it inherits (§P3.9).

- `operation` is one of §P2.30's tokens.
- `rationale` says why the operation is safe to disclose the output of. It carries a character other than white space
  (§P4.116), and a host records it verbatim with every disclosure the routine clears, so the audit trail explains the
  exemption.
- `acceptingScopes` names the contributing parties that accept the routine as a declassifier of their own data: each a
  `contributorScope` a declared disclosure policy carries (§P4.118), none blank and none twice (§P4.117). A policy with a
  `contributorScope` is cleared only by a routine that names its party here, so an absent member clears no party-scoped
  policy. A policy with none makes no per-party claim, and any declared routine clears it.
- `versions` names the versions of the operation the routine clears, each matched exactly against the version a fact or
  figure was computed at, none blank and none twice (§P4.117). For `forecast` a version is `<name>@<version>` of a
  declaration (§P2.30). A routine that names versions clears nothing computed at any other version, or at a version the
  host did not record, so an acceptance given for one declaration is never inherited by a declaration raised or added
  afterwards. Absent, the routine clears every version, now and later: for `forecast` that includes a forecast a host
  scores from a model line it admits outside the composition, whose version names the line and its promotion.
- `budget` (8.6) counts the crossings the routine clears. `countedCrossings` is the ceiling: how many disclosures
  through the routine each contributing party may be charged for in one epoch, a count string from 1 (§P4.119). A
  crossing is charged to each party in `acceptingScopes` whose policy it cleared, or, where it cleared no party-scoped
  policy, to one bucket standing for the unscoped data, so one party's crossings never spend another's ceiling. `epoch`
  says when each party's count starts again (§P2.31), and `withholdCharge` whether a disclosure the gate denies after
  the routine was reserved for is charged (§P2.32). A routine with no `budget` is not counted: its crossings are free,
  exactly as at 8.5. The budget counts questions asked; it is an accounting control and not a differential-privacy
  guarantee, so no member states a privacy loss, which only a mechanism drawing calibrated noise could justify.

**What it obliges** is §P3.9's: a host registers each routine with the gate beside the declared policies, and a
derived fact, or a figure the host computes and never stores, is released from what it inherits where a declared
routine for its operation, at its version, clears every policy it inherits.

**What a budget obliges** (8.6). A host registers each declared budget, keyed by its routine's operation, with the
budget configuration of the same gate. Every disclosure whose derivation crosses a budgeted routine reserves one
crossing against each charged party's count for the current epoch **before** the gate's verdict, and settles the
reservation **after** it: a released disclosure keeps its charge, and a denied one keeps it or returns it as
`withholdCharge` says. A disclosure whose reservation would pass a party's ceiling is denied, on exactly the path a
policy denial takes, and so is one whose crossing the host's ledger cannot account for, because its storage cannot be
read or written: a ledger that cannot say a crossing is affordable has not shown that it is, and both refusals fail
closed. A refusal names the routine and never the count, so a caller cannot read its remaining allowance back. A
reservation a host takes and never settles, because its process stopped between the two, lapses after a period of the
host's own choosing above zero; the composition does not state it.

**The ledger is the host's.** It is wired outside the composition, as every store is (§P8), and the ceiling bounds
crossings for as long, and across as many processes, as that ledger remembers them. A host with no durable ledger
counts in its own process: the ceiling then holds for that process and is counted afresh after a restart and on any
other replica, a weaker bound the host states and never a free crossing. A host that runs more than one replica, or
restarts, and claims the ceiling across them accounts through one durable ledger every replica shares. A ledger that
records nothing, admitting every reservation, does not count, and a host never drops a declared budget, nor accounts it
through such a ledger, for want of a durable one.

**What it reduces to.** On forge the routines reduce, with the declared policies, to the one `DisclosureTaintConfig`
the fact tier's disclosure gate resolves from the application's services, built by `DisclosureTaintConfig.ofLists`
(`ToolUp.Facts.Core`). Each node is one `DeclassificationRoutine`: its `OperationId` the id its `operation` token is
bound to (`forecast` to `NarrativeForecasts.FactOperationId`, `toolup.facts.forecast`), and its `Rationale`,
`AcceptingScopes` and `Versions` the members, an absent list the empty one. Every crossing a routine clears is decided by
`DisclosureTaintConfig.routineClears` and recorded as a `FactDisclosureDeclassified` row naming the routine's rationale
and the version it cleared at.

A routine's `budget` reduces to one `DeclassificationBudget` (`ToolUp.Facts.Server`), built by
`DeclassificationBudget.countedCrossings` from the routine's operation id and `countedCrossings`, then
`DeclassificationBudget.withEpoch` with the case its `epoch` is bound to (`perpetual` to `PerpetualBudget`, `daily` to
`DailyBudget`, `monthly` to `MonthlyBudget`) and `DeclassificationBudget.withWithholdCharge` with the case its
`withholdCharge` is bound to (`charged` to `WithholdCharged`, `free` to `WithholdFree`). The budgets of every routine
that declares one are gathered, with the host's ledger, by `DeclassificationBudgetConfig.create` into the one
`DeclassificationBudgetConfig` the fact tier is composed with (`FactsComposeOptions.DeclassificationBudgets`), which
`DeclassificationBudgetGate` reserves and settles through. A composition in which no routine declares a budget leaves
that field `None`, and the gate takes no budget path at all. A reservation's lifetime is forge's default,
`PrivacyBudgetPolicy.DefaultReservationTtlMinutes`, fifteen minutes.

### §P3.27 `modelledFacts`

| Member | Type | Presence |
|---|---|---|
| `backend` | profile token (§P2.33) | OPTIONAL (8.7); absent for `blob` |
| `assistantTools` | boolean string | OPTIONAL (8.7); absent for `"false"` |
| `narrativeRunModes` | profile token (§P2.38) | OPTIONAL (8.27); absent for `approvedOnly` |
| `assistantRunModes` | profile token (§P2.38) | OPTIONAL (8.27); absent for `includingPreviews` |

**Modelled facts** (8.7): the store a host keeps a model's published outputs in, whether its assistant may read them,
and which run modes each surface admits as verified figures (8.27). A child of `appRoot` and a leaf; a composition
carries at most one (§P4.1). A published model output is a modelled fact — an estimate a statistical or analytical model
produced, carrying the model's provenance and how it ran — and never an observed fact: the store keeps none of the fact
tier's records and the fact tier none of its. A composition carrying no `modelledFacts` keeps no modelled fact store,
exactly as before 8.7.

- `backend` is one of §P2.33's tokens: which store keeps the records. Absent, `blob`.
- `assistantTools` says whether the host's assistant may read the records. `"true"` gives it tools of their own;
  absent, or `"false"`, it has none, and the records are read only where something else reads them, such as a grounded
  narrative citing one. Tools stand only over model inference (§P4.120) and a fact tier (§P4.121).
- `narrativeRunModes` is one of §P2.38's tokens: whether published narratives admit approved outputs (`promoted` and
  `frozen`) alone, or previews (`extendedPreview` and `refitPreview`) besides. Absent, `approvedOnly`.
- `assistantRunModes` is one of §P2.38's tokens: whether the assistant's answer gate admits previews (`extendedPreview`
  and `refitPreview`) alongside approved outputs (`promoted` and `frozen`), or approved outputs alone. Absent,
  `includingPreviews`.

**What it obliges.** A host keeps each published record under its own content address, in the scope it was published
in, and answers it only in that scope; republishing a stored record changes nothing, and a different record under a
stored address is refused, never overwritten. Where `assistantTools` is `"true"`, the assistant reads the records
through tools that read this store and no other, and so never answer an observed fact: each record it is given carries
the reference a grounded narrative cites it by, its value as rendered, the model's provenance and its run mode, and its
uncertainty where the model stated one. Every record is judged for its reader, by its own classification, by the fact
tier's disclosure gate before it is given, and one the gate withholds is given as its id and the restricting policy,
never its value. The tools also list the models that published, by version and run mode, naming only the metrics their
reader may see. Neither tool writes anything. At the narrative publication check, a record whose run mode is `promoted`
or `frozen` is admitted, and one whose run mode is `extendedPreview` or `refitPreview` is refused under a named reason
naming the reference and the run mode unless `narrativeRunModes` is `includingPreviews`. At the assistant's answer gate,
a record whose run mode `assistantRunModes` admits verifies with its run mode carried on the verdict (and shown on the
chat surface when it is a preview), while a preview record under `approvedOnly` does not verify.

**What it reduces to.** On forge the node reduces to `FactsCompose.withModelledFactStore` (`ToolUp.Facts.Server`), the
store over the composed blob storage. A `backend` of `postgres` reduces, besides, to
`PostgresModelledFactStoreCompose.withPostgresModelledFactStoreSignIn` (`ToolUp.FactStores.Postgres`), whose store
replaces the blob one in either order, given the connection string the deployment supplies and the sign-in
`TOOLUP_FACT_STORE_SIGN_IN` selects (§P9.2), and runs in the schema mode `TOOLUP_FACT_STORE_SCHEMA` selects (§P9.2). An `assistantTools` of `"true"`
reduces to `FactsCompose.withModelledFactTools`, which declares `query_modelled_facts` and `list_modelled_fact_models`
beside the fact tools; they arm where the model-inference tier composes. `narrativeRunModes` and `assistantRunModes`
reduce to `FactsCompose.withModelledRunModes` over `ModelledRunModePolicy` (`NarrativeRunModes` and `AssistantRunModes`,
each `ModelledRunModeAdmission.ApprovedOnly` or `ModelledRunModeAdmission.IncludingPreviews`; absent, both take
`ModelledRunModePolicy.defaults`).

### §P3.28 `signedStart`

| Member | Type | Presence |
|---|---|---|
| `profile` | profile token (§P2.35) | OPTIONAL (8.17); absent for `standard` |
| `lowestLevel` | profile token (§P2.36) | OPTIONAL (8.17); absent for `attributed` |
| `trustedKeys` | array of string | REQUIRED (8.17); one or two fingerprints, never empty (§P4.126, §P4.127) |

**A signed start** (8.17): the host refuses to start unless what is running is what was sealed. A child of `appRoot`
and a leaf; a composition carries at most one (§P4.1). A composition carrying none starts its host exactly as before
8.17: whether its host checks anything at start is its application's own affair, and the composition says nothing
about it.

- `profile` is one of §P2.35's tokens. Absent, `standard`.
- `lowestLevel` is one of §P2.36's tokens: the lowest level a start may stand on. Absent, `attributed`, which every
  verified seal meets.
- `trustedKeys` names each key whose seals the host accepts by its **fingerprint**: `sha256:` followed by the 64
  lowercase hexadecimal digits of the SHA-256 digest of the key's public key, encoded as a SubjectPublicKeyInfo in DER.
  It names one key or two. Two let a deployment trust the next key before its seals move to it, so the host need not
  stop for a key to change; the outgoing key starts hosts until the composition drops it, or until the deployment's own
  key ledger revokes it. A fingerprint names a public key and is never a secret. A key id is not used: it is a label,
  and whoever writes a key store can put another key under it.

The node carries no policy. Declaring it is a refusing start, and a composition wanting a host that records what it
finds and serves regardless declares no signed start. Leaving a member out never weakens the start: an absent profile
or level reads as the one stated above, and the host refuses all the same.

**What a deployment supplies, and a composition never carries.** The sealed deploy record the host was started from;
the sealed composition binding that accompanies it; the build transcript; the retirement of a decommissioned record,
where there is one; and the public key of each key it trusts. Each is made after the composition is written, the
record and the binding by the deployment that seals the build, so declaring one would be circular. A composition names
no setting for any of them and the environment profile's data states none (§P9): how a deployment hands them to its
host is between the deployment and the code that composes the host.

**What it obliges.** A host with a signed start:

1. runs the check over the finished application, after every other composition step and before it serves anything,
   under the declared profile and with the declared lowest level as its floor;
2. serves only on an affirmative verdict: `verified`, or `verified-unrecorded`, under which the sealed binding is older
   than something the host now records, and each thing it could not compare is named;
3. refuses to start on any other verdict, and names each difference it found, never a digest alone: `unsealed`, when
   no record or no binding was supplied; `unverified`, when a seal does not hold, an artifact does not match, or the
   binding belongs to another record; `drifted`, when the running composition is not the sealed one; `retired`, when
   a supplied retirement binds the record; and `below-verification-floor`, when the start stands below the declared
   level. A refused start ends with code 78 (§P9.4);
4. under `verified`, composes the capability gate, the seam grants and the isolated-execution check, and refuses to
   start where the composition cannot satisfy them;
5. builds its verifying keys from the public keys the deployment supplies, and verifies each seal under those keys
   only, never under whatever a key store holds under the key id a seal carries. A supplied key whose fingerprint
   `trustedKeys` does not name is set aside: it is never used to verify, and supplying it does not by itself stop the
   start. A declared key the deployment supplies no material for does not stop the start either, when the seals verify
   under the other. The start is refused when no supplied key is a declared one, naming the fingerprints it was given
   and the ones the composition declares; a seal made under any key that is not a declared one is `unverified`,
   naming the key id it carries.

**An unsealed start.** A host with a signed start runs with no sealed deploy record only where its run is a local
loopback run (§P9.6), judged on the deployed signals and on every address the listener binds, and the setting
`TOOLUP_ACCEPT_UNSEALED_START` is true (§P9.2). It then runs the same check under
the `standard` profile and serves: its verdict stays `unsealed`, in the row its audit log records and in its
verification report, and never reads as verified. The setting never relaxes a record that is supplied: a host given a
record gets the whole declared check, whatever the setting says. Unset, a start with no record is refused `unsealed`,
on a developer's machine too, and the refusal names the setting. Set outside a local loopback run, it refuses the
host's start, whether or not its composition declares a signed start. The start-up check `unsealed-start` makes that
judgement, over the listener's resolved addresses as well as the configuration; a question asked of the configuration
alone cannot see an address the host setting or a Kestrel endpoint decides, so an evaluator never serves on such an
answer without the host's start-up check having passed. **Still open:** a hosted host that shows none of §P9.6's
signals, listens on loopback only and is given the setting starts unsealed; §P9.6 says how a deployment closes that,
by stating its public base URL.

**What it does not prove.** Nothing about what the process does to itself after it starts: the composition is not
frozen. Nothing about the truth of what was sealed: a seal says who sealed a record and that it is unchanged, not that
what it records happened. Nothing about code linked into the process and composed with nothing. Nothing about the build
transcript when the deployment supplies none: that question is skipped, not answered. And the declaration is not
itself part of the sealed composition: a host built from a changed declaration is caught only through the digest the
deploy record holds of the host's own files.

**What it reduces to.** On forge the node reduces to `BootVerificationPreflight.runWithRetirement`
(`ToolUp.Platform.Server`), over `ServerApp.compositionManifest` of the finished application and a
`BootVerificationOptions` whose `Profile` is the `CompositionProfile` case `profile` names (`standard` is `Standard`,
`verified` `Verified`), whose `Policy` is `RefuseOnDrift`, and whose `MinimumLevel` is the `VerificationLevel` case
`lowestLevel` names (`attributed` is `Attributed`, `isolated-signer` `IsolatedSigner`, `runtime-quoted`
`RuntimeQuoted`). Its `Sealer` verifies under the supplied keys `trustedKeys` admits: each supplied key is read with
`PublicKeyAnchor.ofPem` or `PublicKeyAnchor.ofJwk` (`ToolUp.ArtefactSigning`) and admitted when
`PublicKeyAnchor.fingerprint` is a declared one, and the sealer's verifier is `PublicKeyArtefactVerifier.create` over the
admitted keys. Under `verified` the gates are
`VerifiedCompositionProfile.auditedGate` and `VerifiedCompositionProfile.auditedSeamGate`, and an external-compute
dispatcher passes through `VerifiedCompositionProfile.enforceExecutionProfile`. Whether a run with no record may start
unsealed is `BootVerificationPreflight.mayStartUnsealed`, which answers with the reason when it may not; it reads the
configuration only, and the host's start-up check `unsealed-start` judges the listener's addresses before the host
serves.

### §P3.29 `selfHostedModel`

| Member | Type | Presence |
|---|---|---|
| `address` | string | exactly one of `address` and `addressSetting` (8.23, §P4.131) |
| `addressSetting` | string | exactly one of `address` and `addressSetting` (8.23, §P4.131) |
| `model` | string | REQUIRED (8.23, §P4.132) |
| `weights` | string | REQUIRED (8.23); a digest (§P4.133) |
| `keySecret` | string | OPTIONAL (8.23); absent when the server takes no key, never blank (§P4.134) |
| `abilities` | array of profile token (§P2.37) | OPTIONAL (8.23); absent for none, never empty (§P4.134) |

**A model the deployment hosts itself** (8.23): the selection holding it composes a provider for a model server the
deployment runs, not one a third party runs. A child of a `companionSelection` whose `slot` is `aiProvider` and of
nothing else, and a leaf; a composition carries at most one (§P4.1, §P4.129, §P4.130). A composition carrying none
composes its model provider exactly as before 8.23.

- `address` is the server's root URL, under which it answers chat completions (`/v1/chat/completions`) and lists its
  models (`/v1/models`), fixed when the composition is written. `addressSetting` names instead the setting the host
  reads the address from when it starts, for an address the deployment supplies (§P9.5), and its value is held to
  everything `address` is. Either way the address is an absolute `http` or `https` URL carrying no user, password,
  query or fragment, on a host §P4.131 admits.
- `model` is the model's name as the server reports it in each answer and in its list of models.
- `weights` identifies the weights the deployment means the server to load, as an algorithm and a digest: `sha256:`
  followed by the 64 lowercase hexadecimal digits of a SHA-256 digest. The digest is taken over the files the server is
  given to load the model's parameters from. Where that is one file, it is the digest of the file's bytes, the value a
  published checksum of that file states. Where it is several, it is the digest of a listing of them in UTF-8: for each
  file, the 64 lowercase hexadecimal digits of its own digest, two spaces, its path relative to the directory holding
  the files with `/` between the parts, and a line feed, the lines ordered by path compared byte by byte, which is what
  `sha256sum` prints for the files in the C locale, sorted. Two people with the same files reach the same value however
  they fetched them; renaming a file of a set changes it.
- `keySecret`, when present, names the secret the server's key is held under in the composed secret store, in the
  platform's own scope; the host sends the key as a bearer token. It names a place, never a value: no key is ever
  carried by a composition (§P3.5). Absent, the host sends no credential.
- `abilities` names what the server is stated to do (§P2.37), each once. Absent, it is stated to do none of them: a
  plain, whole, text-only chat. A host claims no ability the declaration does not name.

The node carries no funding and no choice of provider. The selection's `impl` stays opaque (§P2.3): the declaration,
not `impl`, decides that the selection composes the self-hosted provider, and an evaluator composes it for a selection
carrying a declaration and for no other.

**What a deployment supplies, and a composition never carries.** The model server and the weights it loads; the
address, where the composition names its setting; the key, stored under `keySecret` in the composed secret store; and
the egress policy the host's calls go through. A composition carrying a key or a password would publish it, so an
address carrying either is refused (§P4.131) and a key is only ever named.

**What it obliges.** A host whose composition declares a self-hosted model:

1. composes one model provider, for the declared server, and no other, so every model call it makes goes to the
   declared address and nowhere else. It follows no redirect and uses no proxy, and its calls go through the egress
   policy on the model-provider surface, so a policy admitting the server's origin alone is all a call can reach;
2. refuses to start when a part the declaration needs is missing or refused, naming each: the address setting unset or
   blank, or its value an address §P4.131 refuses (§P4.137). The composition's own parts are refused before it is ever
   started (§P4.131 to §P4.134), and the host reads the setting once, at start;
3. serves only what the server says the declared model answered: an answer reporting another model, or none, is
   refused and never returned, and a call naming another model is refused before it is sent;
4. claims exactly the declared abilities, and checks a structured answer against its schema before it returns it,
   whatever the server says it constrained;
5. reports the server ready only when the server answers its list of models and the list names the declared model.

**Still open.** A host does not refuse to start when the secret `keySecret` names is absent from its secret store. The
key is read for each call, so the host starts, its readiness reports the server not ready, naming no value, and each
model call fails naming the secret, while the host serves everything else. A deployment that wants an absent key to
stop a rollout waits for readiness before it serves.

**What it does not prove.** Not which weights the server loads: no host reads the weights or asks the server for their
digest, and a server reports a name, which anyone can give any model. `weights` is the deployment's statement of what
it means to run, recorded where a reader of the composition can compare it with what was deployed. Not that the server
at the address is the deployment's own: an address names a place, and who answers there is the deployment's network's
affair. Not that the model behaves in any particular way: the name check says which name the server reports, not what
produced the answer. And not that the server keeps what it is sent to itself, which is the deployment's to settle with
whoever runs the machine it is on.

**What it reduces to.** On forge the node reduces to `SelfHostedProvider.create` (`ToolUp.AIProviders.SelfHosted`) over
the composed secret store and a `SelfHostedSettings` whose `Address` is `address`, or the value of the setting
`addressSetting` names as the host reads it at start; whose `Model` is `model`; whose `KeySecret` is `keySecret`, `None`
when it is absent; and whose `Abilities` is a `SelfHostedAbilities` with each named ability on (`tools` is `Tools`,
`vision` `Vision`, `constrainedAnswers` `ConstrainedAnswers`, `streaming` `Streaming`) and every other off, which absent
is `SelfHostedAbilities.none`. The AI tier's factory is `DefaultAIProviderFactory.singleProvider` over
`SelfHostedProvider.descriptor` of the same settings and that provider, so every request is served by it and no
caller's configuration is read; and the readiness probe is `SelfHostedProviderHealth.create` over the same store and
settings, registered as a health check. Each refusal is a `SelfHostedSettingError`, described by
`SelfHostedSettingError.describe`, and `SelfHostedSettings.validate` answers the refusals settings earn without building
a provider. `weights` reduces to nothing: forge has no option it sets, and nothing on forge compares it.

## §P4. Composition rules

Each rule names the class it is refused under. All are profile classes (core §9.2) and none is
numbered into the core set.

### §P4.1 Containment — `containment-invalid`

| Parent | Admissible children |
|---|---|
| `appRoot` (root) | `serverConfig`, `dataType`, `moduleRef`, `clientShell`, `portAllocation`, `layoutRef`, `pageRef`, `groundedNarrative`, `referenceData`, `dataDelivery`, `reportTemplate`, `reportProducer`, `subscriptionPrincipal`, `standingSubscription`, `factBrowse`, `theme`, `uiControl`, `datasetModel`, `storedPage`, `knowledgeCollection`, `answerGate`, `forecasts`, `narrativeLearning`, `delegateFacts`, `declassificationRoutine`, `modelledFacts`, `signedStart`, `extensionRef` |
| `serverConfig` | `companionSelection`, `connectorRef`, `configKnob` |
| `companionSelection` whose `slot` is `aiProvider` | `aiFunding`, `selfHostedModel` |
| `companionSelection` whose `slot` is `vectorStore` or `embeddingProvider` | `entityReads` |
| `pageRef`, `layoutRef`, `groundedNarrative` | `entityReads` |
| everything else | none — every other kind is a leaf |

At most one `serverConfig`, at most one `clientShell`, at most one `portAllocation`, at most one
`factBrowse`, at most one `theme`, at most one `uiControl`, at most one `answerGate`, at most one `forecasts`, at most one `narrativeLearning`, at most one `delegateFacts`, at most one `modelledFacts`, at most one `signedStart` and at most one `selfHostedModel` per composition, at most one `aiFunding` per `companionSelection`, and at most one `entityReads` per
surface. A `selfHostedModel` anywhere but under an `aiProvider` selection, or a second one, is refused under the classes
of §P4.129 and §P4.130, not `containment-invalid`.

### §P4.2 Layers — `layer-duplicate`

A layer token appears **at most once** in `layers`. Order is the application order and is preserved
(core §5.1); this profile states no required ordering, because the layers it registers commute.

`rag` **subsumes** `ai`: a composition carrying both is well-formed and the `ai` layer is redundant.
This profile does not refuse it — a redundant layer is a tidiness question, and refusing it would
break compositions that are correct.

### §P4.3 The client shell needs a base that bundles a client — `client-shell-unsupported-base`

A `clientShell` node is admissible only under base `serverApp`. Under
`publicRenderingServerApp` there is no client to shell, and a composition carrying one is stating
something the host cannot do.

The same applies to `portAllocation.client`: under `publicRenderingServerApp` there is no
development-time client toolchain to serve, so the member SHOULD be absent. It is a SHOULD rather
than a MUST because a port reservation is a deployment fact that may be held for a reason outside
the composition, and refusing a reservation is a poor trade for a fact nobody has to act on.

### §P4.4 An undeclared surface kind derives as `view`

Where a `moduleRef` carries no `surfaceKind` (core §5.4), this profile **derives** `view`.

The derivation is the profile's, and it is not the same thing as the composition having said so. It
is `view` because every module reference in this profile carries a client view technology and nothing
else, so what an unannotated surface is read as comes off the client tier. A composition that means
`webhook` or `api` declares it; the derivation is what a reader does with silence, not a default the
document contains.

### §P4.5 Citation obligation

Restating §P2.4 as a rule so it is in one list with the others: `fuaranUI` requires a `viewSpec`;
`bareFeliz` and `custom` MUST NOT carry one (`citation-unexpected`). A `fuaranUI` node carrying no
`viewSpec` is **accepted** as a migration read (core §9.3) and re-emitted with the reader's current
revision; a writer MUST NOT produce one.

### §P4.6 Identity

This profile requires that a `moduleRef`'s `id` is the identity by which the composed unit is known
to the build — the same string, not a derivation of it. Nothing enforces it at read time, and it is
stated because an implementation that synthesises module ids from tree position will produce
compositions that stop resolving the first time a module moves.

### §P4.7 A declared fact table needs a fact tier — `fact-store-absent`

A `moduleRef` carrying `factTables` (core §5.4) is admissible only in a composition whose `FactStore`
setting (§P2.5) is `EnabledFactStore`. A unit that declares tables in a composition with no fact tier
is declaring writes the host has nowhere to put, and reducing it would produce a unit whose output
silently goes nowhere.

### §P4.8 One writer per fact table — `fact-table-duplicate`

A fact-table `id` is declared **at most once** in a composition, across every `moduleRef`. A table
with two declared writers has no single account of what produced its rows.

### §P4.9 A knowledge base composes over model inference — `knowledge-base-without-ai`

A `knowledgeBase` layer is admissible only in a composition whose `layers` also carry `ai` or `rag`
(which subsumes `ai`, §P4.2). The knowledge base is applied to the model-inference tier — it is what
that tier answers from — so a composition carrying it with no such tier names a capability with
nothing to attach to, however completely its seams are bound.

The rule constrains layers, not seams. Which seams a `knowledgeBase` composition binds (the
model-provider and embedding seams it ingests and answers through) is the evaluator's completeness
question, exactly as it is for `ai` and `rag`; this profile states no seam requirement for any layer.

### §P4.10 The rendering layer composes onto a client-bearing base — `public-rendering-layer-unsupported-base`

A `publicRendering` layer is admissible only under base `serverApp`. The base
`publicRenderingServerApp` already renders server-side; carrying the layer as well would compose
rendering a second time onto a host that has it.

### §P4.11 A page needs a rendering tier — `page-without-rendering-tier`

A `pageRef` is admissible only in a composition that renders server-side: base
`publicRenderingServerApp`, or a `publicRendering` layer. A page in any other composition is a page
nothing serves.

### §P4.12 A page is rendered on the server — `page-view-client-only`

A `pageRef`'s `view` is `fuaranUI` or `custom`. `bareFeliz` names the host's client view technology,
and a page is rendered before any client runs.

Whether a gated page has an identity seam bound to gate WITH is the evaluator's completeness question,
as every seam requirement is (§P4.9); this profile states the audience, and the evaluator says what
honouring it takes.

### §P4.13 A fact-store backend needs a fact tier — `fact-store-backend-without-tier`

A `FactStoreBackend` setting (§P2.5) whose value is not the default `Blob` is admissible only in a
composition whose `FactStore` setting is `EnabledFactStore`. A backend chosen for a fact tier the
composition does not compose names a store nothing writes to.

### §P4.14 A declared fact table states its definition — `fact-table-undefined`

Every fact table a `moduleRef` declares carries a `definition` (core §5.4). A table named only by its
references leaves a host that declares tables to be written with nothing to declare it from, and an
evaluator that reduced it anyway would have to invent the subject level, the shapes, the grain, the
cadence and the rest — which is the outcome this rule exists to refuse.

### §P4.15 A definition agrees with its references — `fact-table-definition-disagrees`

A defined table's reference members restate its definition: `subjects` is exactly the definition's
`hierarchy`, `metrics` is the columns' `metric`s in column order, and `grains` is exactly its
`periodGrain`. The references are kept because the core requires them; a table that says two
different things about what it covers has said neither.

### §P4.16 A case that takes an argument has it, and no other does — `fact-definition-argument`

A disclosure carries `policy` exactly when its `class` is `restricted`; a staleness object carries
`windowSeconds` exactly when its `policy` is `freshFor`; a roll-up object carries `tolerance` exactly
when its `kind` is `additive`, and the tolerance is a decimal literal (an optional `-`, digits, and
optionally a `.` followed by digits).

### §P4.17 A definition is well-formed — `fact-table-malformed`

A defined table names a non-empty `producingOperation`, declares at least one column, names no metric
in two columns, and has a positive `refreshCadenceSeconds`.

### §P4.18 A column's metric is registered — `fact-table-metric-unregistered`

Every column's `metric` is the `id` of a metric some `moduleRef` in the composition registers in its
`metricDefinitions`. A column for a metric nothing defines has no unit, direction or staleness to be
written under.

### §P4.19 A table's hierarchy and level are registered — `fact-table-subject-level-unknown`

A defined table's `hierarchy` is the `id` of a subject hierarchy some `moduleRef` registers in its
`subjectDefinitions`, and its `level` is one of that hierarchy's `levels`. A row's subject is a path
from the hierarchy's root down to the table's level, so a level the hierarchy does not have places no
row anywhere.

### §P4.20 One unit per definition — `grounding-definition-duplicate`

A metric `id` is registered by at most one `moduleRef`, and so is a subject hierarchy `id`. Two units
defining one identity give a host two definitions with nothing to choose between them. One unit
registering an identity twice is not refused here, and a writer has no reason to produce it.

### §P4.21 A grounded narrative composes over model inference and a fact tier — `narrative-tier-absent`

A `groundedNarrative` is admissible only in a composition whose `layers` carry `ai` or `rag` (the
narrative is written by a model) and whose `FactStore` setting is `EnabledFactStore` (its numbers are
references to facts, and its check is the fact tier's). Which seams a run that reacts to a change needs
bound — a scheduler to enqueue it on — is the evaluator's completeness question (§P4.9).

### §P4.22 What a narrative names is declared — `narrative-reference-undeclared`

A `groundedNarrative`'s `moduleId` is the `id` of a `moduleRef` in the composition; every `onCommit`
entry is the `id` of a fact table some `moduleRef` declares; every `dependsOnMetrics` entry is the `id`
of a metric some `moduleRef` registers in its `metricDefinitions`; `page`, when present, and the `page` of every entry
of `pages` (8.12) is the `id` of a `pageRef`; and `runsAs`, when present, is the `id` of a `subscriptionPrincipal`
(6.3). A narrative naming something the composition does not declare would read, or publish to, something that is not
there, or run as nobody.

### §P4.23 A narrative's pages each select its narrative one way — `narrative-page-invalid`, `narrative-page-form-twice`, `narrative-page-capture-absent`, `narrative-pages-beside-page`

A `groundedNarrative` serves its `page`, or each page its `pages` names (8.12). This rule holds each of them, in either
form, and refuses under the class it names:

- **A latest page at a captured route** — `narrative-page-invalid`. The `pageRef` a narrative names as its `page`, with
  no `pageCapture`, or as a `latest` entry, has a route with no `{name}` capture. The page serves the run's LATEST
  narrative, and a captured route names a family of pages that no single narrative chooses between.
- **A capture the page's route does not carry** — `narrative-page-invalid`. A `pageCapture` (7.13), or the `capture` of a
  `dated` or `permalink` entry, is the name of a `{name}` capture of its page's route, and a `pageCapture` stands beside a
  `page`. The capture chooses between the narratives the run published, one per address or one per stored id, so the
  family of pages has one narrative for each; a capture the route lacks selects by a value no request could ever carry.
- **One page named twice** — `narrative-page-invalid`. No page is named by two narratives, nor twice by one, whether as
  a `page` or in an entry of `pages`: two runs serving one page would give it two latest narratives, and one page
  selecting two ways would answer one request twice.
- **Two pages of one form** — `narrative-page-form-twice`. A narrative's `pages` holds at most one entry of each form
  (8.12). Two pages of one form serve the same narratives at two routes, so a reader could not tell which address is the
  report's, and a link to one would not be a link to it.
- **A dated or permalink page selected by no capture** — `narrative-page-capture-absent`. An entry whose `form` is
  `dated` or `permalink` carries a `capture` (8.12). Without one the page names no value to select its narrative by, so
  it would serve none, or every one at once.
- **The set beside the single-page members** — `narrative-pages-beside-page`. A narrative carries `page` or `pages`,
  never both (8.12): the set says where the run is served, and a second statement beside it would say it twice, with
  nothing to tell a host which is meant.

Each fault is refused once for the narrative that commits it, and one page named twice once for the page.

### §P4.24 A narrative is well-formed — `narrative-malformed`

A `groundedNarrative` has a non-empty `displayName`, `principal`, `title` and `prompt`; at least one
section; a non-empty `id` and `heading` on every section, and no section `id` twice; no empty tag; no
entry twice in `dependsOnMetrics` or `onCommit`; `cadence` and `runsAs` both present or both absent (6.3, §P3.4);
`timeZone` only beside `cadence` (7.16), since a zone with no schedule to read on it would be one the author believes is
honoured; and,
when `triggers` is present (7.3), at least one trigger and no trigger twice, each trigger's members in §P3.4's grammar,
its `table` the `id` of a fact table some `moduleRef` declares, and its `metric` one of that table's `metrics`, carried
by a column whose `shape`, where the table declares a `definition`, is `scalar`; its `denominator`, when present (8.2),
another of that table's `metrics`, not `metric`, held to the same `shape`; and its `level`, when present (8.2), one of
the `levels` of the subject definition the table's `definition` names as its `hierarchy`, above the table's own
`level`, with every metric it sums (`metric`, and `denominator` when present) one whose `rollUp` `kind` is `additive`.
A question about a table that is not there, or a figure that cannot be compared, never fires, and a reader of the
composition would believe it could.

A narrative carrying `template` (7.10) is held to this rule, and to §P4.21–§P4.23, as the narrative the template expands
to (§P3.4): its prompt and its sections are the expansion's, so a template supplies the non-empty prompt and the
sections a narrative without one must carry itself. The composition's own `template` is two parts joined by exactly one
`/`: a unit id, non-empty, and a template id of 1 to 64 ASCII letters, digits, `.`, `_` and `-`, beginning with a letter
or a digit; and its `sections`, when given, holds at least one section and no section `id` twice: a reference no unit could publish under,
and a re-wording of nothing, are malformed before any template is read.

A narrative carrying `knowledgeReads` (7.11) names at least one collection, and no collection twice: a read of nothing
is the absent member spelled a second way, and a collection named twice is one read twice.

A narrative carrying `referenceKinds` (8.28) names at least one kind, names no kind twice, and includes `fact`: an
empty list is the absent member spelled a second way, a kind named twice is one kind declared twice, and omitting
`fact` both misstates what the narrative admits (every grounded narrative admits observed facts) and spells the same
admitted set a second way alongside the list that names `fact`. A kind outside §P2.39 is `token-unregistered`, and is
not refused here.

A narrative carrying `address` (7.13) names it in §P3.20's grammar for `seed`, and one carrying `pageCapture`, or a
`dated` entry in its `pages` (8.12), carries `address` beside it, and its `pageCapture` is not empty: a page selecting by
an address no run publishes under would answer every request as missing.

### §P4.25 A funding composes over model inference — `ai-funding-tier-absent`

An `aiFunding` is admissible only in a composition whose `layers` carry `ai` or `rag`. Who pays for model
calls is a question only a host that makes them can answer.

### §P4.26 A funding names the host's key exactly when the host pays — `ai-funding-malformed`

Under `platformOnly` and `permissiveWithPlatformFallback` the `aiFunding` carries `keyEnv`; under
`strictBYOK` it does not. The permissive policy is host-paid for this rule: the host pays for every
caller who has configured no key of their own, so its key is named exactly as under `platformOnly`. `keyEnv` is an environment-variable name: a letter or `_`, then letters,
digits and `_`. A host that pays with no named key boots with a provider it cannot call; a `keyEnv`
under `strictBYOK` names a key nothing reads.

### §P4.27 A caller's own key needs a secret store — `ai-funding-secret-store-absent`

A composition carrying an `aiFunding` whose `policy` is `strictBYOK` or
`permissiveWithPlatformFallback` binds the `secretStore` seam. A caller's own key is read from that
store, and a composition that binds none has nowhere to read it from.

### §P4.28 A page's layout is one the composition registers — `page-layout-unregistered`

A `pageRef`'s `layout`, when present, is the `name` of a `layoutRef` in the same composition. A host
asked to frame a page in a layout nothing registered frames it in some other one, or in none, and
neither is what the composition said.

### §P4.29 A typed capture is a capture of its own route — `page-capture-undeclared`

Each member name of a `pageRef`'s `captures` is the name of a `{name}` segment of that page's `route`.
A type for a segment the route does not capture constrains nothing, and would read as a guard that is
not there.

### §P4.30 A declared title is not blank — `page-title-blank`

A `pageRef`'s `title`, when present, carries a character other than white space. A blank title is "no
title" spelled a second way, and the absent member already says it.

### §P4.31 A publication names its readers and its scope — `page-publication-malformed`

A `publication` page's `readers` is non-empty, names each reader once, and each reader, like its
`publishingScope`, is a NAME: non-empty, and carrying no white space, no control character, no `,` and
no `:`. An empty reader set is a publication nobody may read, and a blank scope is a page with nothing to
read; a host refuses both readers silently, so the composition refuses them first. The two separator
characters are excluded so that every name round-trips through the textual form hosts commonly give an
audience (`publication:<scope>:<reader>,<reader>`).

### §P4.32 A reference dataset is one a host can load — `reference-data-malformed`

A `referenceData` node's `source` is a relative path: one or more segments separated by `/`, no segment
empty, `.` or `..`, and no `\`, `:` or control character anywhere — so it names one file under the
application's root on every host, and cannot name one outside it. Its `contentHash` is `sha256:`
followed by exactly 64 lower-case hexadecimal digits. Its `columns` is non-empty, and each column's
`name` is non-empty, carries no leading or trailing white space, no `,`, no `"` and no control character,
and is named once; the first column's name does not begin with `#`, which would make the header read as a
comment (§P3.6). Each is a declaration a host could only meet at start, as a refusal to serve; the
composition refuses it first. A column type outside §P2.12 is `token-unregistered`.

### §P4.33 A subject's calendar is a declared dataset — `subject-calendar-unresolved`

Every subject definition (core §5.4) that states a `calendar` names the `id` of a `referenceData` node in
the same composition. That dataset is the calendar the subject's periods are counted in, so a fact's
period labels trace to a dataset pinned by its hash rather than to a tag nothing declares. A subject
definition stating no calendar is untouched: its periods are the deployment's default. This is the rule
that made 3.0 a major version (§P1).

### §P4.34 An owned entity is declared once, by one unit, in a form a host can carry — `entity-malformed`

An owned entity's `name` is not blank, and no two `moduleRef`s declare an entity of the same `name`: an
entity's record belongs to the unit that owns it, so a second owner is two declarations of one record. A
unit declares each entity once. An entity's disclosure takes a `policy` exactly when its `class` is
`restricted`, and a stated `policy` is not blank (the §P4.16 rule, applied to an entity). A classified
field's `fieldPath` is not blank and is classified once per entity, and a stated `encryptionKeyId` is not
blank — the absent member already says "the deployment's master key". A `level` outside §P2.13, an
`aiExposure` outside §P2.14 and a disclosure `class` outside §P2.8.3 are `token-unregistered`.

### §P4.35 A unit owning an entity no model may see is not exposed to a model — `entity-exposure-forbidden`

A `moduleRef` whose `aiExposure` is `queryable` owns no entity whose disclosure `class` is other than
`surfaceable`. `internal` data is never an egress output and `restricted` data is governed by a policy a
composition cannot read, so a model reaching either through the AI surface is a route the entity's own
class forbids. At 3.1 the AI route is the unit's: a host reaches a unit's data through the cross-unit AI
surface or not at all, so the refusal names the unit, the entity and the exposure. A unit stating no
`aiExposure`, or `notQueryable`, meets the rule whatever it owns.

### §P4.36 What a delivery names is declared — `delivery-reference-undeclared`

A `dataDelivery` node's `source` is the `id` of a `connectorRef` in the same composition, its `module`
(when present) the `id` of a `moduleRef` in it, and its `principal` (when present, 6.2) the `id` of a
`subscriptionPrincipal` in it. A delivery naming a source nothing declares delivers nothing, and one
naming a unit nothing composes names a route no host runs.

### §P4.37 A source is delivered one way — `delivery-duplicate`

No two `dataDelivery` nodes name the same `source`. Two declarations of how one source's data arrives are
two answers to one question; the composition states one.

### §P4.38 An upload has a blob store to land in — `delivery-store-absent`

A composition carrying a `dataDelivery` whose `mode` is `upload` or (6.2) `watched` selects `blobStorage`
(§P2.3). An uploaded file is stored before it is ingested, and a watched location is a prefix in that store;
where either lands is the composition's choice, not a host default a deployment discovers.

### §P4.39 An upload arrives through a connector that reads files — `delivery-source-unfit`

The `connectorRef` an `upload` delivery names is one the host ingests by reading a file from the selected
blob store. Which connectors those are is the host's population, so a host refuses a delivery through a
connector it does not know to read files — a database, a warehouse or an API reads no uploaded file, and
an upload delivered through one would be stored and never read. The same holds for a `watched` delivery
(6.2), whose objects are files in that store. A `scheduledPull` names a `connectorRef` the host composes a
connector for: a source no composed connector answers is one nothing can pull.

### §P4.40 A disclosure policy is declared once, in a form a host can carry — `disclosure-policy-malformed`

A policy's `policyRef` is not blank, and no two declarations — in one `moduleRef` or in two — name the same
`policyRef`: a host keeps one stance per reference, so a second declaration would silently replace the
first. A policy lists each surface at most once, and a stated `contributorScope` is not blank — the absent
member already says "no per-party claim". A `mode` outside §P2.16 and a surface outside §P2.17 are
`token-unregistered`. A `restricted` disclosure naming a reference no unit declares is **not** refused by
this rule or any other (§P3.9); an implementation MAY report it as a warning.

### §P4.41 A grounded narrative publishes only what its facts' policies permit — `narrative-surface-forbidden`

For each metric a `groundedNarrative` names in `dependsOnMetrics`, consider every fact table whose
`definition` carries a column for that metric, and that column's disclosure (its own, else its table's).
When there is at least one such column and every one is `restricted` under a **declared** policy whose
`permitSurfaces` exclude the narrative's `surface`, the composition is refused, naming the narrative, the
metric, each table and the surface: the host's gate would deny every fact the narrative could cite for
that metric. One column whose disclosure admits the surface — `surfaceable`, or a declared policy that
permits it — meets the rule, because a narrative reads every fact its scope holds. A column under an
undeclared policy, or `internal`, cites no declared policy and is outside this rule.

### §P4.42 A surface's edges are declared once, in a form a composition can check — `entity-reads-malformed`

An edge's `module` and `entity` are not blank, and an `entityReads` lists each edge at most once: one edge
is one statement, and a second copy is the same statement said twice.

### §P4.43 An edge names a declared entity — `entity-read-undeclared`

An edge's `module` is the `id` of a `moduleRef` in the same composition, and its `entity` the `name` of an
entity that unit declares in `entities`. An edge to anything else names a record whose class nothing
states, so nothing could say whether the surface may read it.

### §P4.44 A surface reads no entity its class forbids — `surface-entity-forbidden`

No edge names an entity whose disclosure `class` is other than `surfaceable`. Every surface an
`entityReads` may describe is a route to a model or to a published page, and a class other than
`surfaceable` forbids the entity every such route (§P4.35 states the same of the unit's own AI exposure).
A `restricted` entity's policy is not consulted: a disclosure policy (§P3.9) governs the facts a host's
gate discloses, never a unit's own records. The refusal names the surface, the entity, its unit and the
class. A surface reading a unit that owns such an entity while declaring no `entityReads` is **not**
refused by this rule or any other; the unit's boundary is §P4.35's, and an implementation MAY report the
undeclared edges as a warning.

### §P4.45 A subscription's key is one a host can store under — `subscription-key-invalid`

A `standingSubscription`'s `id` — its key — holds only letters and digits (each a character of Unicode
general category L or Nd), `.`, `-` and `_`. The key becomes part of a storage path and of the
idempotency key of the job that runs it, so a space, a `/` or any other character is refused rather than
escaped.

### §P4.46 What a subscription and a producer name is declared — `subscription-reference-undeclared`

A `standingSubscription`'s `producer` is the `id` of a `reportProducer`, its `template` the `id` of a
`reportTemplate`, its `principal` the `id` of a `subscriptionPrincipal`, and each `producer` its `digest`'s
`further` entries name the `id` of a `reportProducer` (7.7), each in the same composition. A `reportProducer`'s `narrative` is the `id` of a `groundedNarrative` and its `template` the
`id` of a `reportTemplate`. A reference to anything else would run, render or deliver as something that
is not there. Each undeclared reference is one refusal.

### §P4.47 A producer fills a placeholder a narrative can fill, and leaves none required — `producer-placeholder-unfit`

A `reportProducer`'s `placeholder` is the `key` of a placeholder its template declares, and that
placeholder's `kind` is `text`: a narrative is prose, and is supplied to no other kind. No OTHER
placeholder of that template is `required`: the producer supplies one value, so a template requiring a
second could never render under it. (A producer whose `template` names no `reportTemplate` is
§P4.46's, and is not also refused here.)

### §P4.48 A subscription names a recipient — `subscription-recipients-empty`, `subscription-addressed-twice`

A `standingSubscription` carries exactly one of `recipients` and `audience` (7.17). Carrying `recipients`, it holds at
least one entry that is not blank; a subscription carrying neither member, or an empty or wholly blank `recipients`, is
refused as `subscription-recipients-empty`. A subscription delivering to nobody is a declaration error, refused here
rather than run on schedule to no effect. A subscription carrying both is refused as `subscription-addressed-twice`: a
host could only deliver to one of them, and a reader of the composition could not tell which. A subscription carrying
`audience` alone meets this rule, and §P4.104 says which audiences it may name. Presence decides, as it does for a
principal (§P4.82): a blank `audience` beside `recipients` is both. Refused once per subscription.

### §P4.49 A subscription's schedule is a cron expression in the registered grammar — `subscription-schedule-invalid`

A `standingSubscription`'s `schedule` is five fields separated by one or more spaces or tabs, in the
order `Minute Hour DayOfMonth Month DayOfWeek`. Each field is one of:

- `*` — every value;
- `*/N` — every Nth value, `N` a positive integer;
- a comma-separated list of integers; or
- one integer.

Every integer is within its field's range: Minute 0–59, Hour 0–23, DayOfMonth 1–31, Month 1–12,
DayOfWeek 0–7, where both 0 and 7 are Sunday. Nothing else is registered: no range (`1-5`), no name
(`MON`, `JAN`), no `?`, `L`, `W` or `#`, and no seconds or years field. `0 6 * * 1` is 06:00 every Monday;
`0 6 * *` (four fields) and `0 6 * * MON` are refused.

The expression is read on the wall clock of the zone the node's `timeZone` names (7.16), and in UTC when it names none,
as every schedule was before 7.16. On a zone's wall clock each field matches local time, and a clock change is honoured
once per local occurrence: a local time the change skips fires once, at the instant the gap ends, and a local time the
change repeats fires once, at its first occurrence. `0 7 * * *` on `Europe/London` is 07:00 GMT in winter and 07:00 BST
in summer; without a zone it is 07:00 UTC all year. §P4.59 and §P4.62 read a pull's and a narrative's `cadence`, and the
`timeZone` beside it, the same way, and §P4.103 says which zones a composition may name.

### §P4.50 A subscription has an email sink to deliver through and a scheduler to run on — `subscription-sink-absent`, `subscription-scheduler-absent`

A composition declaring a `standingSubscription` selects:

- an **email** `transactionalSink` — a `companionSelection` whose `slot` is `transactionalSink` and whose
  `impl` is `Smtp` or `SendGrid`. The report job delivers a transactional email; a sink of another kind
  (SMS, push, a messaging app) cannot carry it. Its absence is `subscription-sink-absent`. This rule reads
  those two `impl` spellings and registers nothing else about `impl` (§P2.3).
- a `jobScheduler` — the schedule runs on the host's scheduler. Its absence is
  `subscription-scheduler-absent`.

Each is refused once for each subscription that lacks it.

### §P4.51 A placeholder carries what its kind carries — `template-placeholder-malformed`

A placeholder's members are those its `kind` carries, and nothing else:

- `hint` appears only on a `number` or `date` placeholder (a format hint, OPTIONAL there) or an `image`
  placeholder (its MIME type, REQUIRED there). A `text` or `table` placeholder carries no `hint`, and an
  `image` placeholder without one is refused.
- `columns` appears only on a `table` placeholder.

A column is held to the same `hint` rule by its own `kind`. A column whose `kind` is `table` is not this
rule's: §P2.20 does not register it, so it is `token-unregistered`, as is a placeholder or column kind
outside §P2.19 or §P2.20, and a template or subscription `format` outside §P2.18.

### §P4.52 A subscription and its template agree on their format — `subscription-format-unfit`

A `standingSubscription` and the `reportTemplate` it names have the same `format`, unless both are
`markdown` or `html`. A subscription's `format` is the format its report is rendered to (§P3.14), and a
host renders the named template's body in it: a `pdf` subscription over a Markdown body would print
Markdown source as HTML, a Markdown or HTML subscription over a `pdf` template would deliver print HTML as
something else, and a subscription and template disagreeing over `docx` or `xlsx` would read a document's
bytes as text, or text as a document. None fails at the host — each renders, wrongly — so the disagreement
is refused here. A subscription and template that disagree between `markdown` and `html` are not this
rule's, as at 3.5. (A subscription whose `template` names no `reportTemplate` is §P4.46's, and a format
outside §P2.18 is `token-unregistered`'s; neither is also refused here.) Refused once per subscription. At 3.6 the rule was stated for `pdf` alone; 3.7 extends it
to the binary formats it registers.

### §P4.53 A template's body is the form its format takes — `template-body-unfit`

A `reportTemplate` whose `format` is a text format (`markdown`, `html`, `pdf`) carries a text body, and one
whose `format` is a binary format (`docx`, `xlsx`) carries a binary body (§P3.11). A host fills a text body
as text and a binary body as a document, so a Word document held as a string, or a Markdown body held as a
file, is a template no host renders as declared. A template whose `format` is unregistered is §P2.18's
`token-unregistered` alone. Refused once per template.

### §P4.54 A binary body names a file a host can load — `template-source-malformed`

A binary body's `source` is a relative path under the application's root, and its `contentHash` is
`sha256:` followed by exactly 64 lower-case hexadecimal digits — the grammar §P4.32 holds a reference
dataset's `source` and `contentHash` to, so a template file names one file under the application's root on
every host and cannot name one outside it. Each is a declaration a host could only meet at start, as a
refusal to serve; the composition refuses it first. Refused once per malformed member.

### §P4.55 A composition with a client shell names the application — `short-name-required`

A composition carrying a `clientShell` carries `shortName` on its root (core §5.1). An evaluator of this
profile names the solution it builds after the application — `<shortName>` with the build tool's solution
suffix, verbatim — and an application that bundles a client is one an operator builds, launches and tells
apart from its neighbours by that name. A composition with no `clientShell` MAY omit the member, and an
evaluator then names its solution by a fixed default; one carrying the member is named by it whether or
not it carries a client shell. Refused once, at the root. A `shortName` that is present and malformed is
the core's refusal (`short-name-invalid`), not this one.

### §P4.56 A declared project is built with the application

An evaluator of this profile builds each project the root's `projects` member declares (core §5.1) with the
application: the solution it names after the application (§P4.55) lists every declared path, verbatim and in
declaration order, beside the projects the evaluator produces from the tree. The list is the whole of what is
added — an evaluator does not discover a project the member does not name, by walking the references inside
another project or by any other route, because then what it builds would be a function of files the
composition does not name. A declared path that names no file is a composition the evaluator cannot build, and
it refuses to build it, naming the path, before it builds anything; that is a check against the application's
files, which a reader of the document does not hold, so no refusal class is registered for it. A composition
declaring no project meets the rule vacuously.

### §P4.57 A delivery carries the members its mode takes — `delivery-member-absent`, `delivery-member-unfit`

An `upload` carries `module`; a `scheduledPull` carries `principal`, `cadence` and `tables`, no entry of which is
blank, and may carry `timeZone` (7.16); a `watched` delivery carries `principal` and `location` (6.2). A delivery missing a member its mode takes is
`delivery-member-absent`; one carrying a member its mode does not take is `delivery-member-unfit`, because a host
would have to ignore it, and a member a host ignores is one the author believes is honoured. A delivery whose
`mode` is unregistered is `token-unregistered` and no more.

### §P4.58 A delivery runs as a principal a host can resolve — `delivery-principal-unresolvable`

The `subscriptionPrincipal` a pull or a watch names carries a `userId` that is not blank, or a `userIdSetting` (7.4). A
host resolves a principal as it resolves a request signed in as its `userId`; a blank one resolves to nothing, at every
host. Whether a non-blank one resolves, and to a scope whose data persists, is the deployment's question, which a host
answers at startup (§P3.13); so is what a setting holds (§P4.83).

### §P4.59 A pull's cadence is a cron expression in the registered grammar — `delivery-cadence-invalid`

A `scheduledPull`'s `cadence` is a five-field cron expression in §P4.49's grammar, read on the zone its `timeZone`
names (7.16, §P4.103) as §P4.49 reads a schedule.

### §P4.60 A watched location stays inside the principal's scope — `delivery-location-invalid`

A `watched` delivery's `location`, read as a `/`-separated prefix (a `\` read as `/`, surrounding whitespace and
slashes trimmed), has no `..` segment. A location that climbs out of the principal's scope names objects the
principal does not own; the empty location is the principal's whole scope.

### §P4.61 A pull and a watch have a scheduler to run on — `delivery-scheduler-absent`

A composition carrying a `dataDelivery` whose `mode` is `scheduledPull` or `watched` selects `jobScheduler`
(§P2.3): a pull runs on its cadence and a watch polls its location, each as a scheduled job.

### §P4.62 A narrative's cadence is a cron expression in the registered grammar — `narrative-cadence-invalid`

A `groundedNarrative`'s `cadence`, when present, is a five-field cron expression in §P4.49's grammar (6.3), read on the
zone its `timeZone` names (7.16, §P4.103) as §P4.49 reads a schedule. A
`groundedNarrative` carrying a `cadence` is a run that reacts to something, so which seams it needs bound — a
scheduler to run it on — is the evaluator's completeness question, as it is for a run triggered by a change
(§P4.21).

### §P4.63 A scheduled narrative runs as a principal a host can resolve — `narrative-principal-unresolvable`

The `subscriptionPrincipal` a `groundedNarrative`'s `runsAs` names carries a `userId` that is not blank (6.3), or a
`userIdSetting` (7.4). A host resolves the principal as it resolves a request signed in as its `userId`, and a blank one
resolves to nothing at every host. Whether a non-blank one resolves, and to which scope, is the deployment's question,
which a host answers at startup (§P3.13); so is what a setting holds (§P4.83). (A `runsAs` naming no
`subscriptionPrincipal` is §P4.22's, and is not also refused here.)

### §P4.64 A fact browse needs a fact tier — `fact-browse-without-tier`

A `factBrowse` is admissible only in a composition whose `FactStore` setting (§P2.5) is `EnabledFactStore` (6.4).
Without a fact tier a host has nothing to mount, and a composition declaring a browse it would not get reads as
served and is not.

### §P4.65 A fact browse's client module needs a client — `fact-browse-client-absent`

A `factBrowse` with no `mount` — the surface and the client module together — is admissible only in a composition
carrying a `clientShell` (6.4). Without one there is no bundled client to add the module to. A composition that
wants the surface alone says `serverOnly`.

### §P4.66 A fact browse is well formed — `fact-browse-malformed`

A stated `label` or `group` is not blank: the absent member already says "the host's own" (6.4). A `serverOnly`
browse carries neither, because it adds no client module, and a name or a group for one makes the document say two
things. A `mount` outside §P2.21 is `token-unregistered`.

### §P4.67 A fact browse shows what its facts' policies permit — `fact-browse-surface-forbidden`

Consider every column of every fact table a `moduleRef` defines, and that column's disclosure (its own, else its
table's). When there is at least one such column and every one is `restricted` under a **declared** policy whose
`permitSurfaces` exclude `browse`, a composition carrying a `factBrowse` is refused, naming each table and its policy
(6.4): the host's gate would deny every fact the browse could show. One column whose disclosure admits `browse` —
`surfaceable`, or a declared policy that permits it — meets the rule, because a reader browses every fact the scope
holds. A column under an undeclared policy, or `internal`, cites no declared policy and is outside this rule, exactly
as under §P4.41. A composition that defines no fact table meets the rule vacuously: nothing it states is denied.

### §P4.68 A home entry names a declared page — `home-entry-page-unknown`

Each `home` entry's `page` is the `id` of a `pageRef` in the same composition (6.5). An entry naming no node, or a node
of another kind, is refused, naming the pages there are: a link to a page the composition does not publish leads
nowhere.

### §P4.69 A home entry links one page — `home-entry-route-captured`

The page a `home` entry names is served at a route with no `{name}` capture (6.5). A captured route names a family of
pages, one per value of its capture, and a link must name one; a composition that wants the latest of a family
publishes it at a literal route beside the family, as §P3.3's precedence allows.

### §P4.70 A home entry links a page its readers can hold — `home-entry-audience-unreadable`

The client's home page is read by the application's users, so a `home` entry links a page whose audience (§P2.7) one of
them can hold (6.5). `public` and `authenticated` admit every one; `scope` admits the holders of a role the deployment
grants its users; `publication` admits a holder of a reader role, whom the deployment's directory or the publishing
scope's own grants name, so a user of the application can be made one. A `client` page is read by the one client whose
own scope is its relationship, and no user of the application is that reader, so an entry linking one is refused,
naming the relationship.

### §P4.71 A home entry is well formed — `home-entry-malformed`

A `home` entry's `title` is not blank, a stated `description` is not blank (the absent member already says "none"),
and no two entries of one shell name the same page (6.5): one page has one link on the home page.

### §P4.72 A theme is one a host can read — `theme-malformed`

A `theme` node's `source` is a relative path in §P4.32's grammar — one or more segments separated by `/`, no segment
empty, `.` or `..`, and no `\`, `:` or control character anywhere — so it names one file under the application's
root on every host and cannot name one outside it. Its `contentHash` is `sha256:` followed by exactly 64 lower-case
hexadecimal digits (6.6). Each is a declaration a host could only meet when it reduces, as a refusal; the composition
refuses it first. Whether the file is present, hashes to `contentHash` and is a theme manifest is the host's to
answer when it reduces (§P3.16), because the composition does not carry the file.

### §P4.73 An assistant operates a client — `ui-control-client-absent`

A composition carrying a `uiControl` carries a `clientShell` (6.8). The controls an allowlist names are rendered by
the bundled client, and a composition with no client has nothing for an assistant to operate, so its allowlist
would grant nothing while reading as though it granted something.

### §P4.74 An allowlist is well formed and names what the composition declares — `ui-control-allow-malformed`

A `uiControl` node's `allow` is not empty: an assistant permitted to operate nothing is a composition with no
`uiControl`, and the empty declaration is refused rather than read as either. Each entry names a tree or a unit that
is not blank; a unit entry names the `id` of a `moduleRef` in the composition; no two entries name the same tree, nor
the same unit; a tree entry names at least one control; a unit entry grants at least one field, button or page
navigation; no identifier is blank and none appears twice in one list. `triageProvider` appears only where `triage`
is `"true"` (6.8). `navigation`, when present, is not empty, and no entry is blank or appears twice (7.19). Each is a grant a host could only refuse when an assistant reached for it; the composition refuses
it first.

### §P4.75 A triage provider is one the composition selects — `ui-control-triage-provider-unknown`

A `uiControl` node's `triageProvider`, when present, is the `id` of a `companionSelection` whose `slot` is
`aiProvider` (6.8). A host cannot route an instruction to a provider the composition does not compose.

### §P4.76 Declared content is well formed — `content-malformed`

A node's `content`, when present, is not empty. Each entry's `contentHash` is `sha256:` followed by exactly 64
lower-case hexadecimal digits. A `serve` entry's file name — the last segment of its `source` — carries an extension:
a `.` that is neither its first nor its last character. A node carrying a `serve` entry has an `id` that is one path
segment: non-empty, neither `.` nor `..`, and carrying no `/`, `\`, `:` or control character (7.1). Each is a
declaration a host could only meet as a refusal when it reduces, or as a file nobody can fetch; the composition
refuses it first. A `mode` outside §P2.22 is `token-unregistered`.

### §P4.77 A declared source stays inside the application — `content-source-invalid`

An entry's `source` is a relative path in §P4.32's grammar — one or more segments separated by `/`, no segment empty,
`.` or `..`, and no `\`, `:` or control character anywhere — so it names one file under the application's root on
every host and cannot name an absolute path or a file outside the root (7.1).

### §P4.78 An inline entry has an inline form — `content-inline-unsupported`

An `inline` entry's `source` ends `.css` or `.js`, in lower case (§P3.18). Inlining an image or a font would oblige a
host to invent an element for it, and two hosts would invent two documents.

### §P4.79 A node declares a file once — `content-duplicate`

No two entries of one node's `content` carry the same `source`, compared character for character, whatever their
modes (7.1). A file declared twice would enter the document twice, or by two routes, and the composition would say two
things about one file. Two NODES may declare one file: a layout and a page it frames that both declare it put it in
the page's document twice, which is theirs to avoid, and not a malformed declaration. Refused once per repeated
source.

### §P4.80 A served file has a path of its own — `content-path-collision`

No two `serve` entries of one node have file names that are equal once ASCII letters are lower-cased: a host's file
system may not distinguish them, and two files written to one path leave one of them unserved. And a composition
carrying any `serve` entry carries no `pageRef` whose `route` begins with the literal segment `_declared`: the prefix
is declared content's (§P3.18), and a page under it would be served or shadowed according to which files a reduction
wrote (7.1). Entries on different nodes cannot collide, because the node's `id` is a segment of the path and no two
nodes share an `id` (core §3.2); two entries naming one source are §P4.79's, not this rule's. Refused once per
colliding entry and once per page.

### §P4.81 Declared bytes are the bytes the composition pins — `content-hash-mismatch`

When it reduces a composition, a host reads each declared file at its `source` under the application's root, and
refuses to reduce when the file is absent or the SHA-256 of its raw bytes is not the entry's `contentHash` (7.1). The
composition alone cannot answer this rule, because it does not carry the bytes; the reduction answers it, before it
writes anything (§P3.18). A vector of this rule names the directory its sources resolve against (§P6).

### §P4.82 A principal names its user one way — `principal-user-malformed`

A `subscriptionPrincipal` carries exactly one of `userId` and `userIdSetting`, whether or not any work names it (7.4).
Presence decides, not content: a blank `userId` beside a `userIdSetting` is both, because absent has one spelling, the
absent member. A `userIdSetting` is a name in §P4.26's grammar for `keyEnv`, a letter or `_`, then letters, digits and
`_`, so that an environment can carry it. A principal with two users would run as whichever a host read first, one with
none as nobody, and a name no environment can hold is a setting no deployment could supply. Refused once per principal.
(A `userId` alone that is blank is not refused here: it is §P4.58's and §P4.63's where work names the principal.)

### §P4.83 A principal's setting gives a host a user — `principal-setting-unresolved`

When it starts, a host reads the `userIdSetting` of each `subscriptionPrincipal` a standing subscription, a delivery or a
narrative's `runsAs` names, and refuses to start when the setting has no value, when its value is blank, or when the
value resolves to nobody: on a team deployment, to no member with an active team (7.4). The refusal is the host's
start failing, not a warning and not the work skipped, and it says this class, the principal and the setting. It does
not print the value. The composition alone cannot answer this rule, because it does not carry the deployment: the rule
is detected at the `runtime` layer (core §12.4), and a vector of it states the environment it runs under (§P6). Whether a
value resolves depends on the deployment's users, which no vector carries, so the vectors pin the absent and the blank
setting, and the rule binds the third case all the same.

### §P4.84 A dataset model is well formed — `dataset-model-malformed`

A `datasetModel`'s `module` is the `id` of a `moduleRef` in the composition, and no two `datasetModel`s name one unit.
Its `tables` name no table twice. No two relations, measures or views of it share a name, and a view's `id` is unique
in the composition and made of lower-case letters, digits and `_`. Every name, `version` and `description` is not
blank; every relation declares at least one key pair; every view declares at least one column, and every column a
description; no view names one parameter or column twice; every `pipeline` decodes as a `Fuaran.Compute` pipeline, and
the parameters its steps name are exactly the ones the view declares (7.5). A model or a view that cannot be read has
said nothing a host could check.

### §P4.85 A model names only what its unit declares — `dataset-model-table-undeclared`

Every `tables` entry is the `id` of a fact table the model's unit declares in its `factTables`, and a relation's `left`
and `right`, a measure's `table` and a view's `table` are each one of the model's `tables` (7.5). A relation naming a
table no unit declares joins nothing, and a model naming another unit's table would describe output its unit does not
write.

### §P4.86 A measure publishes a registered metric — `dataset-model-measure-metric-undeclared`

A measure's `publishes` is the `id` of a metric some `moduleRef` registers in its `metricDefinitions`, and its `column`
is one of the metrics its table's columns carry (7.5). A measure publishing a metric nothing defines has no unit,
direction or staleness to be published under.

### §P4.87 A modelled table is described — `dataset-model-table-undescribed`

Every table a model names in `tables` carries a `description` (core §5.4) (7.5). A model takes a table's meaning from
the table's own description and never restates it, so an undescribed modelled table would reach an assistant with no
meaning at all.

### §P4.88 A view's pipeline passes its model — `dataset-view-pipeline-refused`

A view's `pipeline`, read from its `table`, reads only columns the model's tables carry, as the steps before it rename,
derive and aggregate them; brings in only modelled tables, by `id`, and never a table written into the pipeline; joins
two tables only along a declared relation, on exactly its keys; and answers a closed column set that is exactly the
view's `columns`, in order (7.5). A sort key a call would choose is refused: a request never chooses an identifier the
model has not vouched for. The rule is the check of a pipeline against a dataset model, and a host runs it at start; a
composition meeting it reduces to a host that starts.

### §P4.89 A digest is one a host can carry — `digest-malformed`

A `standingSubscription`'s `digest` lists at least one section and none twice, holds a `maxCharacters` that is a whole
number from 1 to 100000 written with no leading zero, and, when it carries `further`, lists at least one entry, names
no producer twice and carries no blank `subjectPrefix` (7.7). A digest naming nothing carries nothing, a cap of no
characters admits no text, and a blank prefix is a subject nobody can read. Refused once per subscription.

### §P4.90 A digest names only what its narrative declares — `digest-section-undeclared`

Each entry of a `standingSubscription`'s `digest` `sections` is the `id` of a section the `groundedNarrative` declares
that the subscription's `producer` names as its `narrative` (7.7); a narrative carrying `template` declares its
template's sections (7.10, §P3.4). A section the narrative does not declare is one no
publication of it carries, so the digest would be silently empty there. Each undeclared section is one refusal. (A
subscription whose `producer` names no `reportProducer`, or a producer whose `narrative` names no `groundedNarrative`,
is §P4.46's, and is not also refused here.)

### §P4.91 A stored page needs a fact tier — `stored-page-without-tier`

A `storedPage` is admissible only in a composition whose `FactStore` setting (§P2.5) is `EnabledFactStore` (7.8). A
stored page's requests are answered by the host's page request resolvers, which read the fact tier, so a host composes
them only over one: a page stored in a composition with no fact tier would be served with requests nothing answers.
Refused once per stored page.

### §P4.92 A stored page is one a host can store, seed and sign — `stored-page-malformed`

A `storedPage` carries `pageId`, `seed` and `signingKeySetting`, each a string in the grammar §P3.20 states for it:
`pageId` two page-store segments joined by `/`, `seed` a fully-qualified name of at least two segments, and
`signingKeySetting` a name in §P4.26's grammar for `keyEnv` (7.8). No two stored pages name one `pageId`. A page id the
store cannot key is a page no host can store, a seed that is not a name is a function no reduction can call, and a
setting no environment can hold is a key no deployment could supply; two stored pages naming one page would offer it two
seeds, and whichever start ran second would find the first one's stored. Refused once per stored page.

### §P4.93 A knowledge collection needs the knowledge-base layer — `knowledge-collection-without-layer`

A `knowledgeCollection` is admissible only in a composition whose `layers` carry `knowledgeBase` (§P2.2) (7.9). A
collection is what the knowledge base answers from: with no knowledge base composed, its documents are ingested by
nothing and retrieved by nothing, and the composition would vouch for content no host serves. Refused once per
collection.

### §P4.94 A knowledge collection is one a host can verify and scope — `knowledge-collection-malformed`

A `knowledgeCollection`'s `id` is 1 to 32 lower-case ASCII letters, digits and `-`, beginning with a letter or a digit,
and its `displayName` and `description` each carry a character other than white space (7.9). Its `sources` is
non-empty. A `files` source carries `files` and no `container`; `files` is non-empty, each file's `source` is a relative
path in §P4.32's grammar and its `contentHash` is `sha256:` followed by exactly 64 lower-case hexadecimal digits, and no
path is named twice in one collection. An `uploads` source carries `container` and no `files`, and `container` is a NAME
(§P4.31). The collection carries exactly the audience members its `audience` takes, as a page does (§P3.3): a non-empty
`roles` beside `scope`, a NAME `relationship` beside `client`, and beside `publication` a non-empty `readers` naming each
reader once and a `publishingScope`, each a NAME (§P4.31). A `citedTo` (8.18) stands only beside `authenticated` and
only on a collection with no `uploads` source; it is non-empty, names no pair of `publishingScope` and `reader` twice,
and each of the two is a NAME (§P4.31). A file a host cannot find or hash is a start no host can make, a path named
twice is one document ingested twice under one collection, and an audience saying two things is one no host can apply.
A `citedTo` beside another audience would name readers the audience already admits or confines, one on an uploads
collection would cite to readers outside the application documents no composition chose, and an empty or repeated list
says nothing, or says one thing twice. A source `kind` outside §P2.27, or an `audience` outside §P2.7, is
`token-unregistered`; two nodes sharing an `id` are core §3.2's `node-id-duplicate`. Refused once per collection.

### §P4.95 The upload container is declared once — `knowledge-collection-upload-duplicate`

Of all the `knowledgeCollection` sources a composition carries, at most one is an `uploads` source (7.9). A host's
upload path writes each caller's documents to one place, so a second `uploads` source, whether it names another
container or the same one again, is a collection no upload could be told to reach, or one upload in two collections
under two audiences. Refused once for each `uploads` source after the first.

### §P4.96 A narrative's template is its own unit's — `narrative-template-foreign-module`

The unit id of a `groundedNarrative`'s `template` is the narrative's own `moduleId` (7.10). A template is the published
narrative of the unit it belongs to, written against that unit's facts and released with it; one named from another
unit would run under this unit's attribution a narrative its own unit never published, and would move with a version
the narrative's unit does not pin. A narrative that wants another unit's template is attributed to that unit. A
`template` outside §P4.24's grammar is `narrative-malformed` and is not also refused here. Refused once per narrative.

### §P4.97 A narrative's template resolves — `narrative-template-unresolved`

An evaluator resolves a `groundedNarrative`'s `template` against the version of the unit the application composes for
the `moduleRef` its `moduleId` names, which it holds beside the composition (7.10). The reference resolves when that
unit version publishes a template of that id, and every section the narrative re-words is one the template declares,
under the heading the template gives it (§P3.4). A template the unit version does not publish is a narrative with no
prompt and no plan, and a re-wording of a section the template does not declare, or under another heading, would
change the structure the template fixes: either way there is no narrative to expand. The check is the evaluator's at
composition, before the host runs anything, and is made again whenever the application composes another version of the
unit. A reference §P4.96 refuses is not also refused here. Refused once per narrative.

### §P4.98 A narrative reads only declared knowledge it can cite — `narrative-knowledge-undeclared`

Each entry of a `groundedNarrative`'s `knowledgeReads` is the `id` of a `knowledgeCollection` the composition declares
(7.11), with a `files` source or, since 8.3, an `uploads` one. A read of a collection that is not there reads nothing.
Until 8.3 a collection holding only the users' own documents was refused here too, because a citation is sealed with
the narrative and named only bytes the composition pins; since 8.3 a citation of an uploaded passage pins its bytes
itself (§P3.4). A `knowledgeReads` outside §P4.24's grammar is `narrative-malformed`, and its entries are not also
refused here. Refused once per entry.

### §P4.99 A narrative reads only knowledge its readers may see — `narrative-knowledge-forbidden`

The audience of each collection a `groundedNarrative` reads, among the entries §P4.98 admits, admits every reader the
narrative reaches (7.11), read as §P2.7 reads it of a page's reader:

- `public` admits any narrative;
- `authenticated` admits a narrative whose `surface` keeps it among the deployment's identified users — `retrieval`,
  `toolResult`, `narrativePublication`, `browse` or `teamPublication` (§P2.9) — that serves no page, as its `page` or in
  its `pages` (8.12), whose audience is `public`, that serves a `publication` page only where the collection's `citedTo`
  names every one of the page's `readers` for the page's `publishingScope` (8.18), and that no `standingSubscription`
  with a `digest` carries out of the deployment by email, as the narrative of the `reportProducer` its `producer` or a
  `further` entry names (§P3.14);
- `scope`, `client` and `publication` admit no narrative: a narrative is published to the readers of the scope it runs
  in, not only to the roles, the relationship or the readers such a collection is confined to.

A passage a narrative cites reaches whoever reads the narrative, so a collection read by a narrative whose readers its
audience does not admit would disclose what the collection withholds from them. A `publication` page admits every
holder of any one of its reader roles, so one role the collection does not name, for that page's scope, refuses; every
page the narrative serves is judged, under every form it serves it at, and a reader is named only by its exact
spelling. Naming a reader opens nothing else: a `public` page, a digest sent by email and a surface that leaves the
deployment carry the passage to readers no role names, and stay refused whatever the collection names. Refused once per
entry.

### §P4.100 A stored page's signing key is supplied — `stored-page-key-unsupplied`

When it starts, a host reads the `signingKeySetting` of each `storedPage`, and refuses to start when the setting has no
value or when its value is blank (7.12). The refusal is the host's start failing, not a warning and not the page left
unserved, and it says this class, the page's `pageId` and the setting's name. It never prints the value, nor any part
of it. A page whose read-set no key signs is a page no reader's host can verify, and a key the deployment was required
to supply (§P3.20) is one it did not.

The rule is a start-time rule, and that is how it differs from the other two of the kind. §P4.91 and §P4.92 are
answered by the composition alone: a page with no fact tier, or one no host can store, seed or sign, is refused before
anything starts, in every deployment. This rule cannot be answered by the composition, because the composition names
the setting and never carries the deployment that supplies it; the same composition starts in a deployment that
supplies the key and is refused in one that does not. It is detected at the `runtime` layer (core §12.4), and a vector
of it states the environment it starts under (§P6), as §P4.83's do. A stored page §P4.91 or §P4.92 refuses never
reaches a start, so it is not also refused here. Refused once per stored page.

### §P4.101 An answer gate composes over model inference — `answer-gate-without-ai`

An `answerGate` is admissible only in a composition whose `layers` carry `ai` or `rag` (7.15), whatever its `mode`. The
gate checks an assistant's answers, and a composition with no model-inference tier has no assistant to answer: a gate
there would read as guarding answers no host gives. Refused once, since a composition carries at most one gate.

### §P4.102 A gate that verifies needs a fact tier — `answer-gate-without-tier`

An `answerGate` whose `mode` is `annotate` or `strict` is admissible only in a composition whose `FactStore` setting
(§P2.5) is `EnabledFactStore` (7.15). The gate verifies a figure against facts, and without a fact tier a turn has no
fact to match one against: every figure an answer states would be one the gate cannot verify, and the mode the
composition names would check nothing. The rule refuses rather than reports, because a composition naming a check that
can verify nothing reads as checked and is not, as §P4.64 and §P4.91 hold of a browse and a stored page. `off` composes
no gate and stands without a fact tier. A gate §P4.101 refuses is not also refused here. Refused once.

### §P4.103 A schedule's zone is one the time-zone database names — `schedule-zone-unknown`

A `timeZone` — on a `standingSubscription` (§P3.14), a `scheduledPull` `dataDelivery` (§P3.8) or a `groundedNarrative`
(§P3.4) — is the identifier of a zone, or of a link to one, in the IANA time-zone database, such as `Europe/London`,
`America/New_York` or `UTC`, written as the database writes it (7.16). A blank zone, a zone the database does not name,
and a Windows display name such as `GMT Standard Time` are refused. A host reads a schedule on its zone's wall clock
(§P4.49), and given a zone it cannot find it could only run the schedule on some other clock than the one the author
named, while a reader of the composition would believe it ran on the named one. The rule is the same for all three
members and is refused under this one class, once per node. A `timeZone` §P4.24 or §P4.57 refuses for where it stands is
not also refused here.

A host answers which zones the database names from its own copy of the database, so a host whose copy lacks a zone the
composition names refuses it at startup under this class too, naming the node and the zone; on forge that copy is the
host's time-zone data, read by `CronExpression.tryScheduleZone`. A zone added to the database after the copy a host carries
is therefore one a newer host may run and an older one refuses, never one it runs in UTC.

### §P4.104 A subscription's audience is a publication's readers — `subscription-audience-undeclared`

A `standingSubscription`'s `audience` (7.17) is a NAME, as §P4.31 holds a reader to be, and it is one of the `readers`
a `pageRef` of the same composition names whose `audience` is `publication` (§P3.3). A blank audience, and one no
publication names, are refused. A subscription's audience is a reader role the composition already publishes to, so
that what it sends by email reaches the readers the composition has already admitted to the publication, and no
others: a role no page names is one a reader of the composition cannot check against anything it publishes. A
subscription §P4.48 refuses for carrying both members is not also refused here.

A host reads the audience's members from its directory at each send (§P3.14), and a host that has no directory to read
them from refuses a composition declaring an audience at startup under this class too, naming the node, rather than
start a subscription that would deliver to nobody on every tick.

### §P4.105 Operational recipients stand beside an audience — `subscription-operational-recipients-unfit`

A `standingSubscription`'s `operationalRecipients` (7.17) stands only beside `audience`, holds at least one entry, and
each entry is not blank and appears once. Beside `recipients` the member would name a second list nobody reads, since a
subscription to named recipients tells them its failures; an empty list is "no operational recipient" spelled a second
way, and the absent member already says it. A subscription §P4.48 refuses for carrying both `recipients` and `audience`
is not also refused here.

`operationalRecipientsSetting` (8.10) stands only beside `audience` too, for the same reason, and is a name in §P4.26's
grammar for `keyEnv`, a letter or `_`, then letters, digits and `_`, so that an environment can carry it; one beside
`recipients`, or a name no environment can hold, is refused under this class. A subscription giving its operational
recipients both ways is §P4.122's, and not also refused here.

### §P4.106 A forecast's metrics are a declared table's — `forecast-metric-undeclared`

Every entry of a `forecasts` declaration's `metrics` is the `metric` of a column of the `definition` of a fact table
some `moduleRef` in the composition declares (core §5.4) (7.18). A forecast is fitted over a series of facts of its
metric, and a metric no declared table carries has no facts the host writes for the series to be read from: the host's
forecast tool would refuse every request for it, while a reader of the composition would believe it forecasts something.
Because a declared table stands only over a fact tier (§P4.7), a composition meeting this rule composes the tier its
forecasts are composed over. A blank entry is §P4.109's, not this rule's. Refused once per declaration.

### §P4.107 A fitted forecast reads a declared calendar — `forecast-calendar-unresolved`

A declaration whose `method` is fitted (§P2.29.1) stands only in a `forecasts` node carrying a `calendar` (7.18). A
node's `calendar` names in `dataset` the `id` of a `referenceData` node of the same composition whose `columns` are a
calendar's (§P3.23): `period` of type `text`, `periodIndex` of type `integer` and `longCycle` of type `integer`, in that
order, and after them only columns of type `integer`, each named one or more ASCII letters, digits, `-` and `_`. A fitted
forecast with no calendar has no period-of-cycle or event to fit, and a calendar over a dataset that is not one gives a
host nothing to build the calendar's periods from; either way the evaluator would have to invent the calendar, and an
invented calendar is a worse outcome than a refusal. A `linearTrend` declaration reads no calendar and is not judged
here. Refused once per fitted declaration in a node with no calendar, and once per node whose calendar names a dataset
that is not one.

### §P4.108 A forecast is named once — `forecast-name-duplicate`

No two declarations of a `forecasts` node share a `name` (7.18). A forecast reference names its declaration, and a
statement of a forecast is checked against the declaration its name resolves to; two declarations under one name would
leave the check two forecasts with nothing to choose between them. Refused once for each declaration after the first
that repeats a name.

### §P4.109 A forecasts node is one a host can declare — `forecast-malformed`

A `forecasts` node's `declarations` is non-empty, and its `keepAsFacts`, when present, is `"true"` (7.18). In each
declaration: `name` is one or more ASCII letters, digits, `-` and `_`; `version` is a count string from 1; `metrics` names
no blank metric; `minimumHistory` is a count string from 3 to 366 and `maximumHorizon` one from 1;
`maximumHorizonFraction` is a decimal string above 0 and at most 1; `structuralBreaks` is non-empty and each entry is a
label of the declaration's `period` (§P2.29.2); `label` is one or more letters and spaces, at least one a letter;
`rounding`'s `places` is a count string from 0 to 10; `format` carries `code` exactly when its `kind` is `currency` and
`scale` exactly when its `kind` is `scaled`, and `code` is three ASCII letters; and `events` is non-empty and names no
event twice. A `linearTrend` declaration carries neither `events` nor `intervalLevel`, a `linearTrendWithEvents` one
carries `events`, and a fitted declaration's `intervalLevel` is a decimal string strictly between 0 and 1. A fitted
declaration in a node whose calendar §P4.107 admits is read in the calendar's `period`, names only events the
calendar's dataset has a column for, and has a `minimumHistory` larger than its design, so that the fit has a residual:
the calendar's `cycleLength` plus 2 plus its events for `linearTrendSeasonal`, and 2 plus its events for
`linearTrendWithEvents`. A calendar's `cycleLength` is a count string from 2. Each is a refusal forge's own declaration
makes (`NarrativeForecasts.declare` and `NarrativeForecasts.declareWithCalendar`), made by the composition first, so a
host meets none of them at start. A token outside §P2.29 is `token-unregistered`; a fitted declaration §P4.107 refuses
for having no calendar is not judged against one here. Refused once per node.

A calendar's rows are its dataset's bytes, which the composition pins by hash and does not carry, so a fault in a row is
detected at the `runtime` layer (core §12.4): a host builds the calendar from the dataset when it starts, after verifying
it as §P3.6 obliges, and refuses to start under this class, naming the node and the row, when the dataset has no row, a
`period` cell is not a label of the calendar's `period` or labels a period another row labels, a `periodIndex` cell is
outside 1 to the calendar's `cycleLength`, or a `longCycle` or event cell is other than `0` and `1`. No vector exhibits
these faults, because none carries a dataset's bytes.

### §P4.110 A unit opened from anywhere is one whose pages are granted — `ui-control-navigation-ungranted`

Each entry of a `uiControl` node's `navigation` is the `module` of a unit entry of the same node's `allow` whose `pages`
is `"true"` (7.19). `navigation` widens where a unit's page grant is consulted, and a unit no entry grants `pages`, or
one no entry names, has no grant to widen: the entry would read as letting an assistant open the unit's pages while the
allowlist refuses every one of them. An entry §P4.74 refuses as blank or repeated is not also judged here. Refused once
per entry.

### §P4.111 A learning loop learns from a declared narrative — `narrative-learning-without-narrative`

A `narrativeLearning` node is admissible only in a composition carrying at least one `groundedNarrative` (7.19). The
loop learns from the runs of the composition's narratives, and a composition with none has no run to learn from: the
node would read as learning while nothing is counted, and forge's compose step refuses an application with no grounded
narratives. Refused once, since a composition carries at most one node.

### §P4.112 A learning loop is one a host can run — `narrative-learning-malformed`

A `narrativeLearning` node's `window`, when present, is a count string from 1 to 50, and its `threshold`, when present, a
count string from 1 to the window in force (7.19). A count string is one or more ASCII digits with no leading zero. The
window in force is `window`, or 5 when it is absent, and the threshold in force is `threshold`, or 3 when it is absent,
so a node carrying only a `window` below 3 is refused too. A window longer than the runs a host keeps could never fill,
and a threshold above the window could never be met, so either would read as a loop that learns while no class ever
recurs. A node §P4.111 refuses is not also judged here. Refused once per node.

### §P4.113 A delegated table is a declared one — `delegate-facts-table-undeclared`

The `table` of every element of a `delegateFacts` node's `tables` is the `id` of a fact table some `moduleRef` in the
composition declares in its `factTables` (core §5.4) (8.4). A table no unit declares has no writer, no definition and no rows for a host to
hold, so the entry would read as delegating a table the composition does not have; forge refuses to start on it,
naming the table. Because a declared table stands only over a fact tier (§P4.7), a composition meeting this rule
composes the tier its delegated tables are held by. A `table` §P4.114 refuses as blank, and an element §P3.0 refuses,
is not also judged here. Refused once per element, naming its table.

### §P4.114 A delegated list is one a host can hold — `delegate-facts-malformed`

A `delegateFacts` node's `tables` is not empty, and each element's `table` is not blank and is named by no other element
(8.4). An empty list is "no table is delegated" spelled a second way, which the absent node already says, and a table
named twice is one choice written twice. An element that is not an object, or carries no `table`, is refused under this
class too, by §P3.0 (§P3.25). Refused once per node.

### §P4.115 A routine is declared once per operation — `declassification-routine-duplicate`

No two `declassificationRoutine` nodes name the same `operation` (8.5). A host keeps one routine per operation, so a
second would silently replace the first, and which acceptance and which versions held would turn on the order the nodes
were read in. Refused once per repeated operation, naming every node that declares it. A node whose `operation` is
outside §P2.30 is `token-unregistered` and is not judged here.

### §P4.116 A routine says why its operation is safe — `declassification-routine-rationale-blank`

A routine's `rationale` carries a character other than white space (8.5). A host records it verbatim with every
disclosure the routine clears, so a blank one would leave the audit trail an exemption with no reason. Refused once per
node.

### §P4.117 A routine names each party and each version once — `declassification-routine-malformed`

A routine's `acceptingScopes` and `versions`, when present, are each non-empty, and no entry of either is blank or
written twice (8.5). An empty list says what the absent member says, and a repeated entry says nothing the first did
not. A blank entry names no party a policy could carry and no version a host could record, so it would read as an
acceptance that accepts nothing. A fault the grammar refuses in a routine's members (§P3.0) is refused under this class
too, a `budget` that is not an object and a fault in its `epoch` or `withholdCharge` included (8.6); a fault in its
`countedCrossings` is §P4.119's. Refused once per node.

### §P4.118 A routine is accepted only by a party a declared policy names — `declassification-routine-scope-undeclared`

Every entry of a routine's `acceptingScopes` is the `contributorScope` of a disclosure policy some unit declares (8.5,
§P3.9). Acceptance is a party's consent to have its own restricted data declassified, so a scope no declared policy
carries names no party whose data the routine could release: a host would read the entry as inert and clear nothing by
it, and a misspelled party would withhold every figure its author meant to release, with nothing to say why. A blank
entry is §P4.117's and is not judged here. Refused once per node, naming each undeclared scope. This is not §P4.40's
undeclared policy reference, which a fact's disclosure may carry and a host denies everywhere: a routine is declared by
the composition itself, and an acceptance it states is about the policies the same composition declares.

### §P4.119 A budget admits at least one crossing — `declassification-routine-ceiling-invalid`

A routine's `budget`, when present, carries `countedCrossings`, and it is a count string from 1 (8.6). A ceiling of
`0` admits no crossing at all: it is a routine that declassifies nothing, written by accident, which the absent routine
already says, and a host refuses to register it. A budget carrying no ceiling, or a ceiling that is not a count string,
states no count for a host to keep. A `budget` §P3.0 refuses as a whole is §P4.117's and is not judged here. Refused once
per node.

### §P4.120 Modelled-fact tools compose over model inference — `modelled-fact-tools-without-ai`

A `modelledFacts` node whose `assistantTools` is `"true"` is admissible only in a composition whose `layers` carry `ai`
or `rag` (8.7). The tools are the assistant's, and a composition with no model-inference tier has no assistant to give
them to: the member would read as a read the host never offers. A node whose `assistantTools` is absent or `"false"`
keeps its store and stands without model inference. Refused once, since a composition carries at most one node.

### §P4.121 Modelled-fact tools need a fact tier — `modelled-fact-tools-without-tier`

A `modelledFacts` node whose `assistantTools` is `"true"` is admissible only in a composition whose `FactStore` setting
(§P2.5) is `EnabledFactStore` (8.7). Every record the tools read is judged for its reader by the fact tier's disclosure
gate, and without a fact tier there is no gate: the tools would either hand out what no gate judged or withhold
everything, and neither is what the composition names. The store itself needs no fact tier. A node §P4.120 refuses is
not also refused here. Refused once.

### §P4.122 Operational recipients are given one way — `subscription-operational-recipients-twice`

A `standingSubscription` addressed to an `audience` carries at most one of `operationalRecipients` and
`operationalRecipientsSetting` (8.10). Carrying both says two things about who is told of a failed run, and a host would
have to choose one and ignore the other, so the subscription is refused rather than read as either. Carrying neither is
admitted: a failure is then recorded on the run and in the audit trail only (§P3.14). A subscription §P4.48 refuses for
carrying both `recipients` and `audience`, and one §P4.105 refuses for carrying either member beside no audience, is not
also refused here. Refused once per subscription.

### §P4.123 A subscription's page is one its producer's narrative serves — `subscription-page-undeclared`

A `standingSubscription`'s `page` (8.13) is the `id` of a `pageRef` that the `groundedNarrative` named by its
`producer`'s `narrative` serves as its latest narrative or by permalink: the narrative's `page` when it carries no
`pageCapture`, or the `page` of a `latest` or `permalink` entry of its `pages` (§P3.4). Any other page is refused,
naming the subscription and the page: a page no declared narrative serves, one another narrative serves, and a page the
producer's narrative serves dated, by `pageCapture` or a `dated` entry. A link to a page the narrative does not serve
would open something other than the report the delivery announces; and a dated page selects by an address the delivery
does not carry, so its link could name no value, while the permalink page names the delivered narrative itself. A
subscription whose `producer` names no `reportProducer`, or whose producer's
`narrative` names no `groundedNarrative`, is §P4.46's, and is not also refused here. Refused once per subscription.

### §P4.124 A signer signs over a fact tier — `artefact-signer-without-tier`

A `companionSelection` whose `slot` is `artefactSigner` is admissible only in a composition whose `FactStore` setting
(§P2.5) is `EnabledFactStore` (8.16). The signer signs the grounding certificates the fact tier issues, and without a
fact tier no certificate is issued: the selection would read as a host whose reports are signed when it signs nothing.
The rule refuses rather than reports, because a composition naming a signer that can sign nothing reads as signed and
is not, as §P4.102 holds of a gate that can verify nothing. Refused once, however many signers the composition selects.
A selection anywhere but under the root's `serverConfig` is `containment-invalid` (§P4.1) and is judged neither here nor
by §P4.125.

### §P4.125 A composition selects one signer — `artefact-signer-duplicate`

A composition carries at most one `companionSelection` whose `slot` is `artefactSigner` (8.16). A host signs its
certificates with one signer, the last one composed, so a second selection names a signer that signs nothing, and a
reader could not tell which of the two does. Two selections in a composition §P4.124 refuses are not also refused here.
Refused once.

### §P4.126 A signed start names the keys it trusts — `signed-start-key-absent`

A `signedStart` carries `trustedKeys` (8.17). A start that trusts no key can verify no seal: the host would refuse
every start, or, built by an evaluator that took the omission for permission, verify seals under whatever key a key
store holds, which is the start the declaration exists to rule out. The member's absence is refused rather than read
as a default, because no key is a safe one to assume. A `trustedKeys` carried and empty is §P4.127's. Refused once,
since a composition carries at most one node.

### §P4.127 Each trusted key is a fingerprint, named once, and at most two — `signed-start-key-malformed`

Each element of a `signedStart`'s `trustedKeys` is a fingerprint (§P3.28): `sha256:` followed by exactly 64
characters, each a digit or a lowercase letter from `a` to `f` (8.17). The member is refused when it is empty, when
an element is not a string or not a fingerprint, when one fingerprint is named twice, or when it names more than two.
A fingerprint in another case, or of another digest, names no key a host computes, so a host would trust nothing;
a fingerprint named twice reads as two keys and is one; and a third key widens the set of keys that start a host
beyond the one being replaced and the one replacing it, which is all a change of key needs. A key id in place of a
fingerprint is refused here too. Refused once, however many elements are at fault. A `signedStart` §P4.126 refuses is
not also refused here.

### §P4.128 A latest page's list is bounded and leads to pages its readers can open — `narrative-page-recent-unfit`, `narrative-page-recent-invalid`, `narrative-page-recent-unlinked`, `narrative-page-recent-audience`

A `recent` (8.20) on an entry of a `groundedNarrative`'s `pages` is held to this rule, which refuses under the class it
names:

- **A list beside a page that selects its narrative** — `narrative-page-recent-unfit`. `recent` stands on a `latest`
  entry only. A `dated` or `permalink` page serves the narrative its capture names, not the run's newest, so a list
  beside it would list from a narrative the reader did not ask for.
- **A bound that is not a count from 1 to 50** — `narrative-page-recent-invalid`. The value is a count string
  (§P3.23) from 1 to 50. A list of none says nothing, and the ceiling holds the read's cost to a page's worth however
  much a run publishes and whatever a composition asks.
- **A list with nowhere to lead** — `narrative-page-recent-unlinked`. The narrative's `pages` holds a `dated` entry or
  a `permalink` entry whose page's route carries no `{name}` capture but the entry's `capture`. A listed narrative is
  reached at its own page: the `dated` one where it qualifies, and otherwise the `permalink` one. Without either, an
  entry could lead nowhere, and a route with a second capture names a path the narrative alone cannot fill.
- **A list leading to pages of another audience** — `narrative-page-recent-audience`. The page the entries lead to
  carries the same `audience` as the latest page, and the same `roles`, `relationship`, `readers` and
  `publishingScope` as written, each present on both or on neither. A reader the latest page admits and the page it leads to refuses would be shown
  that narratives exist that the reader may not open; a lead page read in another publishing scope would list one
  scope's narratives at another's pages.

Each fault is refused once for the narrative that commits it. A narrative §P4.23 refuses is not also refused here
under `narrative-page-recent-unlinked` or `narrative-page-recent-audience`.

### §P4.129 A self-hosted model is declared on a model provider — `self-hosted-model-misplaced`

A `selfHostedModel` is the child of a `companionSelection` whose `slot` is `aiProvider`, under the root's
`serverConfig`, and of nothing else (8.23). Declared on any other selection it would name a server for a seam that calls
no model; declared anywhere else it would name a server no selection composes, and a reader would take the composition
for one whose model runs in its deployment when no provider would call it. It is refused under this class rather than
`containment-invalid` (§P4.1), once per node, and a node refused here is judged by no other rule of the kind.

### §P4.130 A composition declares one self-hosted model — `self-hosted-model-duplicate`

A composition carries at most one `selfHostedModel` (8.23), whether two stand under one selection or under two. A host
composes one model provider, so a second declaration names a server it never calls, and a reader could not tell which
of the two answers. Refused once, however many it carries; two declarations under two selections are not also refused by
§P4.135.

### §P4.131 A self-hosted model's address is one a host admits — `self-hosted-model-address-invalid`

A `selfHostedModel` carries exactly one of `address` and `addressSetting` (8.23). An `address` is an absolute URL whose
scheme is `http` or `https`, that carries no user and no password, and no query and no fragment. A host
given as an IP address is not link-local, a cloud metadata endpoint, multicast, broadcast, reserved, a transition range
or "this network": no model server a deployment runs sits there. Plain `http` is admitted only to a loopback, private
(RFC 1918), shared (RFC 6598) or unique-local address, to `localhost`, or to a single-label host name; every other host
is reached over `https`, since a dotted name may resolve anywhere and what the application sends would cross it in the
clear. A user or password would publish a credential in the composition, and the key is named by `keySecret` instead;
a query or fragment is no part of a server's root. An `addressSetting` is a name in §P4.26's grammar for `keyEnv`, a
letter or `_`, then letters, digits and `_`, so that an environment can carry it. Carrying both members says two things
about where the server is, and carrying neither says nothing. Refused once per node.

### §P4.132 A self-hosted model's name is one a server can report — `self-hosted-model-name-invalid`

A `selfHostedModel` carries `model`, and it is not blank, is at most 256 characters, and holds no whitespace and no
control character (8.23). The host refuses every answer whose reported model is not this name, so a blank name refuses
every answer, and a name no server reports in one token is one no answer could carry. Refused once per node.

### §P4.133 A self-hosted model's weights are a digest — `self-hosted-model-weights-malformed`

A `selfHostedModel` carries `weights`, and it is `sha256:` followed by exactly 64 characters, each a digit or a
lowercase letter from `a` to `f` (8.23, §P3.29). Absent, the declaration names no weights, and a reader could not tell
what the deployment means to run. A digest of another algorithm, of another length or in another case is not the value
two people with the same files reach, so it identifies nothing. Refused once per node.

### §P4.134 A self-hosted model's key and abilities are stated once — `self-hosted-model-malformed`

A `selfHostedModel`'s `keySecret`, when present, is not blank, and its `abilities`, when present, name at least one
ability and none twice (8.23). A blank key name names no secret, so the host would send a credential it cannot read; an
empty list says what the absent member says, and an ability named twice reads as two. Refused once per node, however
many of the three it commits. An ability outside §P2.37 is `token-unregistered`, and is not refused here.

### §P4.135 A self-hosted model is the composition's only model provider — `self-hosted-model-beside-provider`

A composition that declares a `selfHostedModel` carries no other `companionSelection` whose `slot` is `aiProvider`
(8.23). A host composes one model provider, so the other selection would compose a provider that calls a model a third
party runs beside the server the composition declares, or be dropped in silence; either way a reader could not tell
where a model call goes, and the composition would read as demanding no outside inference service when it composes
one. Refused once. A composition §P4.130 refuses is not also refused here.

### §P4.136 A self-hosted model carries no funding — `self-hosted-model-funded`

An `aiProvider` selection that declares a `selfHostedModel` carries no `aiFunding` (8.23). A funding says who pays a
third party for model calls (§P2.10): a caller's own key, the host's key, or the one under the other. The deployment
pays for its own server by running it, and its host serves every request with that server and reads no caller's
configuration and no host key, so every policy would read as honoured and none would be. Refused once.

### §P4.137 A self-hosted model's address setting gives a host an address — `self-hosted-model-address-unresolved`

When it starts, a host reads the setting a `selfHostedModel`'s `addressSetting` names, and refuses to start when the
setting has no value, when its value is blank, or when the value is an address §P4.131 refuses (8.23). The refusal is
the host's start failing, not a warning and not a provider skipped, and it names this class and the setting; it does
not print the value. The composition alone cannot answer this rule, because it does not carry the deployment: the rule
is detected at the `runtime` layer (core §12.4), and a vector of it states the environment it runs under (§P6), as
§P4.83's do.

### §P4.138 A narrative naming modelled facts needs a modelled store — `narrative-modelled-facts-absent`

A `groundedNarrative` whose `referenceKinds` (8.28, §P3.4) names `mfact` is admissible only in a composition that
carries a `modelledFacts` node (§P3.27). Without a modelled fact store, no `mfact:` reference can resolve and no
modelled-fact tool can run, so naming `mfact` would read as a narrative grounded in published model outputs when the
composition holds none. A `referenceKinds` element outside §P2.39's closed vocabulary is refused as
`token-unregistered` (§P3.0, §P6); an empty `referenceKinds` list, one naming a kind twice, or one omitting `fact` (or
a non-array or non-string value) is refused as `narrative-malformed` (§P4.24). One refusal per fault: a narrative whose
`referenceKinds` fails `token-unregistered` or `narrative-malformed` is not also refused here. Refused once per
narrative.

## §P5. Extension

This profile registers no extension declaration of its own. The core registry (core §7.4) applies
unchanged, including the reserved `fuaran.program/logic-tree` pair, and an `extensionRef` under this
profile is refused or carried exactly as the core states.

Stated explicitly because "this profile adds none" and "extensions do not apply here" are different
claims, and only the first is true.

## §P6. Conformance

A claim to this profile runs **every `core`-scope family plus `profile-server-app-host`**, and reports
the profile by name. It carries every `core` obligation (core §2.1) and additionally:

- refuses an unregistered token in each **closed** slot of §P2;
- holds every member of a profile-only kind, and of every shape a member holds, to §P3.0's grammar, refusing each
  fault under the class §P3.0 says, and ignores an unknown member;
- refuses, on a **registered** key of §P2.5, a value its grammar does not admit;
- reads and writes `clientShell`, `layoutRef`, `pageRef`, `groundedNarrative`, `aiFunding`,
  `referenceData`, `dataDelivery`, `entityReads`, `reportTemplate`, `reportProducer`,
  `subscriptionPrincipal`, `standingSubscription`, `factBrowse`, `theme`, `uiControl`, `datasetModel`,
  `storedPage`, `knowledgeCollection`, `answerGate`, `forecasts`, `narrativeLearning`, `delegateFacts`, `declassificationRoutine` and `modelledFacts` (§P3), and the `content` member of `layoutRef` and `pageRef` (§P3.18);
- enforces §P4.1–§P4.3, §P4.5, §P4.7–§P4.55 and §P4.57–§P4.123, builds each project the root declares as §P4.56 obliges,
  checks an assistant's answers in the mode a declared answer gate names as §P3.22 obliges,
  declares a composition's forecasts and builds their calendar from its dataset as §P3.23 obliges,
  learns from its narratives' refused claims where a learning loop is declared, as §P3.24 obliges,
  holds each table a `delegateFacts` node names as rows, as §P3.25 obliges,
  keeps published model outputs and gives its assistant their tools where a `modelledFacts` node says so, as §P3.27 obliges,
  serves a page as §P3.3 obliges, a fact browse as §P3.15 obliges and a client shell's home entries and browser history as §P3.1 obliges,
  seeds and serves a stored page and declares its signing-key setting as §P3.20 obliges,
  verifies, ingests and scopes retrieval to each knowledge collection as §P3.21 obliges, gives a narrative the
  knowledge it reads and resolves a `knowledge` reference as §P3.4 obliges,
  applies a declared theme as §P3.16 obliges, inlines and serves declared content as §P3.18 obliges, enforces a
  declared allowlist as §P3.17 obliges, verifies every reference dataset as §P3.6 obliges and every binary template
  body as §P3.11 obliges before it serves, honours each unit's AI exposure and classified fields as §P3.7 obliges, and
  registers each declared disclosure policy and declassification routine as §P3.9 obliges, and counts
  each declared routine budget as §P3.26 obliges.

**A vector that carries its files.** §P4.81 is answered by a reduction, not by the composition, so its vector supplies
the bytes the composition declares: its manifest entry's `contentRoot` names a directory, relative to the manifest,
that stands for the application's root, and every `source` in the vector resolves against it. A claim to this profile
reads the declared files there when it runs the vector, as it reads them under an application's root when it
reduces. The round-trip vectors that declare content carry a `contentRoot` too, and each of their hashes is the hash
of the file it names there, so the one vector whose bytes do not match is the reject.

**A vector that states its environment.** §P4.83 and §P4.100 are answered by a start, not by the composition, so their
vectors state the deployment they start under: a manifest entry's `environment` is an object from setting name to
value, and a setting it does not list has no value. A claim to this profile reads a principal's setting, and a stored
page's signing-key setting, from there when it runs the vector. The round-trip vectors whose principals name a setting,
and those that store a page, carry an `environment` too, and it supplies every setting a start reads, so the ones that
do not are the rejects. The accepted vector whose subscription names its operational recipients by a setting carries an
`environment` too, supplying that setting; one a start finds absent is a finding and not a reject (§P3.14). Each value in
a vector is synthetic.

**A vector that names its units' templates.** §P4.97 is answered against the unit versions an application composes,
not by the composition, so a vector whose narrative carries `template` states the templates those versions publish: its
manifest entry's `templates` is an object from a template reference, `<moduleId>/<templateId>`, to that template's body,
`{ "prompt", "sections" }`, each section `{ "id", "heading", "guidance" }` as a narrative's is. A reference it does not
list is one no composed unit version publishes. A claim to this profile resolves each `template` there when it runs the
vector, as it resolves it against the unit it composes when it reduces. The round-trip vectors whose narratives carry
`template` carry `templates` too, so the ones that do not resolve are the rejects. Each template in a vector is
synthetic.

An implementation that reads compositions written for this profile but implements none of the above
claims `core`, not this profile, and that claim is both honest and useful (core Appendix B.4).

**A facet claim is separate and additional** (core §11.2). Claiming this profile says nothing about
runtime behaviour; an implementation that also claims facet values names them from §P8's declaration
and runs the vectors demonstrating exactly those. An evaluator conforming to this profile while
guaranteeing nothing at runtime is a coherent and reportable position — it is what an emitter, a
generator or a preview tool is.

## §P7. Forward coupling

A change to this profile updates, in the same change-set: this document, [`registry.json`](registry.json), the
`profile-server-app-host` vectors and their digests in [`fixtures/manifest.json`](fixtures/manifest.json), the facet
declaration in §P8 and its renderings in the registry and that manifest, forge's binding of the registry to its
surface ([`surface-binding.json`](surface-binding.json)), and the environment profile's data
([`environment-profile.json`](environment-profile.json), §P9). When the change is one §P1 names as a version event, the
profile version moves in all six of its renderings — the header, the §P1 table, the registry's `profileVersion`, the
manifest's, the surface binding's and the environment profile data's — in that same change-set. A forge change that moves the composable surface this profile registers is
such a change, and lands with it.

The gate is the composition-profile surface check in forge's Platform test pack, run by `verify.ps1`. It compares
this document's tables against the registry in both directions; holds every member the registry lists to §P3.0's
grammar, every accepted vector's members to that grammar, and every refused vector's grammar faults to its class;
holds every fixture to its recorded digest; certifies
§P8 against the core's facet-family vectors pinned in `fixtures/core/`; and holds the registry against forge's
reflected composable surface through `surface-binding.json`; and holds §P9's tables and its data to each other, to
forge's registry of configuration keys and the host's reading of them, and to the start-up flags the host declares. It
fails when any of them disagree — the renderings of
one artefact, and the surface it describes, held together by something other than care.

## §P8. Facet declaration

Core §11 registers the facet axes and the rule that a declared value must be demonstrated. This is
what evaluators of this family provide, **captured from what they do and not from what would be
better to say**.

| Axis | Honoured |
|---|---|
| `delivery` | `atMostOnce`, `atLeastOnce` |
| `idempotency` | `idempotent`, `nonIdempotent` |
| `restart` | `lostOnRestart`, `retriedAfterRestart` |
| `convergence` | `singleWriter` |
| `attestation` | `attestedAtLaunch`, `attestedWithinWindow` |
| `recompute` | `fullOnChange`, `rowLocal`, `groupLocal` |

Each value is demonstrated by a vector in a family this profile is in scope of (§P1) — the core's own
facet-family vectors for this profile, which stay with the core (core §8.5) and are pinned by digest in
`fixtures/core/` — and every value
**not** listed is a statement rather than a gap (core §11.3). What each absence says:

- **`exactlyOnceEffective` is not honoured.** An operation interrupted before it takes effect is
  either retried or lost; nothing in a composition of this family suppresses the repeat. The value is
  the sharpest sentence on the delivery axis and this profile does not get to say it.
- **`idempotentWithStore` is not honoured.** The store an effective-exactly-once claim rests on is not
  composed by evaluators of this family — where one exists it is wired outside the composition, so
  nothing the composition describes can be relied on to remember a replay. A setting may record that
  a deployment wired one; that is a note about somewhere else, not a guarantee this profile makes.
- **`survivesRestart` is not honoured.** No durable work queue is composed, so in-flight work is
  either dropped or re-attempted. (Core §11.5 additionally records that the value is not yet
  discriminable at all, so no profile may declare it.)
- **`convergentFold` and `divergentMerge` are not honoured**, because an evaluator of this family is
  handed a composition **value**, not an authorship stream. It folds nothing, and the honest posture
  is `singleWriter`: divergent streams are refused rather than linearised silently.
- **`unattested` is not honoured, and could not be.** Core §11.5 records that no family states a
  discriminator for it, because it is the absence of evidence and a family of quote vectors cannot
  exhibit an absence. A profile that attests nothing says so by declaring the axis empty with a
  reason (core §11.4), not by claiming this value.

### §P8.1 Concurrent authorship — `concurrent-authorship-unsupported`

Divergent authorship streams over one composition, presented to an evaluator of this family, are
**refused** under this class. The refusal is the `singleWriter` demonstration and is detected at the
`runtime` layer (core §12.4).

It is stated as a refusal rather than as silence for the reason core §12.2 gives about interference: a
holder that linearises two streams by arrival order produces a composition neither author wrote, and
does so without any symptom. Refusing hands the resolution back to something that has the authority
to make it.

Note this profile's declaration and `core`'s differ on the `convergence` axis and are not in conflict.
Core §11.2 is why: a facet declaration is not part of the decode obligations an evaluator profile
inherits from `core` (§2.2), so an implementation of this profile is a complete `core` reader without
thereby making `core`'s facet claim.

### §P8.2 What honouring the two attestation values does and does not say

**It says an evaluator of this family CAN carry the evidence, not that every one of them does.** Core
§11.2 declares per value what an implementation of a profile **may** claim, and an implementation's
own facet claim names a subset. So an evaluator of this family hosted in a measured environment
claims `attestedAtLaunch`, one that re-establishes the evidence inside a declared window claims
`attestedWithinWindow`, and one hosted in an ordinary process claims **neither** — which is the same
posture as a deployment that wires no idempotency store, one axis along.

The contrast with `exactlyOnceEffective` is what makes this a declaration rather than an
overstatement, and it is worth stating because the two look alike from a distance. That value is
declined because **no** implementation of this family could claim it: the store it rests on is not
composed by evaluators of this family at all, so the sentence has nothing behind it in any
deployment. Here the evidence is a property of where the evaluator is hosted, which some deployments
have and most do not, and §11.2's per-value declaration is exactly the construct for that difference.

Two consequences a reader should not have to infer. **The window is checked by the relying party, not
by the attester** — a quote is a fact about a moment, and whether that moment is still current is a
judgement made with a policy and an observation instant, which is why core §12.5 puts both in the
vector rather than in the quote. And **a lapsed window downgrades rather than fails open**: the
evidence still says what was launched, so the honest reading is `attestedAtLaunch`'s and never
`attestedWithinWindow`'s. An implementation that let a lapsed quote keep answering the second
question has not honoured the value; it has stopped checking it.

### §P8.3 What honouring the whole `recompute` axis does and does not say

**The ordinary reduction of a composition of this family is `fullOnChange`, and that is stated first
because it is what the family does rather than as a fallback.** An evaluator of this family reduces a
composition to an application serving requests over its registered data types; a request evaluates the
pipeline behind the data type it asks about, over the data as it stands. Nothing from the previous
request is carried, and the answer is correct every time without a cache having to be right about
anything.

**`rowLocal` and `groupLocal` are honoured on core §11.2's per-value reading**, exactly as the two
attestation values are one axis along: they say an implementation of this family **may** claim them,
not that every one does. An implementation that composes an incremental evaluation of a registered
data type's pipeline claims them; one that evaluates per request claims the first value and neither of
the others, and that is a complete and honest claim rather than a partial one.

The contrast with `exactlyOnceEffective` is again the discriminating one, and it is worth writing down
because the three look alike from a distance. That value is declined because **no** implementation of
this family could claim it: the store it rests on is not composed by evaluators of this family at all.
These two are declared because an implementation of this family **can** compose the thing they rest
on — the pipeline is already in the composition, and what is missing is an evaluator that maintains it
rather than a substrate nobody has.

**Which is why the vectors matter more here than the declaration does.** Core §11.3 forbids declaring
a value no family demonstrates, and the `incremental-recompute` family (core §12.7) is that
demonstration: it fixes what the answer must be, what counts as work, and what a decline owes by way
of a reason, **before** any implementation of this family maintains anything. An instrument written
after the engine it measures is an instrument shaped by that engine.

## §P9. Environment profile

This part is the profile's **environment profile**: what a deployment of a host of this profile must be given, and
how the host is asked whether it has it. It is written in the **environment-contract format, version 0.2**, which the
core specification publishes beside the core (`ENVIRONMENT_CONTRACT_WIRE.md` in the core's repository, cited here as
*environment* §E1 to §E10), and it states only what environment §E10.1 lets a profile state. It adds no member and no
token to that format, carries no secret's value, and changes neither its encoding nor its refusals (environment
§E10.2).

**The data file [`environment-profile.json`](environment-profile.json) is normative and is the machine-readable form
of this part.** It is profile data of kind `environmentProfile` for profile `server-app-host` at this profile's
version, written in the core's canonical encoding (environment §E3.4). The tables below and the data are one artefact
in two renderings, held together by the gate (§P7) on the terms §P1 states for the registry. A contract resolved for a
composition cites the data by its digest (environment §E10.4); the data states no contract, no posture list, no
runtime and no identity, which are a contract's alone.

### §P9.1 Selectors

A selector (environment §E10.3) names a selection a composition may make. This profile defines two forms, and a
composition selects a selector when it carries what the selector names anywhere in its tree:

| Selector | Selected when the composition carries |
|---|---|
| `slot:<token>` | a `companionSelection` whose `slot` is `<token>`, a token of §P2.3, other than an `aiProvider` selection that declares a `selfHostedModel` (8.23) |
| `knob:<Key>=<Value>` | a `configKnob` whose `key` is `<Key>`, a key §P2.5 registers, and whose `value` is `<Value>` |

No setting carries a selector. A host of this profile reads every setting of §P9.2 on every start, whatever the
composition selects, so a contract resolved for any composition carries all of them; the selectors decide the demands
alone (§P9.3), and the settings of §P9.5 are declared by the composition's own members, not by a selector. The vectors
`environment-every-demand` and `environment-no-demand` are a composition that selects every selector the data names and
one that selects none of them.

An `aiProvider` selection that declares a model its deployment hosts itself (§P3.29) selects no selector (8.23): it
composes no provider that calls a model a third party runs, so it demands no inference service, and its demands are
otherwise those of the same composition without it. The selector's spelling is unchanged, so a reader of 8.22 that
matches it the earlier way demands more of such a composition, never less. The vector `environment-self-hosted-model`
is `environment-every-demand` with its model provider declaring a self-hosted model: it selects every selector but
`slot:aiProvider`.

### §P9.2 Settings

Every setting below is read by the host at start (`takesEffect` absent, environment §E4.6) and is optional as the data
states it: unset, the host takes the default the setting's `whenUnset` states, which is the default the host's
configuration reference documents. One setting is optional in a local loopback run only, and one may be true in a local loopback run only; their rules say so (below). Each is supplied by the `operator` (`provenance` and `actor`, environment §E4.2, §E4.4). A secret is named
by its slot, never by a value.

A setting has a `rule` when its value is one of a closed set of tokens and the host **refuses to start** on any other:
the rule is a `pattern` (environment §E5) admitting those tokens in any letter case, which is how the host compares
them. Two settings have a rule of the other form the format offers, the id of a check that judges the value
(environment §E5), each the `validate-config` check (§P9.4) and shown in the table as *judged by* that check. Whether
each is admissible is not a fact of the setting alone. `TOOLUP_GROUNDING_CERTIFICATE_SIGNING_KEY`: a host whose fact
tier signs its grounding certificates with a composed signer refuses to start without it outside a local loopback run
(§P9.6), and in any run with a key that is not the one its signer reports. `TOOLUP_ACCEPT_UNSEALED_START` (8.17): a
host refuses to start with it true outside a local loopback run, whether or not its composition declares a signed
start (§P3.28). For each, the validator that refuses is one that check runs. No other setting has a rule. A token setting whose unrecognised value the host warns about and replaces by its
default has none, because the host accepts every value of it; and a setting the host refuses on a grammar that is not
a token set (a port, an address, a URL) has none here, because that grammar is judged by the host's validators, which
the `validate-config` check runs (§P9.4).

One setting is required under a condition on another's value, which the data states as its `requiredWhen` (environment
§E4.8): `TOOLUP_OIDC_ISSUER`, whenever `TOOLUP_AUTH_MODE` is `oidc`. The host compares the mode in any letter case and a
condition compares code point for code point, so the condition lists every spelling. Both the auth provider and the
`oidc-config-completeness` validator refuse a start that leaves the issuer unset under that mode. The host enforces no
other condition of this kind: `TOOLUP_NOTIFICATION_CHANNEL` or `TOOLUP_DISTRIBUTED_LOCK` set to `redis` without
`TOOLUP_REDIS_CONNECTION` falls back to the in-process backend with a warning; and the GitHub sign-in companion takes a
client id from the composition root first and reads `TOOLUP_GITHUB_CLIENT_ID` only when that is blank, so whether the
setting is needed is the composition's, not a value's.

An email sink's settings are required together, which no condition states, since a condition reads one setting's value
and this requirement reads whether any of several is set (8.19). A host that composes the `Smtp` sink of §P4.50 through
its setup and finds none of the `TOOLUP_SMTP_*` settings set starts: it states a start-up finding, a warning of the
`validate-config` check (§P9.4) saying that mail is not configured and naming `TOOLUP_SMTP_HOST`, `TOOLUP_SMTP_PORT` and
`TOOLUP_SMTP_FROM`; its health reports the sink `Degraded`, which leaves the host ready; and the sink refuses every
email by naming them, a refusal the host records as a failed delivery, never as sent. Finding some of them set and one
of those three unset, or `TOOLUP_SMTP_PORT` not an integer in 1-65535, it refuses to start, naming each, and defaults
none. The `SendGrid` sink reads the `TOOLUP_SENDGRID_*` settings the same way, `TOOLUP_SENDGRID_FROM` the one it cannot
send without; its API key is not a setting, and is read from the secret store at each send. The data states this in
each of those four settings' `whenUnset`.

`TOOLUP_SMTP_RECIPIENTS` (8.26) says where the `Smtp` sink puts the recipients of a send, which is one message either
way. Under `to` every recipient is on the message's To line, so each reads the others' addresses. Under `bcc` the message
the host hands the mail server names no recipient of the send, on its To line or in any other header, a Bcc header
included; its To line holds the sender's own address, the one its From line already shows; and every recipient is on the
envelope, so none is dropped. The sender is on the envelope only when it is a recipient. A value outside the rule is
refused at start by name, whether or not a sink is composed, and is read as neither. It counts as one of the
`TOOLUP_SMTP_*` settings above: set alone, it is a partly set sink. The `SendGrid` sink does not read it. The
`validate-config` check (§P9.4) names a configured `Smtp` sink with the line its recipients are on.

`TOOLUP_FACT_STORE_SIGN_IN` (8.21) says how the host signs in to the database of a `Postgres` fact store and of a
`postgres` modelled store: `connection-string` as the connection string the composition root supplies says, or
`renewed-credential` with a credential the composition root obtains and renews, which is no setting. Under
`renewed-credential` a connection string that carries a password or a password file is refused at start, by name; a
credential is used for its renewal interval and never after it; and a renewal that fails refuses every new connection
by one fixed description, which never carries the credential, until a later attempt succeeds. One composition
therefore signs in with a password in one deployment and without one in another.

`TOOLUP_FACT_STORE_SCHEMA` (8.22) says how the same two stores reconcile their schema as they start: `auto-migrate`
issues the idempotent migration, which needs a role with the right to change the schema, and `verify-only` checks that
the tables the deployment provisioned are present, refuses a missing one at start by name, and issues no statement that
changes the schema on any path, so the role needs no schema rights. Set, it is the mode of both stores whatever options
the composition root gave them; unset, each keeps the mode its options name, which is `auto-migrate` unless the root
says otherwise. A value outside the rule is refused at start by name, with the two it admits, and is read as neither.
The gate sets each token of every setting that has a rule, alone, reads what the start refuses, and fails when a refusal
names a setting whose own value clears it and the data states no condition for it, or when a condition the data states
is not one the host refuses on.

The table is the settings array of the data, in its order, without the settings of §P9.5. forge's registry of configuration keys is the source of
both, and the gate fails when a key the host reads is missing here, when an entry names a key the host does not read,
when a form or a secret differs from the registry's, or when a rule and the host disagree: the gate runs the host's
own readers over every token a rule admits and over a value it refuses: the server configuration, the auth
provider in an authenticated deployment, which is the only one that reads the `TOOLUP_OIDC_*` settings, and the
start's admission of each setting against its rule, which every start runs before either and which is how the host
refuses `TOOLUP_FACT_STORE_SIGN_IN` (8.21), `TOOLUP_FACT_STORE_SCHEMA` (8.22), `TOOLUP_KNOWLEDGE_STORE_SCHEMA` and
`TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE` (8.25) and `TOOLUP_SMTP_RECIPIENTS` (8.26), settings a companion reads and the
server configuration does not. The gate reads that admission for those settings alone, so every other setting's rule
is held to the reader that consumes it. Keys the build
and test tooling read, and a running host does not, are not settings of a host and are not listed.

| Setting | Secret slot | Rule: one of, in any letter case | Form |
|---|---|---|---|
| `SERVER_BIND_ADDRESS` | none | none | Address the listener binds: an IPv4 or IPv6 literal or localhost (0.0.0.0 for every IPv4 interface, :: for every interface). Unset binds loopback only. A value that is neither refuses startup. |
| `SERVER_PORT` | none | none | TCP port the server listens on. A value that is not an integer in 1-65535 refuses startup. |
| `TOOLUP_ACCEPT_ANONYMOUS_MODE_WITH_AI` | none | none | Lowers a startup preflight refusal to a warning: an AI deployment with an Anonymous surface, no rate-limit policy for anonymous callers and a platform-paid provider, attested cost-bounded upstream. |
| `TOOLUP_ACCEPT_EPHEMERAL_RAG_INDEX` | none | none | Allows a RAG index that does not survive a restart. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_EPHEMERAL_SHARE_TOKEN_KEY` | none | none | Acknowledge an auto-generated (ephemeral, operator-unmanaged) share-token HMAC signing key in a production-shaped deployment. Without it, a public or multi-replica deployment whose share_token_signing_key is unprovisioned refuses to boot. |
| `TOOLUP_ACCEPT_FORWARDED_HEADERS_FROM_ANY_PROXY` | none | none | Trusts X-Forwarded-* headers from any peer instead of the configured proxy CIDRs, which lets a client spoof its own IP. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_HEADER_AUTH_IN_AUTH_MODE` | none | none | Acknowledge running the spoofable HeaderAuthProvider in an authenticated mode (only safe behind a mTLS proxy). |
| `TOOLUP_ACCEPT_INMEMORY_OAUTH_STATE_MULTI_INSTANCE` | none | none | Acknowledge the in-memory OAuth state store under a multi-instance deployment (callback may hit a replica without the state). |
| `TOOLUP_ACCEPT_INMEMORY_SHARE_TOKEN_RATE_LIMITER_MULTI_INSTANCE` | none | none | Allows the in-memory share-token rate limiter when ReplicaCount is above 1, making the limit per-instance. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_INPROCESS_INGESTION_MULTI_INSTANCE` | none | none | Allows in-process ingestion when ReplicaCount is above 1, so a document may be ingested more than once. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_INPROCESS_SCHEDULER_MULTI_INSTANCE` | none | none | Allows the in-process job scheduler when ReplicaCount is above 1, so scheduled jobs run on every instance. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_INVITE_BY_EMAIL_WITHOUT_DIRECTORY` | none | none | Acknowledge a team invite-by-email surface mounted with no IUserDirectory (emails silently never send). |
| `TOOLUP_ACCEPT_LOCAL_EMBEDDER_AT_SCALE` | none | none | Allows the local embedding provider at a corpus size it is not built for. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_LOCAL_FALLBACK` | none | none | Acknowledge a cloud-declared blob backend silently falling back to local storage (downgrades the refusal to a warning). |
| `TOOLUP_ACCEPT_NO_RATE_LIMIT_IN_AUTH_MODE` | none | none | Acknowledge an internet-facing authenticated deployment with no rate limiting. |
| `TOOLUP_ACCEPT_PENDING_INVITE_STORE_MULTI_INSTANCE` | none | none | Acknowledge the in-memory pending-invite store under a multi-instance deployment (per-replica drift). |
| `TOOLUP_ACCEPT_PLAINTEXT_SECRETS` | none | none | Acknowledges that the composed secret store does not encrypt at rest. Same acknowledgement as TOOLUP_ACCEPT_PLAINTEXT_SECRETS_IN_AUTH_MODE — either spelling lowers the plaintext-secrets refusals to warnings. |
| `TOOLUP_ACCEPT_PLAINTEXT_SECRETS_IN_AUTH_MODE` | none | none | Allows a plaintext secret store while auth is required. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_PLAIN_DISCLOSURE` | none | none | Accepts a disclosure configuration that cannot withhold anything at the egress surfaces a deployment composes (every policy plain, unscoped and permitting them), where the withheld-point paths are unreachable. Silences a startup preflight finding. |
| `TOOLUP_ACCEPT_QUERYPARAM_SSE_AUTH_IN_AUTH_MODE` | none | none | Acknowledge SSE query-param auth fallback in an authenticated mode (leaks the userId in URLs/logs). |
| `TOOLUP_ACCEPT_SAMESITE_ONLY_CSRF_IN_AUTH_MODE` | none | none | Acknowledge relying on SameSite cookies alone (no server-side CSRF token) for cookie auth. |
| `TOOLUP_ACCEPT_SHARED_EMBEDDING_CACHE_IN_TEAM_MODE` | none | none | Allows a shared embedding cache in a team-scoped deployment, weakening tenant isolation of cached vectors. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_STICKY_ROUTED_AI_MULTI_INSTANCE` | none | none | Allows sticky-routed AI streaming when ReplicaCount is above 1 without a distributed notification channel. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ACCEPT_UNBOUND_AUDIENCE_IN_AUTH_MODE` | none | none | Acknowledge an unset OIDC audience in an authenticated mode (token-reuse risk). |
| `TOOLUP_ACCEPT_UNLIMITED_EVENT_RETENTION` | none | none | Accepts a persistent event store that prunes on neither age nor count in a production or multi-instance shape, where the blob trail grows without bound. Silences a startup preflight warning. |
| `TOOLUP_ACCEPT_UNSEALED_START` | none | judged by `validate-config` | Allows a host whose composition declares a signed start to start with no sealed deploy record, in a local loopback run only; its boot verdict stays unsealed. True outside a local loopback run (a container, a Kubernetes pod, more than one replica, a listener off loopback or a public base URL), the host refuses to start, whether or not its composition declares a signed start. It never relaxes a deploy record that is supplied. |
| `TOOLUP_ACCEPT_UNSIGNED_PUBLISHABLE` | none | none | Allows publishable surfaces without artefact signing. Lowers a startup preflight refusal to a warning. |
| `TOOLUP_ADMIN_TOKEN` | `toolup-admin-token` | none | Bearer token guarding the crypto-shred encryption-admin endpoints. Unset leaves those endpoints unmounted (preflight warns if the surface is composed). |
| `TOOLUP_AD_ANALYTICS` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the advertising-analytics surface. |
| `TOOLUP_AI_MODEL` | none | none | Model id passed to the selected AI provider. |
| `TOOLUP_AI_PROBE_ON_STARTUP` | none | none | Probes the configured AI provider during preflight, so a bad key fails at boot rather than on first use. |
| `TOOLUP_AI_PROVIDER` | none | none | Selects the IAIProvider companion the AI surface resolves at startup. |
| `TOOLUP_ALLOW_DEV_ADMIN_BOOTSTRAP` | none | none | When true in an auth-requiring mode, the first sign-in auto-promotes to Platform Admin (privilege-escalation surface; preflight warns). |
| `TOOLUP_APP_NAME` | none | none | Display name the platform shell and startup banner present for this deployment. |
| `TOOLUP_ASSET_STORE` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the IAssetStore substrate for uploaded media and derivative rendering. |
| `TOOLUP_AUDIT_ADMIN_REQUIRED` | none | none | When true, audit-log read endpoints require Platform Admin rather than team-level access. |
| `TOOLUP_AUDIT_FAILURE_POLICY` | none | `log`, `logandcontinue`, `refuse`, `refuseaction`, `degrade`, `degradetofile` | What happens when an audit sink write fails: log and continue, refuse the action, or degrade to a local file. |
| `TOOLUP_AUDIT_LOG` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the audit log and its sink dispatcher. |
| `TOOLUP_AUTH_COOKIE_ISSUANCE` | none | none | Issues the platform auth cookie alongside the bearer token, so SSE can authenticate without a query parameter. |
| `TOOLUP_AUTH_MODE` | none | `oidc` | Selects the IAuthProvider. Unset uses the dev-only HeaderAuthProvider (trusts X-User-Id); 'oidc' requires TOOLUP_OIDC_ISSUER. An unrecognised value refuses startup. |
| `TOOLUP_AWS_S3_BUCKET` | none | none | Target S3 bucket name used when TOOLUP_BLOB_STORAGE=s3. |
| `TOOLUP_AWS_S3_ENDPOINT` | none | none | Custom S3-compatible endpoint for the S3 blob-storage companion. |
| `TOOLUP_AWS_S3_REGION` | none | none | AWS region for the S3 blob-storage companion. |
| `TOOLUP_AWS_SECRETS_REGION` | none | none | AWS region for the Secrets Manager secret-store companion. |
| `TOOLUP_AZURE_KEY_VAULT_URL` | none | none | Vault URL for the Azure Key Vault secret-store companion. |
| `TOOLUP_AZURE_STORAGE_CONNECTION_STRING` | `toolup-azure-storage-connection-string` | none | Azure Blob Storage connection string used when TOOLUP_BLOB_STORAGE=azure. |
| `TOOLUP_BACKFILL_MISSED_TICKS` | none | `1`, `on`, `true`, `yes`, `0`, `false`, `no`, `off` | On startup, runs schedule ticks that were missed while the process was down. |
| `TOOLUP_BLOB_STORAGE` | none | none | Selects the IBlobStorage backend. Unrecognised / cloud-without-credentials values warn and fall back to local. |
| `TOOLUP_CALDAV_ENDPOINT` | none | none | CalDAV endpoint override, replacing the base URL for every request. |
| `TOOLUP_CALDAV_URL` | none | none | Base URL of the CalDAV server the calendar bridge talks to. Relative external calendar ids resolve against it. |
| `TOOLUP_CALDAV_USERNAME` | none | none | Username the CalDAV bridge authenticates as. The matching password or app-password comes from ISecretStore, never from the environment. |
| `TOOLUP_COLUMN_MAPPING` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the column-mapping subsystem for uploaded tabular data. |
| `TOOLUP_COMPONENT__` | none | none | Prefix for per-component config overrides, spelled TOOLUP_COMPONENT__ComponentId__Key. Not read as a variable in its own right. |
| `TOOLUP_COMPOSITION_HOT_SWAP` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Lets a running composition replace a declared component without a redeploy; disabled refuses every swap. |
| `TOOLUP_COMPUTE_BUDGET` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables compute-budget accounting and enforcement for long-running work. |
| `TOOLUP_CONFIG_DRIFT_DETECTION` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables startup detection of drift between persisted config and the composed defaults. |
| `TOOLUP_CONFIG_FILE` | none | none | Path to the deployment configuration manifest (JSON, keys are these env-var names). Set: the named file must exist. Unset: ./toolup.config.json is probed and used when present, else no manifest is loaded. |
| `TOOLUP_CONFIG_PLACEHOLDER_MARKERS` | none | none | Comma-separated value prefixes the startup preflight treats as a provisioning placeholder, added to the built-in set (pending-operator:, @Microsoft.KeyVault(, @Microsoft.AppConfiguration(). A registered key whose value begins with one refuses the boot, naming the key and never the value. |
| `TOOLUP_CONSENT_AUDIT` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables consent-change auditing. |
| `TOOLUP_CONSENT_STATE_STORE` | none | `no`, `off`, `disabled`, `inmemory`, `in-memory`, `entity`, `entity-backed` | Selects the consent-state backend. |
| `TOOLUP_CONVERSATION_STORE` | none | `no`, `off`, `disabled` | Disables AI conversation persistence. Enabling it requires a retentionDays value, so it must be set in ServerConfig rather than here. |
| `TOOLUP_DATA_INGESTION` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the data-ingestion pipeline (IDataIngestor plus the background ingestion service). |
| `TOOLUP_DATA_SUBJECT_REQUESTS` | none | none | Disables the data-subject-request surface. Enabling it requires an explicit ErasurePolicy, a compliance decision, so it must be set in ServerConfig. |
| `TOOLUP_DEFAULT_STORAGE_QUOTA_BYTES` | none | none | Default per-team storage quota in bytes. Unset means unlimited. |
| `TOOLUP_DEPLOYMENT_READINESS` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the deployment-readiness report surface. |
| `TOOLUP_DEPLOYMENT_VERIFICATION` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the one-command post-deployment verification report. |
| `TOOLUP_DISTRIBUTED_LOCK` | none | none | Selects the IDistributedLock backend (the SDK-wide cross-instance lease primitive). 'redis' requires TOOLUP_REDIS_CONNECTION; unset uses InProcessDistributedLock, which is correct for a single instance and excludes nothing across replicas. Read by DistributedLockSelection.fromEnv, which the composition root threads its companion resolvers into. |
| `TOOLUP_EMBEDDING_BATCH_SIZE` | none | none | Maximum inputs per batched embedding call for the API-backed embedding companion. |
| `TOOLUP_EMBEDDING_DIMENSIONS` | none | none | Output dimensionality declared for the selected embedding model. Needed only for a model the companion has no native size for; a wrong value silently corrupts the vector store, so a mismatch against a known model is refused. |
| `TOOLUP_EMBEDDING_MODEL` | none | none | Embedding model id passed to the selected embedding-provider companion. |
| `TOOLUP_EMBEDDING_PROVIDER` | none | none | Selects the IEmbeddingProvider companion EmbeddingProviderEnv.fromEnv resolves at startup. Unset leaves the composition root's own provider in place, unchanged. |
| `TOOLUP_ENABLE_CITATION_DEV_ENDPOINT` | none | `1`, `on`, `true`, `yes`, `0`, `false`, `no`, `off` | Exposes the RAG citation inspection dev endpoint. |
| `TOOLUP_ENABLE_DEV_ENDPOINTS` | none | `1`, `on`, `true`, `yes`, `0`, `false`, `no`, `off` | Exposes the /dev/* inspection endpoints. Should stay off in production. |
| `TOOLUP_ENTITY_OUTBOX` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the entity outbox, so entity saves publish transactionally instead of being discarded unpublished. |
| `TOOLUP_ENTITY_STORE` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the IEntityStore substrate (registered entity types and persistence). |
| `TOOLUP_ENTRA_DIRECTORY_ENABLED` | none | none | Enables the Entra directory companion for user lookup and invitation via Microsoft Graph. |
| `TOOLUP_ENTRA_DIRECTORY_GRAPH_ENDPOINT` | none | none | Microsoft Graph endpoint override for the Entra directory companion. |
| `TOOLUP_ENTRA_DIRECTORY_SENDER_OID` | none | none | Object id of the principal used as the sender for directory invitations. |
| `TOOLUP_EVENT_STORE` | none | `inmemory`, `in-memory`, `persistent` | Selects the IEventStore backend. The persistent option uses the blob-backed store with the 90-day retention policy. |
| `TOOLUP_EVENT_TRIGGER_CATCHUP` | none | `1`, `on`, `true`, `yes`, `0`, `false`, `no`, `off` | On startup, replays event triggers that fired while the process was down. |
| `TOOLUP_EXTERNAL_COMPUTE` | none | none | Selects the external-compute companion. |
| `TOOLUP_EXTERNAL_COMPUTE_HTTP_` | none | none | Prefix for the HTTP external-compute companion settings; the suffix names the setting. Not read as a variable in its own right. |
| `TOOLUP_EXTERNAL_CONTACT_STORE` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the external address book: recipients with no platform account, each reachable only on the channels they have consented to. Requires TOOLUP_ENTITY_STORE=enabled. |
| `TOOLUP_FACT_STORE_SCHEMA` | none | `auto-migrate`, `verify-only` | How the PostgreSQL fact stores reconcile their schema as they start. 'auto-migrate' issues the idempotent migration, which needs a role with the right to change the schema; 'verify-only' checks that the provisioned tables are present and issues no statement that changes the schema, for a role that holds no schema rights. Unset, each store keeps the mode its options name, auto-migrate by default. Read by PostgresFactSchemaMode.fromSetting. An unrecognised value refuses startup. |
| `TOOLUP_FACT_STORE_SIGN_IN` | none | `connection-string`, `renewed-credential` | How the PostgreSQL fact stores sign in to their database. 'connection-string' signs in as the connection string says, with its password where it carries one; 'renewed-credential' signs in with a short-lived credential the host obtains and renews, and refuses a connection string that carries a password. Read by PostgresSignIn.fromSetting. An unrecognised value refuses startup. |
| `TOOLUP_GCP_PROJECT_ID` | none | none | GCP project id for the Secret Manager and Cloud Storage companions. |
| `TOOLUP_GCS_BUCKET` | none | none | Target Google Cloud Storage bucket name used when TOOLUP_BLOB_STORAGE=gcs. |
| `TOOLUP_GCS_CREDENTIALS_JSON` | `toolup-gcs-credentials-json` | none | Service-account credentials JSON for the Google Cloud Storage companion. |
| `TOOLUP_GITHUB_ALLOWED_ORGS` | none | none | Comma-separated GitHub organisations whose members may sign in. Unset allows any account. |
| `TOOLUP_GITHUB_API_BASE_URL` | none | none | GitHub API base URL. Override it for GitHub Enterprise. |
| `TOOLUP_GITHUB_AUTH` | none | none | Enables the GitHub OAuth auth provider. |
| `TOOLUP_GITHUB_CACHE_TTL_SECONDS` | none | none | Seconds a resolved GitHub identity is cached. |
| `TOOLUP_GITHUB_CLIENT_ID` | none | none | Client id of the GitHub OAuth app this deployment signs users in through; required when TOOLUP_GITHUB_AUTH is enabled. The client secret is read from the secret store, never from the environment. |
| `TOOLUP_GITHUB_FETCH_PRIMARY_EMAIL` | none | none | Additionally fetches the primary email address, which requires the user:email scope. |
| `TOOLUP_GITHUB_USER_AGENT` | none | none | User-Agent sent on GitHub API calls. |
| `TOOLUP_GROUNDING_CERTIFICATE_SIGNING_KEY` | none | judged by `validate-config` | Key id of the IArtefactSigner that signs grounding certificates, as its KeyId reports it: an ISecretStore key id for the in-process signer, or the key name or id a key-management signer is built over. Unset, a local loopback run keeps the development signer its composition provides; outside one, a host with a fact tier and a composed signer refuses to start. |
| `TOOLUP_HEALTH_STATE_TRACKING` | none | `1`, `on`, `true`, `yes`, `0`, `false`, `no`, `off` | Tracks health-check state transitions, so a probe can report how long a component has been unhealthy. |
| `TOOLUP_INCLUDE_PLATFORM_DEFAULTS` | none | `1`, `on`, `true`, `yes`, `0`, `false`, `no`, `off` | Merges the SDK platform default config schema into the composed surface. |
| `TOOLUP_INITIAL_PLATFORM_ADMIN` | none | none | User id (OIDC sub/oid) granted Platform Admin on first boot when no admin exists yet. |
| `TOOLUP_INITIAL_TEAM_ID` | none | none | Stable id of the bootstrap team created on first boot. |
| `TOOLUP_INITIAL_TEAM_NAME` | none | none | Display name of the bootstrap team created on first boot. |
| `TOOLUP_JOB_SCHEDULER` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Selects the in-process IJobScheduler. Dev-shaped: a multi-instance deployment needs a distributed scheduler companion. |
| `TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE` | none | `halfvec`, `vector` | How ToolUp.KnowledgeStores.Postgres stores chunk and embedding-cache vectors in pgvector. 'halfvec' (the default, requires pgvector >= 0.7.0) stores 2-byte IEEE-754 half-precision vectors up to 4000 HNSW dimensions; 'vector' stores 4-byte single-precision vectors up to 2000 HNSW dimensions. Unset, each store keeps the storage its options name, halfvec by default. Read by KnowledgeStoreSettings.embeddingStorageFromSetting. An unrecognised value refuses startup. |
| `TOOLUP_KNOWLEDGE_STORE_SCHEMA` | none | `auto-migrate`, `verify-only` | How the PostgreSQL knowledge stores reconcile their schema as they start. 'auto-migrate' issues the idempotent migration (including the pgvector extension), which needs a role with DDL rights; 'verify-only' checks that the provisioned tables, pgvector extension, and column types are present and issues no statement that changes the schema, for a role that holds no schema rights. Unset, each store keeps the mode its options name, auto-migrate by default. Read by KnowledgeSchemaMode.fromSetting. An unrecognised value refuses startup. |
| `TOOLUP_LDAP_ALLOW_PLAINTEXT` | none | none | Allows an unencrypted LDAP connection, which sends bind credentials in the clear. |
| `TOOLUP_LDAP_ALLOW_UNTRUSTED_CERT` | none | none | Skips LDAP server certificate validation. |
| `TOOLUP_LDAP_AUTH` | none | none | Enables the LDAP / Active Directory auth provider. |
| `TOOLUP_LDAP_BIND_DN` | none | none | DN of the service account used to bind before searching. |
| `TOOLUP_LDAP_BIND_SECRET_KEY` | none | none | ISecretStore key holding the service-account bind password. The password itself is never read from the environment. |
| `TOOLUP_LDAP_CACHE_TTL_SECONDS` | none | none | Seconds a resolved LDAP identity is cached. |
| `TOOLUP_LDAP_CERT_THUMBPRINT` | none | none | Pins the LDAP server certificate to this thumbprint. |
| `TOOLUP_LDAP_CHANNEL` | none | none | Transport security used for the LDAP connection. |
| `TOOLUP_LDAP_DISPLAY_ATTR` | none | none | LDAP attribute the display name is read from. |
| `TOOLUP_LDAP_EMAIL_ATTR` | none | none | LDAP attribute the email address is read from. |
| `TOOLUP_LDAP_HOST` | none | none | LDAP server hostname. |
| `TOOLUP_LDAP_LOGIN_ATTR` | none | none | LDAP attribute the login name is read from. |
| `TOOLUP_LDAP_MEMBEROF_ATTR` | none | none | LDAP attribute the group membership is read from. |
| `TOOLUP_LDAP_NESTED_GROUPS` | none | none | Resolves nested group memberships when mapping roles. |
| `TOOLUP_LDAP_PORT` | none | none | LDAP server port. Defaults to the standard port for the selected channel. |
| `TOOLUP_LDAP_SEARCH_BASE` | none | none | Base DN for user searches. |
| `TOOLUP_LDAP_TIMEOUT_SECONDS` | none | none | LDAP operation timeout, in seconds. |
| `TOOLUP_LDAP_USER_ID_ATTR` | none | none | LDAP attribute the stable user id is read from. |
| `TOOLUP_LDAP_USER_OBJECTCLASS` | none | none | objectClass used to filter user entries. |
| `TOOLUP_LINEAGE` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the lineage store recording dataset and derivation provenance. |
| `TOOLUP_LINEAGE_DURABILITY` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables durable lineage, so a lineage link the store fails to record is retried until recorded or dead-lettered instead of logged and dropped. |
| `TOOLUP_LOG_FORMAT` | none | none | Selects the default logger's output shape: human-readable text or structured JSON lines. |
| `TOOLUP_LOG_LEVEL` | none | none | Floor for the default ConsoleLogger. Error is never silenced. An unrecognised value warns and uses Info. |
| `TOOLUP_MAPPING_DRYRUN_BLOCK` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | When enabled, a failed column-mapping dry run blocks the import instead of only warning. |
| `TOOLUP_MAX_FILE_BYTES` | none | none | Maximum accepted upload size in bytes for file-management endpoints. |
| `TOOLUP_MAX_REQUEST_BODY_BYTES` | none | none | Kestrel per-request body cap in bytes. Unset leaves the framework's 30 MB default. |
| `TOOLUP_MAX_SSE_CONNECTIONS_PER_SCOPE` | none | none | Maximum concurrent SSE connections per scope. |
| `TOOLUP_META_WHATSAPP_ENDPOINT` | none | none | Meta Graph API base-URL override for the WhatsApp Cloud sink. |
| `TOOLUP_META_WHATSAPP_GRAPH_API_VERSION` | none | none | Graph API version the Meta WhatsApp Cloud sink calls (overrides the pinned default). |
| `TOOLUP_META_WHATSAPP_PHONE_NUMBER_ID` | none | none | WhatsApp Business phone number id for the Meta WhatsApp Cloud notification sink. |
| `TOOLUP_METRICS_ENDPOINT` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Exposes the Prometheus-style scrape endpoint for the registered IMetricsSink. |
| `TOOLUP_MIGRATE_WEBHOOK_SECRETS` | none | `1`, `on`, `true`, `yes`, `0`, `false`, `no`, `off` | Migrates inline webhook secrets into the secret store on boot. |
| `TOOLUP_MODULE` | none | none | Restricts the composed surface to a single named module. Intended for local iteration. |
| `TOOLUP_MODULE_BINDING_ALLOW_UNBOUND` | none | `1`, `on`, `true`, `yes`, `0`, `false`, `no`, `off` | Allows modules that carry no signed binding manifest to load. |
| `TOOLUP_MODULE_BINDING_ANCHORS` | `toolup-module-binding-anchors` | none | Semicolon-separated module-binding trust anchors, each mac:keyId:scope:key or asym:keyId:alg:base64pubkey. |
| `TOOLUP_MSGRAPH_CALENDAR_CLIENT_ID` | none | none | Entra application (client) id the Microsoft Graph calendar bridge signs users in with. The client secret comes from ISecretStore, never from the environment. |
| `TOOLUP_MSGRAPH_CALENDAR_ENDPOINT` | none | none | Microsoft Graph calendar bridge endpoint override, replacing both the Graph and the sign-in base URL for every request. |
| `TOOLUP_MSGRAPH_CALENDAR_NOTIFICATION_URL` | none | none | Public HTTPS URL of the notification route Microsoft Graph delivers calendar change notifications to. Unset, the bridge declares itself polling-only and opens no subscriptions. |
| `TOOLUP_MSGRAPH_CALENDAR_TENANT` | none | none | Entra tenant segment of the Microsoft Graph calendar bridge's sign-in authority: common, organizations, consumers, a tenant id or a verified domain. |
| `TOOLUP_NOTIFICATION_CHANNEL` | none | none | Selects the INotificationChannel backend. 'redis' requires TOOLUP_REDIS_CONNECTION; unset uses the single-instance in-memory channel. |
| `TOOLUP_NOTIFY_INVITER_ON_INVITE_EXPIRY` | none | `1`, `on`, `true`, `yes`, `0`, `false`, `no`, `off` | Opt in to emailing the inviter when a pending-by-email team invite expires unconsumed (needs an Email transactional sink). |
| `TOOLUP_OAUTH_REDIRECT_BASE` | none | none | Absolute base URL used to build OAuth-connector redirect URIs (must match the provider's registered callback origin). |
| `TOOLUP_OAUTH_REFRESHER` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the background OAuth token refresher for stored data-source credentials. |
| `TOOLUP_OIDC_ADMIT_TEAM_MEMBERS` | none | `1`, `on`, `true`, `yes`, `0`, `false`, `no`, `off` | When true, a team membership or a live pending invite to the principal's email also makes it an app member, so adding someone in Team Management is enough for them to sign in. Requires a tenant rule (ClaimMapping.AllowedTenants). Unset: the directory alone decides. |
| `TOOLUP_OIDC_API_ROLE_GRANTS` | none | none | Comma-separated allow-list of mapped directory roles (after group aliasing) that are ALSO granted as API roles, which [<RequiresRole>] gates read. Unset grants none: role mapping then governs page audiences only. A blank entry, an entry carrying whitespace, or PlatformAdmin (resolved server-side, never from a token) refuses startup. |
| `TOOLUP_OIDC_AUDIENCE` | none | none | Expected OIDC token audience. Unset accepts any audience (preflight warns in authenticated modes). |
| `TOOLUP_OIDC_GROUPS_CLAIM` | none | none | Claim whose values (group ids or names) also become directory roles (page audiences only, unless TOOLUP_OIDC_API_ROLE_GRANTS names them), e.g. `groups`. Unset maps no group claim. Same shape rules as TOOLUP_OIDC_ROLES_CLAIM; a group overage (`_claim_names` naming the claim) rejects the token rather than reading as no groups. |
| `TOOLUP_OIDC_ISSUER` | none | none | OIDC provider discovery URL. Required when TOOLUP_AUTH_MODE=oidc; missing issuer refuses startup. |
| `TOOLUP_OIDC_PREFLIGHT_TIMEOUT_MS` | none | none | Milliseconds the OIDC preflight waits for the issuer discovery document. |
| `TOOLUP_OIDC_ROLES_CLAIM` | none | none | Claim whose values become directory roles — the roles audience-gated pages read — e.g. `roles` for Microsoft Entra app roles. A directory role is NOT an API role ([<RequiresRole>]) unless TOOLUP_OIDC_API_ROLE_GRANTS names it. Unset maps no role claim. A string or an array of strings; any other shape rejects the token (fail-closed). |
| `TOOLUP_OIDC_TENANT_ID_CLAIM` | none | none | Claim name projected onto AuthenticatedUser.TenantId (e.g. `tid` on Microsoft Entra). Unset leaves TenantId unpopulated. Fail-closed: a token missing the named claim is rejected. |
| `TOOLUP_OIDC_USER_ID_CLAIM` | none | none | Claim name projected onto AuthenticatedUser.UserId in place of `sub`, for IdPs whose `sub` is pairwise-pseudonymous (e.g. `oid` on Microsoft Entra). Unset keeps `sub`. Fail-closed: a token missing the named claim is rejected, never silently mapped back to `sub`. |
| `TOOLUP_PEER_ROUTE_PREFIXES` | none | none | Comma-separated route prefixes served by the cross-deployment peer substrate. |
| `TOOLUP_PLATFORM_KNOWLEDGE_BASE` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the platform-level knowledge base, the SDK-shipped document KB surface. |
| `TOOLUP_PLATFORM_SURFACES` | none | none | Comma-separated surface profiles the deployment exposes, for example anonymous, user, multi-team or claim-bearer. |
| `TOOLUP_PROCESS_PROFILE` | none | `allinone`, `all-in-one`, `web`, `webonly`, `worker`, `workeronly`, `dispatcher`, `dispatcheronly` | Which role this process plays when the deployment is split: everything, web only, worker only, or dispatcher only. |
| `TOOLUP_PROFILE` | none | none | Name of the configuration profile this deployment imports — a named bundle of keys resolved one rung BELOW the manifest, so any explicit environment or manifest line still wins. A manifest selects one with its "$profile" entry instead, which takes precedence over this variable; an unrecognised name refuses startup and lists the available profiles. |
| `TOOLUP_PUBLIC_BASE_URL` | none | none | Absolute base URL the deployment is reachable at. Used to build links in emails, share tokens and OAuth redirects. |
| `TOOLUP_PUBLIC_PATH` | none | none | Filesystem path served as static public content. |
| `TOOLUP_PUBLIC_RENDERING` | none | `no`, `off`, `disabled` | Disables server-side public page rendering. Enabling it requires a ContentRoot path, so it must be set in ServerConfig rather than here. |
| `TOOLUP_RAG_REFUSE_ON_INDEX_CORRUPTION` | none | none | Refuses to start when the vector index fails its integrity check, instead of rebuilding it. |
| `TOOLUP_RATE_LIMITER` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the request rate-limiter middleware. |
| `TOOLUP_RATE_LIMIT_PERMITS` | none | none | Requests allowed per window. Set alongside the window and queue keys to switch rate limiting on. |
| `TOOLUP_RATE_LIMIT_QUEUE` | none | none | How many requests may queue once the permit count is exhausted. |
| `TOOLUP_RATE_LIMIT_STORE` | none | `no`, `off`, `disabled`, `inmemory`, `in-memory`, `external` | Selects where rate-limit counters live. The in-memory store is per-instance and therefore wrong for a multi-instance deployment. |
| `TOOLUP_RATE_LIMIT_WINDOW_SECONDS` | none | none | Length of the rate-limit window, in seconds. |
| `TOOLUP_REDIS_CONNECTION` | `toolup-redis-connection` | none | Redis connection string for the distributed notification channel / caches / distributed lock used when TOOLUP_NOTIFICATION_CHANNEL=redis or TOOLUP_DISTRIBUTED_LOCK=redis. |
| `TOOLUP_REPLICA_COUNT` | none | none | Number of instances this deployment runs behind a load balancer. >1 makes multi-instance config validators refuse single-instance substrates. |
| `TOOLUP_REQUIRE_DIRECTORY_PROOF_FOR_DIRECT_ADD` | none | `enabled`, `on`, `yes`, `true`, `1`, `disabled`, `off`, `no`, `false`, `0` | Requires a directory existence proof before a direct member add writes a membership row (refuses unknown ids; needs an IUserDirectory). |
| `TOOLUP_REQUIRE_HTTPS` | none | `1`, `on`, `true`, `yes`, `0`, `false`, `no`, `off` | When true, the platform enforces HTTPS (redirect + HSTS) for browser-facing surfaces. |
| `TOOLUP_RESULT_STORE` | none | `no`, `inmemory`, `in-memory`, `persistent` | Selects the result store backing long-running job output retrieval. |
| `TOOLUP_SECRETS_MASTER_KEY` | `toolup-secrets-master-key` | none | Base64-encoded 32-byte master key for the encrypted local secret store. Unset stores secrets as plaintext at rest (preflight warns). |
| `TOOLUP_SECRETS_PATH` | none | none | Filesystem path the file/encrypted secret store reads and writes secrets under. |
| `TOOLUP_SECRET_STORE` | none | none | Selects the ISecretStore backend. Cloud values require their companion's own env vars; unset uses the encrypted local file store. |
| `TOOLUP_SECURITY_HARDENING` | none | `no`, `off`, `disabled`, `default`, `on`, `strict` | Security-header and hardening posture applied to every response. |
| `TOOLUP_SENDGRID_ENDPOINT` | none | none | SendGrid API endpoint override. |
| `TOOLUP_SENDGRID_FROM` | none | none | Default From address for SendGrid-delivered notifications. |
| `TOOLUP_SENDGRID_FROM_NAME` | none | none | Default From display name for SendGrid-delivered notifications. |
| `TOOLUP_SERVERLESS_HOST` | none | `kestrel`, `serverless` | Host shape the server assumes: the standard Kestrel host, or a serverless host that skips long-lived background services. |
| `TOOLUP_SHARE_TOKEN_STORE` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the IShareTokenStore substrate backing publishable share links (signed tokens + claim store). |
| `TOOLUP_SKIP_PREFLIGHT` | none | none | Skips the entire startup config preflight. Intended for local iteration; a production deployment that sets it boots unvalidated. |
| `TOOLUP_SLOW_RATE_LIMIT_MS` | none | none | Milliseconds a request may wait on the rate limiter before that wait is logged as slow. |
| `TOOLUP_SLOW_REQUEST_MS` | none | none | Milliseconds above which a request is logged as slow. |
| `TOOLUP_SMOKE_TEST` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables the post-boot smoke-test surface, which is itself guarded by TOOLUP_SMOKE_TOKEN. |
| `TOOLUP_SMOKE_TOKEN` | `toolup-smoke-token` | none | Bearer token guarding the post-deploy smoke-test endpoint (GET /api/_internal/smoke). |
| `TOOLUP_SMTP_FROM` | none | none | Default From address for SMTP-delivered notifications. |
| `TOOLUP_SMTP_FROM_NAME` | none | none | Default From display name for SMTP-delivered notifications. |
| `TOOLUP_SMTP_HOST` | none | none | SMTP server hostname for the email notification sink. |
| `TOOLUP_SMTP_PASSWORD` | `toolup-smtp-password` | none | SMTP password. |
| `TOOLUP_SMTP_PORT` | none | none | SMTP server port. |
| `TOOLUP_SMTP_RECIPIENTS` | none | `to`, `bcc` | Which line of an SMTP-delivered email holds its recipients. 'to' lists every recipient on the To line, where each reads the others' addresses; 'bcc' names none of them in the message, whose To line holds the sender's own address. One send is one email either way. An unrecognised value refuses startup. |
| `TOOLUP_SMTP_TLS` | none | none | TLS mode used for the SMTP connection. |
| `TOOLUP_SMTP_USERNAME` | none | none | SMTP username. |
| `TOOLUP_SSE_AUTH` | none | none | When set to a cookie value, the OIDC provider also accepts the JWT from the toolup-auth-token cookie so EventSource SSE handshakes authenticate. Unset keeps bearer-header-only. |
| `TOOLUP_STATIC_PATH_BEHAVIOUR` | none | none | How a missing static-content path is treated at boot: warn, refuse to start, or skip silently. |
| `TOOLUP_STORE_EVICTION_MINUTES` | none | none | Idle minutes before an ephemeral in-memory store entry is evicted. |
| `TOOLUP_STRICT_CONFIG` | none | none | Escalates the unknown-config-key preflight guard from a warning to a startup refusal. Off: a set TOOLUP_* variable whose name is in no registry entry is warned about once at preflight. On: it refuses the boot. |
| `TOOLUP_TEAM_CREATION_POLICY` | none | `platformadminonly`, `platform-admin-only`, `admin`, `anyauthenticateduser`, `any`, `authenticated` | Who may create a team: platform admins only, or any authenticated user. |
| `TOOLUP_TRACE_CATEGORIES` | none | none | Comma/semicolon/space-separated whitelist of trace categories to emit. Matched case-sensitively against the categories composed emission sites declare with Logger.registerCategory; the SDK's own canonical category is ai.agent (per-provider-call tracing in the AI agent loop), and a companion or consumer adds its own. A value matching no declared category emits nothing and is reported by the trace-categories startup validator; the composed set with a currently-enabled marker is on the /dev/inspect Trace categories panel. Empty emits no Trace output. |
| `TOOLUP_TRUSTED_PROXY_CIDRS` | none | none | Comma-separated CIDR ranges whose X-Forwarded-* headers are trusted. |
| `TOOLUP_TRUST_FORWARDED_HEADERS` | none | `1`, `on`, `true`, `yes`, `0`, `false`, `no`, `off` | When true, trusts X-Forwarded-* headers from the upstream proxy. Only safe behind a proxy that strips/re-injects them (preflight warns without RequireHttps). |
| `TOOLUP_TWILIO_ACCOUNT_SID` | none | none | Twilio account SID for the SMS notification sink. |
| `TOOLUP_TWILIO_ENDPOINT` | none | none | Twilio API endpoint override. |
| `TOOLUP_TWILIO_FROM` | none | none | Originating phone number for Twilio-delivered SMS. |
| `TOOLUP_TWILIO_WHATSAPP_CONTENT_SIDS` | none | none | Template name to Twilio content SID map for the Twilio WhatsApp notification sink, as comma-separated name[@language]=HX... pairs. |
| `TOOLUP_TWILIO_WHATSAPP_FROM` | none | none | WhatsApp-enabled sender number (E.164) for the Twilio WhatsApp notification sink; shares the Twilio account SID and auth token with the SMS sink. |
| `TOOLUP_USAGE_METERING` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables per-scope usage metering, the counters feeding quota and billing surfaces. |
| `TOOLUP_WEBHOOKS` | none | `enabled`, `on`, `yes`, `disabled`, `no`, `off` | Enables outbound webhook delivery (subscriptions, signing, retry). |
| `TOOLUP_WEBHOOK_URL_ALLOWED_HOSTS` | none | none | Comma-separated host allow-list for outbound webhook URLs. Unset allows any host. |

### §P9.3 Dependencies

What a composition needs outside the process, by the format's dependency kind (environment §E6.2). Each row is one
`demands` entry of the data: the selectors that demand it, the condition on a setting's value under which it applies
(`appliesWhen`, environment §E4.8), and its kind. **The settings that carry each are the demand's `carriedBy` in the
data**, which lists every setting of every alternative the host offers; a deployment sets the ones its choice needs. A
companion composed in place of the host's own backend takes its connection through the composition's secret store, as
every companion does, and a demand reached that way alone has no `carriedBy`.

| Selector | Applies when | Kind |
|---|---|---|
| `slot:blobStorage` | always | `blobStore` |
| `slot:secretStore` | always | `secretStore` |
| `slot:notificationChannel` | always | `messageQueue` |
| `slot:dataSource` | always | `externalSource` |
| `knob:FactStoreBackend=Postgres` | always | `relationalStore` |
| `knob:KnowledgeStoreBackend=Postgres` | always | `relationalStore` |
| `slot:aiProvider` | always | `inferenceService` |
| `slot:transactionalSink` | always | `sink` |
| every composition | `TOOLUP_DISTRIBUTED_LOCK` is `redis`, in any letter case | `cache` |

A selector names a slot, never the implementation composed in it (§P2.3 registers nothing for `impl`), so a slot
demands a dependency only when every implementation the host ships for it reaches one. `aiProvider` and
`transactionalSink` do: each provider composed for a selection that declares no self-hosted model calls a model a third
party runs, and each sink hands a message to a delivery service. A deployment that sets none of an email sink's settings reaches no such service and its host still starts,
refusing each email (§P9.2): the demand states the service a deployment that sends mail reaches. The other slots
demand nothing. `jobScheduler` runs in the process. `embeddingProvider`, `vectorStore`,
`auditSink`, `metricsSink`, `artefactSigner` and `knowledgeStore` each have an implementation that runs in the process (the local
embedder, the in-memory and graph vector stores, the audit sinks that write to the host's own stores, the in-process
meters, the in-process signer, the blob knowledge catalog store) beside ones that reach a service, and a slot selector cannot tell them apart. `authProvider` reaches an identity provider when the composition
signs users in through one, and no dependency kind of format 0.2 names an identity provider.

The shared cache is chosen by a setting's value, not by a selection: a deployment that sets `TOOLUP_DISTRIBUTED_LOCK` to
the backend the shipped `production-multi-instance` configuration profile selects needs one, reached through
`TOOLUP_REDIS_CONNECTION`. A condition reads the setting's own value, so a deployment that takes the lock from that
configuration profile (§P9.6) and does not set it itself is not seen by the condition. The key
`TOOLUP_GROUNDING_CERTIFICATE_SIGNING_KEY` names is no demand either. It is held where the composed signer holds it:
a `keyStore` for a key-management signer, whose key never leaves it, and the composed secret store for the in-process
signer. A composition selects its signer by `slot:artefactSigner` (§P2.3), and a local loopback run signs with the
in-process signer whichever signer the composition selects, so a demand the slot or the fact tier selected would state
a key store that run does not need.

The relational store's connection string comes from the composition root, and no setting carries it. How the host
signs in to it is a setting, `TOOLUP_FACT_STORE_SIGN_IN` (§P9.2), so it is the demand's `carriedBy` (8.21). The
credential a `renewed-credential` sign-in uses is no setting either: the composition root obtains it and the host
renews it.
Whether the host may change the store's schema is a setting too, `TOOLUP_FACT_STORE_SCHEMA` (§P9.2), so it is the
demand's `carriedBy` beside the sign-in (8.22): under `verify-only` the store's tables are the deployment's to provision.

A `Postgres` `KnowledgeStoreBackend` (`knob:KnowledgeStoreBackend=Postgres`, 8.25) demands a PostgreSQL `relationalStore`
with the `pgvector` extension (`>= 0.7.0` for the default `halfvec` storage, `>= 0.8.0` for HNSW iterative scan). Its
connection string comes from the composition root or secret store (and may share the same `NpgsqlDataSource` as
`ToolUp.FactStores.Postgres`), never from a CLI flag or plain setting. `TOOLUP_KNOWLEDGE_STORE_SCHEMA` and
`TOOLUP_KNOWLEDGE_STORE_EMBEDDING_STORAGE` (§P9.2) are the demand's `carriedBy`. **Redis-free multi-replica rule:** when
`KnowledgeStoreBackend=Postgres` is composed via `KnowledgeStoresCompose.withPostgresKnowledgeStores` (together with
`withPostgresKnowledgeCatalog` and `withPostgresNarrativeStore`), every multi-replica (`ReplicaCount > 1`) RAG and
knowledge-base startup validator — shared vector store, shared sparse index, durable `FOR UPDATE SKIP LOCKED` ingestion
queue, and cross-replica `halfvec` embedding cache — is satisfied on PostgreSQL + `pgvector` alone, demanding no `cache`
(Redis) service for RAG or the knowledge base.

A composition whose model provider declares a self-hosted model (§P3.29) demands no inference service (8.23, §P9.1).
The server it calls is the deployment's own, and format 0.2 cannot say so: `inferenceService` names a service that runs
a model, not who runs it, so a demand of that kind would read as the outside service the composition does not call. The
deployment is told what it runs by the declaration, and, where the deployment supplies the address, by the setting the
composition names for it, which a contract declares as required (§P9.5). `TOOLUP_AI_PROVIDER` does not redirect such a
host: it names one of the providers a host offers to choose between, and this host offers one.

### §P9.4 The host's checks

What the host answers when its own entry point is started with each argument vector (environment §E7.1). Every check
but `health` and `health-json` needs the settings and nothing running: the host resolves its configuration, answers,
and exits without binding a listener. `health` and `health-json` need a running host, which they ask; they bind no
listener either. Each is one `checks` entry of the data.

| Check | Arguments | Prints | Exit codes |
|---|---|---|---|
| `print-config` | `--print-config` | `text` | 0 pass |
| `print-config-json` | `--print-config` `--json` | `json`, `whole` | 0 pass |
| `validate-config` | `--validate-config` | `text` | 0 pass, 1 fail |
| `validate-config-json` | `--validate-config` `--json` | `json`, `whole` | 0 pass, 1 fail |
| `verify-deployment` | `--verify-deployment` | `text` | 0 pass, 1 fail |
| `verification-report-json` | `--describe` `--describe-section` `verification-report` | `json`, `whole` | 0 pass, 1 fail, 2 inconclusive |
| `health` | `--health` | `text` | 0 pass, 1 fail, 3 inconclusive |
| `health-json` | `--health` `--json` | `json`, `whole` | 0 pass, 1 fail, 3 inconclusive |

- **`print-config`** reads every setting the host reads, through the same resolution the host starts with (the
  environment, then a configuration manifest, then a configuration profile, then the default), and prints each with its
  effective value and the layer that supplied it. It judges nothing and exits 0. `--diff` beside it prints only the
  settings some layer supplied. `print-config-json` prints the same as one object: `kind` is
  `effectiveConfiguration`; `manifest` (`path`, `sha256`) and `profile` (`name`, `selectedBy`) are null when none is
  loaded; each of `settings` has `name`, `category`, `secret`, `set`, `source`, for a setting that is not a secret
  only `value`, `outsideRule` and `replacedBy`. `outsideRule` is true when the value a layer supplied is outside the
  setting's rule (§P9.2), so the host refuses to start with it; `print-config` prints such a value as supplied and
  still exits 0. `replacedBy` names the default the host uses in place of a token it does not recognise, for a token
  setting it does not refuse, and is null otherwise. The text form marks each, beside the setting.
- **`validate-config`** runs every configuration validator the composition registers and prints one line per
  validator, ok, warning or error. It exits 0 when none answered an error and 1 when one did; the host would then
  refuse to start. A setting outside its rule (§P9.2) is one error, its validator named `setting-rule:` and the
  setting, its message naming the setting and its rule; a secret's value is never shown. `validate-config-json` prints one object: `kind` is `configValidation`; `outcome` is `pass` or
  `fail`; `counts` holds `ok`, `warning` and `error`; each of `validators` has `name`, `status`, `message` and
  `elapsedMs`; `profile` names the configuration profile in force, or is null.
- **`verify-deployment`** builds the host without binding a listener, reads every verification section the
  composition composes, and prints the deployment verification report: each section's verdict, its findings, what the
  report does not prove, and the outcome. It exits 1 when a composed section failed or did not answer, or the host
  could not be built, and 0 otherwise. `verification-report-json` prints the same report as one JSON document, with the
  same exit codes, and 2 when its arguments name no document the host describes.
- **`health`** asks the running host whether it is ready: its readiness endpoint, `/ready`, at the address the host's
  own settings bind (the first address of its listen plan, an address that binds every interface asked on loopback).
  It exits 0 when the host answers with a success status (every probe healthy, or the worst degraded), 1 when it
  answers with any other status (a probe unhealthy), and 3 when no host answers: nothing listening, no answer within
  ten seconds, or a process that binds no listener. It prints one line: the outcome, the endpoint asked, the status the
  host answered and the probes it reported not healthy, or why no host answered. `health-json` prints one object:
  `kind` is `hostHealth`; `outcome` is `healthy`, `unhealthy` or `unreachable`; `url`, `httpStatus`, `status`,
  `notHealthy` and `reason`, each null where the outcome has none. Neither prints a setting's value or a probe's
  message.

**Where a JSON document starts.** A JSON check's document is the whole of its standard output, at every log level: when
the entry point is started for one (`--json` beside `--print-config`, `--validate-config` or `--health`, or
`--describe` without `--describe-out`), what it logs as it starts goes to its error stream. The data states `whole`
(environment §E7.1). The text forms print what the host logs on the standard output as before.

**`print-config` prints no secret's value.** Its text form prints a secret that is set as `<redacted>`, and its JSON
form gives a secret no `value` member at all, set or not. The JSON form of `validate-config` prints each validator's
message exactly as the text form does, and adds no value of its own.

A start that is not a check refuses a setting outside its rule (§P9.2), an unrecognised configuration profile, a
configuration manifest it cannot load, or a refused combination (§P9.2's issuer, a validator that answered an error),
before it binds a listener: the process names on its error stream each setting it refused, never a secret's value, and
ends with the one code the data states as its start refusal (environment §E7.4): `78`, the configuration-error code,
on every operating system. No check exits with it. A reader therefore reports such an exit `fail`, with the refusal's
prose, on Linux and on Windows alike.

### §P9.5 Settings a composition names

Five members of this profile name a setting rather than carry a value: `keyEnv` (§P3.5), `userIdSetting` (§P3.13),
`signingKeySetting` (§P3.20), `operationalRecipientsSetting` (§P3.14) and `addressSetting` (§P3.29, 8.23). The setting's name is the composition's, so the
data cannot give it; it declares each as a setting a composition names (environment §E10.5), under an id of its own,
with `namedBy` naming the member as `<kind>.<member>`: a node of that kind in the composition carrying that member, whose
value is the setting's name. A contract resolved for a composition declares the setting once for each distinct name
those members give, and not at all when they give none, supplied by the `operator`, and, where the table says so, as a
secret whose slot is the given name. All but `operationalRecipientsSetting`'s are `required` (the data states no
`required`, which the format reads as true); `operationalRecipientsSetting`'s is not, since its absence is a start-up
finding rather than a refused start, and its `whenUnset` says so. A `subscriptionPrincipal` gives a name only where something names the principal
(§P3.13). This is the entry the sections above mean by the deployment's environment contract. The host reads it once,
at start, and a start with a required one unset is refused as each section says.

| Member | Id in the data | Secret | Required |
|---|---|---|---|
| `aiFunding.keyEnv` | `KEY_ENV_SETTING` | yes, slot `KEY_ENV_SETTING` | yes |
| `subscriptionPrincipal.userIdSetting` | `USER_ID_SETTING` | no | yes |
| `storedPage.signingKeySetting` | `SIGNING_KEY_SETTING` | yes, slot `SIGNING_KEY_SETTING` | yes |
| `standingSubscription.operationalRecipientsSetting` | `OPERATIONAL_RECIPIENTS_SETTING` | no | no |
| `selfHostedModel.addressSetting` | `MODEL_ADDRESS_SETTING` | no | yes |

No condition names one of these settings, since a condition needs one value and a composition may give several names
(environment §E3.3).

### §P9.6 Postures

The format's postures (environment §E4.5) are `local`, `demo` and `production`. **The host reads no posture**: it
does not know which one it is in, and the data states nothing by posture. Format 0.2 lets a setting state the value
that serves a posture (a variant's `value`), and a reader holds a set value to it as to a rule; but `TOOLUP_PROFILE` has
no one such value in any posture. Two shipped profiles below serve `production`, and a consumer may register a profile
of its own for any posture (forge's own samples import one for a local run), so stating `dev-single-instance` for
`local` would refuse a local deployment the host serves. It tells one thing apart, a **local loopback
run** from any other, and only where a check needs it: a host is not one when it runs in a container
(`DOTNET_RUNNING_IN_CONTAINER=true`) or a Kubernetes pod (`KUBERNETES_SERVICE_HOST` set), declares more than one replica,
binds its listener off loopback (`SERVER_BIND_ADDRESS`), or has a public base URL. The signing key of §P9.2 is judged
on that line, by the `validate-config` check its rule names, so a `local` deployment may leave it unset and a `demo` or
`production` one supplies it wherever its fact tier signs. A hosted deployment that shows none of those signals (one
instance behind a proxy on its own machine, say) is not told apart from a local run, so the check cannot refuse it; it
states its public base URL, as it does for the links it sends, or sets the key. `TOOLUP_ACCEPT_UNSEALED_START` is
judged by the same check on a stricter line (8.17): the signals above, and every address the listener binds, however
it was decided (`SERVER_BIND_ADDRESS`, the `urls` host setting such as `ASPNETCORE_URLS` or `DOTNET_URLS`, or a
`Kestrel:Endpoints` entry); any address off loopback, or a listener that names none, makes the run not a local
loopback run. A process with no listener is judged on the signals alone. True in a local loopback run, the setting lets
a host whose composition declares a signed start start with no sealed deploy record, its verdict still `unsealed`;
true in any other run, it refuses the start (§P3.28). The same gap is open for it: a hosted deployment that shows none
of those signals and listens on loopback only (behind a proxy on its own machine), given the setting, starts unsealed,
and stating its public base URL closes it. What it distinguishes are the three
configuration profiles it ships, each a named bundle of settings a deployment imports with `TOOLUP_PROFILE`, resolved
below the environment and the configuration manifest so that an explicit setting still wins. A deployment takes the
posture it serves by importing one, or none:

| Configuration profile | Serves | Requires | What it relaxes |
|---|---|---|---|
| `dev-single-instance` | `local` | none | One instance, so the notification channel and the lock are in-process and nothing outside the process is needed for them; the `/dev/*` inspection endpoints are open and logs are verbose. |
| `production-multi-instance` | `production` | `TOOLUP_REDIS_CONNECTION` | Nothing: it requires the shared channel, lock and rate-limit store, enforces HTTPS and sets strict hardening. |
| `serverless` | `production` | `TOOLUP_BLOB_STORAGE` | The background job scheduler, which it disables, since nothing in the process outlives an invocation; it persists the event and result stores instead. |

A `demo` deployment imports no profile of its own: it is a `local` or a `production` one, as its instance count
decides. Two kinds of setting relax a check in any posture. With no `TOOLUP_AUTH_MODE` the host trusts a
caller-supplied identity, which is the `local` posture's arrangement, and the refusals that guard an authenticated
deployment do not apply. Each `TOOLUP_ACCEPT_*` setting but one is an explicit acknowledgement that lowers one
start-up refusal to a warning, which `validate-config` then reports as `warning`. The exception is
`TOOLUP_ACCEPT_UNSEALED_START` (8.17): it lowers no refusal to a warning. In a local loopback run it lets a host with a
signed start serve with the verdict `unsealed`, and anywhere else it is itself refused (§P3.28).

### §P9.7 States that are not faults

Conditions the host reports that pass every check and still leave something not working, with the report member that
shows each:

| State | Shown by |
|---|---|
| A verification section whose substrate the composition does not compose | `verify-deployment`: the section's verdict `not-composed`, with what would have to be composed; outcome `nothing-composed` when no section is composed |
| A composed section read with nothing to affirm (an empty ledger, a log with no rows) | `verify-deployment`: the section's verdict `observed`; outcome `partially-verified` |
| A validator that judged a value weak but not wrong (an acknowledged refusal, a secret store that does not encrypt at rest, an unbound token audience) | `validate-config`: the validator's `warning` line; `validate-config-json`: its `status` `warning` and `counts.warning` |
| A setting left on its default, where the deployment may have meant to set it | `print-config-json`: the setting's `set` false and `source` `default`; `print-config --diff` omits it |
| A token setting holding a value the host does not recognise, which it replaced by its default | `print-config-json`: the setting's `replacedBy`, the default the host uses; `print-config`: the note beside the setting; and the warning the host logs at start |


---

## Appendix P-A — Why the profile was a role, and why it names forge now *(non-normative)*

Every token registered above is a byte some composition already carries, so the vocabulary is inherited rather than
designed. Until 6.8 the document described "the vocabulary of an evaluator that does a particular job" rather than a
named product, because it lived beside the core, and a specification that names its first implementation makes that
implementation the definition.

Core §8.5 resolves that differently: a vocabulary profile is published by the owner of the evaluator whose surface it
registers, beside that implementation and versioned with it, while the core stays neutral. Published here, the profile
can name its evaluator without making the core that evaluator's — the core still names no implementation, and still
registers this profile by identifier. A second evaluator of the same shape still implements this profile rather than
negotiating with it, and one of a different shape still registers its own.

---

## Licence

Apache-2.0 — see this repository's [`LICENSE`](../LICENSE) and [`NOTICE.md`](../NOTICE.md). Copyright 2024–2026 ToolUp Analytics Ltd.
