# The fact store

*Phase 520 (`ToolUp.Facts`).* A **bitemporal, content-addressed fact
store** — the typed *memory* tier of a grounded application. A numeric
answer quotes facts verbatim; prose exists for comprehension, not recall.

> Companion package — a deployment that composes no fact store
> (`ServerConfig.Stores.FactStore = FeatureMode.Disabled`, the default) is byte-for-byte
> unchanged (GP 13).

## Which half lives where

The **kernel is the published [`Fuaran.Facts`](https://www.nuget.org/packages/Fuaran.Facts) package**, the .NET
reference implementation of the [Fact wire specification](https://github.com/Fuaran-Data/fuaran-fact-specification),
pinned once in `Directory.Packages.props` (`FuaranFactsVersion`). It owns the fact types (`Fact`, `FactValue`,
`MethodRef`, `Disclosure`, `SubjectRef`, `MetricRef`, `TemporalExtent`, `Evidence`, `Confidence`, with quantities as
`DecimalText` and times as `Instant`), the identity frame and lineage key (`Fact.compute`, `Fact.lineageKey`,
`Fact.lineageDigest`), the laws (`History`, `Freshness`), the metric and subject definitions
(`MetricDefinition`, `SubjectDefinition`, `Definition.checkMetric`), the codec (`FactWire`, and `LegacyFact` for the
legacy saved shape) and the rendering standard (`FactRendering.renderFor`, rule `FactRendering.Rule`). Forge uses
them directly. `ToolUp.Platform.Core` references the package for the metric registry's definitions.

**Forge keeps the store and the gates**: the stores (`BlobFactStore`, the Postgres store), the write plan, the
disclosure gate and its taint walk, the metric registry and its compose-time checks, the fact tools, the grounding
certificate, and four small pieces of its own vocabulary in `ToolUp.Facts`: `Disclosure.toString` / `tryParse` /
`floor`, `DeclaredMethod`, `FactLineage` (a lineage key or digest from its parts) and `FactStoreCodec.read`. A store
writes the specification's encoding (`FactWire.writeFact`); `FactStoreCodec.read` reads that and the legacy saved
shape, verifying every id, so a fact stored before forge adopted the package is read as it stands and never
rewritten. Ids and lineage digests are byte for byte the ones forge minted: the `Fact kernel` list of the Platform
pack holds facts as forge stored them, and the `Fact wire specification` list certifies the store and identity
against the specification's corpus. The move: [`docs/migrations/1229-fact-kernel-rebase.md`](../migrations/1229-fact-kernel-rebase.md).

## What a fact is

A **fact** is a verified assertion about a `(subject, metric, period)`:

| Field | Meaning |
|---|---|
| `FactId` | Content-addressed identity — the kernel's `Fact.compute`, the identity frame over `(subject, metric, period, method, inputHashes)`, byte for byte `CanonicalFrame.digest` of the same fields ([Content ids](#content-ids-one-frame-phase-1089)). |
| `Subject` | A node in a registered subject hierarchy (`{ Hierarchy; Path }`). |
| `Metric` | A registered metric id (`MetricRef`). |
| `Value` | `Scalar` / `Interval` (decimal text) / `Series` (a content address or a host key such as a data-object version) / `Distribution` / `Categorical` / `Absent`. |
| `Period` | **Valid time** — the extent the value describes. |
| `AsOf` | **Transaction time** — when the assertion entered the store. |
| `Method` | `Computed(op, ver, paramHash)` / `HumanAsserted(principal)` / `Imported(certRef)`. |
| `Evidence` | Provenance refs — result/fit-artifact id, input hashes, trigger. |
| `Confidence` | Optional attribution (cites the method's diagnostics). |
| `Supersedes` | The `FactId` this one superseded — **derived**, never supplied. |
| `Disclosure` | `Surfaceable` / `Internal` / `Restricted policy` — classified at birth. |

## The laws (all decidable)

- **L1 — append-only.** No fact is ever mutated or deleted; a correction
  is a new fact that supersedes its predecessor.
- **L2 — identity determinism.** `FactId` is a hash of the identity
  tuple, so asserting an identical tuple is idempotent — the store
  converges under replay and duplication.
- **L3 — supersession shape.** Supersession edges link only *within* a
  lineage `(subject, metric, period, method id)`, and a superseder's
  `AsOf` strictly exceeds its predecessor's — the chain is acyclic by
  construction.
- **L4 — AsOf visibility.** `visible t = { f | f.AsOf ≤ t ∧ ¬∃g.
  g.Supersedes = f.Id ∧ g.AsOf ≤ t }` — the one rule every reconstruction
  and cache key derives from. `Query` with `AsOf = Some t` reconstructs
  "what we knew at `t`".

Two consequences the model gives for free:

- **Forecasts are derived.** `Fact.isForecast f` is `f.Period.To >
  f.AsOf` — a fact whose valid time runs past its transaction time. No
  flag; the timestamps carry it.
- **Competing facts are never merged (D19).** Two *methods* computing one
  `(subject, metric, period)` produce two current, method-attributed
  facts — not a supersession. `FactQuery.Method` selects one lineage.

## Content ids: one frame (Phase 1089)

Every content id the fact plane mints is `CanonicalFrame.digest` of a documented field list —
lowercase-hex SHA-256 over the UTF-8 bytes of the fields, each written `<length>:<field>` with the
length in UTF-16 code units (`ToolUp.Platform.CanonicalFrame`, in `ToolUp.Platform.Core`). The frame
is the one the deployment evidence chain and the grounding-envelope seal already used
(`ProvenanceFraming.frame`); a length prefix, unlike a delimiter, cannot be smuggled through a field
value, so two different field lists never frame to the same bytes. `Sha256.hex` / `Sha256.hexOfUtf8`
is the one SHA-256 helper beside it. The first field names the recipe, so a fact id can never equal a
different kind of id over the same values.

| Id | Field list |
|---|---|
| `FactId` (`Fact.compute`) | `"fact"`, subject (`hierarchy/a>b`), metric, period (`from..to`, both UTC round-trip), method identity, then each input hash, ordinal-sorted |
| `BatchAssertReceipt.Digest` | `"batch-assert-receipt"`, then each disposition's outcome and fact id, in submission order |
| `FactTableSnapshot.digest` (a watermark's content digest) | `"fact-table-snapshot"`, table id, then per row: the subject path's length and members, from, to, the cell count, each cell's metric and value hash |
| A grounding certificate's node hash | `"certificate-node"`, node id, kind, disclosure, method, certificate ref, `withheld` / `disclosed` |
| A narrative trigger's change key | the first 16 hex of `"narrative-trigger-change"` + the invalidated keys, sorted |

The subject, period and method renderings are the ones the lineage key uses, and the lineage key,
`Fact.valueHash` and `InputHash.isContentHash` are unchanged in meaning. So is every id a signature
covers: a team publication's manifest and a promoted artifact's signing input keep their bytes,
because signatures over them are at rest (and the second is fixed by the federation specification).
The model envelope ids (the fit composite key, the evaluation, fold, comparison and registration ids,
the promotion decision id) are routed through `Sha256.hexOfUtf8` with their recipes unchanged and
pinned byte for byte in `FederatedModelExecutionTests`: they move with the sidecar store that holds
them, so they move once.

**Ids written before 0.38.0 are migrated, not dual-read.** `BlobFactStore.MigrateIds(scope, dryRun)`
and `FactStoreMigration.migrateIds target scope dryRun` re-key a scope's persisted facts —
`FactId`, `Supersedes`, the blob store's point-read index leaves, the Postgres row and its payload —
through one shared plan (`FactIdMigration.plan`); a second run changes nothing. The upgrade step, its
verification and its rollback are in
[`docs/migrations/1089-redesign-h-sha256-hex-and-canonicalframe.md`](../migrations/1089-redesign-h-sha256-hex-and-canonicalframe.md).

## Assert / query

```fsharp skip=fragment
open ToolUp.Facts

let store = BlobFactStore.create blobStorage eventStore   // IFactStore

// The scope is the one the platform resolved: on a request,
// ScopeResolution.forRequest ctx; in a job, JobContext.Scope.
let scope = ScopeResolution.forRequest ctx

// Assert is idempotent under the content address; a changed input
// supersedes the current lineage head with a derived edge.
let! fact = store.Assert(scope, { Subject = subject; Metric = MetricRef "revenue"; ... })

// Reconstruct the fact base as of a past transaction time (L4). Every
// member answers Result<_, FactStoreError>: a storage fault is an Error,
// never a shorter answer.
let! asOfMay3 =
    store.Query(scope, FactQuery.forSubjectMetric subject metric |> FactQuery.asOf may3)

// Walk a lineage:
let! chain = store.QuerySupersessionChain(scope, factId)
```

Every `Assert` (and each derived supersession) emits a durable audit
event to `IEventStore` under the reserved `_facts` source module
(`FactAsserted` / `FactSuperseded`, GP 6 — the same `ILineageStore`
pattern, queryable via `IEventStore.ReadBySource scope "_facts"`); an
idempotent re-assertion changes no state and emits nothing.

### What a write is: one plan, executed by every store (Phase 1091)

What asserting drafts *means* is one pure function in `ToolUp.Facts.Core`, not a property each store
re-implements. `FactWrite.prepare` pre-flights a request (a batch with a malformed draft is refused whole,
naming each offender by position; a scalar `Assert` is never refused there, GP 11) and addresses each draft.
`FactWrite.plan` then takes what the store read — which addresses are already stored, and the stored facts of
the lineages the request writes into — and the store's clock, read once, and returns a `WritePlan`:

| Field | What it is |
|---|---|
| `Facts` | the facts to store, in submission order, each with its id, `AsOf` and `Supersedes` derived |
| `Supersessions` | every edge the write adds, as (superseding id, superseded id) |
| `IndexDeltas` | one head move per lineage a new fact landed in: the head it retires, the head it leaves |
| `Audit` | the audit rows: per fact for `Assert`, one summarised row carrying the receipt for `AssertBatch` |
| `Unchanged` | the addresses already stored, by an earlier write or an earlier draft of the same request |
| `Receipt` | the batch receipt over the full ordered disposition, with its digest |

A store is an executor. `BlobFactStore` reads its census and the touched lineages' heads (through the
point-read index when it is complete), plans, uploads the facts and their index leaves, writes `plan.Audit`
through `FactAudit.write`, and folds the facts into the metric surface. `PostgresFactStore` does the same
inside its transaction and its lost-race retry, clearing the heads `IndexDeltas` retires and marking the heads
it leaves. A delegated store's minted rows are its inner store's plan, and a quote of a past run is the plan's
own draft-to-fact step (`FactWrite.recordedAt`). So a fact asserted through any store supersedes, competes and
audits identically by construction; the contract pack's write-plan law holds each store to it, and
`FactWriteTests` states the plan's own laws (deterministic in its inputs; a batch settles exactly as the same
drafts asserted one at a time; an unchanged draft is never a new fact).

```fsharp skip=fragment
match FactWrite.prepare WriteShape.BatchAssert drafts with
| Error refused -> Error refused   // MalformedDrafts; FactStoreError.describe renders it
| Ok request ->
    let plan = FactWrite.plan now isStored lineageFacts request
    // persist plan.Facts, apply plan.IndexDeltas, write plan.Audit, return plan.Receipt
```

The competition indicator and canonical selection of a read are likewise one definition
(`FactCompetition.competingMethods`, `FactCompetition.selectCanonical`), read by both stores.

A blob store's surface maintenance after a write never fails the write (the surface is derived, and reads
reconcile against the log), but each failed step is now counted on `BlobFactStore.SurfaceFaults` and logged.

### One scope form, one error (Phase 1157)

`IFactStore` has seven members and one scope form: each takes a `ResolvedScope`, the value the platform's
scope resolution minted, and answers `Result<_, FactStoreError>`. There is no string form and no adapter to
one: a `ResolvedScope` is minted by the resolver and nowhere else, and what crosses a persistence or wire
boundary is a `ScopeKey` (security rule TI-7). Where a caller gets its scope:

| Caller | Its scope |
|---|---|
| a request (an AI tool, a handler, the browse API) | `ScopeResolution.forRequest ctx` |
| a job (a recompute, a coherence sweep, a publication) | `JobContext.Scope`, re-minted by the runner from the job's sealed carrier; a job that carries none is refused by name |
| standing work a deployment declares (a coherence sweep, its health probe, a peer egress route, a publication read) | a declared principal, resolved through the platform's `DeclaredPrincipalResolver` |

`FactStoreError` has four cases that never blur: `MalformedDrafts` (a batch refused before anything was
written, its offenders by position), `StorageFault` (the store could not read or write — on a read it is an
`Error`, never an absent fact or a shorter list), `Refused` (a population ordering the store cannot
resolve) and `IntegrityFault` (the store holds a fact it cannot trust: the id it holds it under, and the fact
reader's refusal of the stored bytes — content that does not give the id it states, or bytes that are not a
fact at all). A fact in a scope the id migration has not yet re-keyed is not one: it is a `StorageFault` naming the
migration (`FactIdMigrationRead.awaitsMigration`). `FactStoreError.describe` renders each; `FactStoreResult.orRaise` reads an answer where the caller's
own surface has no failure channel, raising `FactStoreFault` rather than reading a fault as nothing.

Both faults are `FactStoreError.isFault`; only a storage fault is `FactStoreError.isTransient`. Another attempt can
pass an unreachable store or a timeout, and reads the same refused bytes of a damaged fact, so a job retries the
first and ends once on the second, naming the fact. The blob, Postgres and delegated stores report it on every
read member that meets the fact, and on a write that reads it first; the `IFactStore` contract's integrity law
(`IFactStoreContract.integrityFaultTests`) holds them to it. Repairing or removing a damaged fact is the
deployment's decision ([migration note](../migrations/1554-a-typed-integrity-fault.md)).

Three more damages read as the same case, each found by comparing what the read already holds, so none costs a
read or grows with history ([migration note](../migrations/1557-fact-store-integrity-checks.md)): a stored fact
whose content is a whole, verifiable fact other than the one its key names (the blob's name, the row's `fact_id`,
a delegated quote's id), reported as `fact-id-mismatch` naming the key; a supersession chain whose links do not
join, which `QuerySupersessionChain` holds to the kernel's history law (`History.checkAt`) and reports naming the
first fact whose link breaks; and a modelled fact the modelled reader refuses or that sits under another record's
id, which both modelled stores now report as `IntegrityFault` rather than as `StorageFault` text. A link is checked
only where the read holds both of its facts: a point read answers heads and does not read their predecessors. The
grounded narrative job ends once on an integrity fault its run raises as `FactStoreFault`, as on one it reads
itself, and retries a storage fault.

The same holds one seam out: the disclosure gate, the clause planner, the answer planner (one plan path, no
`PlanScope.Legacy`), the fact resolver, the provenance graph, the table writer, the import door, the narrative
grounding and certificate seams and the narrative ingestor each take the resolved scope; the recompute path is
one path over it (`RecomputeJobHandler.reactToDataChange`), and a data write whose writer resolved no scope for
its shard reacts with nothing. The executors' operator members (`ExportScope`, `QueryShard`, …) stay keyed by
shard id for the composition root's operator tasks.

## Point reads vs population reads

`IFactStore` has two shapes of read, and they answer different questions.

| | Point read (`Query`) | Population read (`QueryPopulation`) |
|---|---|---|
| Asks | "what is metric M for subject S in period P?" | "which subjects rank highest/lowest on M, and what does that population look like?" |
| Subject | one instance, a branch (Phase 1123), both, or an open filter | a **set** — hierarchy + optional depth + optional path prefix, any-of branches and excluded branches |
| Returns | every matching fact, unordered, unbounded | a **bounded ranking** plus a **summary** |
| Ordering | none | declared — registry direction, or the caller's explicit choice |
| History | `IncludeSuperseded` available | deliberately absent |

Reach for the point read when the answer *is* a number. Reach for the
population read when the answer is a *comparison* — a superlative, a
top-k, a count above a threshold, or "what is even in here".

```fsharp skip=fragment
open ToolUp.Facts

// "Which SKUs are the most elastic?" — direction comes from the metric
// registry, never from the caller's intuition.
let! result =
    store.QueryPopulation(
        scopeId,
        { PopulationQuery.create (MetricRef "elasticity") "product_hierarchy" with
            Level = Some 2          // leaf SKUs only, not the brand roll-ups
            Ordering = RegistryDirection
            TopK = 20 })

match result with
| Ok population ->
    population.Ranked                 // the top 20 facts, best first
    population.Stats.SubjectCount     // how many subjects were ranked over
    population.Stats.Mean             // ... without materialising them
| Error refusal ->
    // e.g. the metric is unregistered, or declares Neutral — the store
    // declines to invent a sort order rather than guessing one (GP 9).
    ()
```

### The ceiling is the contract, not a courtesy

`PopulationQuery.TopK` is clamped into `[1, PopulationQuery.MaxTopK]` by
every implementation. **A population read returns a ranking and a summary
— never the population.** That bound is deliberate on three counts:

- The caller that wants "all 300,000" wants a *different thing* — an
  export, a batch job, a report — and should say so through a surface
  built for it. Letting a read grow without bound turns every consumer
  (a tool result, an answer prompt, an HTTP response) into an accidental
  bulk channel.
- The summary is what makes the bound tolerable. `PopulationStats`
  answers "what does this population look like?" — cardinality, period
  coverage, extremes, mean, freshness distribution — so the questions a
  full listing would have been used for are answered without one.
- A bound that lives in the *contract* cannot be forgotten at a call
  site. `PopulationResult.EffectiveTopK` and `Truncated` report what was
  applied, so a caller is told about the ceiling rather than left to
  infer it from a suspiciously round result count.

### What ranks, and what is only counted

Only a `Scalar` value carries a single magnitude, so only `Scalar`
members are ranked. `Categorical`, `Absent`, `Series`, `Distribution` and
`Interval` members are part of the population and appear in
`PopulationStats.NonComparableCount` — counted, never ordered. An
`Interval` is the interesting case: it asserts *bounds*, and ranking it by
its low bound, its high bound, or its midpoint would each encode an
optimism the assertion never contained (GP 9 — ordering is declared, never
guessed).

Ordering itself is registry-resolved. `RegistryDirection` reads the
metric's `Grounding.DirectionOfBetter`, so "most elastic" on a
negatively-signed metric is a registry fact rather than a model judgment.
Two situations refuse rather than guess, with separate messages because
they have separate remedies: the metric is **unregistered** (register it,
or rank explicitly), or it declares **`Neutral`** (there is no better
direction — say `Ascending` or `Descending`). An explicit ordering always
works, registry or not.

The read resolves over the **current heads visible at `AsOf`** (law L4), so
a superseded value never ranks and an `AsOf` dated before a supersession
ranks the head that was current then. Competing methods (D19) default to
the metric's canonical method and surface every competitor on request
(`PopulationMethodSelection`) — a population that admitted every method by
default would rank one subject once per method.

The default `BlobFactStore` implements this by enumerating the scope's
heads: correct at any size, efficient at small. An indexed current-heads
read model behind the same contract is the scale path; the decidable parts
of the pipeline (the subject predicate, the threshold, the ordering
resolution, the ranking and the statistics fold) live in
`PopulationQueryTypes` and are shared, so an indexed implementation is
equivalent by construction rather than by a second reading of this page.

### Narrowing the set: any of several branches, and branches left out

"The top four countries outside the UK" and "these three sites" are
populations too, and they are asked as populations rather than by ranking a
wider one and filtering it by eye. Filtering afterwards gets three things
wrong: a member's rank is its place in the wider population, the statistics
describe members the question excluded, and a ceiling-capped ranking can
omit members the narrower question would have reached.

`PopulationQuery` therefore carries two path filters beside `PathPrefix`:

- `PathAnyOf` admits a subject whose path starts with **any** listed prefix.
  It AND-combines with `PathPrefix`. `Some []` lists no prefix and admits no
  subject: an empty disjunction is never read as "everyone".
- `PathExclude` drops a subject whose path starts with any listed prefix,
  applied after the inclusion clauses. An empty prefix in the list excludes
  every subject.

```fsharp skip=fragment
// "The top four countries outside the UK."
let! outsideUk =
    store.QueryPopulation(
        scope,
        { PopulationQuery.create (MetricRef "revenue") "geography" with
            Level = Some 1
            PathExclude = Some [ [ "uk" ] ]
            Ordering = Descending
            TopK = 4 })
```

Both are part of the subject predicate, `PopulationQuery.matchesSubject`, so
they apply exactly where `PathPrefix` does: in the store, before the ranking,
the `TopK` ceiling and `PopulationStats`. Every backend applies them:

- **`BlobFactStore`** through the shared predicate, on both the enumerating
  and the surface path.
- **`PostgresFactStore`** as `WHERE` predicates over the indexed path (an `OR`
  of prefix slices, and its negation). The path is carried by the covering
  population index, so the read stays index-only; the live arm's `EXPLAIN`
  case pins that.
- **`DelegatedFactStore`** translates them into its table's declared query,
  which reads one prefix. `PopulationQuery.asOnePrefix` restates the three
  path clauses as one prefix exactly where they can be: an any-of whose
  branches lie under one of them, an exclusion covering the whole branch (no
  subject), or an exclusion outside it (nothing removed). Anything else (two
  disjoint branches, or a hole cut inside one) is **refused, naming the
  filter**, rather than answered over a wider population.

A path that names no subject is not an error: the answer is an empty
population, with empty statistics. `query_metric_population` exposes the two
as `path_any_of` and `path_exclude` (arrays of `>`-separated paths), refuses a
malformed value by name, and echoes the filters it applied under `filters`.
Migration: [`docs/migrations/1142-population-path-filters.md`](../migrations/1142-population-path-filters.md).

### Companion metrics on a ranking: `with_metrics`

A population is one metric across many subjects, but the question is often
wider: "the top countries by revenue, with their shoppers". Without help that
is a ranking call and then a `query_facts` call per ranked subject, each a
provider round trip. `query_metric_population` takes `with_metrics`, a list of
up to `PopulationQueryTool.MaxCompanionMetrics` (5) registered metric ids, and
answers the table in one call:

```json
{ "metric": "revenue", "subject_hierarchy": "geography", "level": 1,
  "top_k": 10, "with_metrics": ["shoppers"] }
```

- **The ranking is unchanged.** One metric, ordered and filtered by the store,
  with its statistics over that metric alone. Every field of the answer and of
  each ranked entry is byte-identical with or without companions; the answer
  only gains `withMetrics` (the ids read) and each entry `companions`.
- **Companions are point reads after the gate.** For each ranked member that
  crossed the disclosure door, the tool reads each companion for the member's
  subject and its ranked fact's period exactly (a fact over an overlapping but
  different period is not that period's companion), at the request's `as_of`,
  under the metric's canonical method where one is declared. The fact store
  offers no read of many named subjects, and a branch-wide read would cost the
  population the ranking exists to avoid, so it is one point read per member
  and companion; on the indexed blob store each is one download. That is why a
  call naming companions may ask for at most `PopulationQueryTool.MaxCompanionTopK`
  (100) members.
- **Each cell is a fact, a marker or an absence.** A cell carries the metric,
  `absent`, `facts` (each with its `factId`, `metric`, `method` and canonical
  `rendering`, so the answer verifier's tool-result scope sees every quoted
  figure) and `withheld`.
- **Disclosure.** Every companion fact passes the gate at `FactToolResult` on
  its own. A withheld companion is the point read's typed marker (`factId`,
  `policyRef`, the canonical refusal `status`), never its value. A member
  withheld from the ranking gets no companion read at all: its existence is
  disclosed once, in the policy-grouped count.
- **Refusals.** An unregistered companion is refused by name before anything is
  read (with no metric registry composed, none is registered), as are a
  non-array or empty list, more than five ids, a repeated id, the ranked
  metric itself, and a `top_k` above 100 with companions. A companion with no
  fact for that subject and period is `absent: true`, never a zero.

### How the blob store serves a point read (Phase 890)

Below a threshold, `BlobFactStore` answers a point read the way it always
has: list the scope's `_facts/` prefix, download every fact, filter. At or
above it (`FactIndexOptions.defaults`: 512 facts), a point read, the
lineage-head lookup inside `Assert` / `AssertBatch`, and
`QuerySupersessionChain` read the facts they concern and no others. Measured
over a 10,000-fact scope, counting downloads rather than timing them:

| Operation | Before | After (warm) |
|---|---|---|
| Point read — one subject, metric and period | 10,000 | 1 |
| `QuerySupersessionChain` of a one-fact lineage | 10,001 | 2 |
| `Assert` superseding one fact | 10,001 | 2 (the head it confirms, and the metric surface's own probe) |
| `Assert` of a new lineage | — | 1 (the surface probe; no fact is read) |

The same counts hold at 1,000 facts: an indexed read's cost follows the
facts it returns, not the scope it searches.

**The index.** One empty leaf per fact, in the Phase 9f blob-index layout,
under `_factindex/{subject-metric}/{lineage}/{asOf}_{factId}.ref` — so one
leaf set is both the by-subject-and-metric index (the first segment) and
the by-lineage index (the first two). It holds no fact data: the fact blobs
are the truth, and deleting every leaf loses nothing.

**When it answers.** Every consulting read lists the census (`_facts/`) and
the leaves, and the index answers only when every fact in the census has a
leaf. Anything else — a failed leaf write, a fact written behind the store's
back, an index someone deleted — makes that one read enumerate, which is
always right, and write the missing leaves from the facts it just read. A
failed index write therefore costs one slower read and never a different
answer; the listings are two calls that fetch names, never blobs.

**A batch that crosses the threshold indexes the scope (Phase 1122).** The
size test is taken on the scope as it will stand once the batch's writes
land, so an `AssertBatch` that takes a scope from below the threshold to at
or above it writes a leaf for every fact it stores, and for every fact
already there (which that batch has read anyway, to find its lineage
heads). Before 1122 the test was taken on the census the batch started
with: a first upload of thousands of facts into an empty scope — the shape
a table's first run takes — wrote no leaf, and the first point read after
it enumerated the scope. A consumer deployment measured that as 1,755 blob
downloads for a handful of fact-detail opens at 1,742 facts; the pinned
case reads 2,002 downloads for one point read and its chain after a
2,000-fact batch, and 3 after the fix.

**What still enumerates** is set out per read in
[What each read costs on the blob store](#what-each-read-costs-on-the-blob-store-phase-1122).

**Operating it.** `RebuildIndex(scope)` on the `BlobFactStore` rewrites every
leaf, and `IndexConsistencyCheck(scope, sampleSize)` reports the Phase 9f
`IndexConsistencyEntry` (a fact with no leaf, a leaf whose fact is gone) —
the same two members the event and job stores expose. Neither is needed for
correctness. Choose the policy with `BlobFactStore.createWithIndex`:
`FactIndexOptions.disabled` for the pre-890 behaviour exactly, `always` to
index at every size. Every parallel blob read or write in the store runs at
most 16 at a time.

### How the blob store serves a population read (Phases 702, 891)

At or above `FactSurfaceOptions.MinimumHeads` (512 by default) a population
read answers from the **metric surface**: one derived snapshot blob per
(scope, metric) under `_factsurface/`, holding one row per current head and
nothing else. The fact log stays the truth — the surface is a derived cache, slow to
rebuild, never wrong, safe to delete — and only the top-k the ranking
returns are read as facts.

**Never wrong.** Every surface read lists the scope's `_facts/` prefix (the
census the enumeration takes anyway) and compares it with the census the
snapshot has folded in. Equal: answer. Behind: fold the missing facts in,
or rebuild from the log. So a failed maintenance write, a second replica's
write, a restore or an erasure costs a slower read and never a different
answer.

**What a snapshot records of the census (Phase 891).** A count, a digest
(the sum of each fact id's 64-bit key — the first eight bytes of its
SHA-256), and a fixed-width invertible Bloom lookup table over the same
keys, which decodes a small difference back into the ids to fold. Its width
is set by `FactSurfaceOptions.MaxIncrementalFold` — never by history — and a
difference too large to decode is a rebuild, as a difference larger than
`MaxIncrementalFold` always was. It rests on one assumption: two different
sets of fact ids never share a count and a digest (a 2^-64 accident, and a
decoded difference is re-checked against the log before it is trusted).
Because a deletion moves the digest even when an addition restores the
count, an out-of-band erasure is now detected and rebuilt without help;
`FactSurface.drop` remains the operator's flush.

**Linear folds.** A batch — `AssertBatch`'s maintenance, or the read-time
reconcile — retires superseded rows by key and walks the snapshot once,
however many heads it supersedes.

**The parse cache.** Each surface-enabled store keeps parsed snapshots in
process, keyed by scope, metric and the census value above, and serves one
only to a read whose census — taken from the log on that read — is equal.
A hit also checks that the snapshot blob still exists (a probe, not a
download), so `FactSurface.drop` flushes every replica's cache too. It is
bounded at 16 (scope, metric) entries and 64 MiB of estimated encoded
snapshot, evicts oldest first, and does not exist under
`FactSurfaceOptions.disabled`. A second replica, a restart or a cold cache
reads the blob exactly as before; the seam stays stateless (GP 12 rule 4).

Measured at 100,000 heads of one metric seeded into the log (in-memory
backend, on a loaded machine; before is the Phase 702 format):

| | Before (Phase 702) | After (Phase 891) |
|---|---|---|
| Census entries | 100,000 | 100,000 |
| Snapshot bytes | 13,288,933 | 13,420,039 (the fixed census table) |
| … after a second metric of 100,000 facts | 14,288,938 | 13,420,039 |
| Superseding batch folded over 100,000 rows | 8.2 ms **per fact** (4,000 facts: 33.5 s) | 100,000 facts in one fold, 200,000 row visits |
| Superseding fold, three runs | — | 177 / 293 / 386 ms |
| Census digest per surface read | — | 17–23 ms |
| Repeat population read, same log | download + parse every time | no snapshot download; 381–415 ms against 455–599 ms for the same read with a cold cache |

The id list the before-column carried was ten bytes an id in that test; a
real content-addressed id is about 68, so in a deployment the growth is
roughly seven times larger. The repeat-read saving is small here because the
backend is in memory: what the cache removes is one download and one parse
of a 13 MB blob, and against object storage the download is the larger half.
What remains of a cached read is the census listing, the digest, and the
decidable pipeline over the rows.

A snapshot written before Phase 891 (format version 1) reads as no surface
and is rebuilt on the first population read after the upgrade.

### How the blob store serves a series read (Phase 1122)

The fact browse's chart read (Phase 1113's `QuerySeries`) asks the store
for the current heads of one metric under one method over a period range,
naming no subject: `IFactStore.Query` with `Metric`, `Method` and
`PeriodOverlaps` set. The point-read index cannot serve that — its leaves
are keyed by (subject, metric) and there is no prefix that walks one metric
across subjects — so until Phase 1122 the query enumerated, and every chart
downloaded every fact in the scope. A consumer deployment on a one-core
host measured 5,011 blob downloads (745 s of blob time) for about three
chart loads at 1,742 facts, with requests of 15–31 s.

**It now rides the metric surface.** A current-heads query naming a metric
and no subject reads the metric's snapshot (from the parse cache when the
census matches), keeps the rows whose period overlaps the range and, unless
the caller asked for the competition indicator, whose method matches, and
downloads those heads and no others. They then run through the same query
pipeline the enumeration uses, in census order, so the two paths agree by
construction. Since Phase 1123 the browse's subject prefix and level travel
to the store as the query's `SubjectBranch`, and the rows narrow by it too
(see below); the disclosure gate still judges every point, and since Phase 1125 it
judges the points the read holds rather than reading them again.

