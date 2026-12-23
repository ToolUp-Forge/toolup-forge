# Modelled facts have a store of their own

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Facts.Server (`IModelledFactStore`, `ModelledFactQuery`, `BlobModelledFactStore`,
`FactsCompose.withModelledFactStore`), ToolUp.FactStores.Postgres (`PostgresModelledFactStore`,
`PostgresModelledFactStoreCompose.withPostgresModelledFactStore`). Additive.

**Affected:** a deployment that publishes model outputs as facts. Nothing changes for a deployment that does
not compose the new store. `IFactStore`, `FactsComposeOptions` and every existing signature are unchanged.

## What changes

**1. A separate seam for model outputs.** `IModelledFactStore` stores `Fuaran.Facts.ModelledFact` records:
`Publish`, `Get` and `Query`, all scope-bound. It never returns an observed fact, and `IFactStore` never
returns a modelled one. Do not write model outputs into `IFactStore` as observed facts with a model method.
Publish them here, keyed by their content address, with the model's provenance on the record.

**2. Publishing is all-or-nothing and idempotent.** A replayed record is a no-op. A record whose id is not its
own content address, or a record that differs from one already stored under its id, refuses the whole publish
(`FactStoreError.Refused`), and nothing is written. There is no supersession. A re-run is a new vintage
(`ModelProvenance.ModelVersion`), and readers choose a vintage with `ModelledFactQuery.forVintage`.

**3. Opt-in composition.**

```fsharp
app |> FactsCompose.withModelledFactStore                    // blob-backed, under <scope>/_modelled_facts/
```

For Postgres, add `PostgresModelledFactStoreCompose.withPostgresModelledFactStore connectionString
PostgresModelledFactStoreOptions.defaults`. It uses its own table, `toolup_modelled_facts` by default, and never
the observed `toolup_facts`. It replaces the blob registration in either order. `withPostgresFactStore` does not
compose it, so compose both builders to keep both kinds of fact in Postgres.

## What to do

Nothing, unless you publish model outputs. If you do, resolve `IModelledFactStore` from the container after
composing one of the builders above. If you provision tables by hand (`SchemaMode = VerifyOnly`), create the
table shown in the Postgres companion's README under "Modelled facts" first.
