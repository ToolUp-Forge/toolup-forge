# Migration — Phase 1680: the PostgreSQL fact stores connect at first use

> **Valid as of the release after SDK 0.55.1 and `ToolUp.FactStores.Postgres` 0.40.13.** This page records the release
> it ships in; it is not rewritten as the API moves.

**Status:** no public member is added, moved or removed. Where a missing database is reported changes.

**Affected:** a deployment that composes `ToolUp.FactStores.Postgres`; code that calls `PostgresFactStore.create*` or
`PostgresModelledFactStore.create*` itself; a test or tool that hosts such a composition with no database.

## What changes

- **Building a store opens no connection.** `create`, `createWithSignIn`, `createWithDataSource` and the four compose
  steps validate the options and the connection string and return. The first read or write connects and reconciles the
  schema, once under concurrent first calls. A first use that fails answers `FactStoreError.StorageFault`, naming the
  store and what to do, and is tried again by the next call.
- **A boot preflight refuses the start.** The compose steps register `postgres-fact-store (<table>)` and
  `postgres-modelled-fact-store (<table>)`. Each connects, and refuses the start by the store's name when the database
  does not answer, when `VerifyOnly` finds no table, or when the modelled store is pointed at another store's table.
  Neither changes the schema.
- **A readiness check reports the same** on `/ready`: `fact_store:postgres` and `modelled_fact_store:postgres`. It is
  `Degraded`, which keeps the host in service, when the database answers but the store's last first use failed.
- **`toolup facts migrate`** makes the table store's first use before it reads or writes either store, so an
  unreachable database still stops it with nothing moved.

## What to do

**A deployment: nothing**, if its database is up when it starts. Three things to know:

- The start is now refused without the database even in a host that resolved no fact store until its first request, and
  `--validate-config` connects too. `ServerConfig.SkipPreflight` (`TOOLUP_SKIP_PREFLIGHT`) rides through an outage; the
  store then connects when it is first used.
- Under `AutoMigrate` a release that builds an index builds it at the first use, not while the host starts, and the
  calls that arrive meanwhile wait for it. Provision it first, under `verify-only`, where that wait matters.
- A role that may not change the schema, under `AutoMigrate`, is reported by the first use and by readiness, not by a
  refused start.

**Code that builds a store itself:** a `try ... with PostgresFactStoreException` around `create*` still sees invalid
options and an unusable connection string. An unreachable database, a missing table and a failed migration now arrive as
the `Error` of the first call. Code that creates the table by building a store must make one call on it first.

**A test or tool that hosts the composition with no database:** set `SkipPreflight` and drop any stand-in store it used
only to avoid the connection.

**A store composed and then replaced** (`FactsComposeOptions.StoreImplementation`, or an `IFactStore` instance
registered after it) is neither preflighted nor checked for readiness.