**Why the surface, and not a by-metric leaf set beside the point-read
index.** The deciding case is a slice-scoped run that supersedes one period.
A leaf set gains a leaf per new fact and keeps the superseded fact's, so a
read through it downloads every fact of the metric in the range — the heads
and the history behind them — and grows with each revision. The surface
folds the run's facts into its snapshot when the batch is asserted (one
snapshot read and one write per metric the batch touches, which the
population read already pays), drops the superseded rows, and so a read
after the run downloads exactly the heads it returns. A replica that missed
the batch folds the difference it decodes from the census, one fact read
per unseen fact, and rebuilds only past `MaxIncrementalFold`. It also means
one read model, already maintained, rather than a second index to keep.

**When it declines, and the read enumerates.** A historical `AsOf`; full
history (`IncludeSuperseded`); a scope below `MinimumHeads`; an admitted
head stamped after the read's instant (law L4 would show its predecessor,
which a heads-only snapshot does not hold); an admitted head the census or a
download cannot produce. And the first read of a metric whose snapshot does
not exist yet builds it — one enumeration per metric, once, exactly as the
first population read of that metric does — unless the batch that wrote the
metric's facts already built it (Phase 1124, below).

Measured with the counting storage fake in `FactStoreTests` (in-memory
backend; nine in ten facts originals, every ninth lineage revised once, two
metrics alternating by subject; the chart is one metric over three months):

| Scope | Points | Before: downloads | Before: time | After, warm: downloads | After: time | Second replica | After a slice-scoped revision |
|---|---|---|---|---|---|---|---|
| 2,000 facts | 225 | 2,000 | 80.9 ms | 225 (+1 listing) | 6.4 ms | 226 | 225 |
| 20,000 facts | 2,250 | 20,000 | 276.0 ms | 2,250 (+1 listing) | 102.8 ms | 2,251 | 2,250 |

The cold first read of each size was the surface build plus the read: 2,226
and 22,251 downloads. Since Phase 1124 a first upload builds the surface as
it writes, so that cold read is now paid only by a metric whose snapshot is
absent and whose batch could not build it (see below). The in-memory times understate the change against
object storage, where each download is a round trip: at the 136–148 ms per
GET the deployment above measured, and 16 downloads in flight
(`BlobFanOut.Bound`), the 20,000-fact enumeration is about 1,250 sequential
rounds — roughly three minutes — and the warm 2,250-point read about 141
rounds, some twenty seconds. A chart's cost now follows its points: a
24-point chart is two rounds for the store, whatever the scope holds (and,
until Phase 1125, two more for the gate).

**A chart of one branch reads that branch (Phase 1123).** Until 1123 the
store read the metric's heads over the range across every subject and the
browse filtered its prefix and level afterwards, because `FactQuery` could
name one subject and nothing coarser: a 100-point chart of one brand in the
browse pack's 2,400-fact table read 1,200 heads and the gate's 100.
`FactQuery.SubjectBranch` now names a branch in the shape `PopulationQuery`
names its subject set — a hierarchy, an optional path prefix, an optional
depth — decided by the same predicate (`PopulationQuery.matchesSubject`,
through `SubjectBranch.matches`), so the two reads cannot disagree on what
"under this branch" means. The surface rows carry the subject, so the series
read narrows by the branch before it downloads anything; the enumerating and
indexed paths filter by it in the shared pipeline; the Postgres store binds it
into SQL with the population read's own clauses; the delegated store forwards
it to the inner store. A level the registry cannot resolve to a depth is the
one thing the browse still cannot express, and, as before, it is not applied.

Measured with the browse pack's counting storage (in-memory backend; one
table run of SKUs under twenty brands, two months, two columns; one brand
charted over a warm surface):

| Scope | Metric heads in range | Points | Before: downloads | After: downloads |
|---|---|---|---|---|
| 2,000 facts | 1,000 | 50 | 1,050 | 100 |
| 20,000 facts | 10,000 | 500 | 10,500 | 1,000 |

The after figure is the chart's points plus the gate's look at each; since
Phase 1125 the gate no longer looks again, and the chart costs its points
(50 and 500). A chart
of the whole table is unchanged: its branch is the hierarchy, which every head
lies in.

**`Subject` and `SubjectBranch` AND-combine and are never exclusive.** Both may
be named; a subject inside the branch reads as the subject alone, and a subject
outside it matches nothing, as any two disjoint clauses do.

### A chart is one download: the browse's series read answers from the rows (Phase 1126)

After Phase 1123 a chart still downloaded **one fact blob per point**: the
store found the candidate heads on the surface and then fetched each full
`Fact`, although the snapshot it had just read already held almost everything
a point needs. Since Phase 1126 the browse's `QuerySeries` takes the points
from the rows themselves, and judges them as rows, so a chart costs the
metric's one surface snapshot (nothing at all when the parse cache holds it)
and no fact blob.

**What a row now carries.** Each `FactSeriesPoint` field was decided against
the row (the record is in the `FactSurface.fs` header): the subject, period
bounds, fact id and `AsOf` were already there, freshness derives from `AsOf`,
and the withheld verdict comes from the classification the row has carried
since 702. The row gained the period `Label` and the head's value — the value
because a point's rendering renders the whole value under the metric's display
format, and a non-scalar head (a table run's `Absent` gap, an interval, a
category) cannot be rendered from a magnitude. The codec writes the value only
for a non-scalar head, so a scalar surface grows by its labels alone. The
snapshot format moved to version 3; a version-2 snapshot decodes to nothing
and is rebuilt through the census path, never read without its labels. The
assert-time build (1124) and the read-time rebuild still go through one heads
selection, and a test holds them byte-for-byte equal in the new shape.

**The rows are the answer, not a hint.** For the chart's query — one metric,
one method, no subject, current heads — every step of the store's pipeline is
decided by what a row holds: the branch, the exact period overlap, the method,
L4 visibility (every row is a head; a head stamped after the read's instant
declines) and the listing order (census order, then the stable sort on
hierarchy and period start). So the browse's own rules run unchanged over the
rows — head-for-period, overlap membership, the later-`AsOf` tiebreak, the cap
checked before the gate — and a parity test over originals, revisions, a
slice-scoped run, `Absent` heads and an `Internal` column holds the row path's
`FactSeries` equal to the fact path's, field for field, with the same audit
rows. It declines, and the browse reads facts exactly as before, wherever the
fact path would enumerate, for a method-less query, and for an admitted row
with a `Local` instant (whose read-back from a blob depends on the reading
machine's zone). `IFactStore.Query` itself is unchanged and still returns, and
downloads, facts; the rows are the store's `IFactSeriesRowRead`, which any store
may offer (the PostgreSQL store does, below), and a store without it — or a
decorator over one — is read the fact way.

**The gate judges rows (`IHeldFactRowDisclosureGate`).** Beside 1125's held
form, a Facts-tier, in-process entry takes the rows the door read — each a
`HeldFactRow` of fact id, metric and classification — under the same vouching
rule. Its verdicts and audit rows are the id form's in every configuration,
because the gate's decision procedure reads of each fact exactly those three
things; the contract pack holds that for the base and taint configurations and
the disclosure suite for the viewer-aware one. **Under a taint configuration
the row form still decides**: the taint stage walks the scope's
disclosure-taint index, which the gate reads in every form and walks to each
fact by id, so it never needed the points' facts. A chart under taint pays one
index read and no per-point read (since Phase 1093; before it, the graph load:
the scope's whole listing). The browse takes the row form from its held gate by
capability; a held gate that does not offer it is asked in its held form, over
facts, so a decorator is never bypassed.

Measured with the browse pack's counting storage (in-memory backend; one table
run of SKUs under twenty brands, two months, two columns; one brand charted):

| Scope | Points | Before: fact downloads | Before: time | After: fact downloads | After: snapshot downloads | After: time |
|---|---|---|---|---|---|---|
| 2,000 facts, warm | 50 | 50 | 6.3 ms | 0 | 0 | 3.0 ms |
| 20,000 facts, warm | 500 | 500 | 52.7 ms | 0 | 0 | 44.0 ms |
| 2,000 facts, first read after the upload | 50 | 50 | 5.3 ms | 0 | 0 | 4.7 ms |
| 20,000 facts, first read after the upload | 500 | 500 | 73.6 ms | 0 | 0 | 35.3 ms |

The snapshot count is 0 because the writing replica's parse cache holds the
snapshot the batch built (1124); a cold replica downloads it once. The
in-memory times are the handler's own work and understate the change against
object storage: at the 136–148 ms per GET and 16 downloads in flight measured
above, the 500-point chart was about 32 rounds (some 4.5 s) and the 2,250-point
chart of the 1122 measurement about 141 (some 20 s); each is now at most one.
Under a taint configuration, over the parity corpus (7 points, 16 facts in
scope): the fact path after 1125 read 23 facts (the graph's 16 plus the 7
points), the row path reads 16 — the graph load alone.

### A chart's disclosure check costs nothing when the policies cannot taint (Phase 1134)

Every chart read is also a disclosure check, and until 1134 the gate built the
derivation graph — `Query` of the whole scope with `IncludeSuperseded`, which on
the blob store downloads every fact — whenever any `DisclosureTaintConfig` was
composed. A deployment that registers policies only for their per-surface
stance paid it on every chart: on the first consumer deployment, one `Plain`
policy with no contributor scope and no declassifier, a warm chart cost 1,748
GETs and 15 s at 1,742 facts, the scope again on every read.

**The rule.** The gate builds the graph only when the walk can change a verdict
or an audit row: some registered policy is `TaintPropagating`, OR some policy
declares a `ContributorScope`, OR a declassification routine is registered.
Otherwise the config is taint-inert (`DisclosureTaintConfig.isTaintInert`) and
the check is decided exactly as by an empty walk, with no graph. The walk can
only seed taint from a `Restricted(TaintPropagating)` input, records a crossing
only where a routine clears taint, and names contributors only for scoped
policies, so an inert config's walk ends where an empty walk starts. The id,
held and row forms share the one decision procedure, so all three skip
together, and the policies still drive the resolver, which reads no graph.

**No verdict or audit row moves.** The disclosure suite judges a corpus with
the shapes the taint, multi-party, budget and egress suites use. It runs every
surface, in the id and row forms, under three inert configs, with and without
a crossing budget. Each run happens twice: once with the skip and once under the
pre-1134 rule. The verdict maps and the audit streams are equal, and the
skipping gate's reads equal a taint-free gate's.

**Concurrent cold reads of one metric share one convergence.** A cold page
fires several series reads of one metric at once (after a deploy that moved the
snapshot shape, each finds no usable snapshot). Each used to rebuild it, a scope
read and a PUT apiece. The store now runs one convergence per (scope, metric,
listed census) in process, and concurrent readers await it. A reader shares
only a run begun from the census it listed itself. A rebuild that then sees a
newer census is the answer that reader would have got alone. No lock is held
across a read or a write.

Measured with the browse pack's counting storage (in-memory backend; the
1126 table shape, one brand of twenty charted, Debug build):

| Read | Scope | Before: fact downloads | Before: time | After: fact downloads | After: time |
|---|---|---|---|---|---|
| Warm chart, inert config | 2,000 facts | 2,000 | 79.8 ms | 0 | 3.1 ms |
| Warm chart, inert config | 20,000 facts | 20,000 | 411.7 ms | 0 | 39.5 ms |
| Cold three-chart page, inert config | 2,000 facts | 12,000, 3 PUTs | 239.8 ms | 2,000, 1 PUT | 46.2 ms |
| Cold three-chart page, inert config | 20,000 facts | 120,000, 3 PUTs | 1,920.6 ms | 20,000, 1 PUT | 501.4 ms |
| Warm chart, `TaintPropagating` config | 2,000 facts | 2,000 | 40.5 ms | 2,000 | 37.8 ms |
| Warm chart, `TaintPropagating` config | 20,000 facts | 20,000 | 466.7 ms | 20,000 | 385.3 ms |

What a chart's gate check costs, per configuration:

| Configuration | The gate's reads per chart |
|---|---|
| No taint config | none (the row form judges the rows it holds) |
| Taint-inert config (`Plain` policies only, unscoped, no declassifier) | none, since Phase 1134 |
| A `TaintPropagating` policy, a contributor scope, or a declassifier | the scope's taint index: one listing and one index download, every check (Phase 1093; before it, one download per fact in the scope) |

The propagating cost was unchanged by 1134; Phase 1093's write-maintained taint
index retired it: the warm `TaintPropagating` rows above now download one blob,
the index, at both sizes (pinned by the browse pack), in 47.5 ms at 2,000 facts
and 188.2 ms at 20,000 on the same in-memory backend. That backend makes a
download nearly free, so its times are the index's parse and the census rather
than I/O; on object storage the saving is the 2,000 or 20,000 round trips. A cold page's one rebuild
still reads the scope once, which is the convergence's own cost and not the
gate's.

### A view reads once and refines locally: the view slice (Phase 1127)

The browse was built on the rule "every change of page, metric, direction or subject
prefix is a new server read". Each of those reads pays the store, the gate and a round
trip. Fact tables change when a run lands, not while someone explores, so the browse
now works the other way round.

`IFactBrowseApi.QuerySlice` reads one table's current heads over a period range, an
optional subject branch and a metric set. It returns them as one columnar table, a
`Fuaran.Core.Column` `Table` in its canonical codec, which any columnar consumer can
bind with no adapter. The client prepares the slice once (`DataFrame.prepare`). It then
answers every drill-down page, sort, metric change, branch filter and chart as a
`Fuaran.Compute.DataFrame` pipeline over it (`FactBrowseSlice.rowPage`, `.series`).
It reads again only when it leaves the slice or the slice's **run stamp** moves.

- **One read per metric, each one the series read.** Each metric's heads come from the
  same head query `QuerySeries` uses. On the blob store with the row-form gate (Phase
  1126) that is one surface download per metric and no fact. Elsewhere the slice falls
  back to fact reads, as the series read does.
- **Judged before it is encoded.** The gate decides every cell before encoding. A
  withheld cell keeps its subject, period, fact id and ranking position, the
  existence-level data the series and drill-down reads already serve. It carries no
  value and no rendering.
- **Ranks without values.** Each metric's comparable heads are ranked over the whole
  slice in the population read's own order (value, then fact id), in both directions,
  withheld heads included. A drill-down under any prefix inside the slice is that order
  restricted to the prefix. So the client can number a withheld row's place without
  holding its value, and its page matches `QueryRows` row for row.
- **The summary is stricter.** A local page's minimum, maximum and mean are withheld
  whenever any matched head is withheld. The server withholds them only when the
  ranking up to the page's end holds one, because it can fold values the slice never
  receives. The local summary can therefore be stricter than the server's, never looser.
- **The run stamp.** `FactTableListing.RunStamp` is the current run's watermark token.
  The slice records it, read before any head, so a run that commits mid-read leaves the
  slice looking older than it is and never newer. A refreshed listing that names
  another stamp drops the slice, and so does the per-run notification.
- **Bounded.** `FactBrowseApi.MaxSliceCells` (25,000 heads across metrics) is checked
  before the gate. A table over it is refused with the cap named, and the browse falls
  back to the server's page reads for that table.
- **What stays a server read.** `GetFact` returns a fact's supersession chain and
  `GetRunMovers` returns a run's movers with the facts they replaced. Neither is in a
  slice of current heads.

The packages are the published Apache-2.0 `Fuaran.Core.Column` and
`Fuaran.Compute.DataFrame`, restored from nuget.org. The ruling that admits them is
recorded in [the open-core boundary](open-core-boundary.md).

**Measured** (in-memory blob store, twenty brands, two months, two columns). The
session is: open a table, change metric twice, sort, filter to a brand, page three
times, open one chart.

| | 2,000 facts | 20,000 facts |
|---|---|---|
| Before: server reads | 9 | 9 |
| Before: blob downloads | 250 | 325 |
| Before: per interaction | 2.0–3.0 ms | 19.8–38.5 ms |
| After: server reads | 1 (the slice) | 1 (the slice) |
| After: blob downloads | 2 (one surface per metric), then 0 | 2, then 0 |
| After: slice read + decode + prepare | 65 ms | 743 ms |
| After: encoded slice | 452 KB | 4.55 MB |
| After: per interaction (local) | 0.5–6.6 ms | 7.6–43.9 ms |

These figures are in-process, so they price neither the network nor object storage.
On a deployment each "before" interaction is a round trip plus its share of the 325
downloads, at the 136–148 ms per GET measured above. That cost is what made each
interaction take seconds, and after the slice it is paid once per table. Locally, an
interaction over the 20,000-fact table costs about what the in-memory server read does,
so the saving is the trip, not the compute. At the cap (25,000 cells, one metric) the
slice encodes to 5.9 MB. It decodes and prepares in 279 ms on .NET and 946 ms under
Fable on Node, and a page over it takes 32 ms on .NET and 238 ms under Fable.

### From a series to a chart: the presentation builders (Phase 1129)

A series read answers with numbers; something still has to draw them without inventing
one. `ToolUp.Facts.Presentation` is that step, as a library both compilers build, so a
server and a browser draw the same node from the same read.

A **presentation request** names what to draw: the kind (`trend`, `breakdown`,
`comparison` or `table`), the table, its metric(s), the subject prefix and level, the
period and the labels. It carries no number, which is the point: an author, a model
included, can ask for a chart and cannot put a figure on it. Its JSON codec refuses a
malformed request by name. `PresentationRequest.toColumnQueries` turns it into the series
reads it needs, its metrics together (`toQueries` gives the same reads a metric at a time),
and `Presentation.build` draws the answers as a Fuaran-UI node with the
`BlockProvenance` (Phase 1128) that produced it.

