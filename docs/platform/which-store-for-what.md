# Which store for what

The platform now offers several server-side surfaces that all, loosely, "store
outputs". They are **not** interchangeable — each has a different lifecycle, a
different key, and a different consumer. Reaching for the wrong one produces
subtle problems: outputs that should be governed leak into a cache with no
lifecycle, or provenance that should be queryable is buried in a module's
result history. This page draws the lines.

## The one-line answer

| Surface | Stores | Keyed by | Lifecycle |
|---|---|---|---|
| **`IDataObjectStore`** | Opaque versioned byte content (the substrate every other surface rides) | `(scopeId, objectId)` you choose | Versioning policy (`Unversioned` / `Versioned` / `StrictlyVersioned`) |
| **`IDatasetStore`** | Rectangular typed **datasets** — immutable vintages | `(scopeId, datasetId, version)` | Immutable versions ("vintages") |
| **`IResultStore`** | An analytical **module's outputs** — a result cache/history | `(scopeId, moduleName, resultType)` | `StrictlyVersioned` history of the latest computed result |
| **`IModelRegistry`** | A fitted **model artifact** — governed, provenance-complete | The fit **composite key** `(specHash, datasetVersion, seed, providerId, providerVersion)` | Lifecycle status (`Draft` → `Fitted` → `Approved` → `Retired`) |
| **`IModelLineStore`** | A **model line** — a stable name for the current promoted artifact, and its history | `(scopeId, lineName)` | Append-only history of promotions and vacancies |
| **Knowledge Base** (`ToolUp.KnowledgeBase`) | User **documents** for retrieval (RAG) | `(scopeId, documentId)` | Ingested → chunked → embedded; erasable |

If you can answer "what is the natural key of the thing?", the surface follows:

- Keyed by **content you chose** → `IDataObjectStore`.
- Keyed by **a dataset + its version** → `IDatasetStore`.
- Keyed by **which module produced it** → `IResultStore`.
- Keyed by **the reproducible identity of a fit** → `IModelRegistry`.
- Keyed by **a name that should outlive every refit** → `IModelLineStore`.
- Keyed by **a document a user uploaded to ask questions about** → Knowledge Base.

## `IModelRegistry` vs `IResultStore` — the decision that trips people up

Both persist "an analytical output" as `StrictlyVersioned` data objects. The
plan draws the line deliberately (decision **D11**):

**`IResultStore` is a result cache.** A module runs, produces its `resultType`
output, and saves it under `(moduleName, resultType)`. The *latest* version is
what consumers read; the version history is an audit trail of "the last time
this module ran, here is what it produced". There is **no lifecycle** — a
result is not "approved" or "retired", it is simply the current output of a
module. The key names the *producer*, not the identity of the computation.

**`IModelRegistry` is a governed artifact catalogue.** A fitted model is keyed
by its **composite identity** — `(specHash, datasetVersion, seed, providerId,
providerVersion)` — so two fits differing in *any* component (a re-seed, a new
data vintage, a provider upgrade) are **different artifacts you can query side
by side**. That is the whole point: "which model version produced the number in
front of the CFO, trained on which data" is one query (`QueryBySpecHash` returns
every vintage of one modelling decision). An artifact carries a **lifecycle**
(`Draft` → `Fitted` → `Approved` → `Retired`) with gated, audited transitions
(promotion to `Approved` requires Owner/Admin — GP 4/GP 6). The registry stores
the artifact *record* (identity + diagnostics + gate verdicts + lifecycle +
provenance); the fitted parameters themselves are an opaque blob in
`IDataObjectStore` (dedup + immutability inherited).

> **The registry never stores a module output, and the result store never
> governs a lifecycle.** If you are caching "the last thing my module computed",
> that is `IResultStore`. If you are cataloguing "a reproducible, approvable,
> provenance-complete fitted model", that is `IModelRegistry`.

## Where the bytes actually live

Every surface above is layered over `IDataObjectStore`, which is itself layered
over `IBlobStorage`. So:

- A **dataset vintage's** rows are an `IDataObjectStore` object (content =
  encoded frame; dedup by content hash).
- A **model artifact's** fitted parameters are an `IDataObjectStore` object
  (the `ArtifactRef` the provider returned); the registry stores a *separate*
  record object holding the artifact's identity + lifecycle.
