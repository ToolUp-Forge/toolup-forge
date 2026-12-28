# ToolUp.FactStores.Postgres

A PostgreSQL-backed `IFactStore` for `ToolUp.Facts`. Facts are rows, and a
point read, a lineage-head lookup, a population read and a batch write are
each an indexed query — so the cost of a question scales with its answer, not
with the scope's history. Server-only; the Npgsql dependency stays in this
package (GP 1).

`BlobFactStore` remains the default. Reach for this companion when a scope
holds tens of thousands of facts, or when several replicas share the fact
base: the blob store reads the whole scope for a population read, an assert
and every whole-store walk, on every replica. With more than one replica
configured, the blob store's startup guard warns above 50,000 facts in one
scope and refuses above 300,000, naming this package.

## Requirements

- PostgreSQL 13 or later (any build; no extension is needed).
- A role with DDL rights on the target schema for `AutoMigrate`, or a table
  provisioned from the DDL below for `VerifyOnly`, which a role with no schema
  rights runs (see [The schema mode](#the-schema-mode)).

## Composition

```fsharp skip=fragment
ServerApp.empty
|> ServerApp.withStorage blob
|> FactsCompose.withOptions FactsComposeOptions.defaults
|> PostgresFactStoreCompose.withPostgresFactStore connectionString PostgresFactStoreOptions.defaults
|> ServerApp.run
```

`withPostgresFactStore` replaces the composed `IFactStore` through
`FactsComposeOptions.StoreImplementation`, so every registration the fact
tier builds over the store — the evidence source, the disclosure gate, the
resolver, the provenance graph, reactive recomputation, the fact tools —
follows it. Place it before the root's `FactsCompose.withOptions` when that declares `DelegateFacts` or
`CoverageNarratives`: both decorate the store it replaces, and composed after them it is refused, naming them,
because it would discard that store. A root that declares neither may place it before or after. The store is built when
first resolved, with the composed `IEventStore`, the metric registry when one is
registered, and `DateTime.UtcNow` as the transaction-time clock.

**It connects at its first use.** Composing it, building the host and resolving it open no connection. The compose step
registers a boot preflight, `postgres-fact-store (<table>)`, which refuses the start by the store's name when the
database does not answer or, under `VerifyOnly`, holds no such table, and a readiness check, `fact_store:postgres`,
which reports the same while the host runs and is `Degraded` when the store's last first use failed. The modelled
store's step registers its own pair. `ServerConfig.SkipPreflight` builds the host with no database in reach.

To build one directly (a test, a tool, a shared pool):

```fsharp skip=fragment
let store =
    PostgresFactStore.createWithDataSource dataSource PostgresFactStoreOptions.defaults events (Some registry) (fun () -> DateTime.UtcNow)
```

`create` takes a connection string and owns the pooled `NpgsqlDataSource`
it builds; `createWithDataSource` uses a pool the caller owns. Both validate
the options, raising `PostgresFactStoreException` where they cannot be used, and
open no connection. The store's first read or write probes (or migrates) the
schema, once under concurrent first calls, and answers a `StorageFault` naming
the operator action where it cannot; the next call tries again. A store built
directly has no preflight: make one call on it to find a missing database early.

| Option | Default | Meaning |
|---|---|---|
| `Table` | `toolup_facts` | Plain SQL identifier, at most 48 characters |
| `SchemaMode` | `AutoMigrate` | `AutoMigrate` issues the idempotent DDL; `VerifyOnly` refuses a missing table and changes no schema. In the compose steps `TOOLUP_FACT_STORE_SCHEMA`, where set, decides it ([The schema mode](#the-schema-mode)) |
| `CommandTimeoutSeconds` | `0` | `0` inherits the data source's timeout; the first use's migration runs with none |
| `MaxWriteAttempts` | `5` | Attempts for a write that loses a race to a concurrent writer |

## Signing in with a credential the host renews

Some databases admit a short-lived credential in place of a stored password: the host obtains it from whatever
identity service its deployment trusts, and obtains a fresh one before the old one lapses. Both stores sign in that way
when they are given a `PostgresSignIn.RenewedCredential`. This package obtains no credential itself and depends on no
identity service: the host supplies the function that does.

```fsharp skip=fragment
// The host's own function: it asks the deployment's identity service for a
// database credential. Nothing in this package knows which service that is.
let obtain (cancel: CancellationToken) : Task<string> = identityClient.GetDatabaseCredentialAsync cancel

let credential: PostgresRenewedCredential = {
    Obtain = obtain
    RenewalInterval = TimeSpan.FromMinutes 30.  // inside the credential's life
    FailureInterval = TimeSpan.FromSeconds 15.  // how long new connections are refused after a failed attempt
}

// No password in the connection string: the credential is the password.
let connectionString = "Host=db.internal;Database=facts;Username=fact-writer;SSL Mode=VerifyFull"

let signIn =
    match PostgresSignIn.fromSetting credential with
    | Ok signIn -> signIn
    | Error problem -> failwith problem

ServerApp.empty
|> ServerApp.withStorage blob
|> FactsCompose.withOptions FactsComposeOptions.defaults
|> PostgresFactStoreCompose.withPostgresFactStoreSignIn connectionString signIn PostgresFactStoreOptions.defaults
|> PostgresModelledFactStoreCompose.withPostgresModelledFactStoreSignIn
    connectionString
    signIn
    PostgresModelledFactStoreOptions.defaults
|> ServerApp.run
```

**The deployment chooses.** `PostgresSignIn.fromSetting` reads `TOOLUP_FACT_STORE_SIGN_IN`: unset or
`connection-string` signs in as the connection string says, exactly as `withPostgresFactStore` and
`withPostgresModelledFactStore` do; `renewed-credential` signs in with the credential. So one composition signs in
with a password in one deployment and without one in another. The host refuses to start on any other value.
`PostgresFactStore.createWithSignIn` and `PostgresModelledFactStore.createWithSignIn` take the same `PostgresSignIn`
when you build a store directly; the store owns the data source it builds and disposes it with itself.

**What a renewed credential does.**

- The credential is handed to the driver as each new physical connection opens. One obtained is used for
  `RenewalInterval` and never after it; the next connection to open asks the host again. Concurrent opens wait for one
  call. A pooled connection already open keeps its session, since PostgreSQL authenticates a session only as it
  starts; the pool's `Connection Lifetime` (an hour by default) retires it.
- A renewal that fails, or answers blank, is never answered with the credential held before it, nor with a password.
  Every new connection is refused until an attempt made after `FailureInterval` succeeds, and every operation it
  refuses reports one fixed description, `PostgresSignIn.CredentialUnavailable`. That description never carries the
  credential or what the host's function raised, so no log, error, metric or audit record can repeat either. A first
  sign-in that fails refuses the start, in the boot preflight, with the same description.
- A connection string that carries a password or a password file beside the credential is refused at construction,
  by name, before anything is built: the two are never combined.
- Both intervals must be positive. Set `RenewalInterval` comfortably inside the credential's life, so that a
  connection opened at the end of the interval still signs in.

The driver's own periodic password provider is not used: when a renewal fails it keeps signing in with the last
credential it obtained, which is the fallback this package refuses.

## The schema mode

`AutoMigrate` issues the migration below at each store's first use, which needs a role with the right to change the schema.
`VerifyOnly` checks that the tables are present, refuses a missing one at start by name, and issues no statement that
changes the schema, at start or later, so the role needs only to read and write the tables (`SELECT`, `INSERT`,
`UPDATE`, `DELETE`) and to use their schema.

**The deployment chooses.** Both compose steps (`withPostgresFactStore`, `withPostgresFactStoreSignIn`,
`withPostgresModelledFactStore`, `withPostgresModelledFactStoreSignIn`) read `TOOLUP_FACT_STORE_SCHEMA` as each store is
built, through `PostgresFactSchemaMode.fromSetting`: `auto-migrate` or `verify-only`, in any letter case, is the mode of
both stores whatever options the composition gave them; unset, each store keeps the mode its options name, which is
`AutoMigrate` in `defaults`. Any other value is refused by the host at start, naming the setting and the two values it
admits, and a store asked to build under it refuses with the same words before it issues any statement: it is read as
neither mode. `PostgresFactStore.create*` and `PostgresModelledFactStore.create*` take the mode from their options alone.

```powershell
$env:TOOLUP_FACT_STORE_SCHEMA = 'verify-only'
```

**Provisioning for `VerifyOnly`.** The statements are the ones `AutoMigrate` issues, and the package ships them as
functions, so a deployment's migration tool takes them from the package it runs rather than from a copy:

```fsharp skip=fragment
let observed =
    Sql.migration options.Table
    @ Sql.rowColumns options.Table
    @ [ Sql.citationIndex options.Table ]
    @ Sql.taintAncestry options.Table

let modelled = ModelledFactSql.migration modelledOptions.Table
```

Run them in that order, each on its own (three build an index `CONCURRENTLY`, which no transaction block admits), as a
role that may change the schema, then grant the store's role `USAGE` on the schema and `SELECT, INSERT, UPDATE, DELETE`
on the five tables (the observed table, its `_taint`, `_taint_edge` and `_taint_scope` tables and the modelled table). These are the functions
`AutoMigrate` itself runs, so what they provision is what `AutoMigrate` would have made, and the schema-mode tests of
the test pack provision a schema from them and start both stores on it under `VerifyOnly`. The DDL in [Schema](#schema)
and [Modelled facts](#modelled-facts) is a reading copy for the default table names; provision from the functions. Every
statement is idempotent, so a migration tool runs them again at each upgrade, before the stores start.

## Schema

```sql
CREATE TABLE IF NOT EXISTS toolup_facts (
    scope text NOT NULL,
    fact_id text NOT NULL,
    hierarchy text NOT NULL,
    path text[] NOT NULL,
    metric text NOT NULL,
    period_from_ticks bigint NOT NULL,
    period_to_ticks bigint NOT NULL,
    method_identity text NOT NULL,
    lineage_hash text NOT NULL,
    as_of_ticks bigint NOT NULL,
    as_of timestamptz NOT NULL,
    supersedes text NULL,
    is_head boolean NOT NULL,
    magnitude numeric NULL,
    payload text NOT NULL,
    PRIMARY KEY (scope, fact_id)
);
CREATE INDEX IF NOT EXISTS toolup_facts_point_idx ON toolup_facts (scope, hierarchy, path, metric, period_from_ticks);
CREATE INDEX IF NOT EXISTS toolup_facts_lineage_idx ON toolup_facts (scope, lineage_hash);
CREATE UNIQUE INDEX IF NOT EXISTS toolup_facts_head_idx ON toolup_facts (scope, lineage_hash) WHERE is_head;
CREATE INDEX IF NOT EXISTS toolup_facts_population_idx ON toolup_facts (scope, metric, hierarchy, period_to_ticks)
    INCLUDE (period_from_ticks, as_of_ticks, magnitude, method_identity, path, fact_id) WHERE is_head;
DROP INDEX IF EXISTS toolup_facts_pop_idx;
CREATE INDEX IF NOT EXISTS toolup_facts_succ_idx ON toolup_facts (scope, supersedes) WHERE supersedes IS NOT NULL;
CREATE INDEX IF NOT EXISTS toolup_facts_txtime_idx ON toolup_facts (scope, as_of_ticks);
CREATE INDEX CONCURRENTLY IF NOT EXISTS toolup_facts_span_idx ON toolup_facts (scope, metric, (period_to_ticks - period_from_ticks));
CREATE TABLE IF NOT EXISTS toolup_facts_taint (scope text NOT NULL, fact_id text NOT NULL, node text NOT NULL, PRIMARY KEY (scope, fact_id));
ALTER TABLE toolup_facts ADD COLUMN IF NOT EXISTS disclosure text NULL;
ALTER TABLE toolup_facts ADD COLUMN IF NOT EXISTS period_label text NULL;
CREATE INDEX CONCURRENTLY IF NOT EXISTS toolup_facts_cite_idx ON toolup_facts (scope, fact_id) INCLUDE (disclosure, is_head);
```

**The row read's columns.** `disclosure` (`Disclosure.toString` of the
fact's classification) and `period_label` (its `Period.Label`) let the fact
browse's series read answer from the row: with the member columns and the
`magnitude` (a scalar head's value) they are everything a chart point needs, so
the store implements `IFactSeriesRowRead` and decodes no stored fact for such a
row. Every write fills both from the same read-back of the payload as every other
column.

- **Adding them rewrites no row.** They are nullable with no default, so
  PostgreSQL records them in the catalogue only. `AutoMigrate` adds them at
  first use when its probe finds them absent, and only then, since the
  statement takes the table's exclusive lock for that moment even when they
  are present.
- **A row stored before them is read from its payload.** It keeps both columns
  null, and the row read decodes its payload, as it does a head with no
  magnitude (an `Absent` gap, a category). Nothing converts a stored row; a
  row answers from its columns once a later write supersedes it.
- **`VerifyOnly` adds them out of band** with the two statements above. Until
  it does, the store writes the original columns, reports the missing columns
  through `Trace` at first use, and the browse reads facts. Restart after
  adding them.
- **A migration from `BlobFactStore` leaves them null** (it stages the original
  columns), so a migrated row reads from its payload like any row stored before.
- **What they cost.** See the measurement in
  `docs/migrations/1579-the-fact-browse-reads-rows-on-postgresql.md`.
  `PostgresFactStore.FactsDecoded` counts the stored facts a store has decoded,
  which is how a deployment sees which reads decode.

**The disclosure-taint index.** `toolup_facts_taint` holds one row
per stored fact, inserted in the fact's own transaction: what the disclosure
gate's taint walk reads of it. The gate reads a scope's rows instead of every
fact in the scope; the first read after an upgrade records a row for every
stored fact that has none. A `VerifyOnly` deployment provisions the table out of
band; until it does, the store reports it through `Trace` and the gate lists
the scope per check, as before.

**The disclosure-taint ancestry.** `toolup_facts_taint_edge` holds what each node
cites and produced, keyed, so a check reads only the ancestry of the facts it
judges. `toolup_facts_taint_scope` marks a scope whose edges are complete, which
the first whole-index read does. The DDL, the measurement and what a deployment
without the two tables reads are in
`docs/migrations/1778-the-gate-reads-taint-ancestry.md`.

**The population index.** `toolup_facts_population_idx` covers the
population read: the current heads of one metric, keyed by the period's END so
the latest period is a narrow range, and carrying every column the summary, the
method mix and the top k read, so the read is an index-only scan of the asked
period's heads. It replaces the original `toolup_facts_pop_idx`
`(scope, metric, is_head)`, which `AutoMigrate` drops once the new index exists.

- **`VerifyOnly` checks only that the table exists**, and of its indexes
  reports only the span index below. A
  `VerifyOnly` deployment adds the population index out of band, then drops
  `toolup_facts_pop_idx`. Without it every population read scans the table.
  `ExplainPopulation(scope, query)` returns the executed plan of a population
  read's summary: an `Index Only Scan` on the population index is the check.
- **On a populated table, build it `CONCURRENTLY` first.** `AutoMigrate`'s plain
  `CREATE INDEX` holds a lock that blocks writes while it builds: 6 s for
  3,900,000 rows on the machine `docs/rag/performance.md` names, so about
  75 s at 46,800,000. `CREATE INDEX CONCURRENTLY` does not block writes. Run it
  under the same name before upgrading, and the migration's `IF NOT EXISTS`
  then finds it in place:

  ```sql
  CREATE INDEX CONCURRENTLY IF NOT EXISTS toolup_facts_population_idx ON toolup_facts (scope, metric, hierarchy, period_to_ticks)
      INCLUDE (period_from_ticks, as_of_ticks, magnitude, method_identity, path, fact_id) WHERE is_head;
  DROP INDEX CONCURRENTLY IF EXISTS toolup_facts_pop_idx;
  ```

  A `CONCURRENTLY` build that fails leaves an INVALID index of that name, and
  `IF NOT EXISTS` then skips it. Drop it and build again; `pg_index.indisvalid`
  says which state it is in.

**The span index.** `toolup_facts_span_idx` holds each metric's period
lengths, so the longest is one index row. A read that names a period and a
metric bounds its range by it at both ends: a period no longer than the
metric's longest, `L`, that overlaps the window starts after `from - L` and
ends before `to + L`. Without the bound the point index's range starts at the
series' first period and the population index's runs to the metric's last, so
a 30-day read of the last month of a three-year daily series fetched and
discarded 1,065 rows; with it, the read examines the window. The longest
period is read in the statement it bounds, from the rows themselves, so a
table any release wrote reads correctly.

- **`AutoMigrate` builds it `CONCURRENTLY`**, which does not block writes: 351 ms
  over 175,200 rows on PostgreSQL 17.12. It waits for transactions already
  open on the database to finish first, so a long-running transaction delays
  the first use that builds it. Every migration statement runs with no command
  timeout (an index build took 75 s at 46.8M rows, against Npgsql's default
  of 30), so a first use that builds an index waits for it, and for the
  transactions it waits on, rather than failing; the build of any index waits
  for writes already open on the table. Only the migration's statements are
  unbounded: the reachability probe and every read and write keep the data
  source's timeout, or `CommandTimeoutSeconds`. A deployment that will not
  have a first use wait provisions the index out of band first, with the
  statement above, and composes with `SchemaMode = VerifyOnly`.
- **The store issues the bound only where the index is present and valid.**
  Without it the longest period would be a scan of the table, so the store
  reads as an earlier release did, and its first-use check reports the missing
  index through `Trace`, naming it and the table. A `VerifyOnly` deployment
  therefore takes the release unchanged, and gains the bound once it builds
  the index and restarts. A `CONCURRENTLY` build that fails leaves an INVALID
  index the migration's `IF NOT EXISTS` skips, and the first-use check reports
  it the same way: drop it, build it again and restart.
- **It costs a write nothing measurable** and the table 0.4% (1.2 MB over
  175,200 rows, because B-tree deduplication stores each scope, metric and
  period length once; 7.1 MB if every period's length were distinct).

**The citation index.** `toolup_facts_cite_idx` keys each fact by its scope
and id and carries its `disclosure` and `is_head`: what a citation join reads
of a cited fact, so the join (`ToolUp.KnowledgeStores.Postgres`'s hybrid
search) is an index-only scan with no heap fetch. It names the row read's
`disclosure` column, so `AutoMigrate` builds it after adding that column, and
`CONCURRENTLY`, so a populated table keeps taking writes while it builds. A
build that fails is reported through `Trace` and the store answers: the join
then reads each cited fact from the heap. A `VerifyOnly` deployment builds it
out of band with the statement above; the knowledge store builds the same
index under the same name when it is composed over the fact table, so
whichever starts first builds it. It is keyed as the primary key is, so the
planner may answer a lookup by id through either; both probe one row by key,
and each write maintains one more B-tree.

`payload` is the fact exactly as `BlobFactStore` serialises it; every other
column is a projection of that payload, written in the same row. Valid and
transaction time are `DateTime` ticks, so the one-tick successor rule (`AsOf`
strictly increasing within a lineage) survives the round trip; `as_of` is a
readable copy. `magnitude` is the value's rankable magnitude
(`PopulationValue.comparable`), `NULL` for a shape that has none.

**Scope isolation (GP 4).** `scope` leads every key and is a predicate of
every statement; `Sql.scopeBoundStatements` enumerates the statement shapes
and the test pack asserts each one binds it.

## Semantics

- **Idempotent by constraint.** The content address is the primary key
  within a scope; a replayed assert writes nothing and audits nothing.
- **Supersession in one transaction.** The old head's `is_head` is cleared
  and the successor inserted together. The partial unique index keeps one
  current head per lineage; writers of one lineage serialise on advisory
  locks (a batch touching more than 64 lineages takes the scope's lock
  instead), and a writer that still loses a race rolls back and re-derives.
  Chains stay linear across replicas.
- **A write's lookups do not depend on the planner's statistics.** The
  already-stored check, the read of the touched lineages' heads, the clear of
  the heads a write supersedes and the fetch of facts by content address each
  take a list, and each probes the primary key or the unique head index once
  per element of it: the statement's shape fixes that, not the planner's
  estimate. As a plain `= ANY` filter, a table never analysed (autovacuum off,
  or a load faster than it) was walked whole per batch: at 191,040 facts held
  each lookup read 191,040 rows to return none, and a batch write rose from
  122 to 564 µs a fact, until one `ANALYZE` brought it back to 111. The store
  issues no `ANALYZE` and needs no maintenance setting. On PostgreSQL 17.12,
  for a batch of 960 on a table never analysed, each lookup read 2 to 4 pages
  per id and the clear 7 to 9, at 1,000 facts held and at 100,000 alike.
- **Nor on whether the statistics have seen the scope.** Each probe binds the
  scope as a sub-select, `(SELECT @scope)`, which the planner costs at the
  column's average share of rows. Bound as a plain parameter, a scope written
  since the last `ANALYZE` was costed at a row or so, so every small index
  that leads with the scope tied with the primary key, and the smallest won:
  on PostgreSQL 16 a write's already-stored check of 20,000 ids walked the
  scope's 20,000 rows once per id, 50 s, where the primary key answers in
  milliseconds. The as-of read's fetch of superseded facts by id, the read of
  one fact by id and the read of one lineage bind it the same way: on
  PostgreSQL 17 either single read of a scope written after the last
  `ANALYZE` examined the scope's 20,000 rows (590 buffers) through the span
  index, where the primary key or the lineage index examines one.
  A check made once per row binds it the same way, so the row's key is part
  of each probe: the as-of read's check for a successor by `t` (bound as a
  parameter, it compared 10,000 superseded facts with the scope's 20,000 rows,
  200M comparisons and 4.7 s on PostgreSQL 17; bound once, one pass of the
  supersession index, 76 ms), the read of the facts with no taint node (148M
  index rows and 31 s at 20,000 facts; bound once, one probe of the node index
  per fact, 65 ms), and the migration's re-key, drop and re-lineage of a row
  (the scope's 20,000 rows per statement; bound once, one).
- **A read whose length is not bounded binds the scope as a parameter.** The
  average share is the wrong figure for a scope that holds most of the table,
  or for a small one in a table of few, so a long read bound once took an index
  where a sequential scan is cheaper, or the reverse. On PostgreSQL 17, a
  history listing of a scope of 3.15M rows in a table of 3.25M, laid down in no
  index's order, took 3.2 s and 2.2M buffers bound once against 1.1 s and
  0.46M bound as a parameter with 6 GB of shared buffers (medians of three),
  and 10.6 s against 1.6 s with 128 MB.
  - **A read that names a subject** (hierarchy and path) first counts the
    subject's rows through the subject index, up to 1,000, whatever the
    statistics say of the scope. Fewer are read the same way; a subject of
    1,000 facts or more is read by the plain statement. Both are in one
    statement, and one of them runs. A read that names one metric and a period
    as well counts the facts whose periods start in the window's range. In a
    scope of 1M rows written after the last `ANALYZE`, one subject's history of
    200 facts reads 412 buffers in 0.2 ms; the plain statement read all 1M rows
    in 1.4 s. The count costs less than a millisecond, planning included, on a
    small answer.
  - **The successors an as-of read looks for after `t`** are read through the
    transaction-time index up to 100, and by the plain statement from there.
  - **A read by metric that names no subject** binds the scope as a parameter
    too. Which binding is faster depends on whether the table fits in shared
    buffers, which the planner is not told. In a scope of 3.15M rows in a
    table of 3.25M (3.6 GB), the history of one metric in eight, bound as a
    parameter, is a sequential scan of the table: 1.2 to 1.6 s with shared
    buffers from 128 MB to 6 GB. Bound once, as release 0.55.0 did, it is an
    index read: 0.2 to 0.4 s at 4 and 6 GB, but 1.2 to 2.2 s at 2 GB and below,
    and 2.2 to 6.3 s against 1.3 to 2.8 s for two metrics. So while the table
    fits, these reads are slower than in 0.55.0: the history or as-of listing
    of one to three metrics, alone or with a level, a method or a threshold,
    1.1 to 6.8 times, and the bucketed read of them up to 1.4 times. Where one
    metric holds most of a scope, the listing is 1.2 to 1.9 times faster than
    0.55.0 or level, and the summary, the top members and the members are up
    to 2.3 times slower (tables of 1M rows that fit). A metric with a period
    is level.
  - **Three reads still walk the scope** when it was written after the last
    `ANALYZE`: a subject of 1,000 facts or more, an as-of read with 100 or
    more facts written after `t`, and a read that names no subject. The last
    includes a read by metric: in such a scope of 1M rows, the history of a
    metric of 25,000 facts takes 0.6 to 1.2 s where 0.55.0 took 20 to 39 ms,
    and that of a metric the scope does not hold walks it as well (0.8 to 0.9 s
    against under 1 ms). Analysing the table ends all three.
- **Batches are all-or-nothing.** A malformed batch is refused before any
  write, naming offenders by position (the `BlobFactStore` message); a
  storage failure rolls the whole batch back.
- **AsOf reads (law L4)** come from the same table: the current heads written
  by `t`, plus the predecessors of successors written after `t` (driven from
  the transaction-time index by the statement's shape, not by the planner's
  statistics). No separate read model, so a head dated ahead
  of the reading clock is simply not yet visible.
- **Population reads** push down the subject set, the metric, the period,
  visibility, a single named method and — when no canonical selection can
  apply — the value threshold. The statistics and the top k
  are computed in the database too, in one repeatable-read snapshot, so a
  summary row, the method mix and k members cross the wire instead of every
  member. Each statistic is computed with the shared pipeline's arithmetic:
  counts, the period bounds, the minimum and maximum (`numeric` comparison is
  exact decimal comparison), the freshness histogram (`as_of >= t - window`),
  the method mix (ordered ordinally in .NET) and the top k (by value, ties by
  content address, re-ranked in .NET by `PopulationRanking.rankMembers`). The
  sum is exact in `numeric`, and the mean is the same `total / count` division,
  taken in .NET. Three cases still read every member and run the shared
  `PopulationQueryTypes` functions in memory, because the database cannot
  compute them with identical decimal arithmetic:
  - a canonical-method selection with two methods present to choose between
    (the in-snapshot probe finds them);
  - a sum whose left-to-right `decimal` fold would round, where the sum of
    absolute values at the largest scale overflows `decimal`'s mantissa;
  - a freshness window reaching past `DateTime`'s range, where the shared
    derivation throws.

  Only the ranked top-k are read in full.
- **Audit (GP 6)** is the blob store's: `FactAsserted` (+ `FactSuperseded`)
  per fact on the scalar path, one `FactBatchAsserted` row per batch, under
  the reserved `_facts` source module, written after the commit.
- **Listing order.** A point read is ordered by (hierarchy, metric, period
  start) as the contract says; ties are broken by content address.
- **A fact's identity does not depend on the machine.** The content address
  and the lineage key read each period endpoint through `Fact.instant`: a
  `Utc` value as it is, an `Unspecified` value as UTC, a `Local` value
  converted. `lineage_hash` is the hash of the lineage key of the fact the
  row's `payload` reads back as, like every other column. So a row written,
  migrated or verified on a machine in any zone carries the value a UTC
  server computes. Rows keyed on a non-UTC host before this rule have a
  shifted `lineage_hash`; `--verify` names them and `--ids` moves them (see
  `docs/migrations/1178-fact-identity-timezone-independent.md`).

## Operating it

`ExplainQuery(scope, query)` returns the executed plan
(`EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)`) of a point read's visible-heads
statement — which index answered, and how many rows it touched. At 300,000
subjects in one scope a subject-and-metric point read touched 5 rows, with
no sequential scan. `ExplainPopulation(scope, query)` does the same for a
population read's summary statement: on a correctly indexed table
it is an `Index Only Scan` on `toolup_facts_population_idx` touching one row per
subject of the asked period.

**The population read is linear in the population, not flat
(measured).** Measured on one local PostgreSQL 17 with four concurrent callers,
the same table and statement shapes the load harness runs. Each population is
`N x 1 metric x 4 weeks`, and the read ranks the latest week (top 10). Each
cell is the p50 / p95 in ms:

| Subjects | Before (member read) | After (aggregates in the database) |
|---:|---|---|
| 25,000 | 250.52 / 391.20 | 81.59 / 245.75 |
| 100,000 | 737.01 / 1,351.16 | 229.43 / 303.83 |
| 300,000 | 1,875.44 / 2,232.92 | 659.28 / 858.41 |

The read is about three times faster at every size, and it still grows with
the population. What remains is the database's own scan of the matching rows.
Every statistic is defined over the whole filtered population, at an `AsOf`
instant, a period, a subject prefix and a threshold the caller chooses. No
per-query read can therefore touch fewer rows than the population. A flat read
needs an aggregate maintained on every write, and this companion does not build
one. `docs/rag/performance.md` has the breakdown and the reasoning.

**History no longer costs the read anything (measured).** The cell above
had 4 weeks of history. At 3 metrics x 52 weeks, one metric's latest week is
1/156 of the table, and before the population index every statement scanned the
whole table. Population read p50 / p95 in ms, four concurrent callers:

| Subjects (facts) | Before | After |
|---:|---|---|
| 25,000 (3,900,000) | 1,286.42 / 1,959.17 | 32.98 / 39.00 |
| 100,000 (15,600,000) | 16,268.31 / 16,721.22 | 124.40 / 141.21 |

A 300,000-subject population read 386.65 / 520.37. The read still grows with the
population, at about 1.2 µs per subject. A write-maintained aggregate was
prototyped and measured. Its read was flat (0.05 ms), but no shipped caller's
question can be answered by it alone, and four concurrent writers to one metric's
period queued on its row, tripling their median assert. So it was not built. The
index costs about 247 bytes a row and about 8% of bulk-seed throughput, with no
measurable change per assert. The performance document has the full tables.

## Modelled facts

`PostgresModelledFactStore` is the package's `IModelledFactStore`: published
model outputs (`Fuaran.Facts.ModelledFact`) kept in a table of their own,
never the observed store's. No statement of either store names the other's
table, so an observed read cannot return a modelled row. The boot preflight and
the store's first use check that the configured table has a `modelled_fact_id`
column, so a store pointed at the observed table is refused and leaves it
untouched.

```fsharp skip=fragment
app
|> FactsCompose.withModelledFactStore
|> PostgresModelledFactStoreCompose.withPostgresModelledFactStore
    connectionString
    PostgresModelledFactStoreOptions.defaults
```

`withPostgresModelledFactStore` replaces the blob-backed store that
`FactsCompose.withModelledFactStore` registers, whichever is composed first.
`withPostgresFactStore` backs the observed store only. To keep both kinds in
Postgres, compose both builders. They may share a database.

The schema (`ModelledFactSql.migration`), for provisioning out of band under
`SchemaMode = VerifyOnly`:

```sql
CREATE TABLE IF NOT EXISTS toolup_modelled_facts (
    scope text NOT NULL,
    modelled_fact_id text NOT NULL,
    hierarchy text NOT NULL,
    path text[] NOT NULL,
    metric text NOT NULL,
    period_from_ticks bigint NOT NULL,
    period_to_ticks bigint NOT NULL,
    model_id text NOT NULL,
    model_version text NOT NULL,
    dataset_vintage_hash text NOT NULL,
    run_mode text NOT NULL,
    as_of_ticks bigint NOT NULL,
    payload text NOT NULL,
    PRIMARY KEY (scope, modelled_fact_id)
);
CREATE INDEX IF NOT EXISTS toolup_modelled_facts_model_idx
    ON toolup_modelled_facts (scope, model_id, model_version, metric);
CREATE INDEX IF NOT EXISTS toolup_modelled_facts_subject_idx
    ON toolup_modelled_facts (scope, metric, hierarchy, period_from_ticks);
```

The content address is the key. A replayed record is a no-op. A publish is
one transaction that refuses the whole list when a different record is
already stored under one of its ids. There is no supersession: a model re-run
is a new vintage (`ModelVersion`), and a reader chooses it in the query.

The read by id and a publish's check of its ids probe the primary key once
per id, as the observed store's write lookups do, whatever the planner's
statistics. As a plain `= ANY` filter, a table never analysed was walked
through its model index: a lookup of 960 ids read 200,000 rows at 100,000
records held. The migration runs with no command timeout, as the observed
store's does.

A query by model alone, or with its version or a metric, binds the scope as
those probes do, so one model of a scope written since the last `ANALYZE` is
read through the model index: 100 records of 20,000 in 98 buffers, where the
scope was walked in 20,145. Every other query binds the scope as a parameter.

## Migrating from `BlobFactStore`

`FactStoreMigration.migrate` moves a deployment's facts from its
`BlobFactStore` into the table without losing history, and proves the copy.

**Why not re-assert the facts.** `IFactStore.Assert` stamps a new transaction
time. Every `AsOf` read depends on each fact's original transaction time and
its supersession link (law L4), so a copy through `Assert` answers "what did
we know at `t`" differently from the source. The migration writes each row
raw instead, through the same row projection the store's own writes use:
original content address, transaction time, supersession link and head flag.

**What it does, per scope.** First it counts the scope's fact blobs (one
listing, no download) and refuses a scope that holds more than
`MaxScopeFacts` (default 300,000), naming the count and the bound (Phase
964; see "Memory" below). Then:

1. Reads every fact blob (`BlobFactStore.ExportScope`). A blob that does not
   read, parse, or sit under its own content address refuses the scope and is
   named, unless `AllowUnreadableSource` says otherwise (the blob store's own
   reads of such a scope fail, so accepting it migrates the facts that do read,
   and the verification compares against those).
2. Checks the source is a fact base the table can hold: content addresses
   unique, every chain linear with strictly increasing transaction time, one
   current head per lineage. A violation refuses the scope, naming each fact.
3. Writes the facts in (transaction time, content address) order, a page per
   transaction (`PageSize`, default 1,000). Each page is staged with a binary
   `COPY` and inserted with `ON CONFLICT (scope, fact_id) DO NOTHING`, under
   the scope's exclusive write lock, and records its progress in
   `<table>_migration` in the same transaction.
4. Verifies source against target: every row's presence, payload,
   transaction time, supersession column, lineage hash and head flag; every
   lineage's chain as the target's columns walk it; and both stores' `AsOf`
   reads (current heads and history) at `AsOfSamples` of the source's
   transaction times, one tick before each, and the end of time. Each
   difference names its fact id.
5. Writes one `FactStoreMigrated` audit record to `IEventStore` under the
   reserved `_facts` source: source, target, counts and verification result.
   The per-fact `FactAsserted` history already lives in `IEventStore`, so no
   per-fact event is re-emitted.

**Resumable.** An interrupted run leaves its committed pages and their
progress row; the next run continues after the last committed page. A page
replayed from the start writes nothing, because the content address is the
primary key. A scope an earlier run verified over the same source facts (a
digest of their content addresses) is skipped.

**Memory.** A scope is read whole, and so is the target's copy
of it during the verification: the source check and the differential both
need every fact of a lineage at once. One scope therefore costs roughly twice
its facts in memory, and the blob store has no bound of its own to lean on.
`MaxScopeFacts` is that bound, checked before any fact is read, and
`migrate` and `verify` both refuse a larger scope with a named difference
(`scope holds N fact blobs, above the migration's bound of M`) and a
non-zero exit. A host with the memory for a larger scope raises
`MaxScopeFacts` for that run. Paging the read would bound the copy alone and
leave the verification unbounded, so the bound is the honest form.

**Where to run it: `toolup facts migrate`.** Compose the task beside the
store, and the `toolup` CLI runs it through the composition root, with no
listener bound:

```fsharp skip=fragment
ServerApp.empty
|> ServerApp.withStorage blob
|> FactsCompose.withOptions FactsComposeOptions.defaults
|> PostgresFactStoreCompose.withPostgresFactStore connectionString PostgresFactStoreOptions.defaults
|> FactStoreMigrationCompose.withFactsMigrateTask
```

```powershell
toolup facts migrate --dll ./publish/App.dll --all-scopes --dry-run   # check, write nothing
toolup facts migrate --dll ./publish/App.dll --all-scopes             # migrate and verify
toolup facts migrate --dll ./publish/App.dll --all-scopes --verify    # verify again before the switch
```

The CLI stays dependency-free: it starts the root in its
`--operator-task facts-migrate` startup mode, and the task (`FactsMigrateTask`)
builds the source over the composed `IBlobStorage`, takes the composed
`PostgresFactStore` as the target, and audits into the composed event store,
so no connection string or storage credential is ever a flag. `--ids` moves
persisted fact ids onto the canonical frame through the same task, and then
moves each stored `lineage_hash` that differs from the hash recomputed from
its row's payload, in one guarded transaction per scope.
`FactsMigrateTask.run` is the same entry point for a host that builds its own
stores. The library form, for a console or script that references this
package directly:

```fsharp skip=fragment
let events: IEventStore = (* the deployment's event store *)
let source = BlobFactStore(blobStorage, events, registry, (fun () -> DateTime.UtcNow))
use target = PostgresFactStore.create connectionString PostgresFactStoreOptions.defaults events registry (fun () -> DateTime.UtcNow)
let! scopes = scopeEnumerator.ListScopes()
let! report = FactStoreMigration.migrate source target events FactStoreMigrationOptions.defaults scopes
printfn "%s" (FactStoreMigration.render report)
exit (FactStoreMigration.exitCode report)   // 0 only when every scope verified
```

Build both stores with the same metric registry (or both without one): the
verification compares their `AsOf` reads, and the registry decides the
canonical-method selection those reads apply. `FactStoreMigration.verify`
runs the same check without writing anything.

**The procedure.**

1. **Stop writers.** Every replica that asserts facts, including scheduled
   recomputation. The verification is a snapshot comparison, so a fact
   written to the blob store mid-run is simply not migrated.
2. **Migrate.** Run `migrate` over every scope. Re-run it until the exit code
   is `0`; a re-run continues where the last one stopped and skips verified
   scopes.
3. **Verify.** `migrate` verifies each scope it copies. Read the rendered
   report: a failed scope lists each difference by fact id. Run `verify` again
   immediately before the switch if any time has passed.
4. **Switch the composition.** Add `PostgresFactStoreCompose.withPostgresFactStore`
   after the root's `FactsCompose.withOptions`, deploy, and restart writers.
5. **Roll back** by removing that line and redeploying. The migration never
   writes to or deletes from the blob store, so the blob store is exactly as
   it was when writers stopped. Facts asserted after the switch are in the
   table only; before rolling back past them, decide whether to lose them or
   re-assert them against the blob store. To retry a migration from nothing,
   delete the scope's rows and its progress row:
   `DELETE FROM toolup_facts WHERE scope = '<scope>'` and
   `DELETE FROM toolup_facts_migration WHERE scope = '<scope>'`.

Memory: a scope is read whole, as the blob store's own population read and
assert already do; the rows are written a page at a time.

## Testing

The contract packs, the differential against `BlobFactStore`, the audit
shape, racing writers, the schema modes, the 300,000-subject read and a
batch write's lookups on a table never analysed run against a live database
when `TOOLUP_TEST_POSTGRES` holds a connection string:

```powershell
docker run -d --name toolup-pg -e POSTGRES_PASSWORD=<password> -p 5432:5432 postgres:17
$env:TOOLUP_TEST_POSTGRES = "Host=localhost;Port=5432;Username=postgres;Password=<password>;Database=postgres"
dotnet run --project src/FactStores/ToolUp.FactStores.Tests -- --filter-test-list "PostgresFactStore (live)"
dotnet run --project src/ToolUp.Cli.Tests -- --filter-test-list "the task over a composed provider (live)"
```

Unset, the live arm reports one Pending case; the options, statement-shape,
scale-guard and composition tests run regardless. Read the passed count, not
the exit code: an unarmed arm and a filter that matches nothing both exit 0.

CI runs every list the variable arms on every push, in the `postgres-live`
job of `.github/workflows/checks.yml`, against a PostgreSQL 17 service
(`pgvector/pgvector:pg17`); the job fails when a list passes fewer cases than
its floor, or a pack fails or errors any.
It is not yet a required check.