- **A gap is never a number.** Fuaran-UI's chart lowering reads a missing cell as 0, so a
  withheld or absent point left in a chart's rows would draw as a zero. A trend drops a day
  on which any subject has no published number and marks the day on the axis. A breakdown
  and a comparison drop the subject. A table drops the cell. Each is named, with its
  reason, beside the block.
- **A refusal is shown, not hidden.** A series the read refused (over the point cap, say)
  is a callout carrying the read's own text. A chart the lowering would refuse, with more
  series or points than it draws, is a callout naming that, never a truncated picture.
- **Validated before it leaves the builder.** Each chart is drawn from a canonical
  columnar table, so Fuaran-UI's pre-emit validator grounds every field it names and every
  column's type. A node the validator refuses is a builder defect and is returned as one.
- **A table is Fact nodes.** One group per subject, one Fact node per published cell,
  each carrying its fact id as a `data-fact` attribute, the same convention a narrative's
  quoted numbers use. The attribute is host-side: a block that travels as wire JSON is
  rebuilt from its request where the reader is, under the reader's gate.

#### A comparison with a day offset (Phase 1171)

A comparison draws its delivery against a baseline, `compareTo`. `previousDelivery` (the
default) is the latest earlier day the period's read holds a fact for. `daysBefore:<days>`
is the delivery that many days before: `daysBefore:7` is the same day last week,
`daysBefore:364` the same weekday last year. The offset is from 1 to 3,660 days; the codec
refuses anything else naming `compareTo`.