- A **result** is an `IDataObjectStore` object under the `moduleName__resultType`
  id convention.

Content-addressable dedup means identical bytes across any of these share one
`_content/{hash}.data` blob within a scope — you never pay twice for the same
payload, regardless of which surface referenced it.

## Dataset wire formats — the codec seam

A dataset vintage's content bytes are encoded through the pluggable
`IDatasetCodec` seam, and the composition chooses the wire format an external
compute worker will find behind a `DatasetContentRef`:

| Composition | Codec | `Format` tag | Worker expectation |
|---|---|---|---|
| `BlobDatasetStore.create` (default) | `JsonFrameDatasetCodec` (BCL-only) | `"toolup-frame-v1"` | A self-describing JSON frame; not Parquet |
| `BlobDatasetStore.createWithCodec … (ParquetDatasetCodec())` | `ToolUp.DataSources.Parquet` companion | `"parquet"` | Native Parquet — readable by any Python / R Parquet reader with no ToolUp code |

The format tag on `DatasetContentRef` is **honest by construction**: a worker
inspects `Format` before parsing, so a non-Parquet default composition can
never silently hand Parquet-expecting workers the wrong bytes. Deployments
that fit through external compute workers should compose the Parquet codec;
everything else can stay on the dependency-free default. The declared
`DatasetSchema` (dtypes, nullability, panel roles) travels inside the Parquet
file's custom metadata, and the codec verifies it against the physical schema
on every decode.

## `SpecHash` is submitter-minted and opaque

The fit composite key `(specHash, datasetVersion, seed, providerId,
providerVersion)` starts from a hash **the submitter mints under its own
canonicalisation rule**. Forge stores, keys, and compares `SpecHash` as an
opaque string and **never re-derives, normalises, or validates it against
the spec payload** — the payload is equally opaque (GP 1). This is what
keeps artifact identities stable across every consumer that minted hashes
under the spec's rule: a server-side re-hash or payload canonicalisation
would silently fork identities and corrupt the cross-record join between
submissions, outcomes, and registry queries. The posture is executable —
the model-fit contract pack fits requests whose declared hash deliberately
matches no canonical hash of their payload and proves they are keyed and
retrievable by exactly the declared value. (In-process helpers like
`ModelSpecRef.ofPayload` are conveniences for callers that *choose* forge's
hashing rule; nothing server-side applies them to submitted specs.)

## Composing the model registry (Phase 728)

`IDataObjectStore` and `IResultStore` are composed for you; `IDatasetStore` arrives with
`ServerConfig.Stores.Datasets`. **`IModelRegistry` is composed by neither — it needs an explicit opt-in
leg**, and this section exists because that was previously true and undocumented, so a deployment
found out from a `SubstrateDisabled "model registry"` refusal on its first request:

```fsharp skip=fragment
ServerApp.empty
|> ServerApp.withConfig { ServerConfig.defaults with ModelExecution = FeatureMode.Enabled }
|> ServerApp.withModelExecution ComposeModelExecution.ModelExecutionComposeOptions.defaults
```

The defaults register the blob-backed `BlobModelRegistry` over the `IDataObjectStore` + `IAuditLog`
already composed, emitting the artifact → dataset-version lineage edge below when an `ILineageStore`
is present. `ModelExecutionComposeOptions.withRegistry` substitutes a companion registry;
`withObserver` wraps it with Phase 651 registration observers; `withScorer` / `withPolicy` fill the
scoring leg. Everything is `TryAddSingleton`, so a registry you registered yourself is never
overridden.

Absent by default (GP 13): a deployment that never calls `withModelExecution` composes exactly what
it composed before. If it nonetheless mounts the model-execution API, the `model-execution-deps`
preflight validator warns at startup naming the missing registration — a composition mistake caught
where it can still be corrected, rather than on the first read. Full recipe:
[`docs/migrations/728-model-execution-compose-leg.md`](../migrations/728-model-execution-compose-leg.md).

**`IModelScorer` is not part of the default leg**, deliberately. Forge can build a default registry
because it needs only substrate forge already composes; a default scorer would need a
`ModelScoreProviderRegistry`, and one with no providers refuses every request in a way that reads as
a forge defect rather than an unconfigured deployment. Compose your own — through `withScorer` or
directly — when you use `RequestScore`.

