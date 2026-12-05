# Dataset assembly (transforms-as-data)

`DatasetAssemblyExecutor` produces model-ready dataset versions (Phase 448
vintages) from platform stores **declaratively** — a `DatasetAssemblySpec` is
serialisable data (source bindings + a closed transform list), and the executor
materialises it into a new immutable version whose metadata records the spec and
every source identity it read. Replaying the same spec against moved sources is
the mechanical "new vintage" path the out-of-time evaluation story depends on:
the spec hash is unchanged, only the source identities move, and the provenance
shows exactly what moved.

## What assembly does

- **Sources.** A `DatasetVersion` (an existing vintage), a `TimeSeriesRange`
  (Phase 439, optionally downsampled to a grain — the `Downsample` surface feeds
  `Resample`), or an `ExternalTable` (entity query / ingested table) resolved by
  a caller-supplied resolver wired into the executor.
- **Transforms (closed DU).** `Join` (declared keys, inner / left-outer),
  `Resample` (period grain + `Sum`/`Mean`/`Min`/`Max`/`Last`/`Count`), `Lag` /
  `Window` (shift & rolling over the `PanelPeriod` role, partitioned by the panel
  unit), `Filter` (the typed `DatasetFilter`), and `Split` (period cutoff or a
  deterministic unit-hash → named subsets, each landing as its own version).
- **Provenance.** Every produced version carries `assembly.specHash`,
  `assembly.subset`, and `assembly.sources` in its metadata. Because
  `DatasetVersion.Metadata` is an existing field, provenance is
  queryable/joinable with zero new machinery.

## Reading a whole vintage

Assembly, the evaluation runner, the scorer and declassification all read a source vintage in full through one
function, `DatasetStore.readAll store scopeId datasetId version`: it pages `IDatasetStore.ReadPage` in fixed windows
until the store's `TotalRows`, and returns the schema with the rows in store order, or the first failing page's
`DatasetError` for the caller to map onto its own refusal. A store may cap a page below the window; that only costs
round trips. The function asks nothing of a store beyond `ReadPage`, so a companion store needs no capability for it.

## Reading a few columns of a wide vintage

A consumer that touches a few columns of a wide vintage, a cross-tab over four of a survey's thousand variables,
reads them with `IDatasetStore.ReadColumns` rather than paging rows. The answer is one typed array per column with a
`Present` mask, ready for a columnar consumer such as `Fuaran.Core.Column`, and each column equals the same column of
`ReadPage`. Over the Parquet codec the store fetches only the footer and the named columns' chunks through ranged
reads; over any other codec, or storage that refuses ranges, it decodes the version once and projects. A read is
capped at `DatasetColumnRead.MaxCells` cells; read a taller one in row windows. A virtual binding answers the same
read through `VirtualDatasetReader.ReadColumns`, from the rows its source returns. The migration page is
[`docs/migrations/1271-column-addressed-reads.md`](../migrations/1271-column-addressed-reads.md).

## Scope guard — assembly is plumbing, not features (plan risk #3, GP 1)

**Assembly rearranges and folds; it never computes a new derived value outside
the closed aggregate list.** The transform DU is deliberately small and has **no
case** for:

- interaction terms, polynomial / basis expansions;
- decays, adstocks, saturation / response curves;
- categorical encodings (one-hot, target, hashing beyond the split key);
- imputation strategies beyond structural nulls;
- any domain feature engineering.

These are a **provider or consumer concern**, not a forge-substrate concern
(plan decisions D1 / D10, GP 1 — forge owns contracts, data plumbing, and
lifecycle; algorithms live in provider companions, consumer apps, or external
workers). The boundary is enforced *by construction*: there is no expression
language and no user-supplied function anywhere in a spec, so a derived-value
computation simply cannot be expressed. A caller that needs one runs it in a fit
/ score provider (Phase 449 / 454) or an external worker over the assembled
vintage, and lands the result as its own dataset version.

This keeps assembly:

- **deterministic** — identical sources always yield identical output, so a
  replay is a faithful re-materialisation;
- **auditable** — the whole recipe is data recorded on the output;
- **portable** — any executor implementation honours the same spec, because the
  spec carries no code.

## Fact-slice vintages

A dataset version can also be minted from facts. A **fact-slice vintage** (`FactSliceVintage` in
`ToolUp.Facts`) reads one metric over one subject branch and one period range from `IFactStore`, at an
as-of rule (`Current`, a fixed instant, or the close of a UTC day), judges every fact through the
disclosure gate at the export door for the principal the read runs as, and writes the held facts as a
columnar version: `fact_id`, `subject` (the panel unit), `period_from` (the panel period), `period_to`,
`value` (an exact decimal, the target) and `method`. Transaction time is not a column, so two clones
holding the same facts write the same bytes.

- **Identity.** The vintage's address is a digest over the slice spec, the as-of rule, the sorted held
  fact ids and the withheld record. When the latest version of the bound dataset carries the same
  address, materialising returns it and writes nothing. This is stronger than a re-vintage replay above,
  which always mints a new version over a shared content blob.
- **Change.** A new fact is named `added`; a fact whose lineage (subject, metric, period, method) is now
  held at a different fact is named `revised`, as `old>new`.
- **Disclosure.** A withheld fact is absent, never interpolated. The version records the withheld count
  and policies, never the id or value, and is labelled `fact-slice:partial`. A `Restricted` fact the gate
  admitted labels the version `fact-disclosure:restricted:<policy>`, and the label policy above applies.
- **Trigger.** `FactsComposeOptions.FactSliceVintages` registers the `_facts.slice-vintage` job, and,
  where a table writer is composed, enqueues it when a table carrying the slice's metric commits. The
  migration page is [`docs/migrations/1226-fact-slice-vintages.md`](../migrations/1226-fact-slice-vintages.md).