- **A second read, under the same gate.** `PresentationRequest.toQueries` asks for the
  period's read and then a read of the one metric over the comparison day alone, however
  far outside the period it lies. Every caller of `toQueries` (the render tools, the page
  request resolver, a block the conversation panel rebuilds, a report's projection) issues
  it, so one request resolves to the same rows on the client and on the server.
- **The gap rule holds.** A subject is drawn only when both deliveries carry a published
  number for it. A withheld point on the comparison day is absent from the rows and counted
  in the notes (`… of revenue on 2025-10-04 are withheld …`) and in the provenance. A
  comparison day with no facts, or one whose read was refused, is named on the block and
  draws no chart; it is never drawn as zero.
- **What the assistant is told is the deployment's choice.**
  `PresentationCompose.withComparisonOffsets [ 7; 364 ]` lists each offset as a
  `compareTo` baseline in `render_chart`, `layout_add_block` and `layout_set_request`. A
  deployment that never calls it has the tool schemas it had before, byte for byte. The
  offering is what the model is told, not what the vocabulary accepts: a stored request
  naming any offset in bounds is drawn either way.

#### A period that follows the reader's delivery

A period is fixed or relative. `{"day":"2026-10-03","rangeDays":28}` (`Ending`) is the 28
days ending on that day, and `{"from":…,"to":…}` (`Between`) is that range; both are
fixed, so a page that stores one reads those days on every visit. `{"anchor":"delivery",
"rangeDays":28}` (`EndingAtDelivery`) is the 28 days ending on the delivery the reader
chose, so a page stored once follows its reader. The range is at least one day, and
defaults to one.

- **Anchored before it is read.** A relative period names no day of its own.
  `PresentationRequest.atDelivery` (and `PageRequest.atDelivery`) makes it the fixed
  `Ending` on the chosen delivery's UTC day, and leaves a fixed period as it is. Until then
  `toQueries` asks for no read and the builders refuse it as malformed, so no block is
  drawn at a guessed day. Anchored, it draws exactly what the fixed period ending there
  draws: the resolved days on the axis, the gap rule unchanged, the resolved range in the
  provenance's `Period`.
- **The resolver takes the reader's delivery.** `PageRequestResolver.atDelivery day
  resolver` anchors every entry point (`Resolve`, `ResolvePresentation`, `ByKind`). The
  resolution route reads an optional `"delivery":"yyyy-MM-dd"` beside `requests` in the
  posted set (`PageRequestSet.toJsonAt` writes it; a set with none is written as it always
  was), so a client page and a server-rendered report that chose one delivery answer the
  same bytes. A relative request with no delivery chosen is refused under its key with the
  cause `no-delivery` (`PageRefusal.NoDelivery`). The session cache keys on the anchored
  request, so a moved delivery misses.
- **The tools take it too.** `render_chart` and `render_table` accept the form and draw it
  at their `delivery` argument, refusing it by name without one. The layout tools carry it
  through `layout_set_request` (and `layout_add_block`, `layout_set_default`) into the
  stored request, and resolve it for their check and preview at their own `delivery`
  argument. A pipeline request reads fixed instants, so `layout_set_request` and
  `layout_set_default` refuse a relative period for one by name.

### A series over a registered view: a chart and an answer draw one number (Phase 1349)

A module's views (Phase 1348, `ServerModule.declareViews`) reach the assistant as one tool
each. A chart reads through `QuerySeries`, so a chart of a view's figure and an answer about
it would otherwise take two paths, with room for a different filter, grouping or withheld
set. `FactSeriesQuery.View` closes that: a series request may name a registered view and its
arguments in place of reading its table's metric column, and `Metric` then names the view's
result column to draw.

- **One evaluation.** The browse resolves the view (`FactBrowseDeps.Views`, an
  `IFactViewSeriesReader`), reads the view's table and every table it joins for the same
  caller over the request's period range and subject prefix (through the server's own
  view-input read, below), and evaluates it with `ViewRegistry.evaluate`, the evaluation
  the view's tool runs. The
  series carries the view's id and version, the pipeline hash and the model hash
  (`FactSeries.View`), so a page's figure and an answer's figure can be shown to be one
  evaluation.
- **The same gate and the same gap rules.** Every cell passed the gate at `FactBrowse` in
  the slice read. A result column whose lineage reads a withheld cell is withheld whole, as
  `evaluate_pipeline` withholds it, so every point of a series drawn from it is marked
  withheld with no value and no rendering, and the presentation builders draw a gap. A null
  cell is a point with no value. The point cap applies as for a table read.
- **What a view must answer.** A view drawn as a series answers `subject`, `subject_path`,
  `period_from` and `period_to` (and `period_label` when it has one); its rows are the
  points, in subject path then period order. A view-sourced point carries no fact id: it
  is a derived figure, and its provenance is the series' view identity.
- **Refused by name.** A view the deployment does not register, a parameter the view does
  not declare, a required one left unnamed, an argument of the wrong type, a column the
  view does not answer, a table other than the view's own and a subject level (a view
  decides its own rows) are each refused naming what to repair. A deployment that
  registers no views refuses every view-sourced request.
- **Never from a slice.** `FactBrowseSlice.coversSeries` is false for a view-sourced
  request and `FactBrowseSlice.series` refuses one, so a client's local reads never answer
  a view from a table slice.
- **A table read is unchanged.** A request with no `View` (or none on the wire) reads its
  table exactly as before, and the series it answers is the same bytes whether or not the
  deployment registers views.

A deployment composes the reader once, over the views `ViewRegistry.registerOrRefuse`
answers: `ViewRegistry.withSeries views`. With no fact store composed, or no view, it
changes nothing.

#### Several columns in one read (Phase 1801)

A table of five figures, or a chart of three lines, over one view is five or three
`QuerySeries` calls, each reading the view's tables and walking its pipeline again.
`IFactBrowseApi.QuerySeriesColumns` takes the columns together: a `FactSeriesColumnsQuery` is
a `FactSeriesQuery` naming `Metrics`, a list, in place of `Metric`, and its answer is one
`FactSeriesColumn` for each, in the order named: the column and its `FactSeries`, or its
refusal.

`FactSeriesColumnsQuery.ofSingle` makes the request from a single-column one;
`docs/migrations/1801-a-series-read-answers-several-columns-in-one-read.md` shows a call.

- **Each column is what it answers alone.** Its points and their order, its rendering, its
  withheld marks, its counts by policy and its refusal are those of `QuerySeries` naming it,
  over a view and over a table's own metric columns alike. A column that reads a withheld
  metric is withheld and the column beside it is served.
- **One read and one walk, where that is shown to be the same.** Each table is read once, for
  the union of the metrics the columns' own reads name, the gate is asked once about it, and
  the view's pipeline, cut to all the columns, is evaluated once. Where the server cannot
  show that this decides a column as its own read does, it reads the column alone, which
  costs what `QuerySeries` costs; where the joint read was made first and set aside, the
  request costs that read as well.
- **What an audit reader sees.** Each fact is judged on its own, under its own metric, policy
  and party, and the joint read writes the same denial, declassification and access rows as
  the single reads, once: a fact that several columns read in one joint read is judged and
  audited once for that read, where the single reads would write its row once each. Columns
  read alone write what single reads write. A view's column refused after the joint read was
  judged, over the point cap or the result cap, is judged and audited again by its own read.
- **What refuses the request.** Naming no column, naming one twice, naming more than
  `FactBrowseApi.MaxSeriesColumns` (10), a period grain not offered or a range off its
  buckets, a view in a deployment that registers none, and a grain coarser than the view's
  table where the registered view reader reads through the browser slice (at the table's own
  grain such a reader is read a column at a time). Every other refusal is a column's own, in
  the words of its single read, and leaves the others served.

The columns are read alone in these cases:

- **A gate that charges a budget, or may.** A declassification budget
  (`FactsComposeOptions.DeclassificationBudgets`) is charged once for a fact in each read, so
  columns sharing a fact would spend less together than apart. The platform gate says whether
  it composes one. No other facet of it matters here: under a disclosure taint configuration,
  a contributing party, a routine with no budget, a purpose or a viewer condition the columns
  are one read. A deployment's own gate, whether it decorates the platform's or inherits from
  it, is taken as one that may charge, so its columns are read alone.
- **Rows that are not every column's.** One metric has no head at a subject and period another
  has (a column added to a table later, say), or their heads carry different period labels.
  A joint read would then hold rows a column's own read does not, or head them by another
  column's label. This is decided over every table of the view before any fact is judged.
- **A read refused before the gate.** The union is over the server's input ceiling, or a
  period of one metric straddles two buckets of the grain. Each column's own read is held to
  the same ceiling and the same rule.
- **A column whose metrics do not all add up at a coarser grain.** Its own read refuses it,
  after judging any table it reads first.
- **No one plan.** The view's pipeline, cut to all the columns, does not walk the union to the
  same columns over the lineage each has in the view.
- **A walk refused.** A result is at most 25,000 cells, and several columns can pass that
  together where each is inside it. The pipeline is then walked once for each column over the
  slices already read, and a column whose walk is still refused is read alone.
- **A view's column over the point cap.** The points are counted once the view is drawn, so a
  column of more than the request allows (`FactBrowseApi.MaxSeriesPoints` at most) is refused
  by its own read.

The heads of a table's column over the point cap are not judged, in one read or alone.

A page's presentation request reads its metrics this way, ten to a read, so it draws every
metric its single reads would. On the
client, `BlockSeriesResolver.resolveColumns` is the same read over the browse proxy.

#### A view reads only what it reads, under the server's own ceiling (Phase 1581)

A view is evaluated on the server, so its input is not the browser's slice. Each table a
view reads, its own and each it joins, is read through `FactBrowseHandler.viewInputs`: the
same heads, the same gate at the same door and the same cells as `QuerySlice`, with three
differences.

- **Only the metrics the view reads.** The read names the metric columns an output
  column's lineage reads (the lineage `evaluate_pipeline` judges withheld marks and fact
  ids by), and any column a step names, which must be present whether or not an output
  depends on it. A table none of whose metrics is read is read by its first metric: a
  slice's rows are its heads, and the table writer writes every column of every row, so
  one metric carries the table's rows. The narrowing is kept only when the pipeline walks
  the narrowed slices to the same outputs over the same lineage; otherwise, and for a
  view whose lineage cannot be walked, every metric is read. A step that reads every
  column, a `Distinct` before the view projects, reads every metric.
- **Ranked only where it is read.** The population ranking (`m/rank_desc`,
  `m/rank_asc`) is computed only for a metric whose ranking columns the view reads; every
  other ranking cell is null.
- **The server's ceiling, not the browser's.** One table's read is bounded by
  `FactBrowseHandler.MaxViewInputCells` (1,000,000 heads across the metrics it names, at a
  coarser grain the buckets a store that sums them returned, or for a view's leading roll-up
  the store answers the groups and classifications it returned),
  independent of `FactBrowseApi.MaxSliceCells` (25,000), which still bounds the browser
  slice exactly as before. A roll-up whose input is 120,000 cells and whose output is a
  chart is served; the point cap (`MaxSeriesPoints`) still bounds what is answered. A read
  past the ceiling is refused naming the table, the count and the ceiling.

What a reader sees is unchanged: the points, their values, withheld marks and counts, the
view's identity, and a `view:` citation's re-check verdict, value and input trace are each
the same as reading every table whole. A `view:` citation re-checked through
`ViewRegistry.citations` reads the same way. One verdict is narrower: a re-check of a
point the view no longer draws reads as withheld only when a withheld fact of a metric the
view reads stands where the point stood; a withheld fact of a metric it never reads is not
why the point is missing, and the point is refused as no longer on the view.
`ViewRegistry.series` and `ViewRegistry.recheck` keep their signatures and read every table
whole through the slice read they are handed.

**A series reads only what its drawn column needs (Phase 1657).** A view-sourced series
draws one column of a view, so before any table is read the view's pipeline is cut to that
column and the row's subject, path, period and label. Every step that decides which rows
survive or in what order is kept (a filter, a grouping's keys, a sort, a limit, a join's
keys); a step that only produces a column nothing kept reads is dropped, and so is a
projected or aggregated column nothing kept reads. The metrics are then chosen from the cut
by the rule above, and the cut is kept only when it walks the narrowed slices to the drawn
columns over the same lineage as the whole view walks every metric. Otherwise, and past a
step whose outputs are not attributed column by column (a distinct, a pivot, an unpivot, a
fit, a prediction, a set operation), the view is read as above. A view with a column per
metric, drawn as one of them, reads that metric and any metric a row-deciding step reads: a
roll-up of four metrics over 120,000 heads each, drawn as one column, reads 120,000 heads
where it read 480,000.

What the series answers does not change: its points, their values, the drawn column's
withheld marks and its counts by policy are those of the whole view's read, because the
drawn column's withheld state is judged by its own lineage, which the cut keeps; a withheld
cell of a metric the column does not read bore on it in neither read. What changes is what
refuses a series, since a column it does not draw no longer counts. A series is served where
the whole view's read would pass `MaxViewInputCells`, would answer more cells than the
pipeline's result cap, or at a coarser grain would read a metric not declared additive, as
long as the drawn column's own read does not; drawn as a column that reads such a metric, it
is refused by name as before. A step that feeds only columns the series does not draw is not
evaluated. A `view:` citation re-check, the `view_<id>` tools and `ViewRegistry.series` read
the whole view: a re-check's verdict on a missing point reads the withheld facts of every
metric the view reads, so a cut would change what it answers.

**Stored pipeline blocks re-run under the profile.** A page request holding a pipeline
re-runs through `PipelineAnsweringTool.rerunUnder` with the deployment's registered
pipeline profile (`PageRequestResolver.createUnder`; the composed `PageRequestResolvers`
reads the profile from the container), so a stored pipeline that joins along a declared
relation re-resolves as it ran, rather than being refused by the full algebra, which
admits no join.

#### A series at a coarser period grain: summed before a view divides

`FactSeriesQuery.Grain` asks for a coarser period than the table's own:
`FactPeriodGrain.IsoWeek` (Monday to Monday, labelled `2026-W41`) or
`FactPeriodGrain.CalendarMonth` (labelled `2026-10`). `None`, or no `Grain` on the wire, is
`FactPeriodGrain.Native`: the table's own periods, exactly as before. The answer names the grain
it was read at (`FactSeries.Grain`).

- **Summed in the engine, before the view.** Each subject's heads are summed into the buckets
  after the gate judges every head. A table series answers one point per bucket. A view-sourced
  series sums every table the view reads into the buckets first and then evaluates the view once,
  so a view that divides (a unit value, revenue over orders) divides the weekly totals, not the
  daily ratios. The blob store, PostgreSQL and a delegated table answer the same buckets.
- **Summed in the database where the store can.** A store that offers `IFactBucketRowRead` sums
  the buckets itself: PostgreSQL groups the heads by subject and bucket and sums them exactly in
  `numeric`, decoding no fact, and returns each bucket with the id and classification of every
  head summed into it. The browse judges those heads at the gate (`IHeldFactRowDisclosureGate`)
  exactly as it judges the heads it reads, so the verdicts, the withheld buckets, their policies
  and the audit rows are the engine's under every gate configuration. Where an answer could
  differ (a straddling or overlapping head, a row with no classification column, a sum a
  `decimal` would round, a gate that cannot judge rows) the store declines or is not asked, and
  the engine sums the heads as before. The seam also groups to a coarser subject level, for an
  additive metric only. See `docs/migrations/1649-bucketed-row-read.md`.
- **Only what adds up.** A metric is summed only when its registry declaration says it adds up
  (`RollUp = Some(Additive _)`, served as `FactSeries.RollUp = "additive"`). A non-additive metric,
  an undeclared one and an unregistered one are refused by name, for a table series and for every
  view column that reads it; nothing is averaged or taken as an extreme in their place. A table
  whose values the drawn column does not read (one a view joins only to decide its rows, or the
  view's own table when the column reads only a joined one) is still read, because its rows decide
  which rows the join keeps, but for its rows alone: no metric of it is refused for not adding up,
  and its buckets of one that does not add up hold no number. So a view joining a table of
  revenue to one of distinct shoppers is drawn weekly as its revenue, and refused drawn weekly as
  its shoppers, in the words a table series is refused.
- **Whole buckets.** A range off the bucket boundaries is refused naming the aligned range; a head
  straddling a boundary, and two overlapping heads of one bucket, are refused.
- **Withheld, derived.** A bucket holding a withheld head is withheld whole under its policy. A
  bucket carries no fact id, and its `AsOf` is its oldest head's.
- **Cited by a reading mint.** A bucket point of a view-sourced series does not carry the periods
  it summed, so `ViewRegistry.citationOf`, which is pure over the series, refuses it and names
  `ViewRegistry.bucketCitation`. That mint takes the series request, the subject and the bucket's
  start. Under the reader's gate it reads the bucket at its grain and the bucket's periods at the
  table's own grain, and returns a `view:` reference naming the grain and those periods
  (`/@isoWeek/2026-10-05..2026-10-06,…`). The periods are those the view's own table holds a row
  for: a day with no row is left out, so a reader can see it is absent. A metric that does not add
  up, a bucket holding a withheld day and a point at the table's own periods are refused by name.
  The grounding gate reads both again and refuses a reference whose periods differ, naming each
  one (see `grounded-narratives.md`). `ViewRegistry.bucketCitations` cites every point of the series
  at once, from two view reads in all, and an app composed with `ViewRegistry.withCitations` holds it
  as the service `ViewRegistry.IViewBucketCitations`. A table series' bucket stays uncited: cite its
  days by id. See `docs/migrations/1768-bucket-citation.md`.
- **Server only.** `FactBrowseSlice.coversSeries` is false and `FactBrowseSlice.series` refuses a
  coarser grain, as `ViewRegistry.series` does; what the server holds for one table's read is
  bounded by `FactBrowseHandler.MaxViewInputCells`: the heads it sums, or the buckets a store that
  sums them returned. See `docs/migrations/1582-engine-period-read-grain.md`.

#### A view's leading roll-up is answered by the store (Phase 1658)

A view whose pipeline begins by rolling its table up (any filters on the columns it keeps,
then one `groupBy` of the leading subject levels and the period, every aggregate a `sum` of a
metric the view reads) need not read the heads it rolls up. A store that offers
`IFactBucketClassRead` answers that roll-up itself: PostgreSQL returns, per metric, each group's
exact sum, its heads and how many of them hold a number, the least subject among them, and one
row per classification of the heads it summed, carrying the classification, its least fact id
and its count. What the server holds is those groups and those classes, not a row or an id per
head, so a read past `MaxViewInputCells` in heads and under it in groups is served.

Whether the store's groups are served is the disclosure gate's verdict on the classes
(`IFactClassDisclosureGate.JudgeClasses`, which the platform gate offers), not the browse's: the
browse takes the store's groups only when the store offers the grouped read, the gate offers the
class verdict, and the gate admits. The platform gate admits a class read only where judging every
head it counts would disclose each and write no audit row, so the answer is the one the heads would
give: no declassification budget is composed (it charges each figure's own crossings), no class is
withheld for the purpose claim or the viewer, no class carries a contributing party's data (whose
access row names the figure), and the taint configuration cannot taint a figure (a walk reaches a
figure by its id). A class verdict writes no audit row and charges no budget either way; the heads
are audited and charged where they are judged. A gate that does not offer the class verdict (a
deployment's decorator) is judged head by head. The groups go through the view's pipeline
unchanged, each as one cell under its group's least subject, so the pipeline's own `groupBy` sums
the same partial sums in the same order. Otherwise, and where the store declines (a head with no
classification column, a sum a `decimal` would round, a subject the store and .NET order
differently), the view reads its heads as before, and a refusal of that read past the ceiling says
why the store's result was not used: the view's pipeline, the gate's reason (a composed budget, a
withheld classification, an owed access row, the taint configuration), a ranking the view reads, or
the store. The plain table series, a coarse-grain read that is not a view's leading roll-up, a
`view:` citation re-check and the `view_<id>` tools read as before. See
`docs/migrations/1649-bucketed-row-read.md` and `docs/migrations/1712-the-gate-judges-class-reads.md`.

#### Which compositions have the class path

The store asked is the composed one, so what decorates the store decides whether the read reaches it:

| Composed store | A view over a table no delegate holds | A view over a delegated table |
|---|---|---|
| PostgreSQL | the store's groups | (none) |
| Delegated tables over PostgreSQL | the store's groups | rows |
| The blob store, alone or under delegated tables | rows | rows |

`DelegatedFactStore` offers `IFactBucketClassRead` over any inner store. It forwards a call to the inner
store when no metric the call names is held by a delegated table and the inner store offers the read.
A call naming a delegated metric, alone or beside others, is declined whatever the inner store offers,
because the inner store holds only what was quoted of that table; the read then sums the table's rows and
judges each of them, as before. It declines too where its own bucketed row read would: a grain it does not
offer, a sum of a metric the registry does not declare additive, and a fault, which the read made in its
place reports. The coverage-narrative store above it offers what it offers.

A read a delegated composition declines names that in a refusal past `MaxViewInputCells`: it ends with
`because the store declined its grouped read`, also over an inner store with no grouped read, where the
refusal named no reason before.

### A presentation request names a view: a stored page draws a view's series (Phase 1353)

A `PresentationRequest` carries the view its series read, `View: FactSeriesViewSource
option`, and `PresentationRequest.toQueries` names it on every read, so a chart, a table, a
stored page and a grounded narrative draw a view's figure through the one evaluation the
section above describes.

- **On the wire.** The request's JSON gains a last member, `"view": {"id": ..., "arguments":
  {...}}`, the arguments sorted by name: a string, a whole number, a decimal number (a
  whole decimal is written with `.0`, so it reads back as a decimal) or `true`/`false`. A
  request with no view writes no member, so its bytes are the bytes it had before, and a
  stored page's request hash does not move.
- **Refused by name, before any read.** The codec refuses a view that is not an object, a
  missing or blank id, arguments that are not an object, a repeated name and an argument of
  no admitted type; validation refuses a subject level beside a view. `render_chart`,
  `render_table`, the page request resolver and the layout tools then refuse a view the
  deployment does not register, an argument it does not take, a column it does not answer
  and every table it reads that the deployment does not declare (`RenderTools.viewTables`,
  over `ViewRegistry.IFactViewReads`, which `ViewRegistry.seriesReader` answers).
- **The read-set covers a view's reads.** `PageReadSet.withViews` adds each table a page's
  view reads (its own and each it joins) to the page's read-set, so `PageReadSet.check`
  refuses a page drawing a view over a table the deployment does not declare; a view's
  columns are not held to its table's metrics.
- **What the model reads, and the answer gate.** For a view-sourced request the render
  tools' text is a JSON object: the summary and the `view:` reference
  (`ViewRegistry.citationOf`) of every drawn point, never its value. The chat answer gate
  reads those references back through `ViewRegistry.citations`, whose scoped face
  (`IScopedCitableReferenceKind.ResolveIn`) re-reads the view for the turn's principal at
  the tool-result surface: a figure the reader may see is admitted, a withheld one admits
  nothing, so under `Strict` its sentence is withheld.
- **A stored page re-resolves.** `PageRequestResolver` resolves a view-sourced page through
  the view reader for the page's reader, to the cells the conversation drew; a view column
  withheld from that reader marks every point withheld, and the page is refused naming the
  count. A resolution over a view that joins other tables is not kept in the session cache,
  since the change signal drops an entry by the one table it was kept under.
- **Provenance.** A view's point has no fact id, so it adds none to a block's `FactIds` and
  draws no `data-fact` cell attribute; the block's panel carries the view identity
  (`data-view`, `data-view-version`, `data-view-pipeline`, `data-view-model`,
  `Presentation.viewOf`), and the client shows it as the block's provenance.
- **A grounded narrative.** `PresentationNarrative.drawCiting` and `projectCiting` take the
  citation function (`ViewRegistry.citationOf`), so each cell over a view cites the
  reference the view mints and the grounding gate reads the view again for the narrative's
  reader; `draw` and `project` refuse a view request by name.

Migration: [`docs/migrations/1353-presentation-request-names-a-view.md`](../migrations/1353-presentation-request-names-a-view.md).

### A first upload leaves its metrics' surfaces warm (Phase 1124)

`AssertBatch` loads the whole scope to find lineage heads whenever the
point-read index is not consulted (below `FactIndexOptions.MinimumFacts`, or
crossing it in this batch) or is incomplete. On those paths the batch then
holds every fact of the scope — the ones it read and the ones it wrote — so
for each metric it touched whose snapshot does not exist, and when the scope
as it now stands reaches `FactSurfaceOptions.MinimumHeads`, it builds that
snapshot with writes and no fact reads. It lists the scope once after the
writes and builds through the read-time rebuild's own path (the same heads
selection, row order and census), so a snapshot built at assert is
byte-for-byte the one a read would build over the same log; a test asserts
exactly that, over a crossing batch that also supersedes earlier heads. A
fact another writer lands concurrently is left out of the census, so the next
read folds it as unseen. The build is best effort, like all surface
maintenance: a failure costs the later read its enumeration, never a
different answer, and never fails the batch.

**What still builds on first read:** a batch over a scope whose index is
complete (it reads only the touched lineages' heads and does not hold the
scope), a scalar `Assert`, and any snapshot flushed or lost afterwards.

Measured with the counting storage fake in `FactStoreTests` (one batch into
an empty scope, two metrics alternating by subject; the series read is one
metric over three months, the population read a top-10 ranking of the other):

| Scope | First series read: before | after | First population read: before | after | Second replica: series / population |
|---|---|---|---|---|---|
| 2,000 facts | 2,253 | 252 (its points) | 2,011 | 10 (its page) | 253 / 11 |
| 20,000 facts | 22,503 | 2,502 (its points) | 20,011 | 10 (its page) | 2,503 / 11 |

The browse pack's cold `QueryRows` after a 2,400-fact table run reads 20
downloads, the same as a warm page (2,421 before).

### What each read costs on the blob store (Phase 1122)

Above the thresholds (`FactIndexOptions.defaults` and
`FactSurfaceOptions.defaults`, 512 each), with the index complete and the
metric's surface built:

| Read | Shape | Downloads |
|---|---|---|
| Point | `Get`; `Query` naming a subject and a metric | the facts it returns |
| Lineage | `QuerySupersessionChain`; the head lookup inside `Assert` / `AssertBatch` | the lineage's facts (one, to confirm, for a head lookup) |
| Population | `QueryPopulation` | the top-k page it returns, plus the snapshot when the parse cache is cold |
| Series | `Query` naming a metric and no subject, current heads | the metric's heads in the range under the query's `SubjectBranch` (all of them when it names none), plus the snapshot when the parse cache is cold |
| Browse chart | `FactBrowseHandler.querySeries` (Phase 1126) | **one surface download** — the snapshot, only when the parse cache is cold — and no fact; under a taint configuration, plus the gate's taint-index read (below) |
| Full history | `Query` with `IncludeSuperseded`, or with a historical `AsOf` | every fact in the scope |

**What enumerates by definition**: a query naming neither a subject nor a
metric (`FactQuery.all`, and the full-history listing built on it) — its
answer is every fact, so no index makes it read fewer; a query naming a
subject and no metric; and the history reads above, because reconstructing
what was current at an earlier instant needs the superseded facts a heads-only
read model has dropped. **What enumerates once**: the first consulting read
after the index went incomplete (it rewrites the missing leaves), and the
first read of a metric whose surface does not exist (it builds it — no
longer after a first upload, which builds it at assert; Phase 1124). The
disclosure gate's own check under taint policies reads the scope's taint
index (a listing and one blob) and is not covered by this table.

## The indexed store: `ToolUp.FactStores.Postgres` (Phase 888)

The implementation the paragraphs above have promised since Phase 520: an
opt-in companion package in which facts are rows and every read is a keyed
query, so the cost of a question scales with its answer rather than with the
scope's history. `BlobFactStore` stays the default; a deployment that does
not reference the package is unchanged, and `perf-budgets.json` lists the
package among the assemblies the minimal deployment must not contain.

```fsharp skip=fragment
ServerApp.empty
|> ServerApp.withStorage blob
|> PostgresFactStoreCompose.withPostgresFactStore connectionString PostgresFactStoreOptions.defaults
|> FactsCompose.withOptions FactsComposeOptions.defaults
|> ServerApp.run
```

`FactsComposeOptions.StoreImplementation` is the seam underneath: it
replaces the composed `IFactStore`, and every registration built over it —
the evidence source, the disclosure gate, the resolver, the provenance
graph, reactive recomputation, the fact tools — follows the replacement.

**When it connects: at its first use.** Composing the store, building the host
and resolving `IFactStore` open no connection. The first read or write connects
and reconciles the schema, once, whatever number of calls arrive together; where
it cannot, each call answers a `StorageFault` naming the store, and the next one
tries again. A deployment without its database is told so at start instead: the
compose step registers

- a boot preflight, `postgres-fact-store (<table>)`, which connects and refuses
  the start, naming the store, when the database does not answer or, under
  `VerifyOnly`, holds no such table. It changes no schema.
- a readiness check, `fact_store:postgres`, which asks the same on `/ready`:
  `Unhealthy` while the database does not answer, and `Degraded`, with the
  reason, while it answers but the store's last first use failed (a role that
  may not make the table, say).

`PostgresModelledFactStoreCompose` registers the same pair for the modelled
store, `postgres-modelled-fact-store (<table>)` and
`modelled_fact_store:postgres`, and its preflight also refuses a table that is
not a modelled-fact table. A store composed and then replaced is asked nothing.
To build a host in-process with no database in reach, set
`ServerConfig.SkipPreflight`, which skips every preflight that probes a
dependency and no other. `docs/migrations/1680-postgres-fact-store-connects-at-first-use.md`
has what an upgrade changes.

**What is keyed.** The content address is the primary key within a scope,
so a replayed assert is a no-op by constraint. Point reads use
(scope, subject, metric, period start); the lineage-head lookup uses a unique
index on (scope, lineage) over current heads only; the population read uses
a covering index on (scope, metric, hierarchy, period end) over current
heads; and a windowed read finds its metric's longest period in an index on
(scope, metric, period length). Supersession clears the old head's flag
and inserts the successor in one transaction, and a batch is one
transaction, all-or-nothing. Concurrent writers of one lineage serialise on
advisory locks, and the unique index is the guarantee behind them: a writer
that loses a race rolls back and re-derives against the winner, so
supersession chains stay linear across replicas.

**AsOf from the same table.** A fact is visible at `t` when it was written
by `t` and no successor written by `t` names it — the current-head flag
answers the common case, and the predecessors of successors written after
`t` come from the transaction-time index. There is no separate read model,
so a head whose transaction time is ahead of the reading clock is simply
not yet visible, and its predecessor is.

**What a windowed read costs: its window (Phase 1577).** A read that names a
period tests overlap, `period_from < @to AND @from < period_to`, and neither
index holds both ends of a period: alone, the test bounds the point index's
range from above only and the population index's from below only. So a read
also names a period no longer than the metric's longest, `L`, read in the
same statement from one index row: `period_from > @from - L` and
`period_to < @to + L`. Every period the overlap test admits passes both, so
the answer is unchanged, and the range is the window plus the periods that
start within `L` before it. Over one series of 1,095 daily periods a 30-day
read examines its 30 rows (32 with the reads of the longest period) at the
start, the middle and the end of the series;
before the bound it fetched and discarded every earlier period, 1,065 of
them for the last 30 days, and a one-day population read on the first day
walked every later head of the metric. A metric that mixes period lengths
pays for its longest: a daily series beside a yearly fact of the same metric
reads up to a year of periods before its window. A read that names no metric
is not bounded; no platform reader makes one. The store issues the bound only
where `<table>_span_idx` is present and valid (`AutoMigrate` builds it
`CONCURRENTLY`), and otherwise reads as before and says so at first use. The
measurement and the decision: `docs/migrations/1577-a-windowed-fact-read-costs-its-window.md`.

**What the database decides, and what the shared pipeline decides.** The
subject set, the metric, the period, visibility, a single named method and
— when no canonical-method selection can apply — the value threshold run
in SQL, where the arithmetic is provably the pipeline's. Canonical
selection, the ranking (its decimal tie order), and every statistic (the
mean, the first-extreme minimum and maximum, the method mix, the freshness
histogram) run over the projected rows through `PopulationQueryTypes`, so
the answer is the blob store's by construction. Only the ranked top-k are
read in full.

**Held to the blob store.** Both `IFactStore` contract packs bind to it
unmodified. Its writes execute the same `FactWrite.plan` the blob store
does (the contract pack's write-plan law); `IFactStoreContract.differentialTests`
asserts one seeded fact base into both stores and compares every population
shape of the Phase 702 matrix and every point-read shape of Phase 890's,
value for value, which is what still holds the two READ paths together. At 300,000 subjects in one scope a subject-and-metric point read
touched 5 rows by its executed plan, with no sequential scan (Phase 888,
the live test arm; the same read enumerates the scope on the blob store
below its index threshold).

**The multi-replica guard.** With `ServerConfig.MultiInstance.ReplicaCount > 1` and the
blob store composed, `FactsCompose.withOptions` registers
`BlobFactStoreScaleValidator`: it counts each scope's fact census, warns
above `BlobFactStoreScale.WarnAboveFacts` (50,000) facts in one scope, and
warns again, in stronger terms, above `BlobFactStoreScale.RefuseAboveFacts`
(300,000), naming this companion as the remedy both times. **It is
warn-only in this release** (operator decision, 2026-09-29): Phase 888
shipped the upper threshold as a startup refusal, and it now reports a
warning instead — both thresholds and the advice to move to this companion
stand, the constant keeps its name so no caller breaks, and nothing the
guard reports stops a deployment starting. A single-replica deployment
registers nothing, and the guard stands down once another store is
composed.

### The browse reads rows on PostgreSQL too: `IFactSeriesRowRead` (Phase 1579)

The row form of the series read is a public seam beside the contract, in
`IFactStore.fs`: `IFactSeriesRowRead.QuerySeriesRows(scope, query)` answers
`Some rows`, exactly `Query`'s facts for the same query as `FactSurfaceRow`s
(`FactSurfaceRow.ofFact` of each, in the same order), or `None` where the store
cannot answer that query identically, and the caller reads facts. A store may
decline any query; the browse's series and slice reads ask only for one
metric under one method, with no subject and no superseded facts, and take
the row form only when the disclosure gate can judge rows
(`IHeldFactRowDisclosureGate`), so a row is judged exactly as the fact it
stands for would be.

**What a store gains by implementing it.** A chart's points are built from
the rows and no stored fact is decoded or downloaded for them. On PostgreSQL
the browse read every point through `Query`, decoding each stored fact at
about 45 KB a point: a 364-point series allocated 16.6 MB and took 45 ms, and
1,095 points 47.9 MB and 52 ms (PostgreSQL 17.12, one sku of a daily table,
median of nine reads). `PostgresFactStore` now implements the seam: the read
selects the row's columns, never the payload of a row its columns answer, and
the same reads take 7.4 ms and 2.8 MB, and 19.3 ms and 8.8 MB, decoding none.
A write costs no measurable time more, and a row 23 bytes more (904 against 881).

**Where a row's fields come from on PostgreSQL.** The member is the columns
the population read already reads; a scalar head's value is its `magnitude`;
the classification and the period label are two nullable columns,
`disclosure` and `period_label`, which every write fills from the same
read-back of the payload as every other column. `AutoMigrate` adds them
without rewriting a row. A row an earlier release wrote has them null and is
read from its payload, as is a head that is not a scalar (a table run's
`Absent` gap, a category), so a deployed table reads correctly as it stands.
A `VerifyOnly` deployment adds the columns with the DDL in the companion
README; until it does, the store writes and reads as before, says so at
first use, and the browse reads facts. `PostgresFactStore.FactsDecoded` counts
the stored facts a store has decoded, which is how a deployment sees which
reads decode. The measurement and the decision:
`docs/migrations/1579-the-fact-browse-reads-rows-on-postgresql.md`.

### A slice reads its metrics in one call: `IFactSliceRowRead`

The browse's slice read wants every metric a slice carries under one head
query. `IFactSliceRowRead`, in `IFactStore.fs`, extends the series row read
with `QuerySliceRows(scope, query, metrics)`: `Some groups`, one per entry of
`metrics` in the order named, each the metric paired with exactly
`QuerySeriesRows`'s answer for `{ query with Metric = Some metric }`, so the
browse splits the answer by metric without sorting it again; `query.Metric` is
not read. `None` means the store cannot answer every one of the queries
identically, and the browse asks a metric at a time. `FactQuery` is unchanged.

**How the browse tells the two apart.** A store says it reads several metrics
at once by implementing `IFactSliceRowRead`; the browse probes for it, as it
probes for the series row read, and takes it only in the row form (the gate
can judge rows). A store, or a decorator over one, that implements only
`IFactSeriesRowRead` is read per metric exactly as before, and one that
implements neither is read as facts. The cells, their order, their ranks, the
gate's verdicts and the `MaxSliceCells` refusal are the same whichever way the
heads were read; the cap is judged on the heads the read returned, since no
store counts a slice before reading it (the count would be a second read of
the same rows).

**On PostgreSQL** the slice is one statement over the fact table: the series
row read's statement with `metric = ANY(@metrics)` in place of one metric, its
period clause bounded by the longest period any of the metrics holds (one index
row per metric, inside the same statement), and the metric projected so the
rows split. A one-metric call is the series read's statement unchanged. On
PostgreSQL 17.12, fifty skus of a sixteen-column daily table, median of nine
slices read through the browse:

| Periods | Metrics | Cells | Reads of the table before → after | Median time before → after |
|---|---|---|---|---|
| 1 | 1 | 50 | 1 → 1 | 17.0 ms → 16.5 ms |
| 1 | 8 | 400 | 8 → 1 | 147.6 ms → 30.5 ms |
| 1 | 16 | 800 | 16 → 1 | 129.9 ms → 37.2 ms |
| 30 | 1 | 1,500 | 1 → 1 | 46.9 ms → 57.3 ms |
| 30 | 8 | 12,000 | 8 → 1 | 314.5 ms → 280.7 ms |
| 30 | 16 | 24,000 | 16 → 1 | 598.0 ms → 496.8 ms |

A one-metric slice issues the series read's statement as before, and its times
differ within the run-to-run noise (a second run read 26.4 ms and 50.6 ms). The
thirty-period slices are dominated by the browse's own work over their cells,
not by the read: allocation moved little (433 MB → 430 MB at the largest).

**On the blob store** the slice reads the scope's census once and each
metric's surface once, where the series read lists the census per metric. A
surface is one snapshot per metric, so the call is still one download per
metric; what it saves is the repeated listing.

### Moving a deployment onto it: `toolup facts migrate`

A deployment that has run on `BlobFactStore` moves its facts into the table with
`FactStoreMigration` (the companion's README has the procedure: rows written raw so every `AsOf`
read answers as before, a page per transaction, resumable, verified by a differential check, one
`FactStoreMigrated` audit record per scope). The operator verb is `toolup facts migrate`. The CLI
is dependency-free, so it does not run the migration itself: it runs the deployment's own
composition root in the `--operator-task facts-migrate` startup mode, which composes the
application, runs the task and exits without binding a listener. The task is contributed by
`FactStoreMigrationCompose.withFactsMigrateTask`:

```fsharp skip=fragment
ServerApp.empty
|> ServerApp.withStorage blob
|> PostgresFactStoreCompose.withPostgresFactStore connectionString PostgresFactStoreOptions.defaults
|> FactsCompose.withOptions FactsComposeOptions.defaults
|> FactStoreMigrationCompose.withFactsMigrateTask
```

Running inside the composition is what makes the move faithful. The source is the blob storage the
root composed, whichever storage companion that is; the target is the composed `PostgresFactStore`,
so the table and the connection string are the ones the deployment will serve from (resolved from
its environment or secret store, never passed as a flag, never printed); the audit record goes to
the deployment's event store; and the verification reads with the deployment's metric registry.

```powershell
toolup facts migrate --dll ./publish/App.dll --all-scopes --dry-run   # check the source, write nothing
toolup facts migrate --dll ./publish/App.dll --all-scopes             # copy and verify each scope
toolup facts migrate --dll ./publish/App.dll --all-scopes --verify    # re-check before the switch
```

Per scope it prints the facts read, the rows written, the rows skipped as already present, the
verdict with every differing fact id, and the audit record's id. It exits `1` when any scope
differs, is refused by the source check (a non-linear chain, two heads in a lineage, an unreadable
blob, a scope over `MaxScopeFacts`) or failed to copy. A second run skips a scope already verified
over the same source facts, saying so; an interrupted run resumes after its last committed page.
`--all-scopes` enumerates scopes as the multi-replica guard does: the composed `IScopeEnumerator`,
else the team store, else the two well-known containers.

`--ids` drives the fact-id migration onto the canonical frame (see
[Content ids](#content-ids-one-frame-phase-1089)) through the same task: the blob store's
`BlobFactStore.MigrateIds` and, when a Postgres store is composed, `FactStoreMigration.migrateIds`,
with `--dry-run` to plan only. Without a composed Postgres store only `--ids` runs, over the blob
store, and the copying modes say what the composition is missing.

## How a value renders: the metric's format, and its currency

A fact's rendering is the form an answer quotes verbatim, and every door renders it the same way:
the retrieval resolver, `query_facts`, `query_metric_population` (its members and its statistics),
`aggregate_metric`'s total, the browse handler and the narrative grounding gate all call
`FactRendering.renderFor` with the metric the registry declares. The rendering is invariant culture
throughout, because it is a wire and prompt value, never a localised one.

`renderFor` reads the metric's `DisplayFormat`, and for money its currency too. A metric whose
`Dimensionality` is `currency`, whose `Unit` is an ISO 4217 code and whose format is a `C` format
renders with that currency's symbol: `GBP` under `C0` is `£21,240`, `EUR` under `C2` is `€1,299.00`,
`USD` under `C0` is `$7,729`. The grouping, the decimal separator and the negative form `-£21,240`
stay invariant; only the symbol is the currency's. Invariant culture's own currency symbol is the
generic `¤`, which is what a `C` format rendered before the unit was read.

- **The symbols are a table, not culture data.** `CurrencySymbols.table` in Facts.Core maps each code
  it knows to its English prefix form (`A$` and `CA$` for the Australian and Canadian dollars, so the
  bare `$` is the US dollar's alone). It reads no ICU data, so a container running with
  `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` renders exactly what a desktop does.
- **An unknown code is its own prefix.** A three-letter code the table does not hold renders as
  `CHF 1,299`, never `¤1,299`.
- **Everything else renders as the format alone says.** A non-currency metric, a currency metric under
  an `N`, `F` or custom format, a `Unit` that is not an ISO code (`"£"`), and a metric the registry does
  not hold all render exactly as `FactRendering.render <format>` does. `render` itself is unchanged,
  for a caller that holds only a format string.

The numeric answer gate reads a quoted `£21,240` as 21240 and matches it against the fact's rendering
at the precision the rendering states, so a `C0` money metric verifies exactly as an `N0` one does. A
custom format such as `"£#,##0"` is no longer needed to show the symbol; `C0` / `C2` say the same and
name the currency in the unit, where every door can read it.

It reads a negative written in accounting form too. `(£21,240)`, `(21,240)`, `(£21,240.50)`, `(CHF 1,299)` and `(12%)`
are each the negative of the figure inside, and match the Fact that renders `-£21,240` and so on. Brackets also set an
aside ("a new high (12%)"), so where nothing in the turn bears the negative out, the gate tries the bare figure. The
verdict records the reading that was admitted: `(£21,240)` and `-21240` for the negative, `12%` and `0.12` for the aside.
It follows that a positive Fact quoted in brackets verifies, and the gate does not say whether the writer meant a loss.

### A view's figure renders as its metric's Facts do

A view's drawn column (a series read through `FactSeriesQuery.View`, the table or chart a render tool
projects from it, and the re-check a `view:` citation is held to) renders by the same routine: when the
metric registry holds a metric of the column's name, a point renders as a Fact of that metric renders
(`FactRendering.renderFor`), so a `GBP` revenue column under `C0` reads `£71,760` through a view as it
does through its Facts. The series' `DisplayFormat` is that metric's format.

- **A column the view computes** (an average ticket, a share) is declared by registering a metric of
  its name, with its unit and format, beside the deployment's other metrics: `ticket` registered as
  `GBP` under `C2` reads `£250.06`. The view's column list carries only a name and a description, and
  the dataset model's walk knows a computed column's unit but no format, so the registration is the
  place that already declares both. A computed column nothing registers reads exactly as before, the
  value verbatim; its currency is never inferred from the columns it is computed from.
- **With no registry to read** (`ViewRegistry.series`, `ViewRegistry.recheck` and `seriesOf`, called
  with a slice reader alone) the column renders under its table metric's format with no unit:
  `FactBrowseSlice.renderDerived`, where a `C` format shows the number and no symbol (`71,760`), never
  the invariant culture's `¤`. The browse and the `view:` kind read the registry, so they show the
  currency.
- **Server and browser agree.** A view's figure reaches the browser as the server's text. A figure the
  browser derives itself (a slice's population mean) renders with `renderDerived`, which renders a `C`
  format as `N` on .NET and under Fable alike: the slice names a metric's format, not its unit.
- **Citations hold.** A narrative issued while a view figure read `¤71,760` still grounds: the gate
  compares a stated figure with the point's value (`£`, `¤` or a code before the digits all read as
  a currency), the doors past publication admit it, and its certificate, which sealed the old text,
  still verifies. No value, reference or verdict changes.

A host that worked round the `¤` (a custom `"£#,##0"` format on the table metric, or a text
replacement on the series' renderings) removes it: declare the metric's unit as the currency code and
its format as `C0` / `C2`, and register a metric for each computed column that is money.

## Fact vs result vs model artifact

The fact store sits **above** the analysis-result and model-artifact
stores — see [which-store-for-what.md](which-store-for-what.md). The line:

| Store | Holds | Keyed by | Lifecycle |
|---|---|---|---|
| **Fact store** (`IFactStore`) | *assertions* — the numbers an answer quotes | content address `(subject, metric, period, method, inputs)` | append-only, bitemporal, superseded |
| Result store | *computation outputs* — a run's full result payload | result id | replaceable |
| Model registry / fit artifact | *evidence* — a fit's diagnostics + reproducibility key | the fit's composite key | governed artifact |

A fact is an assertion; an artifact is the record of the computation that
*produced* it. A `Fact.Method = Computed(...)` and its `Evidence.ResultRef`
point *at* the artifact — the fact never inlines it. Likewise a `Series`
value references a data-object *version* rather than inlining its points (a
fact is an assertion *about* data, not a copy of it).

## A forecast kept as a fact, and how accurate it was

Forecastness is derived, never declared: a fact is a forecast iff its valid time extends beyond its
transaction time (`Period.To > AsOf`, `ForecastFacts.isForecast`). A declared forecast's `fcst:` reference
([grounded-narratives.md](grounded-narratives.md), "Declared forecasts") is transient; a deployment that
wants its forecasts kept and tracked opts in with `FactsComposeOptions.ForecastFacts = true` beside
`NarrativeForecasts` (alone it is refused by name). The `forecast` tool then takes `assert: true` and
declares the write beside its read, and the forecast is asserted through the spec-tool door's batch, read back
and judged at the tool-result door, as an asserted pipeline result is:

- one `Computed` fact per period ahead, of the series' **own** metric and subject, so the actual that lands
  later is a competing fact of another method;
- the method `Computed("toolup.facts.forecast", "<name>@<version>", "asOf=<as-of>;history=<from>..<to>")`: a
  forecast made from another as-of is another lineage, so earlier forecasts stay current beside later ones;
- the value in the metric's own units; the history's facts as its inputs (`fact:<id>`) and the `fcst:` reference
  as its result; a prediction interval kept as the confidence (the level, and `interval:<lower>..<upper>`);
- a period ahead that has already ended is refused, since it would not be a forecast once asserted.

A series never reads an asserted forecast as history: it never fills a gap, and never competes with the
actual it predicted in a later fit. Other readers of the metric see the forecast as a competing method, as D19
surfaces every competitor; a metric with a declared `CanonicalMethod` keeps its method-less reads on the actuals.

**Accuracy is a query.** `ForecastAccuracy.query` takes one declared forecast, one series and an as-of range,
and pairs each forecast fact made in the range with the actual that landed for its period: the current head of a
lineage that is not a forecast, read through the disclosure gate at the caller's surface. The error is the
declaration's measure (MAE in display units, MAPE as a percentage), each pair's and the mean's rounded once at
the declared places. An actual that has not landed is `Awaiting`, never interpolated; a revised actual
supersedes and the accuracy follows the head; two competing actuals are `Contested` until a method is named;
one the caller may not see is `Withheld`, by id. A forecast that kept an interval says whether the actual
fell inside it.

## The method a derived table's run declares (Phase 1040)

A declared fact table ([fact-tables.md](fact-tables.md)) writes every cell as a fact whose `Method`
is the **table's** lineage — `Computed(producingOperation, "v<schemaVersion>", tableId)` — so the
table's facts never merge with another producer's. When the table is *derived* (a run computes its
rows from uploaded inputs by some derivation), the run can also say **which** derivation, and at
which version, by declaring a method when it opens:

```fsharp skip=fragment
let options =
    FactTableRunOptions.none
    |> FactTableRunOptions.withInputs [ "sha256:" + fileHash ]
    |> FactTableRunOptions.withMethod (DeclaredMethod.create "trade.derive" "v1")

let! run = writer.OpenRun(scopeId, "trade-daily", options = options)
```

Every fact the run writes, absences included, then names that method in its evidence:
`DeclaredMethod.ofEvidence fact.Evidence` is `Some { MethodId = "trade.derive"; MethodVersion = "v1" }`,
and `DeclaredMethod.describe` renders it for a citation (`trade.derive v1`). A fact's evidence now
names the method as well as the inputs (`InputHash.named`) — what it was computed *from*, and *how*.

**The method is evidence, not identity.** It is stamped as one token, `method:<id>@<version>`, among
the fact's input hashes. That puts it in the fact's **content address** but not in its **lineage
key** (L3), which is exactly the pair of properties a re-derivation needs:

- a run by another method (or another version of one) writes *new* facts — never an idempotent skip
  that would leave the old method's name on an unchanged value;
- those facts stay in the table's one lineage, so they **supersede** what the earlier method wrote
  for the same subject and period, exactly as a same-method run does. Re-deriving a table never
  leaves two current facts behind.

That is the difference from D19's competing methods above: two *producers* computing one
`(subject, metric, period)` are two lineages; two *derivations of one table* are one lineage whose
facts say which derivation wrote them. A run that declares no method writes byte-for-byte what it
wrote before (GP 11), and its facts name none. The token is never in the `InputHash` form, so
`InputHash.named` never reads it as an input.

Both writers honour it: `DefaultFactTableWriter` over any `IFactStore`, and the delegate writer,
which keeps the method beside the run (`_delegate-tables/methods/<runId>.json`, only when declared)
and stamps every row it mints under that run. A method whose id or version is empty, contains
whitespace or a control character, or whose id contains `@`, is refused at open with
`FactTableRunOptionsRefused`. The laws are in `IFactTableWriterContract.provenanceTests`, bound to
every implementer. Migration: [`1040-fact-table-run-method.md`](../migrations/1040-fact-table-run-method.md).

## What a declared table is for: its description

A declaration says what a table holds: its level, columns, grain, cadence and disclosure. It does not say what the
table is *for*. The module knows that, and `ServerModule.describeFactTables` lets it declare it beside the declaration:

```fsharp skip=fragment
ServerModule.create "trade"
|> ServerModule.declareFactTables [ countryTable ]
|> ServerModule.describeFactTables [
    {
        TableId = "trade.country"
        Description = "Daily trade by market and country, from the order header extract, excluding cancelled orders."
        Columns = [ "orders", "Orders placed, counted once per order header." ]
    }
]
```

- **Its own record, keyed by table id.** `FactTableDescription` is a separate record, not a field on
  `FactTableDefinition`. So every existing full-literal declaration, including a generated `FactTables.fs`, compiles
  and behaves exactly as before. A column left out of `Columns` is undescribed.
- **Prose, never a figure.** The rule is the one `MetricDefinition.Context` carries. A number belongs in a fact,
  where it is bitemporal, superseded and disclosure-classified. A description is read by anything that resolves the
  registry, and the disclosure gate never sees it.
- **Refused at compose, by name.** A description naming a table no module declares, or a column its table does not
  carry, stops the composition. So does a table or a column described twice. The message names the module, the
  table and the column (`ServerApp.factTableRegistry`, the registry `run` registers).
- **One read path.** The composed `IFactTableRegistry` also implements the optional capability
  `IDescribesFactTables`. `FactTableRegistry.tryDescription` probes for it, so a registry without it simply has no
  descriptions. The browse's `GetTable` and the model's fact tools resolve the same registry
  (`FactBrowseHandler.factBrowseDeps`). `FactTableDetail.Description` and each `FactTableColumnView.Description` carry
  the text, and the table page shows it under the title, with each column's description as its hint.
- **On the listing too, bounded and filtered.** `FactTableListing.Description` carries the same text, so the table
  select can offer it as an alias. Both reads apply one rule, `FactBrowseApi.describedFor`: a table none of whose
  columns is `Surfaceable` (each `Internal` or `Restricted`) serves no description on either read, because nothing it
  holds may reach the browse's door unqualified. The listing's bound is `FactBrowseApi.MaxListingDescriptionLength`,
  120 characters. A longer description is left off the listing whole, never cut, and the detail carries it in full.
  So every listed description, and every alias derived from one, is the declared text. 120 characters holds a
  one-sentence statement of what a table is for, such as the 93-character example above. A paragraph belongs on the
  detail.

Migration: [`1150-fact-table-descriptions.md`](../migrations/1150-fact-table-descriptions.md).

## What a subject and its levels mean: their description

A subject declaration gives an id, a name and level labels. It does not say what "spend band" or "shopper type" is,
what a "site" is in this deployment, or that a `geography` path reads site, market, country. The module knows, and
`ServerModule.describeSubjects` lets it declare that beside the declaration, on the same rule as a table description:

```fsharp skip=fragment
ServerModule.create "trade"
|> ServerModule.declareSubjects [ geography ]
|> ServerModule.describeSubjects [
    {
        SubjectId = "geography"
        Description = "Where a sale is booked: each site sits in one market, each market in one country."
        Levels = [ "site", "A single trading outlet." ]
    }
]
```

- **Its own record, keyed by subject id.** `SubjectDescription` is not a field on `SubjectDefinition`, so every existing
  declaration compiles unchanged. A level left out of `Levels` is undescribed.
- **Prose, never a figure.** The same rule as above: a number belongs in a fact, where it is superseded and
  disclosure-classified.
- **Refused at compose, by name.** A description naming a subject no module declares, or a level its subject does not
  carry, stops the composition, as does a subject or a level described twice. The message names the module, the subject
  and the level (`ServerApp.metricRegistry`, the registry `run` registers).
- **An optional capability, not a wider interface.** `IMetricRegistry` gains no member. The composed registry also
  implements `IDescribesSubjects`; `MetricRegistry.trySubjectDescription` probes for it, so a registry that predates it
  compiles unchanged and its callers see no descriptions.
- **The model reads it where it already looks.** `list_metric_coverage` adds `description` and `levelDescriptions` (the
  described levels, root to leaf) to a hierarchy that has them. A hierarchy without a description serialises exactly as
  before, with the fields absent rather than null.

Migration: [`1150-fact-table-descriptions.md`](../migrations/1150-fact-table-descriptions.md).

## Preflight names what is undescribed

A description is optional, and an optional field nobody is told about stays empty. A deployment that declares twenty
metrics with no `Context` gets discovery tools that report names and units only, and nothing says so. Composing the fact
store (`FactsCompose.withOptions`) therefore registers one preflight validator, `fact-declarations-described`
(`FactDeclarationsValidator`), that names what is undescribed:

- **Three kinds, one finding.** Each registered metric without `Context`, each declared fact table without a
  description and each subject without a description, grouped by declaring module, with a count per kind and the one
  registration call each needs (`ServerModule.declareMetrics`, `ServerModule.describeFactTables`,
  `ServerModule.describeSubjects`). A blank text counts as none.
- **Information, never a refusal.** The preflight result type has no informational severity, and a `Warning` would move
  every deployment that has not described itself to `Warned` on its readiness report. So the finding is logged at Info
  through the composed `ILogger`, and the validator answers `Ok`. It cannot stop a start.
- **Nothing to say, nothing said.** A fully described deployment, or one that declares no metric, table or subject,
  logs nothing. Nothing changes at runtime.
- **Module names come from the registry.** The composed `IMetricRegistry` also implements the optional capability
  `IAttributesDeclarations`, which `MetricRegistry.tryRegistrations` probes for. A registry that does not carry it is
  still audited; its metrics and subjects are listed under one group, `(module not recorded)`.
- **Order-independent.** The validator reads the registries and the logger from the service collection when preflight
  runs, so it does not matter whether modules are added before or after the fact store is composed.

## Disclosure at birth

Every fact carries a `Disclosure` from its first assertion (plan D14).
Defaults: a fact whose metric is a registry-declared metric is
`Surfaceable`; an undeclared intermediate is `Internal`. Classifying at
birth is what makes a retrofit (reclassifying every fact ever asserted)
unnecessary.

Enforcement at the egress choke points has since shipped. Nine surfaces
are gated, enumerated by the `FactEgressSurface` DU and checked through
the single `IFactDisclosureGate` seam — no choke point re-implements the
predicate:

| Surface | What it gates | Shipped |
|---|---|---|
| `FactRetrieval` | fact resolution into retrieval results / prompt context — default-deny, so the model never *sees* a denied fact ("see but don't say" is not a mode) | Phase 525 |
| `FactToolResult` | a fact-reading AI tool returning facts to the model as a tool result | Phase 525 |
| `FactNarrativePublication` | committing / publishing a fact-referencing narrative to a surfaceable store (KB commit, public-page publication) | Phase 525 |
| `FactExport` | a rendered export leaving the deployment as a document (the Reporting render path); a narrative's citations are withheld as [the one withholding rule](grounded-narratives.md#one-withholding-rule-at-every-door) says | Phase 564.B |
| `FactWebhook` | an outbound fact-event webhook payload — contract-first, so the surface and gate contract landed *before* the emitter and the emitter is born consulting the gate | Phase 564.C |
| `FactPeerEgress` | an answer leaving the deployment across a federation seam to a remote peer — its own door rather than the webhook's, so narrowing what may cross a federation edge does not narrow what may reach a webhook, and an audit row says which one it was | Phase 642 |
| `FactBrowse` | a fact row served to a person browsing the fact tables; a row the viewer may not see is absent from the page, which reports a withheld count and no value | Phase 895 |
| `FactTeamPublication` | a fact table row leaving its team for another team's table under a publication grant; the source team controls what leaves, a `Restricted` fact is decided for the least-privileged viewer of the source team, and a row with any cell denied is absent from the publication | Phase 897 |
| `FactEmail` | a figure leaving the deployment in the body of a transactional email (a scheduled report's digest); closed unless a policy names it, and a `Restricted` fact is decided for the least-privileged viewer, since the audience is the message's recipients | Phase 1248 |

The gate is registered by `FactsCompose` so the tier cannot be composed
without its egress doors armed. Remaining doors (external write-back,
certificates) extend the DU additively, the same way exports and webhooks
did.

**A narrative's door judges every citation, not only its Facts.**
The doors a narrative is served through do not ask `IFactDisclosureGate` about a
narrative's references. Each judges every citation it carries through
`ICitationDisclosureGate`, which the fact tier registers beside this gate. A Fact is
routed to this gate at the door's surface and judged exactly as above; every other kind
is judged by the resolver composed for it. Which doors there are, the surface each
judges at, and what each serves when a citation is not cleared is
[the one withholding rule](grounded-narratives.md#one-withholding-rule-at-every-door).

### Four stages, one read, and an index the writes keep (Phase 1093)

`FactDisclosureGate` decides each fact in four pure stages (`DisclosureStages`),
each with its own tests:

| Stage | Decides from | Answer |
|---|---|---|
| `viewer` | the fact's own classification at the surface, through the resolver; for the viewer when the team-output-visibility facet is composed | the base verdict; `unknown-fact` for an id the scope does not hold, `team-output-visibility-unreadable` for a viewer that cannot be read |
| `purpose` | the declared purpose taxonomy and the ambient claim | a refusal every fact of the check takes, or none |
| `taint` | the scope's disclosure-taint index (never the scope's facts) | the inherited deny, the walk's crossings and contributing parties |
| `budget` | the ledger's answer to the crossings' reservation | the refusal ref of a routine that cannot afford the disclosure |

`FactDisclosureGate.Read` composes them into one `GroundedRead` per fact —
the verdict with what it was decided from (`Taint`, `ContributorScopes`,
`Metric`) — and writes the audit rows in **one step after the composition**
(`DisclosureStages.auditRows`): a `FactDisclosureDenied` row per denial; per
disclosure a `FactDisclosureDeclassified` row per crossing and, when a
contributing party's data left, one `FactDisclosureAccessed` row. `Check` is
the read's verdict projection, so every existing door gets the same answers
and rows it did.

**The taint index.** The walk reads, of each fact, its `Restricted` policies,
its `Computed` operation, its evidence inputs and the `Series` version it
produced (`DisclosureTaintNode`); an edge runs from a fact to the producers of
the versions it cites. `DisclosureTaintIndex` holds those nodes per scope,
keyed by content address. Supersession adds no edge, so a write only adds
nodes (`DisclosureTaintIndex.deltaOf` over the write plan: one node per fact it
stores), and two nodes for one address JOIN (every policy kept, two operations
declassify nothing), which makes applying deltas commutative, associative and
idempotent. One fallback of the old graph is tightened, not kept: where two
facts produced one version, every producer is upstream (the listing used to
pick one, by listing order).

How each store keeps it, read through `IDisclosureTaintIndexSource`:

| Store | Kept as | A check reads | Rebuild |
|---|---|---|---|
| `BlobFactStore` | one blob per scope, `_disclosuretaint/index.json`, written under its ETag where the storage offers one | the `_facts/` listing and the index blob; a listed fact the index lacks is read and recorded, a node of a fact no longer listed dropped | a scope with no index blob: built from its facts once, written, counted (`TaintIndexRebuilds`) and logged |
| `PostgresFactStore` | the `<table>_taint` table, one row per fact, inserted in the fact's own transaction | the ancestry of what it judges (below); where that cannot be answered, the scope's nodes with, in the same statement, whether a stored fact has none (an anti-join, empty once current) | stored facts with no node (every fact on the first read after the upgrade, or rows a bulk path wrote) recorded in one transaction, logged through `Trace`, and the nodes read again |

A schema provisioned without `<table>_taint` (`VerifyOnly`) and any store that
does not offer the index are listed per check, as before. The contract pack
holds every store that offers it to one law: **after any write, the index it
answers equals `DisclosureTaintIndex.ofFacts` over its whole listing**,
superseded facts included.

**A check reads only the ancestry of what it judges, where the store can answer
it.** A walk from a fact reaches the facts it was derived from and nothing else,
so the rest of the index decides nothing. A store may offer
`IDisclosureTaintAncestrySource` beside the index: asked for the facts a check
judges, it answers their nodes and everything upstream of them, or `None` when it
cannot say that the answer is complete. The gate then reads the whole index. A
store never answers in part, because a missing producer would read as a fact
derived from nothing, and be disclosed. `PostgresFactStore` offers it, and
`DelegatedFactStore` offers what the store beneath it answers; `BlobFactStore`
does not, since its index is one blob. The contract's first law is that **for any
set of ids, the walk over the ancestry is the walk over the whole index**, and the
gate's taint packs run over both reads. PostgreSQL finds a fact's producers by an
index over the stored rows themselves, so a row a bulk path wrote is found like any
other, and one without a node sends the check to the whole index, which records it. An
ancestry longer than 10,000 rows (facts and versions) is left to the whole index too,
since a long walk is the slower read. One difference is known. A stored fact that
cannot be read as its own (altered outside the store so that it no longer reads or
no longer gives its id, or still awaiting the id migration), and which has no node,
makes the whole-index read raise. The ancestry read leaves it out unless it reaches
it. A check that takes the whole index for another reason, such as an ancestry over
the 10,000 rows, raises for that row as well. An altered value of a computed or
imported fact, which its id does not cover, is believed by both reads while the
altered text still reads as a fact. The indexes, the measurement and what a
`VerifyOnly` deployment builds are on the
[migration page](../migrations/1778-the-gate-reads-taint-ancestry.md).

**A figure with no node is withheld.** A walk reads a figure the index has no node for as one derived from nothing, so
under a configuration that can taint the gate does not show one: it looks for the node under the figure's id, then in what
the caller handed it (`HeldFactRow.Derivation`: the fact, or a node for a record no fact store keeps), and withholds the
figure under `unknown-derivation` where neither has it, or where the caller's node names a fact nobody has a node for. That
is asked of the figure judged and not of what it was derived from: a stored figure whose evidence names a fact with no
node is judged as before. A record's node may name a fact by its bare id: it names one where the store holds that fact, and
is otherwise a digest of something else, which inherits nothing. A store that answers reads with figures it holds no fact
for offers `IDisclosureTaintFigureSource`, and the gate asks it in place of the two reads above. `DelegatedFactStore` does:
[a cell is judged as the fact it would be](fact-tables.md#a-cell-is-judged-as-the-fact-it-would-be).

### The gate judges facts the caller already holds (Phase 1125)

`IFactDisclosureGate.Check` takes ids and resolves each through the store, so
a door that has just read its facts pays for them twice: once to read them,
once more at the gate. The re-read has one virtue — the verdict is over what
the store holds, and a fact's `Disclosure` is not covered by its content
address, so a fact handed in cannot be verified from its id.

`IHeldFactDisclosureGate.CheckHeld` (Facts tier, beside the id form) trades
that virtue away for in-process callers only. It takes the resolved scope,
the principal, the surface, the ids to judge and **the facts the caller
read**. What the caller vouches for: **every held fact was read from this
scope's fact store, through that scope, during this request.** The verdicts
and audit rows are the id form's — the same taint, viewer, purpose and budget
facets, the same `FactDisclosureDenied` / `Declassified` / `Accessed` rows —
with each id resolved from the held facts instead of the store. An id with no
held fact is denied `unknown-fact`, exactly as the id form denies an id the
scope does not hold, so a door whose read found nothing hands the id with
nothing beside it. Under a taint configuration the taint index is
read as the id form reads it; the held form saves the per-id reads and
nothing else. The row form (`IHeldFactRowDisclosureGate`) takes a `HeldFactRow`
instead of a fact; build one with `HeldFactRow.ofFact`, `ofSurfaceRow` or
`ofContributor`, which say how a gate that walks taint finds what the figure was
derived from.

**In-process only.** A remoting, peer or webhook path never takes it: there
the facts would come from outside the store, and the id form is the only
sound one. That is also why it is not a member of `IFactDisclosureGate`,
which sits below the `Fact` type and has a dozen implementers.

**How a door reaches it.** `FactsCompose.withOptions` registers
`IHeldFactDisclosureGate` as `FactDisclosureGate.held` over the composed
`IFactDisclosureGate` — resolved, not registered beside it, so the two cannot
disagree and `FactsComposeOptions.TeamOutputVisibility`'s replacement gate is the one judged.
The platform gate is its own held form. Any other gate — a deployment's
decorator, a test double — gets its id form behind the held entry: it is
never bypassed, only left without the saving.

The fact browse's four reads ride it (`FactBrowseDeps.Gate` is the held form).
Measured with the browse pack's counting storage (in-memory backend; two
table runs over 200 SKUs, two months; each read warm):

| Read | Store reads | Before: downloads | After: downloads |
|---|---|---|---|
| `QueryRows`, a page of 10 | 10 | 20 | 10 |
| `QuerySeries`, 100 points | 100 | 200 | 100 (0 since Phase 1126: the chart reads and judges rows) |
| `GetRunMovers` | 32 | 52 | 32 |
| `GetFact`, with its chain | 4 | 6 | 4 |

### A figure derived from facts and never stored is decided as a derived fact

A forecast is a figure the server computes from facts and never stores, so the
taint walk has no node for it. The gate gives it one: `IDerivedFigureDisclosureGate`,
which the platform gate implements, judges a figure's inputs and records its
release. `DisclosureTaint.analyzeDerived` walks the figure as a node carrying no
policy of its own, whose evidence names each input as a `fact:` entry and whose
operation is the figure's, so it is decided exactly as a stored fact computed
from the same facts by the same operation would be.

**The admission rule.** Every input is judged by what a figure derived from it would
inherit. An input that taints the figure, whether the surface withholds it or permits
it, is admitted to the figure when a declassification routine is declared for the
figure's operation and clears every policy the figure would inherit from it, through
`DisclosureTaintConfig.routineClears` and nothing else (`DisclosureStages.derivedInput`);
otherwise the figure is withheld under the ref the same figure stored as a fact is
denied under (the permitted case: [a figure inherits the restriction of an input its
surface permits](#a-figure-inherits-the-restriction-of-an-input-its-surface-permits);
the ref and the row: [a refused figure is refused as the stored fact
is](#a-refused-figure-is-refused-as-the-stored-fact-is)). Of the
inputs the surface withholds, only one withheld by taint its own derivation carries, or
by its own `TaintPropagating` policy, can be admitted. One withheld as `Internal`, under a
`Plain` or an unregistered policy, for its purpose, for its viewer or by a budget
is withheld exactly as the id form withholds it: a `Plain` policy taints no derived
fact, so a fact computed from such an input discloses while a figure read from it
directly stays refused.

**The crossing is recorded.** At each surface that admitted an input, the figure's
walk is budgeted (`DeclassificationBudgetGate.reserve`, where budgets are composed)
and audited by `DisclosureStages.auditRows`, as a disclosed fact's is: a
`FactDisclosureDeclassified` row per crossing and a `FactDisclosureAccessed` row
where a contributing party's data left, both naming the figure (a forecast's
`fcst:` reference) as the disclosed fact. A budget that refuses withholds the
figure under its own ref. An input the surface withholds still writes its own
`FactDisclosureDenied` row, as before; one it permits writes none of its own, and a
figure refused for a restriction it would inherit writes one naming the figure.

**Every door asks through one function.** `DerivedFigure.judgeAt` judges the inputs
at each surface a door names and `DerivedFigure.record` records the release; the
`forecast` and `forecast_with_model` tools and the grounding gate's re-score of
each call them, with the operation `toolup.facts.forecast`
(`NarrativeForecasts.FactOperationId`). A gate that does not implement the entry (a
deployment's decorator, a test double) is asked in the id form and admits no input
at all ([a gate decorator offers the entry or refuses](#a-refused-figure-is-refused-as-the-stored-fact-is)),
so it is never bypassed. A deployment that declares no
routine for the operation sees nothing change. The forecast side of the rule:
[grounded-narratives.md](grounded-narratives.md#a-forecast-over-an-input-its-surface-withholds).

### A routine can name the versions of its operation it clears

A `DeclassificationRoutine` names an operation, and a method behind one operation
changes: a forecast method is re-declared at a new version, a model line is promoted
again. `DeclassificationRoutine.Versions` lets a routine clear only the versions an
operator has reviewed. Each entry is matched exactly against the version a fact was
computed at, the second field of `Computed(operation, version, params)`. For a
forecast that is the method's name and version, `<name>@<version>`
(`ForecastDeclaration.methodVersion`): a declared forecast's declaration name and
version, a model-backed forecast's line and promotion.

**The rule is one predicate.** `DisclosureTaintConfig.routineClears config routine
version policyRef` decides every crossing, in the stored-fact walk, in a derived
figure's admission and in `AssemblyTaint.declassify`:

- an empty `Versions` clears at every version, so a routine declared before the field
  existed decides as it did;
- a routine that names versions clears a policy only at a version it names, and never
  where the version is unknown;
- the version is necessary and never sufficient: a party-scoped policy is still cleared
  only when the routine's `AcceptingScopes` names the party.

A crossing records the version it cleared at (`TaintCrossing.OperationVersion`), and the
`FactDisclosureDeclassified` row names it (`OperationVersion`, empty when the walk saw no
single version).

**The index records the version.** A fact's node in the derivation index records the
version it was computed at (`DisclosureTaintNode.Versions`), so a walk read from the
index decides as one over the facts. A node persisted before the index recorded versions
reads as recording none: an unnarrowed routine decides there as before, and a narrowed
routine clears nothing there until the store re-records the node. On the blob store,
delete the scope's `_disclosuretaint/index.json` and the next read rebuilds it from the
facts; on Postgres, delete the scope's taint-node rows and the next read re-records them.

### A composition can declare a routine

A host composed by hand registers its routines in code, with its policies, as one `DisclosureTaintConfig`
(`DisclosureTaintConfig.ofLists`). A host composed from a composition declares them there: forge's composition
profile, from version 8.5, has a `declassificationRoutine` node
([`spec/composition-profile.md`](../../spec/composition-profile.md), §P3.26), and a composition may declare one per
operation. Its members are the record's fields in order:

- `operation`, from a closed vocabulary whose one token is `forecast`, the forecast operation
  (`NarrativeForecasts.FactOperationId`, `toolup.facts.forecast`). The general pipeline evaluation,
  `fuaran.compute.pipeline`, is deliberately not in it: its version is the evaluator's, so a routine a composition
  declared for it would clear every pipeline a caller composes. A deployment that has reviewed its pipelines still
  registers that routine in code;
- `rationale`, recorded verbatim on every crossing the routine clears, and never blank;
- `acceptingScopes`, the contributing parties that accept the routine, each the `contributorScope` of a policy the
  composition declares;
- `versions`, the versions it clears, a forecast declaration's `<name>@<version>`. Absent, every version.

**What it clears** is what this section's predicate clears, and nothing more: a fact or figure computed by the declared
operation, at a version the routine names, is released from each policy it inherits that the routine clears, so a
party-scoped policy still needs its party in `acceptingScopes`. A forecast over inputs restricted under a
`taintPropagating` policy is then released where every policy it inherits is cleared, and audited as any crossing is. A
composition that declares no routine registers none, so its derived facts are decided exactly as before the profile
moved. The profile refuses a second routine for one operation, a blank rationale, a blank, empty or repeated entry, and
an accepting scope no declared policy carries (§P4.115–§P4.118).

### A figure inherits the restriction of an input its surface permits

A `TaintPropagating` policy's `PermitSurfaces` says where a fact classified under it may
be shown; its mode says that whatever is derived from that fact inherits the policy. A
fact computed from such an input is therefore withheld at that surface unless a
routine clears it, and a figure derived from the same input is decided the same way:
`DisclosureStages.derivedInput` judges every input by what a figure derived from it
inherits, not only an input the surface withholds.

- An input the surface discloses and that carries no taint and is no
  `TaintPropagating` source is `Disclosable`, and asks no walk.
- An input that taints the figure is `Declassified` when the routine declared for the
  figure's operation clears every policy the figure inherits from it, at the figure's
  version, through `DisclosureTaintConfig.routineClears`. Otherwise it is `Withheld`
  under the ref the same figure stored as a fact is denied under, so a party that did
  not accept the routine, or a routine narrowed to another version, refuses it
  ([a refused figure is refused as the stored fact is](#a-refused-figure-is-refused-as-the-stored-fact-is)).
- An input the surface withholds is judged exactly as before.

`DeclassifiedInput.InputWithheld` tells the two admitted kinds apart: `true` for an
input the surface withholds itself, `false` for one it shows whose taint the routine
cleared for the figure. Every admitted input, of either kind, is walked by
`DerivedFigure.record`, so its crossing is budgeted and audited as the stored fact's
would be. Only an input the surface withholds has its value kept out of what a door
states about it.

A configuration that cannot taint (`DisclosureTaintConfig.isTaintInert`: no
`TaintPropagating` policy, no contributor scope, no routine) decides every figure as
before, writes the same rows and never reads the taint index; a test pins it against
the verdicts and rows of the gate's own id form. The cost of the walk is paid only where an input is disclosed and the gate
walks taint at all, one index read per judgement, shared with the read.

The forecast side:
[grounded-narratives.md](grounded-narratives.md#a-forecast-over-an-input-its-surface-permits).
Recipe: [`docs/migrations/1553-forecast-inherits-permitted-taint.md`](../migrations/1553-forecast-inherits-permitted-taint.md).

### A refused figure is refused as the stored fact is

A figure refused because it would inherit a restriction that nothing clears is refused
under the ref, and with the row, that the denial of the same figure stored as a
`Computed` fact of its operation and version carries.

- **The ref.** The gate walks the figure once, over every input, as a node of the
  figure's operation at its version (`DisclosureTaint.analyzeDerived`), and decides it
  with the stored fact's taint stage (`DisclosureStages.taint`): a party that did not
  accept the routine is named as the stored fact names it
  (`DisclosureContributorScope.unsatisfiedRef`, `multi-party-unsatisfied:<party>`),
  and otherwise the nearest policy the figure keeps. Every input withheld for the taint
  it passes on to the figure, whether the surface shows it or withholds it, is refused
  under that ref (`DisclosureStages.derivedInput`'s `figureRef`). An input withheld for
  anything else (`Internal`, a `Plain` or an unregistered policy, its purpose, its
  viewer, a budget) is refused under its own ref, as before.
- **The row.** At each surface where it refuses so, the gate writes one
  `FactDisclosureDenied` row for the figure, carrying the ref, the contributing parties
  and the unsatisfied parties the stored fact's denial carries. A refused figure is
  never computed, so it has no id, and the gate is not told its metric: the row names
  `derived:<operation>@<version>` (`DisclosureStages.refusedFigure`) in place of a fact
  id, and an empty metric. An input the surface withholds keeps its own denial row
  beside it. A released figure's rows name its own reference, as before, and so does
  the denial a refusing budget writes at its release.
- **The differential.** A test releases each case as a forecast and as the stored fact,
  over one store, and compares the verdict, the ref and every denial, crossing and access
  row about the figure, with the subject's id and the denial's metric masked.

**A gate decorator offers the entry or refuses.** A gate that does not offer
`IDerivedFigureDisclosureGate` is asked in the id form, which decides each input by its
own disclosure and cannot see what a figure inherits from an input it discloses. So
`DerivedFigure.judge` refuses every input such a gate discloses, under
`DerivedFigure.UnjudgedRef` (`derived-figure-unjudged`), and every input it withholds
under that gate's own ref: no figure is admitted through it. A decorator over the
platform gate that is to serve forecasts offers the entry by forwarding both members to
the gate it wraps; a gate of a deployment's own that judges no taint offers it by
answering each input with its id form's verdict and recording nothing.

### A composition can count a routine's crossings

A routine clears; it does not count. A crossing it clears once it clears every time, so a routine with no budget releases
through it without limit, and the budget gate charges only a routine whose operation a `DeclassificationBudget` names. A
host composed by hand declares those in code (`DeclassificationBudgetConfig.create`, on
`FactsComposeOptions.DeclassificationBudgets`). A host composed from a composition declares them on the routine: from
profile version 8.6 a `declassificationRoutine` may carry a `budget`
([`spec/composition-profile.md`](../../spec/composition-profile.md), §P3.26):

- `countedCrossings`, the ceiling: how many disclosures through the routine each contributing party may be charged for
  in one epoch, from 1 (`DeclassificationCharge.CountedCrossings`);
- `epoch`, when each party's count starts again: `perpetual` (the default, `PerpetualBudget`), `daily` or `monthly`;
- `withholdCharge`, whether a disclosure the gate denies is charged: `charged` (the default, `WithholdCharged`) or
  `free`.

Each reduces to `DeclassificationBudget.countedCrossings` with `withEpoch` and `withWithholdCharge`, and the budgets of
every routine that declares one are gathered into the one `DeclassificationBudgetConfig` the gate reserves and settles
through: a crossing is reserved before the verdict and settled after, and an exhausted ceiling and an unreadable ledger
both deny. There is no epsilon charge in the profile: `ChargedEpsilon` needs the noise mechanism a routine draws from,
and a deployment that has one still declares that budget in code. Nor does the profile state a reservation's lifetime,
which is the host's (forge's default, fifteen minutes), or the ledger, which the host composes: an
`InMemoryPrivacyBudgetLedger` counts per process and starts again at a restart, so a deployment that claims the ceiling
across restarts or replicas composes a durable one, such as `BlobPrivacyBudgetLedger`, and never one that records
nothing: a budget declared over `NoPrivacyBudgetLedger` binds no ceiling, and the preflight warns once at startup
(validator `fact-declassification-ledger`). A routine that declares no budget is decided exactly as before the profile moved. The profile refuses a budget
whose ceiling is not a count string from 1 (§P4.119), and an epoch or a withhold charge outside its vocabulary
(`token-unregistered`).

## What the fact browse lets a resolver set (Phase 1162)

The browse (`FactBrowseView`, module `FactBrowseLinks.ModuleId`) is the client module every grounded deployment
composes, so the instructions a user types about it, such as "open the category table", are the first worth resolving
without a model turn. Since Phase 1164 its Tables page and its Table page are Fuaran-UI trees, lowered through the
shell's tree seam, and what an instruction may set is read off those trees (`Fuaran.UI.Operability.derive`). Nothing in
this SDK declares a field for it.

**The table is the one control a tree names.** Both pages carry the select named `table`, labelled "Table":

| On the tree | What it is |
|---|---|
| Node name | `table`, a `Select` |
| Options | one per listed table (after the metric filter), each option's value and label the table id |
| Value | `Model.SelectedTable`, when that table is listed |
| Change | `Action.Dispatch (OpenTable tableId)` |
| Phrasings | the derived `set table to {value}` and `change table to {value}`, the read `what is table`, and the declared `open {value}`, `open the {value} table` and `show the {value} table` |
| Aliases | each listed table's description (`FactTableListing.Description`), lowered and without its closing punctuation, as an alias of that table. An alias that two tables share, or that spells a table id, is dropped, so it names neither table |

An instruction resolves only when one of those phrasings matches it whole and its value is a listed table id or alias,
so "open the costs table" sends `OpenTable "costs"`, "open the daily sales table" sends `OpenTable "daily_trade"` when
`daily_trade` is described as "Daily sales.", and "bring up the costs numbers" resolves to nothing. A description
containing the words "and" or "then" is split into clauses by the resolver, so it does not work as an alias. Keep a
description that should be spoken to a short noun phrase. On the Tables
page the page's own dispatch also shows the Table page after an `OpenTable`, as the listing's links did; on the Table
page the change opens the chosen table in place. A host that operates the derived affordance through the module's
dispatch rather than the tree's sets the selection and leaves the page where it is.

**Each page is named.** The Tables page's root is a group labelled "Fact tables" and the Table page's a group labelled
"Table", beside the module's declared pages (`TablesRoute`, `TableRoute`, `RowsRoute`), so a host can tell which page a
derived control is on.

What else the browse holds, and what sets it, is unchanged and is not on a tree yet:

| Selection | Held in | Set by | Values |
|---|---|---|---|
| The metric filter | `Model.MetricFilter` | `FilterByMetric metric`, `ClearMetricFilter` (the Tables page's "Show all tables" button) | the listed tables' metrics |
| The ranking | `Model.RowQuery` | `RowsRequested query` (the Rows page, still Feliz) | the selected table's metrics, `TopOfRanking` or `BottomOfRanking`, a subject prefix, a page |
| The run history page | `Model.Runs` | `RunsPageRequested page` (the Table page's run history, a React island in its tree) | a page index |
| The opened fact | `Model.Fact` | `OpenFact factId`, `CloseFact` | a fact id from a page of rows |

**The day is the Table page's second control.** When the selected table has committed runs it can be read as of, the
Table page carries the select named `day`, labelled "Day":

| On the tree | What it is |
|---|---|
| Node name | `day`, a `Select`, clearable |
| Options | one per day in `FactTableDetail.RunDays`, the UTC days a run of the table committed on, newest first, each written `yyyy-MM-dd` |
| Value | `Model.Day`, when it is one of those days. With none chosen, the placeholder "Current run" shows |
| Change | `Action.Dispatch (ChooseDay (Some day))`; clearing it dispatches `ChooseDay None` |
| Phrasings | the derived `set day to {value}`, `change day to {value}`, `clear day` and `what is day`, and the declared `as of {value}` and `show the table as of {value}` |

A chosen day is a whole page: the detail (`IFactBrowseApi.GetTableAsOf`), the drill-down (`FactRowQuery.AsOfDay`) and
the population figures beside it are all read as the table stood at the close of that UTC day. The page then states
the day it is reading. The as-of rules are set in the read contract, not in the client:

- **A day must be one of the table's `RunDays`.** Any other day is refused, naming the table and the day.
- **A `Replace` table has no days.** It keeps only its latest run, so its `RunDays` are empty, the page has no day
  select, and an as-of read of it is refused. A store whose history for the table is approximate (a delegated
  `Replace` table) refuses an as-of population read on its own error channel. No read answers an as-of with the
  current run.
- **A slice holds current heads,** so a request read as of a day goes to the server page by page
  (`FactBrowseSlice.coversRows` is false for it). Clearing the day returns to the held slice.
- **No day chosen is today's browse.** `GetTable`, `QueryRows` with `AsOfDay = None`, and opening a table all read
  the current run, as before. Opening another table, or opening a fact, drops the day.

Two things an instruction might name are not controls here:

- **A level.** A table sits at one declared level (`FactTableListing.Level`), which both pages show. It is a property
  of the table, not a choice.
- **Switching to the browse.** The module declares no phrasing such as "go to the fact browse". Moving between
  modules and between the module's pages is the shell's navigation, over the pages the module declares by name
  (`TablesRoute`, `TableRoute`, `RowsRoute`) and the page groups the trees name ("Fact tables", "Table"). A phrasing
  declared here would be a second, module-local spelling of what the shell's navigation already derives from those
  names.

The move from the Feliz pages:
[`1164-the-fact-browse-renders-as-a-fuaran-ui-tree.md`](../migrations/1164-the-fact-browse-renders-as-a-fuaran-ui-tree.md).

## The numbers a chat answer may state beside its Facts

The chat answer gate admits a number by one of a closed list of classes, tried in order, and records the class on the
verdict, the stream event and the audit row. Facts are the evidence the classes are measured against:

1. **Not a quantity claim** — a date, a time of day, a year a temporal word introduces, a period label, an ordinal, a
   list marker, a heading's or section's number. The same digits counting a noun are a figure.
2. **A grounded value** — a Fact in scope's value, at the precision the number states.
3. **An additive derived total** — a total a fact tool computed from Facts all in scope, for a metric whose `RollUp` is
   `Additive`, within the declared tolerance.
4. **A registered citable reference** — the value of a `<kind>:<id>` reference a tool returned, resolved current
   through the deployment's `ICitableReferenceKind`, on the terms the narrative grounding gate applies. A kind read
   only under a resolved scope (`IScopedCitableReferenceKind`) is asked in the turn's scope, at the tool-result
   surface. A published model output is one: see
   [A modelled figure in a chat answer](#a-modelled-figure-in-a-chat-answer).
5. **A declared comparison** — a difference, percentage change, ratio or share re-derived from two Facts in scope with
   the same metric, or from a Fact and an additive total it is an input of, within half a unit in the number's last
   stated place.
6. **The instruction echo** — a whole number the user's message states, counting the same noun.
7. **The structural count** — the distinct subjects the answer's grounded values cite, or the items or rows of a list
   or table in the answer or in the turn's tool results.

A number no class admits is unverified. Under `Strict` it is withheld whether or not Facts were in scope; under
`Annotate` a number is footnoted only when Facts were in scope and none matched it. The instruction echo, and the
grammar that reads a whole number and the noun it counts, are the ones the narrative grounding gate uses
(`GroundingGrammar`), so the two gates give a sentence the same verdict on them. The chat gate admits a structural
count on a first answer; a narrative admits one only at its repair loop's late stage, because a narrative can be
repaired and a chat answer is not.

**What this does not claim.** A number whose value equals a Fact in scope verifies whatever the sentence attributes it
to; the chat gate checks values, not attributions. A grounded narrative's figure cites a reference that resolves to
the value it states, which also checks what the figure is attributed to. The classes, their labels and their limits
are in [`docs/ai/api-reference.md`](../ai/api-reference.md#the-answer-gate-the-numbers-it-admits-by-class).

### A modelled figure in a chat answer

A published model output reaches the assistant through `query_modelled_facts`, which prints each record with its
`mfact:<id>` reference. The answer gate checks a modelled figure the way a grounded narrative does: it reads the
record the reference names again, and compares the stated number with it.

- **Where the kind comes from.** `FactsCompose.withModelledFactTools` registers the `mfact:` reference kind
  (`ModelledFactQueryTool.citationKind`) beside the two tools. A deployment that does not compose the tools has no
  such kind, and its gate treats a modelled figure as unverified, as before.
- **How a reference is read.** The kind is read only under a resolved scope (`IScopedCitableReferenceKind`), so the
  gate asks it in the turn's own scope, not by a scope id. The record comes from the modelled fact store, and must be
  its own record (its id recomputed from its members, the model's provenance among them). It is judged at the
  tool-result surface by `ModelledFactDisclosure.check`, the same judgement the tools apply. The value is compared at
  the precision the answer states it to, against the record's value and its rendering under the metric registry.
- **A withheld record admits nothing.** A record the reader may not see resolves nothing: no figure is verified by it
  and no rendering of it enters the turn. A record in another scope, an id that does not resolve, and a composition
  with no modelled fact store resolve nothing either.
- **What is not checked.** A modelled figure verifies at any run mode: `frozen`, `extendedPreview`, `refitPreview`
  and `promoted` are all admitted, and the grounding gate admits them the same way. The tools print the run mode
  beside the value. The gate verifies values, not attributions, so a modelled figure stated as an observation still
  verifies.

## Composition

### A root states its facts configuration once

A composition root states everything the fact tier composes as one `FactsComposeOptions` value, and
`FactsCompose.withOptions` composes it: the fact store (where `ServerConfig.Stores.FactStore` enables it, or where
`EnableStore = true` turns it on), and every field over it. `FactsComposeOptions.defaults` composes the store alone,
and every field defaults to absent.

```fsharp skip=fragment
ServerApp.empty
|> ServerApp.withStorage blob
|> ServerApp.addModules [ salesModule ]
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        FactTableWriter = true
        DelegateFacts = [ "sku-sales" ]
        ToleranceTriggers = [ revenueMoved ]
        TeamOutputVisibility = Some(TeamOutputVisibilityDeclaration.create TeamVisible [ TeamVisible; TeamAdmins ])
        PipelineProfile = Some profile
        Methods = Some methods
}
|> ServerApp.run
```

The value is the whole configuration, so a test can construct it, compare it and assert on it, and three things follow
from composing it once:

- **The order is fixed.** The fields apply in one order whatever order the record is written in: the store and its
  replacement (`StoreImplementation`), the gate's facets (`DisclosurePurposes`, `DeclassificationBudgets`,
  `DisclosureFanOut`), the table writer, the decorations over the store and the writer (`DelegateFacts`,
  `CoverageNarratives`, `DeliveryTrigger`, `ToleranceTriggers`, `TeamOutputVisibility`), the services over them
  (`FactPublication`, `FactImport`, `CoherenceChecks`), the tools (`NarrativeCalculations`, `NarrativeForecasts`,
  `PipelineProfile`, `SpecTools`, `Methods`, `DatasetModels`, `FactTables`), the `WithholdingSurfaces`, and the
  `GroundingEnvelopeSeal` last, so the seal covers everything the options compose. No field has to be "inserted
  after" another.
- **A contradiction is refused once, by name.** `FactsComposeOptions.refusals` reads the record as a whole: a
  `DeliveryTrigger` or `ToleranceTriggers` with no table writer (`FactTableWriter` or `DelegateFacts`),
  `ForecastFacts` with no `NarrativeForecasts` (it decides which `forecast` tool those declare), a malformed
  tolerance trigger or visibility declaration, a tool declared twice. `withOptions` raises the first, as a typed
  `CompositionRefused` naming the field (`FactsComposeOptions.DeliveryTrigger`), before anything composes. A
  deployment without the fact store composes nothing and refuses nothing.
- **The store composes once.** A later `withOptions` composes only its own fields over the store an earlier one
  composed, and reads what that one composed (a writer it bound admits a later trigger). That is how a companion
  builder adds to a root's options: `PresentationCompose` names its `WithholdingSurfaces`. A store replacement is the
  exception and goes first: `PostgresFactStoreCompose.withPostgresFactStore` sets `StoreImplementation`, which composed
  after a call that declared `DelegateFacts` or `CoverageNarratives` is refused, because it would discard the store
  they decorate; compose it before the root's options. `DelegateFacts` is declared once: a second call that declares
  it is refused; put every delegated table in one list.

The `FactsCompose.with*` functions each set one field and are obsolete;
[`docs/migrations/1159-factscompose-options.md`](../migrations/1159-factscompose-options.md) has the map and the codemod
that rewrites a chain.

`ServerConfig.Stores.FactStore` (default `FeatureMode.Disabled`) is the introspectable
slot the composition manifest / composable-surface descriptor report as
the resolved fact-store kind. Compose the store today via
`BlobFactStore.create` (over any `IBlobStorage`, auditing to `IEventStore`). The default
is blob-backed, append-only, and stateless between calls — distributed-ready
by construction (the content-addressed id makes concurrent writes
idempotent), and it indexes its own point reads above a threshold (see
[How the blob store serves a point read](#how-the-blob-store-serves-a-point-read-phase-890)).
A large deployment swaps in the indexed implementation,
[`ToolUp.FactStores.Postgres`](#the-indexed-store-toolupfactstorespostgres-phase-888),
behind the same six-rule-audited `IFactStore` contract.

### Facts reach the model two ways, and only one needs the model's consent

There are two doors, and they are armed by different things:

- **The tool door.** `query_facts` / `query_metric_population` /
  `list_metric_coverage` / `list_fact_tables` / `aggregate_metric` — the model asks, and gets an answer. Reliable,
  but it fires only when the model thinks to reach for it. **Armed by**
  composing the fact store AND the AI tier: the store declares the tools,
  and only the AI companion's composition registers them.
- **The push door.** Each user turn is compiled into a
  `RetrievalRequest.FactClause` by the answer planner, resolved ahead of
  vector search, and merged into the prompt ahead of the similarity
  chunks under the verbatim-quoting contract. A question naming a
  registered metric and subject therefore arrives with its facts already
  in context — no tool round-trip, and nothing for the model to decide.
  **Armed by** three things together: the fact store, a RAG app (whose
  retrieval pipeline picks up the fact resolver and the clause planner),
  and a **question compiler** for the planner.

Composing the store on its own therefore arms neither door fully: with no
AI tier the tools are never registered, and with no compiler the planner
refuses every question, so the push door is dormant.

#### The table listing: the model sees what tables exist before it asks

`list_metric_coverage` reports by metric. `list_fact_tables(table?)` reports by table: which metrics sit together, in
which hierarchy, at which level and grain, refreshed how often and when last. A model asked for "the top four countries
for orders" learns from it, before it plans, whether any table holds orders at the country level. It is declared by the
same knob as the other fact tools (the fact store `FactsCompose.withOptions` composes, through `NarrativeGrounding.factTools`, the one list
the grounded narrative also offers), server-resident, declaring `ReadFacts`.

- **What it returns per table.** The id and description; the hierarchy, the level and the path of levels from the
  root to it, each with its description; each metric column with its id, name, unit, display format, `Context` and
  column description; and the grain, refresh cadence, history mode, row count, last committed run, freshness and the
  latest run's outcome. With `table`, one table; an unknown id is refused by name.
- **One projection, over the browse reads.** `FactTablesTool.project` reads the tables through the browse's
  `listTables` / `getTable` (and `FactBrowseHandler.detailOf` beside each listing row) under the request's scope, and
  adds the registry's declarations. It returns a typed `FactTableView` list, which the tool serialises and which a
  prompt fragment can render; it is not a second read of the store.
- **Declarations and counts, never a value.** The bound `list_metric_coverage` keeps.
- **Disclosure, at `FactToolResult`.** Each metric column's first drill-down page (`queryRows`, the table's own method
  lineage, `CoverageTool.DisclosureProbeK` rows) is judged by the gate fixed at the tool-result surface; the rows are
  dropped where they are read. A table with some disclosable sampled fact is described, naming on the table and the
  column the policies anything sampled was withheld under. A table whose sampled facts are all withheld is reported as
  existing, with its id, `withheld: true`, the restricting policies and a reason, and nothing more. A table whose
  committed rows carry no value that could be checked is withheld, saying so; a table with no committed row has
  nothing to withhold and is described. The sample is a floor, not a proof, as coverage's probe is.
- **A small level names its members.** The level a table's rows sit at lists its members' names when it holds at most a
  declared cap of distinct members; a deployment declares the cap as `FactsComposeOptions.FactTables` (default 20,
  `MemberCap = 0` turns it off, `FactTablesOptions.membersOff`); the options are captured at composition, never read from
  the container per request. On that level's entry of `path` the result carries a
  `members` block: `listed: true` with `names` (ordinal-sorted), `count` and `unlisted`, or `listed: false` with the
  `count`, the `cap` and why only a count is given. Names, never values: a member is a subject identity. The model is told
  to use a listed name as it is, and to find a member of a level above the cap by ranking.
- **Member names are an egress of their own.** They are read the way a drill-down is, each metric column's ranking paged
  under the request's scope and judged by the gate fixed at `FactToolResult`. A member is listed when some fact of it was
  admitted; the rest are counted in `unlisted` (withheld by policy, or carrying no rankable value), with the policies
  facts of the level were withheld under, and never named. A level above the cap, or one whose ranking could not be read
  to its end within the ranking ceiling, reports its count and no name. A withheld table gets no member read. The count
  is the largest distinct-member count any one column reports, so it is a floor. `FactTablesTool.projectWith cap`
  returns the same typed projection with the members filled for a caller that renders it (`project` names none).

#### The roll-up: a total the answer gate can check

The model never adds figures itself. `aggregate_metric(metric, subject_hierarchy, group_by_level, path_prefix?,
period_from?, period_to?, as_of?)` sums one metric by group, on the server, from facts the disclosure gate admitted.
It is declared by the same knob as the other fact tools (the fact store `FactsCompose.withOptions` composes, through
`NarrativeGrounding.factTools`, which the grounded narrative offers too), server-resident, declaring `ReadFacts`, and
built on `FactTool.define`.

- **What a group is.** `group_by_level` is one of the hierarchy's declared level labels. The members are the subjects
  at that level, read once through `IFactStore.QueryPopulation` under the request's scope, and each member's group is
  its own segment at that level; every segment above it is collapsed. Under `[ "site"; "category" ]`, grouping by
  `category` sums each category across every site, and `path_prefix` narrows to one site.
- **Only what adds up is summed.** The metric's `RollUp` must be declared `Additive`. A metric declared
  `NonAdditive`, or declaring no roll-up, is refused by name with its declaration; so are an unregistered metric, an
  unknown hierarchy and an unknown level (the refusal lists the declared levels).
- **Disclosure first, at `FactToolResult`.** Every member passes the gate before anything is summed. A group with a
  withheld member is reported withheld with its member count, never as the sum of the disclosed remainder: a partial
  sum is a different number wearing the same label. A group whose every member is withheld is counted
  (`hiddenGroupCount`) and never named, since its label is part of a withheld subject's identity. Withheld members are
  also counted by policy ref.
- **Refused rather than approximated.** A group whose members cover more than one period, or in which one subject
  holds two competing values (no canonical method declared), is refused with the reason. A population larger than one
  read returns (`PopulationQuery.MaxTopK`), or holding members with no single value (an absence, an interval, a
  series), refuses the whole request, because no read can say which group such a member belongs to.
- **What a total carries.** Its canonical rendering under the metric's `DisplayFormat`, its member count, the one
  period its inputs cover, `inputFactIds`, and each input's id, subject and rendering. The ceiling mirrors the
  population read's (`requestedTopK` / `effectiveTopK` / `truncated`). The typed shapes are `AggregateQuery`,
  `AggregateResult`, `AggregateGroup` and `AggregateRefusal` in `ToolUp.Facts.Core`, so a client can render them.

#### Tool results are in the answer gate's scope

The numeric-fidelity gate verifies an interactive answer against the facts in its turn's scope. That scope is the
facts fact-first retrieval surfaced AND the facts the turn's fact tools returned: every result, in this turn, of a
tool that declares `ReadFacts`, read by `AnswerVerifier.toolResultFacts` exactly as the model was shown it. A FACT is
an object carrying a `factId` and a `rendering` (the shape `query_facts` and `query_metric_population` print); a
DERIVED value is an object carrying a `rendering`, a `metric` and `inputFactIds` (the shape of an `aggregate_metric`
total). A withheld fact is never either: the gate decides whether a tool prints a rendering at all, so a refused fact
is in the result as an id and a policy. The grounded narrative's own scope is unchanged.

A derived value verifies a number only when every input is itself a fact in the same scope, the metric is declared
`Additive`, and the number equals the total at its apparent precision within the declared tolerance. The verdict then
carries the inputs (`VerifiedNumber.DerivedFrom`), and the audit row's `CitedFactIds` includes them, so the audit chain
reaches the facts, never the tool that summed them.

#### The render tools: the model asks for a chart, not a number (Phase 1132)

Beside the fact tools, two more let the model *show* facts rather than quote them:
`render_chart` (a trend, a breakdown or a comparison) and `render_table`. The model writes a
[presentation request](#from-a-series-to-a-chart-the-presentation-builders-phase-1129), never
a row. The server reads the series it names through the browse's series read and draws the
block with the presentation builders. It answers the record form a tool result can carry
(Phase 1131): a text summary the model reads, and the block the assistant message carries.

- **Judged at the tool-result door.** The read is gated at `FactToolResult`, where every
  fact tool's result is judged, never at the browse door, so an operator who narrows what
  the model may be shown narrows these too.
- **Refused by name.** A malformed request, an unknown table, metric or subject level, and
  a kind the other tool draws are each refused with a sentence naming what to repair. Each
  tool's description says the ids come from the deployment's standing context, as
  `query_facts` says of its own.
- **The model reads counts, never values.** The summary names the kind, the metric, the
  table, the canonical period, the title, how many points were read and how many were
  withheld under which policy. The values are in the block, which the user sees. A withheld
  point is a count in the summary and is never drawn.
- **A denied principal gets a refusal, not an empty chart.** When no point of the read
  carries a number the caller may be shown, the tool attaches nothing and says why.

They live in their own package, `ToolUp.Facts.Presentation.Server`, because they bring the
Fuaran-UI dependency; `ToolUp.Facts.Server` stays free of it. They are composed explicitly
onto the AI options, beside the three: each takes and returns the pair `ServerApp * AIOptions`, because
a tool rides `AIOptions.AIAnsweringTools` while its gate reads the deployment's config and its endpoint
belongs to the deployment. They arm only with the fact store and the AI
companion. A deployment that does not compose them has neither tool and no new dependency:

```fsharp skip=fragment
let app, ai =
    (app, AIOptions.create factory providerProfile)
    |> PresentationCompose.withRenderTools