## A model line names the artifact a consumer uses

Every refit is a new artifact, because its composite key carries the vintage it read. A deployment, a
forecast or an assistant that named an artifact would have to be edited on every refit, so it names a
**model line** instead: a stable name in a scope whose append-only history records each promotion (the
artifact, its author — a person, a peer or a policy, as the transition seam records them — the reason
and the instant) and each vacancy. The line resolves at an as-of from its history alone, so the answer
changes only when a promotion is recorded, and two clones reading one store give the same answer.

`ModelLines.promote` needs an `Approved` artifact and a grant admitting `Approved`, and retires nothing,
so a rollback is a promotion of an earlier artifact. `ModelLines.retire` drives the transition seam to
`Retired` and records the vacancy; a current artifact retired by another route is stated as vacant at
resolution, never handed out. The durable store is `BlobModelLineStore` over `IDataObjectStore`; the
process-local one is `InMemoryModelLineStore`. Nothing composes either (GP 13).

**The line's history is the record; the audit row is the notice.** Every change to a line, from
`ModelLines.promote`, `ModelLines.promoteByPolicy` and `ModelLines.retire` and so from every caller
including the refresh loop, writes one `ModelLineChanged` audit row once its entry lands: the line and its
scope, the act (`promoted`, `retired` through the line, or `vacated` for an artifact retired elsewhere),
the artifact, the artifact the line named before it, the author as the transition seam records it, the
reason, and for a policy's promotion the policy and who declared it. The row is what an operator reads in
the audit trail; it is never read back to resolve a line. It follows the composed audit failure policy as
the registry's own transitions do, and a refused act writes none. The full description is
[`docs/migrations/1449-model-line-audit.md`](../migrations/1449-model-line-audit.md).

## A line that refreshes itself keeps its evidence beside the artifacts

A line declared with a refresh policy (`FactsComposeOptions.ModelLineRefresh`) is refitted on each new
fact-slice vintage and promoted onto by a rule inside declared bands. Each step leaves a record in the
store that owns its kind of thing, and none of them is a second copy of another:

| Record | Lives in | Keyed by |
|---|---|---|
| The refit | `IModelRegistry`, annotated `modelLine.candidate` and `modelLine.vintage` | its composite key, as every fit |
| A sliding window, a shadow holdout | `IDatasetStore`, as `<dataset>.window` and `<dataset>.shadow` versions naming the vintage they came from | `(datasetId, version)` |
| The shadow comparison | `IDataObjectStore` (`toolup.modelshadowcomparison`) | the candidate's composite key |
| The promotion decision | `IDataObjectStore` (`toolup.modelpromotiondecision`) | `(scope, artifact)` |
| The refresh record: the quality battery, the inputs, the outcome | `IDataObjectStore` (`toolup.modellinerefresh`) | `(scope, line, policy version, vintage)` |
| The promotion itself | `IModelLineStore`, authored by the policy, its reason naming the rule and who declared it | `(scope, line)` |

The full description is [`docs/migrations/1227-model-line-refresh.md`](../migrations/1227-model-line-refresh.md).

## Provenance ties them together

Model-artifact registration emits a **lineage edge** (`ILineageStore`, Phase 8a)
from the artifact to the dataset version its fit read. Combined with the
dataset-assembly provenance (dataset version → assembly spec → source objects),
the walk **artifact → dataset version → assembly spec → sources** is a single
lineage traversal. Lineage is the connective tissue; the stores above are the
nodes it connects.

## See also

- `IDatasetStore` — immutable typed dataset vintages (Phase 448).
- The model-fit envelope — `IModelFitProvider` / `FitOutcome` (Phase 449); a
  `FitOutcome` is what `IModelRegistry.Register` consumes.
- `IResultStore` — analytical module output persistence (Phase 8 / 21c).
- `ILineageStore` — the lineage query surface (Phase 8a).
- `IModelLineStore` / `ModelLines` — model lines; see
  [`docs/migrations/1225-model-lines.md`](../migrations/1225-model-lines.md).
- `ModelLineRefresh` — a line refreshed by declared rules; see
  [`docs/migrations/1227-model-line-refresh.md`](../migrations/1227-model-line-refresh.md).
