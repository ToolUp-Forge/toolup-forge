# Migration — Phase 1753: a deployment sets the PostgreSQL fact stores' schema mode

> **Valid as of SDK 0.54.0 and `ToolUp.FactStores.Postgres` 0.40.10.** This page records the release it shipped in; it
> is not rewritten as the API moves.

**Status:** additive. A deployment that leaves the new setting unset behaves as before. The composition profile moves to
`server-app-host` 8.22.

**Affected:** a deployment whose database role holds no right to change the schema; a composition root that composes
the PostgreSQL fact stores through their compose steps; a tool that reads `spec/` pinned at 8.21.

## What changes

- **A deployment setting selects the schema mode.** `TOOLUP_FACT_STORE_SCHEMA` is `auto-migrate` (the default) or
  `verify-only`, in any letter case, and covers both stores, which share a database and a role. The host refuses to
  start on any other value, naming the setting and the two values.
- **The compose steps read it.** `withPostgresFactStore`, `withPostgresFactStoreSignIn`, `withPostgresModelledFactStore`
  and `withPostgresModelledFactStoreSignIn` read it through `PostgresFactSchemaMode.fromSetting` as each store is built.
  Set, it is the store's mode whatever its options name; unset, the options' `SchemaMode` stands. An unreadable value
  refuses the build, by name, before any statement is issued. `create*` builders take the mode from their options alone.
- **`verify-only` changes no schema.** Neither store issues a statement that changes the schema, at start, at first use,
  on a read or on a write, so a role with `USAGE` on the schema and `SELECT, INSERT, UPDATE, DELETE` on the three tables
  runs both. A missing table is refused at start, by name.
- **New public members:** `PostgresFactSchemaMode.select`, `.fromSetting`, `.Setting`, `.AutoMigrateToken`,
  `.VerifyOnlyToken` (`ToolUp.FactStores.Postgres`), and `ConfigKeys.Names.factStoreSchema` (`ToolUp.Platform.Core`).
- **The profile.** The environment profile gains `TOOLUP_FACT_STORE_SCHEMA` and names it beside the sign-in as the
  `relationalStore` demand's `carriedBy`. No composition member, token or refusal class is added: a composition valid at
  8.21 is valid at 8.22, byte for byte.

## What to do

Nothing, to keep migrating. To run with a role that holds no schema rights:

1. Provision the tables with a role that may change the schema, from the statements the package ships, each on its
   own: `Sql.migration table @ Sql.rowColumns table @ [ Sql.citationIndex table ]` and
   `ModelledFactSql.migration modelledTable` (the package README's "The schema mode" section).
2. Grant the stores' role `USAGE` on the schema and `SELECT, INSERT, UPDATE, DELETE` on the observed table, its
   `_taint` table and the modelled table.
3. Set `TOOLUP_FACT_STORE_SCHEMA=verify-only` in that deployment, and re-run step 1 before each upgrade starts.

A composition root that set `SchemaMode = VerifyOnly` in code keeps it while the setting is unset; a deployment that
sets `auto-migrate` makes such a store migrate.

## Not covered

The other PostgreSQL companions (the knowledge, vector, full-text, entity, time-series and graph stores) still take
their schema mode from their options alone.