app |> AICompose.withAI ai |> ServerApp.run
```

The tools take table, metric and level ids they cannot list, so a deployment names its fact
tables in the assistant's standing context. Migration recipe:
[`docs/migrations/1132-render-tools.md`](../migrations/1132-render-tools.md).

#### `evaluate_pipeline`: the model writes a computation, not a number (Phase 1145)

The render tools draw a fixed shape. `evaluate_pipeline` lets the model group, derive, rank
and reshape: it names one [view slice](#a-view-reads-once-and-refines-locally-the-view-slice-phase-1127)
(a table, a period range, an optional subject prefix and metric set) and writes a
`Fuaran.Compute` pipeline over it, as data. The server evaluates the pipeline. The model
never types a figure into the result, and the result's figures never reach the model.

- **The slice is the gated slice.** The executor (`PipelineTool.answerWith`) reads through
  the browse's own slice read under the caller's resolved scope and principal, judged at
  `FactToolResult`. The cell cap is checked before the gate, and the gate judges every cell
  before anything is evaluated, so no table is ever built from ungated facts. A slice with
  no fact, or with every cell withheld from the caller, is refused: a denied principal gets
  a refusal, never an empty table.
- **The pipeline is static-checked, then evaluated by the reference evaluator.** Each step
  is decoded at its position (`DataFrameCodec`), so a malformed step is refused naming it.
  `join`, `union`, `intersect` and `except` are refused because the slice is the only source.
  A parameter or `now` is refused because nothing is bound and no clock is pinned. The walk
  (`SchemaWalk`) refuses a step reading a column its input lacks, and a step after which
  the output columns cannot be named (`pivot`). The pipeline is then evaluated with
  `DataFrame.evalPrepared` over the prepared slice, with no source resolver. A result over
  the slice's cell cap is refused naming the cap and suggesting a `limit`.
- **The withheld rule.** A withheld cell is a null the evaluator would skip, so a sum over
  it is a partial sum wearing the whole's label. The walk derives each output column's
  lineage: the slice columns its values depend on. Any output column whose lineage reads a
  metric with a withheld cell in the slice is **withheld**: its cells are null, and the
  result reports it with the count by policy. The lineage is conservative. A step that
  decides which rows survive (`filter`, `distinct`, a `groupBy`'s keys, a `limit` after a
  `sort`) joins every later column's lineage, because a list of the subjects whose revenue
  passed a threshold is partial when one revenue is withheld. A count of rows over the
  same groups stays intact. To answer in full, the model narrows the slice to a region with
  no withheld cell and evaluates again. (`SchemaWalk` exposes no lineage, so the walk lives
  in the tool. It is total over the closed `Transform` and `ColExpr` unions, and a column
  it cannot attribute reads every slice column.)
- **The record.** The result table in the column codec, its row count and column names,
  the withheld report, the pipeline's canonical form and hash
  (`IncrementalCodec.pipelineHash`), the slice's run stamp and read time, and the admitted
  fact ids the lineage read, capped at `PopulationQuery.MaxTopK`.
- **Shown, never retyped.** The summary the model reads (`PipelineTool.summary`) names the
  shape, the columns and the withheld report, and never a cell value. A figure the model
  restated in prose would carry no fact id, so the numeric-fidelity gate would treat it as
  unverified. The tool's description says so: present the result, retype nothing.

**Composed in the answering form, beside the render tools.** `PresentationCompose.withPipelineTool`
(in `ToolUp.Facts.Presentation.Server`) registers `evaluate_pipeline` through the record-form funnel
the render tools use. It is opt-in, idempotent, and arms only with the fact store and the AI
companion; a deployment that does not call it registers no pipeline tool and mounts no endpoint:

```fsharp skip=fragment
let app, ai =
    (app, AIOptions.create factory providerProfile)
    |> PresentationCompose.withRenderTools
    |> PresentationCompose.withPipelineTool

app |> AICompose.withAI ai |> ServerApp.run
```

The executor runs unchanged. The model reads its summary, and the assistant message carries one
**pipeline block** part (`PipelineBlock.Kind`, `"pipeline"`). The part persists the request and never
a row: its provenance carries the slice spec and the canonical pipeline in the tool's own argument
shape, plus the pipeline's hash and the run stamp, the fact ids the lineage read and the withheld
report. Its node is the grid's frame, the title and column names with no row. No cell value is
persisted, and none reaches the model.

**A reader's panel computes the block again.** The conversation panel sends the part's request to
`IPipelineBlockApi.Evaluate` (`/api/_facts/pipeline-block/*`, mounted by the same compose call). The
server runs the same executor over the same slice read for the signed-in reader, judged at
`FactBrowse`, the door every other fact a reader is shown passes. The panel draws the result as a
static grid. A withheld column's cells are empty and the column is named with its count by policy.
Where the reader's result differs from the recorded one, the panel says how: a run committed since,
more or less withheld, different facts read. A reader the policy denies every cell to gets a
refusal, never an empty grid. Migration notes: [`docs/migrations/1145-pipeline-tool.md`](../migrations/1145-pipeline-tool.md)
(the executor) and [`docs/migrations/1156-pipeline-tool-composed.md`](../migrations/1156-pipeline-tool-composed.md)
(the composition).

#### The pipeline profile: the grammar the assistant writes in (Phase 1147)

The tool's description teaches the `Transform` and `ColExpr` algebra in one paragraph. A model that
has not seen a `window` step's field names guesses them, and every guess costs a refused call. A
deployment can instead register a **pipeline profile**: the verbs, expressions, binary operators and
functions its assistant may write, and per verb the fields a step of it may write. It is the
[language profile](../migrations/1138-language-profile.md)'s mechanism, applied to computations, so the trade
between prompt size and what the model can write is the deployment's to make.

```fsharp skip=fragment
let profile =
    match PipelineProfile.register PipelineProfile.defaultProfile with
    | Ok registered -> registered
    | Error refusals -> failwithf "%A" (refusals |> List.map PipelineProfileRefusal.describe)

let app =
    app
    |> FactsCompose.withOptions { FactsComposeOptions.defaults with PipelineProfile = Some profile }

let prompt =
    SystemPromptBuilder.promptFragments
        (Some logger)
        [ PromptFragment.create profile.Description profile.Fragment ]
```

- **The vocabulary is the codec's.** Every name is a wire spelling read off `DataFrameCodec`'s own
  encoding of an example of each case (`PipelineProfile.knownSteps`, `knownExpressions`,
  `knownOperators`, `knownFunctions`, `knownFields`). Registration refuses an unknown verb, expression,
  operator, function or field by name (`PipelineProfileRefusal`), so a profile cannot name a spelling
  the decoder does not know.
- **The default profile** (`PipelineProfile.defaultProfile`) admits `filter`, `project`, `derive`,
  `groupBy`, `sort`, `limit` and `window`; `col`, `lit`, `binary`, `coalesce`, `case`, `cast`,
  `isNull`, `in` and `apply`; every binary operator; and the arithmetic and string functions (not the
  host-rounded `exp`, `ln` and `log10`, nor the date functions). It admits no `join`, no set operation,
  no `param` and no `now`. Widen or narrow it with `withSteps` / `withoutSteps`, `withExpressions` /
  `withoutExpressions`, `withOperators` / `withoutOperators`, `withFunctions` / `withoutFunctions` and
  `withFields`. No profile can admit `union`, `intersect`, `except` or `predict` (they read another
  source), or `param` and `now` (nothing binds them), except that the model switch,
  `PipelineProfile.withModels`, admits `fit` and `predict`, a `predict` reading a model fitted over the
  request's own table. It is off by default; an exploratory prediction is a computation, not a forecast
  ([grounded-narratives.md](grounded-narratives.md), "Seasonal and event forecasts"). The two seeded
  verbs, `kmeans` and `bootstrap`, run only under a profile that names them
  ([below](#the-seeded-steps-a-clustering-and-a-resampling)).
- **The fragment is rendered once**, at registration: one line per admitted verb and expression with
  its wire spelling and an example, then the operators, the functions and any narrowed fields. Every
  example decodes through `DataFrameCodec` and encodes back to the same bytes, which a test holds. The
  AI tier serves it through `SystemPromptBuilder.promptFragments`, the seam the language profile's
  fragment also uses (`PromptFragment.ofLanguageProfile`), and boot logs each fragment's size. The
  default fragment is 2,746 bytes, about 690 tokens at four characters a token.
- **The profile is the grammar.** With a profile registered, `evaluate_pipeline` reads every pipeline
  against it before any fact is read (`PipelineProfile.admit`). A verb, expression, operator, function
  or field outside it is refused naming the step, the case and what the profile admits
  (`PipelineRefusal.OutsideProfile`), so the model's correction is one call:

  > `evaluate_pipeline refused the request: step 3 uses the verb 'pivot', which this deployment's pipeline profile does not admit; the verbs it admits are 'filter', 'project', 'derive', 'groupBy', 'sort', 'limit', 'window', so rewrite the step with those.`

  The answering form (`PipelineAnsweringTool`), the asserting form and a reader's re-run read the
  profile the deployment registered. With no profile, the full algebra is read but for the two seeded
  verbs, which are refused by name.
- **A join only through a relation check.** A profile admits `join` only with a relation check
  (`PipelineProfile.withRelationCheck`): a function from the caller and the join step
  (`PipelineJoin`: its position, the request's table, the joined table, the keys and the kind) to
  admit or refuse with a reason. Registration refuses `join` without one. The walk asks the check about
  every join step and refuses a join it refuses, in its own words (`PipelineRefusal.JoinRefused`),
  before anything is read. A join names another fact table by its id (a `Ref` source); a table written
  into the pipeline is refused. The joined table is read through the same gated slice read, over the
  request's period range and subject prefix, every metric of it. A joined table whose every cell is
  withheld is read rather than refused, and its columns are withheld. Withholding propagates through
  the join's lineage: the keys of both sides join the row lineage, and a right column reads its own
  joined column, so a withheld cell on either side withholds exactly the columns that read it. A
  pipeline with a join is evaluated and never asserted. The first check is the dataset model's
  ("joins along declared relations only").

The measurement behind the default: over fourteen scripted analysis pipelines, the full algebra
refuses two (a `pivot`, a parameter) and the default profile six (also `distinct`, `ln`, `not` and
`unpivot`). A scripted turn does not read the prompt, so this is the cost side only: what the profile
refuses of an unchanged script. Whether the fragment lowers a live model's refusal rate is measured
with a live provider. Migration note: [`docs/migrations/1147-compute-profile.md`](../migrations/1147-compute-profile.md).

#### The seeded steps: a clustering and a resampling

`kmeans` clusters rows over named features, and `bootstrap` resamples rows, or whole units of them, and
computes aggregates over every resample. Both draw at random from a seed the step must state, on a
generator pinned in the evaluator, so one pipeline over one slice answers the same bytes on every host.
The seed is part of the pipeline, so it is part of the pipeline's hash: another seed is another
computation, and an asserted figure's method names which.

A deployment opts in by naming the verbs in its profile. The default profile admits neither, and where
no profile is registered, or in a registered view, both are refused by name:

```fsharp skip=fragment
PipelineProfile.defaultProfile
|> PipelineProfile.withSteps PipelineProfile.seededSteps
|> PipelineProfile.register
```

**What each output is to the pipeline.** Neither step reads another source: the slice stays the only one.
`kmeans` reads its group keys and every column its features read. `bootstrap` reads its group keys, its
`cluster` column and every column its aggregates read, a weight included. "The draws' columns" below are
the group keys and whatever decided the order of the rows, because the draws walk the rows in order.
Whatever decided which rows survive joins every column's lineage, as after any step.

| Output | One row per | Columns that restate the step | What the other columns read |
|---|---|---|---|
| `kmeans`, `assignments` | input row | none | `cluster`: every feature and the draws' columns. Each input column keeps its own lineage |
| `kmeans`, `centres` | group and cluster | `cluster` | the centre's coordinates, `size` and `withinSS`: every feature, because all the features place a centre together, and the draws' columns |
| `kmeans`, `summary` | group | `k`, `restarts`, `seed` | `iterations`, `withinSS`, `converged` and `silhouette`: every feature and the draws' columns |
| `bootstrap`, `replicates` | group and replicate | `replicate` | an aggregate's column: that aggregate's columns, the `cluster` column and the draws' columns |
| `bootstrap`, `summary` | group and aggregate | `aggregate` | `estimate`, `std_error`, `lower` and `upper`: every aggregate's columns, the `cluster` column and the draws' columns, because one column holds them all |

A group key keeps its own lineage. A column that restates the step holds the step's own literals, so it
reads only the keys and what decided the rows.

**No output is local to a subject**, even grouped by one. Each group draws the stream its position among
the groups names, so a subject's figures move when a subject before it enters or leaves the slice, its own
facts unchanged. An asserted figure therefore names every fact its column reads as an input, never the
subject's own alone.

**How the release rules apply.** No rule is added for these steps.

- The gate has judged every cell of the slice for this principal before a step draws from it, so a row of
  `assignments` shows nothing a row of the slice does not, and a replicate, however many times it repeats a
  row, holds only cells the principal may read.
- The [withheld rule](#evaluate_pipeline-the-model-writes-a-computation-not-a-number-phase-1145) reads the
  lineage in the table: a column that reads a metric with a withheld cell is withheld, and the others
  stand. A count over the resampled rows stands beside a withheld total.
- A withheld cell is null, and a clustering refuses a null feature, as a resampling's summary refuses a
  replicate with no value: the evaluation fails by name (`EvaluationFailed`) rather than answer a partial
  figure. Filtering the nulls out first makes every later column read the metric, so every column is withheld.
- The result cap (`ResultOverCap`) bounds `assignments` and `replicates` like any result. A `replicates`
  table another step reduces is bounded by the cost below instead.

**What a seeded step may cost.** The steps before a seeded step are evaluated, and the step is measured over
the rows they leave it, before it runs. The steps of one verb are counted together over the pipeline:

| Verb | What is counted | The bound |
|---|---|---|
| `kmeans` | rows by features by clusters by restarts by the most passes, and, for a `summary` with a silhouette, every pair of a group's rows by features | `PipelineTool.MaxClusteringReads`, 1,000,000,000 |
| `bootstrap` | rows by replicates by aggregates, and, for `replicates`, the cells of the table it answers | `PipelineTool.MaxResamplingReads`, 5,000,000 |

Over either, the request is refused (`EvaluationFailed`) naming the step, the count and the bound. Each bound
is a second or two of one core. They differ because one value of a distance is an addition and a
multiplication, and one value of a resample is a cell gathered and folded. A longer computation belongs to a
job, not to a tool call.

**Seeds and counts are literals.** A seed, a `k` or a replicate count written as a parameter is refused as an
unbound parameter, and a step with no seed does not decode, so it is refused as malformed at its position.

**A model pipeline has a profile of its own.** The pipeline a model is fitted by
(`ComputeFitModelProvider`, whose specification ends in a `fit`) may carry one seeded `bootstrap` step
before the fit, under a `ModelPipelineProfile` given to the provider. It is kept apart from the assistant's
profile, so admitting a resampling to one never admits it to the other:

```fsharp skip=fragment
let provider =
    ComputeFitModelProvider(datasets, artifacts, Some(ModelPipelineProfile.bootstrapUnder [ 20270101L ]))
```

`bootstrapUnder` fixes the seeds in advance, which leaves no seed to choose by its result;
`bootstrapUnderAnySeed` admits any. `ComputeFitModelProvider.request` carries the seed the pipeline states,
and the fitted model's composite key records it. A seed the profile does not admit, any seed where the
provider has no profile, a seed the request and the pipeline do not both state, and zero, which the key
reads as no seed, are refused by name (`ComputeFitRefusal.SeedNotNone`). The step runs again over the rows a
score is given, from the same seed, as a grouping before a fit does, so a score has one prediction per
resample. A `kmeans` step is refused under every profile: it would number its clusters afresh over the
scored rows, and the coefficient of a training cluster would be read for another.

#### Asserting a result: a derived figure becomes a fact (Phase 1146)

A figure the pipeline computes is shown and never retyped, so it can appear in no answer and no
grounded narrative. The grounding gate's rule for a derived figure (a margin computed from revenue and
cost; see [grounded narratives](grounded-narratives.md)) is that it is asserted as a fact first, with a
`Computed` method naming its inputs. Derived assertions apply exactly that rule: they satisfy it rather
than relax it, and no arithmetic runs inside a gate.

A deployment opts in with one line beside the pipeline tool:

```fsharp skip=fragment
let app, ai =
    (app, AIOptions.create factory providerProfile)
    |> PresentationCompose.withPipelineTool
    |> PresentationCompose.withDerivedAssertions

app |> AICompose.withAI ai |> ServerApp.run
```

The tool then declares an `assert` argument (`column`, `as_metric`, `level`) and the write it may make
(`WriteState "_facts"`) beside its read, so a tool policy that admits no writes refuses it at compose.
Without the line the argument is absent from the declaration, and a request carrying it is refused
(`AssertionNotOffered`).

- **One fact per result row** (`PipelineAssertion.draft`). The subject is the row's key: a result
  column that copies the slice's `subject` or `subject_path`, resolved against the slice's rows at the
  slice's level, which is the level the request must name. The period is the slice's range. The value
  is the column's number. The method is `Computed("fuaran.compute.pipeline", <the Fuaran.Compute.DataFrame
  version>, <the pipeline hash>)`, so the pipeline keys the lineage: re-running after an input moved
  supersedes, and an unchanged re-run is idempotent.
- **Each fact names its inputs.** Its evidence lists every slice fact the row was computed from as
  `fact:<id>` (`FactInput`). Where the pipeline is subject-local, those are the facts of the row's own
  subject. That means every aggregation keeps the subject among its keys, every window partitions by it,
  no `limit` precedes an aggregation, no step is [seeded](#the-seeded-steps-a-clustering-and-a-resampling),
  and the column reads no ranking or row position. Otherwise they are
  every fact the column reads. Both are supersets of what the value depends on, never subsets. A row
  whose value reads no fact is refused: its inputs cannot be named.
- **Refused by name:** a column the result lacks; a withheld column (its values are partial); a
  non-numeric column; a column through a host-rounded function (`exp`, `ln`, `log10`, a non-integer
  power), which two hosts may differ on in the last place; a metric that is not registered, or not
  registered with `ProducingOperation = Some "fuaran.compute.pipeline"`, so the assistant never asserts
  a source metric; a level other than the slice's; a result whose rows name no subject or one subject
  twice; and a row with no value or more inputs than `PipelineAssertion.MaxInputs`.
- **Disclosure is the join of the inputs' labels.** A derived fact is `Surfaceable` in its own right.
  The taint walk reads the facts its evidence names as a computed lineage, so a `TaintPropagating`
  restricted input taints it at every door. A declassification routine registered for
  `fuaran.compute.pipeline` is the one thing that clears it.
- **One audited batch.** The drafts are written through `IFactStore.AssertBatch`. The facts are read
  back and judged at `FactToolResult`, and the text the model reads carries each fact's id, subject
  and rendering (or the withholding policy) and the receipt's digest. The answer gate reads those
  facts from the turn's tool results, so a figure the model quotes verifies against the fact. The
  grounding gate resolves a citation of it like any other fact.

A derived metric is registered before it is asserted, with its display format and roll-up:

```fsharp skip=fragment
{ Id = "site_total"; Name = "Site total"; Unit = "GBP"; Dimensionality = "currency"
  Direction = HigherIsBetter; DisplayFormat = "N2"; Staleness = UntilSuperseded
  ProducingOperation = Some PipelineAssertion.OperationId
  CanonicalMethod = None; RecomputePolicy = None; RollUp = Some(Additive 0.01m); Context = None }
```

Migration note: [`docs/migrations/1146-pipeline-assertion.md`](../migrations/1146-pipeline-assertion.md).

#### A tool of your own over the same door: spec in, Facts out (Phase 1273)

`evaluate_pipeline` is one instance of a pattern: the model writes a closed, hashable **spec** over
one gated slice of one fact table; the server checks it before any fact is read and refuses by name;
it evaluates it over the cells the gate admitted; the user sees the result and the model retypes
none of it; and rows that name a subject, a metric and a period can be asserted as facts whose
method names the spec's hash. `SpecTool` (in `ToolUp.Facts.Server`) is that pattern's door, written
once, and a deployment's own spec tool supplies only what is particular to its spec:

| Field of `SpecTool<'Spec, 'Refusal, 'Result>` | What the tool supplies |
|---|---|
| `Decode` | the JSON arguments to the slice and the spec (`SpecTool.sliceOf` reads the standard slice arguments, `SpecTool.sliceParameters` declares them) |
| `Validate` | the static checks, run before any read; every refusal found is returned together |
| `Evaluate` | the evaluation over the gated slice (`SpecRead`: the slice, when it was read, the registry, and `Read` for another table through the same gate) |
| `Hash` | the spec's canonical hash, which every asserted fact's `Computed` method names |
| `Project` | the result as the door reads it (`SpecResult`: the table, its shape, the withheld report, and the rows declared as facts) |
| `Summary`, `OfDoor` | the text the model reads, and the door's refusals as the tool's own |

The door owns the rest: the argument parse, the slice read under the caller's scope and principal at
`FactToolResult`, the refusal of a slice with no fact or with every cell withheld, the cell cap
(`FactBrowseApi.MaxSliceCells`), and the assertion write. Rows the result declares
(`SpecResult.Facts`) are checked (each metric must be registered as produced by the tool's
`OperationId`, each row must name its input facts, at most `SpecTool.MaxInputs`), minted with
`Computed(OperationId, Version, Hash spec)`, asserted as one audited batch, read back and judged at
`FactToolResult`. **A result that declares no row is a block only and never a fact.** The result
budget is the definition's, applied by the AI tool registry like every tool's.

**Refusals the model can repair.** The tool's refusal type implements `ISpecRefusal` (`Name`,
`Remedy`, `Admissible`), and the door frames every answer one way: one refusal as
`<tool> refused the request: <remedy>.`, several as
`<tool> refused the request for N reasons: (1) …; (2) ….`, so a model repairs every fault the
validator found in one call. The door's own refusals are `SpecDoorRefusal`. `PipelineRefusal`
implements the interface, and its door cases read exactly as they did.

`SpecTools = [ FactsComposeOptions.specTool tool ]` declares a tool beside the fact tools, as a string-returning tool on
`ServerApp.AITools`; it arms where the AI companion is composed and refuses a second tool of the
same name. `evaluate_pipeline` is `PipelineTool.specToolUnder profile`, behaviour-preserving: its
refusal text, summary, block part and asserted facts are unchanged.

**What the door does not carry yet: the block part.** `evaluate_pipeline`'s block part
(`PipelineAnsweringTool`, Phase 1156) persists the request and is drawn again by re-running it under
the reader's gate, so it is a function of the pipeline spec and its own re-run endpoint, not of the
result alone. A deployment's spec tool registered through `FactsComposeOptions.SpecTools` answers text; a block part
for it needs a spec-generic block request and re-run, which is not built here. Migration note:
[`docs/migrations/1273-spec-tool-pattern.md`](../migrations/1273-spec-tool-pattern.md).

#### Method cards: one tool per registered method, and the method profile (Phase 1275)

A **method card** describes one analytical method: its identity (id, version, the hash of the definition
it binds to, its package and how reproducible it is), its meaning, when it applies (named preconditions,
when it does not, the alternatives, and whether choosing it is a judgement), its signature (the tool name,
each typed argument with its default, the data roles and the seed, plus the refusals its evaluator may
answer), its outputs (tables, diagnostics with their healthy ranges, and warnings), how its result is
read, how it is shown by default, and worked examples. The card is the published `Fuaran.MethodCards`
package's `Card`, and what forge generates from it is the package's generators' (both below).

A deployment binds each card to what runs it and registers the set with `MethodRegistry.register`:

| Binding | What it is for |
|---|---|
| `MethodTool.bind card evaluator` | a card read from a package, or built in code by another component, with a `MethodEvaluator` that component supplies: the definition hash it implements, the preconditions it checks before any read, and the evaluation over the gated slice |
| `MethodTool.ofSpecTool card definitionHash grammar tool` | a card over an existing spec tool, which keeps its own decoding, validation and evaluation; the card's id and version are the tool's operation and version |
| `PipelineCard.binding profile asserting` | `evaluate_pipeline`, the first card, generated from the shipped declaration |

Registration refuses, each by name and all together, and registers nothing: a repeated id or tool name
(`describe_method` included), a card the specification refuses, a default of another kind than its
parameter, a parameter named like a slice argument, a definition hash the binding does not implement, a
condition name that is not an identifier or that the door already refuses with, a condition whose
statement or remedy is not one line, a check for a precondition the card does not declare, and a card
whose tool definition or prompt fragment the package does not generate (`MethodRegistrationRefusal`).

What registration generates for each card, so nothing is written twice:

- **One spec tool**, declared by the card's generated tool definition after the slice arguments. A call
  is refused by the package's validator, each refusal by the specification's name with the path it is
  at, and under a card condition's name where a check or the evaluation fails. Every refusal is a
  `MethodRefusal`, an `ISpecRefusal`. The answer names the method, the result envelope with no table,
  the evaluator's summary, the diagnostics with their healthy ranges and the reading rules, never a
  figure.
- **Facts under the card's identity.** Rows the result declares are asserted through the door as
  `Computed(card id, card version, parameter hash)`, the method the result envelope's Fact projection
  names. The metric must be registered as produced by the card id.
- **The method profile.** One prompt fragment, rendered once, with an entry per card: the package's
  generated entry (what it answers, what it assumes, when it applies and when it does not, what to use
  instead, whether the choice is a judgement, how to read the result), then the grammar its tool reads
  its spec under where it has one. The examples are not in it. The profile is the tool list: a card not
  registered is neither in the fragment nor callable.
- **`describe_method`**, which answers a card's full text on demand, the examples included.

Compose it as `FactsComposeOptions.Methods`, which declares every tool beside the fact tools
and refuses a name already declared, and serve the fragment through the AI tier's fragment seam, whose
builder reports its size at boot:

```fsharp skip=fragment
let methods =
    match MethodRegistry.register [ PipelineCard.binding (Some pipelineProfile) false; meanBinding ] with
    | Ok profile -> profile
    | Error refusals -> failwith (refusals |> List.map MethodRegistrationRefusal.describe |> String.concat "; ")

app
|> FactsCompose.withOptions { FactsComposeOptions.defaults with Methods = Some methods }

SystemPromptBuilder.promptFragments (Some logger) [ PromptFragment.create methods.Description methods.Fragment ]
```

A registration with no card has an empty fragment and no tool, and `promptFragments` serves an empty
fragment as nothing, so a deployment that registers none sends the prompt it sent before. Under a
pipeline profile the pipeline card's entry carries the profile's fragment, so a deployment serving the
method profile does not serve the pipeline profile's fragment beside it. `PipelineCard.binding` binds
the text-answering form; a deployment composing the presentation tier's block-answering
`evaluate_pipeline` keeps that registration and does not register the pipeline card, whose tool name
`FactsComposeOptions.Methods` would refuse as already declared. Migration note:
[`docs/migrations/1275-method-registry.md`](../migrations/1275-method-registry.md).

#### The card is the published specification's: `Fuaran.MethodCards`

The card a method registers by is the published
[`Fuaran.MethodCards`](https://www.nuget.org/packages/Fuaran.MethodCards) package's `Card`, the .NET reference
implementation of the [method card specification](https://github.com/Fuaran-Data/fuaran-method-cards), pinned once in
`Directory.Packages.props` (`FuaranMethodCardsVersion`). Forge holds no card type of its own: the bindings
(`MethodTool.bind`, `MethodTool.ofSpecTool`, `PipelineCard.cardOf`, `ViewRegistry.card`) take and build the package's
`Card`, and a card is read from text with `CardCodec.read` and named by `CardHash.ofCard`, the hash the tool
definition the specification generates for it (`ToolDefinition.generate`) cites.

- **An argument is typed, not a schema.** A parameter's `ParameterType` is an integer or a number with optional
  bounds, a boolean, or a string with optional admitted values, and its default is a `DefaultValue` of the same kind.
  The tool schema the assistant reads is the package's, generated from the type. A call outside the bounds is
  refused before any read as the specification's `ArgumentOutOfRange`, carried by `MethodRefusal.Specification`
  with its path (`call.<name>`).
- **The data roles and the seed are the signature's.** A card that declares roles gets one `roles` argument mapping
  each role to its column (a list of columns where the role binds many), one member per declared role; a card that
  declares none gets no such argument. `describe_method` names the seed a card declares.
- **A judgement names its argument, its evidence and its condition.** A call that sets the judged argument without
  the evidence argument is refused under the condition's name, and the method profile says what a judgement needs.
- **Which outputs become facts is the evaluator's.** A card's outputs are its tables, its diagnostics (with the bands
  that read a diagnostic's value) and its warnings. The derived metrics a method asserts are
  `MethodEvaluator.Asserts`, and `describe_method` lists them beside the bands.
- **The specification decides validity.** Registration runs the package's `Rules.check` and refuses a card it
  refuses as `MethodRegistrationRefusal.CardInvalid`, by the path of each rule broken: an id, a version that is not
  three numbers, a definition hash that is not a `sha256:` content address, a tool or argument name the
  specification does not admit, a repeated argument or condition, a default outside its bounds. Forge's own
  refusals stay for what the tool list needs: a repeated tool name, a parameter named like a slice argument or a
  default of another kind than its parameter, a definition hash the binding does not implement, and a condition
  name the door already refuses with. A view's and the pipeline card's definition hash is therefore a content
  address, `sha256:` and the lower-case hex of the hash it was.

Migration note: [`docs/migrations/1462-method-cards-package.md`](../migrations/1462-method-cards-package.md).

#### What a card generates: the package's four generators

Forge writes none of what the assistant reads about a method, and checks no call by its own rules: each is one of
the `Fuaran.MethodCards` generators, run over the registered card.

| Generator | What forge takes from it |
|---|---|
| `ToolDefinition.generate` | The tool's name, its description (the summary, then what it answers) and every argument's JSON Schema, spliced verbatim after the slice arguments. `RegisteredMethod.ToolDefinition` holds it. |
| `PromptFragment.generate` | The method profile's entry at the default budget, followed by the tool's grammar where it has one. `RegisteredMethod.PromptFragment` holds it; a card whose entry does not fit the budget is refused at registration. |
| `Validator.validate` | Every refusal of a call. Before any read, against a profile that admits any column a role binds, so the call's own faults come back together; after the read, against the gated slice's data profile (`MethodTool.profileOf`), so the checked preconditions hold. The resolved call's content address (`Validator.paramHash`) is the parameter hash. |
| `ResultEnvelope.generate` | The envelope the answer carries: the method, its vintage (the gated slice's content address, `MethodTool.vintageOf`), the call as written and the reading rules, with no table, since the figures are the result block's. Its Fact projection is the method the asserted facts are under. |

`describe_method` stays forge's: the package generates no describe page. A deployment's pipeline card keeps its
shipped declaration (its arguments are an array and an object, which the specification types no shape for), and its
card carries a short meaning, which the fragment's budget admits.

The generators are certified against the package's corpus: `MethodCardCorpusTests` registers each of its cards and
holds the four artefacts to the corpus files byte for byte. The corpus is copied into
`src/ToolUp.Platform.Tests/fixtures/method-cards/` from the public repository's tag, and `pin.json` records the tag,
its commit and each file's SHA-256. The drift check reads no network: a fixture that is not its pinned bytes, an
unpinned file beside them, or a package version other than the pinned tag is red, and names the tag to copy the corpus
from again. Raising the package is therefore one change: the version pin, the corpus copied from the new tag, and the
pin.

Migration note: [`docs/migrations/1463-method-card-generators.md`](../migrations/1463-method-card-generators.md).

#### A card registers from its wire text

A producer ships its cards as canonical wire JSON from its own package, with no dependency on forge. A deployment
registers them by naming where they are, with `MethodRegistry.registerWithTexts bindings texts`: `bindings` are the
cards built in code (exactly what `MethodRegistry.register` takes), and each `MethodCardText` is

- **`Source`**: a `MethodCardSource`: `File path` (read as UTF-8), `Resource(assembly, name)` (a manifest resource of
  the assembly, such as the producer package's), or `Text text`. A deployment names every source; nothing is
  discovered, and nothing is fetched.
- **`Hash`**: the card's content address, `sha256:<64 hex>`, as the deployment cites it. It is the hash every
  artefact generated from the card carries (the tool definition's `card.hash`), so a deployment copies it from the
  producer's published card, as it pins a package version. The specification cites a card by `(id, version, hash)`:
  the version names the edition, the hash proves it.
- **`Bind`**: the card, once read, bound to what runs it: `fun card -> MethodTool.bind card evaluator`, or
  `MethodTool.ofSpecTool`.

Each text is read, checked and hashed by the package in one step (`Fuaran.MethodCards.CardHash.ofText`: the strict
codec, then `Rules.check`). Layout does not matter: the hash is over the canonical form, so a pretty-printed file and
its canonical text are one card. A card read from text is a `Fuaran.MethodCards.Card` and from there takes the same
door as one built in code: one tool, one profile entry, `describe_method`, the four generators, the assertion door.
The profile composes through `FactsComposeOptions.Methods` as before.

Every refusal comes back together, as a `MethodIntakeRefusal`, and nothing registers:

| Refusal | Name (`MethodIntakeRefusal.name`) | When |
|---|---|---|
| `Unreadable` | `Unreadable` | the file or resource cannot be read |
| `Specification` | the specification's own: `Malformed` or `CardInvalid` | the text is not a card, or the card breaks a rule, at the path the package names |
| `HashMismatch` | `HashMismatch` | the card's hash is not the one it is cited by: a byte of what it says has changed |
| `Registration` | the `MethodRegistrationRefusal` case | any refusal `register` gives, over the in-code cards and the cards read from text together |

The three corpus cards register from their `card.json` files in `MethodRegistryTests`, become callable tools and
profile entries identical to the same cards built in code, and a tampered byte, a broken rule, a malformed text and an
unreadable source are each refused by name.

Migration note: [`docs/migrations/1464-card-intake-from-wire.md`](../migrations/1464-card-intake-from-wire.md).

#### The question compiler (Phase 986)

The planner takes its compiler from the first of these that the
composition provides:

1. **An explicit choice** — `FactsComposeOptions.QuestionCompiler = Some compiler`.
2. **A registered `IAIProvider`** — the structured-output compiler over it.
3. **The AI tier's `IAIProviderFactory`** — the registration every AI or
   RAG composition makes. The compiler resolves a provider per plan, as the
   planning principal in the plan's scope (a team member for a team scope,
   the user for a user scope, a session otherwise), so the deployment's
   fallback policy, a team's own provider profile, usage metering and quota
   all apply to the compile exactly as they do to the turn it serves. A
   factory that cannot resolve a provider refuses the question with its own
   reason; nothing is pushed.

With none of them, the planner refuses every question, and a startup
warning — validator `fact-question-compiler` — says so and names the
remedies. To keep the push door off deliberately, and silence the warning,
choose the no-op compiler:
`QuestionCompiler = Some AnswerPlanner.noQuestionCompiler`.
`RagOptions.withFactClausePlanning false` instead stops a RAG app from
consulting the planner at all.

#### A stored page over HTTP: one gated path for the page and its data (Phase 1201)

A stored page reaches a browser through two routes, each mounted by the step that composes what it serves, so a
deployment writes neither route nor gate of its own:

- `GET /api/_pages/{module}/{page}`, mounted by `PageDocumentStoreCompose.withPageDocumentStore`. It serves the page
  folded for the caller (platform, then the caller's team, then the caller) with the sidecar saved with the layer that
  last moved it. That sidecar is the signed read-set the deployment stores, and the route serves it verbatim and never
  re-signs. A reader outside the page's gate is refused `403 scope-refused`, an unknown page `404 not-seeded`.
- `POST /api/_facts/page-requests`, mounted by `PresentationCompose.withPageRequests` under a composed fact store. It
  answers a request set (`PageRequestSet`, `{"requests":{"<key>":<request>}}`) through the caller's
  `PageRequestResolvers` resolver, judged at the `FactBrowse` door like a browse. Each key gets the resolution's
  canonical JSON, the same bytes the in-process resolver answers, or a refusal named by `PageRefusal.cause`. A set that
  names anything but `requests`, a scope for instance, is refused by that name.

Both run under the surface requirement the composition declares for their paths, the strict `userOrTeam` fallback
when it declares none. The envelopes, the refusal codes and how a host builds its stored view from them:
[`docs/migrations/1201-stored-page-routes.md`](../migrations/1201-stored-page-routes.md).

#### A declared page is seeded at start, by the deployment itself (Phase 1456)

`PageDocumentStoreCompose.withPageSeeds` takes each page a deployment ships with the function returning its compiled
default, and offers each seed to `IPageDocumentStore.Seed` once when the host starts, so the store serves the page
from the first request with no seeding on the request path.

The scope and the actor are forge's, never the consumer's. Offering a compiled default is the deployment's own act,
like deploying its code: no request and no person is behind it, and the platform layer is the operator's. So the seed
is written under the platform shard, through an internal mint that can name no scope but the platform's, by the system
actor `system:page-seed-at-start`, which the store recognises by reference rather than by value. No public constructor
of `ResolvedScope` is added, and a consumer can mint no scope it could not mint before. The actor holds exactly what
`Seed` needs: `Seed` writes only a page with no seed, and the store refuses the actor `Reseed`, `Detach` and every
save or reset, whatever a permission document grants its id. Re-seeding stays the operator's recorded act.

A diverged or detached page is logged as a warning naming both hashes, is recorded on the registered
`PageSeedReport`, and does not stop the start; a store refusal does, naming the page. The outcomes, the composition
refusals and the start hook: [`docs/migrations/1456-stored-page-seed-at-start.md`](../migrations/1456-stored-page-seed-at-start.md).

#### A disclosure configuration that cannot withhold is named at startup (Phase 1252)

The render tools, the page requests and the narrative publication read all promise that a withheld point is never
drawn and is named. Whether that promise can ever fire is decided by the deployment's `DisclosureTaintConfig`, and a
configuration can make it vacuous. Read it with `DisclosureTaintConfig.withholdingReachAt surfaces config` (or
`withholdingReach` for every surface):

| Reach | Meaning |
|---|---|
| `Unregistered` | No policy is registered. Every `Restricted` ref is unknown and denies, so withholding is real, if unconfigured. |
| `CannotWithhold` | Policies are registered, none is `TaintPropagating` or contributor-scoped, and every one permits every asked surface. No declared ref can be withheld there. |
| `CanWithhold` | A policy denies an asked surface, or can taint. It names the tainting policies and, per policy, the surfaces denied. |

"Cannot taint" is therefore a statement about **`Restricted` refs**. `Internal` facts are withheld under every
configuration. A reader who sees no withheld-point note on a chart, table or narrative is looking at a deployment where
nothing was withheld, which under `CannotWithhold` is the only thing that could have happened.

When a builder arms a withholding surface (`withRenderTools` asks at `ToolResult`, `withPageRequests` at `Browse`) it
registers it as `FactsComposeOptions.WithholdingSurfaces`, and the fact tier's preflight check `fact-disclosure-reach`
reports `FACTS-DISCLOSURE-CANNOT-TAINT` when the reach at the composed surfaces is `CannotWithhold`. It names each
policy, its mode and what it permits. It is a report, never a refusal: a Warning when the deployment requires
authentication, an Info line in the log otherwise. `TOOLUP_ACCEPT_PLAIN_DISCLOSURE=1` acknowledges a plain
configuration and silences it. To make withholding real, narrow a policy's `PermitSurfaces` or mark it
`TaintPropagating`.

The reach is deliberately not `DisclosureTaintConfig.isTaintInert`, which asks only whether the taint walk can change a
verdict (and so lets the gate skip the derivation graph): a `Plain` policy that permits a few surfaces is taint-inert
and still withholds at the rest.

#### Composing the tier onto a RAG app in one call

```fsharp skip=fragment
ServerApp.empty
|> RAGCompose.withRAG (
    RagOptions.create factory providerProfile embedder
    |> RagOptions.withFacts (
        FactsCompose.withOptions {
            FactsComposeOptions.defaults with
                EnableStore = true
                FactTableWriter = true
        }
    )
)
|> ServerApp.withConfig config
|> ServerApp.run
```

`EnableStore = true` switches `ServerConfig.Stores.FactStore` on, and
`FactTableWriter = true` composes the default writer. `RagOptions.withFacts`
applies the composition to the deployment when the RAG tier is **composed**, at resolve,
so `withRAG` may sit on either side of `withConfig` — which replaces the
whole `ServerConfig`, fact-store knob included. Because a RAG app always
composes the AI tier, this one call arms both doors: the tools through the
AI tier, the push door through the factory-backed compiler. The tier is passed in rather than referenced
because the fact companion is a separate package — a RAG app that composes
no facts takes no dependency on it.

The push door refuses rather than guesses: unregistered vocabulary
compiles to a typed refusal, never a nearest match, so a question that
resolves nothing produces no clause and retrieval is exactly what it
would have been. The compile can cost a provider call, so it is bounded
(default 3 s) and degrades to no clause on overrun or fault — a turn is
never blocked by planning. Turn it off with
`RagOptions.withFactClausePlanning false` when the store is composed
for its tool surface alone.
