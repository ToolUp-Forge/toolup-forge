# Migration — Phase 1577: a windowed fact read costs its window

**Status:** additive. No public member moves. `PostgresFactStore` gains one index, which `AutoMigrate` builds
without blocking writers, and a read that names a period and a metric gains a lower and an upper bound on the
range it scans. What every read returns is unchanged.

## What was measured

A read that names a period tests overlap: `period_from_ticks < @period_to AND @period_from < period_to_ticks`. The
point index is `(scope, hierarchy, path, metric, period_from_ticks)`, so the first half bounds the index range from
above and nothing bounds it from below: the range starts at the series' first period, and every row in it is fetched
from the table to test `period_to_ticks`. Over one series of 1,095 daily periods on PostgreSQL 17.12 the plan the
database reports for a read of 30 periods is:

| Window | Rows returned | Rows fetched and discarded | Buffers |
|---|---|---|---|
| The first 30 days | 30 | 0 | 38 |
| A middle 30 (days 532 to 561) | 30 | 532 | 580 |
| The last 30 days | 30 | 1,065 | 1,122 |

The population read has the mirror of it. Its covering index is keyed `(scope, metric, hierarchy, period_to_ticks)`,
so its range is bounded from below and runs to the metric's latest period: a one-day read of one metric over 40
subjects is index-only and discards 43,760 index rows on the first day of the history, 21,880 on the middle day and
none on the last. The slice read and every read through a subject branch plan onto the same index and pay the same.

Every reader that names a period also names a metric: the series and point reads, the slice read, the browse
table's read, the change signal's point and table reads (the tolerance trigger), and the fact, population,
aggregate and forecast tools. Each one pays one of the two scans above.

## Decision

**1. The range gains its bound from the longest period the metric holds.** A period whose length is at most `L`
overlaps the window only if it starts after `@period_from - L` and ends before `@period_to + L`, so the read adds

```sql
AND f.period_from_ticks > @period_from - L AND f.period_to_ticks < @period_to + L
```

where `L` is read in the same statement, from the same snapshot, as the longest period of the scope's metric:
`(SELECT max(period_to_ticks - period_from_ticks) FROM <table> WHERE scope = @scope AND metric = @metric)`. Every row
the overlap test admits passes both bounds, so the answer cannot move: the bounds only cut the range. A new index
answers `L` with one index row:

```sql
CREATE INDEX CONCURRENTLY IF NOT EXISTS <table>_span_idx ON <table> (metric, scope, (period_to_ticks - period_from_ticks));
```

It leads with the metric, not the scope. Deduplication makes it far smaller than the primary key, so led by the
scope it could win a probe by id wherever the planner has no statistics for the scope, and walk the scope per id. A
table that holds the earlier definition, `(scope, metric, ...)`, has it dropped and rebuilt by `AutoMigrate`; under
`VerifyOnly`, drop it and build this one.

The first bound closes the point index's range from below; the second closes the population index's from above.

Considered and not taken:

- **A kept bound**, a stored longest period per metric, maintained by each write. A writer that does not maintain it
  (an earlier release still running during an upgrade, a bulk load, a hand insert) leaves the stored figure short,
  and a read bounded by a short figure drops facts it should return. A bound derived from the rows in the read's own
  snapshot is right whatever wrote them.
- **An index that leads on the period's end.** It bounds the range from below and leaves it open above: a read of
  the last 30 periods is cheap and a read of the first 30 scans to the series' end, and a middle window scans half
  the series. The population index is already that index, and the second table above is what it costs.
- **A range index** (`int8range` under GiST). The scope and the subject keys need the `btree_gist` extension, which a
  role without the right to create extensions cannot install, and the index is larger and slower to write than a
  B-tree.
- **The longest period of the series** rather than of the metric. Its index repeats the subject's path, and the
  slice and population reads name no subject. The metric is the grain every reader names.

What the metric's grain costs: a series reads the periods that start within its metric's longest period before the
window. A daily series whose metric holds only days examines the window. One whose metric also holds a yearly fact
examines up to a year of periods before the window, which over the three years above is 395 rows rather than 1,095.

A read that names a period and no metric keeps today's clause. No reader in the platform makes one.

**2. What it costs.** Measured on PostgreSQL 17.12 over the same 175,200 rows (40 subjects, 4 metrics, 1,095 daily
periods each, a payload of 840 characters), written with `INSERT … SELECT` into a table carrying the store's indexes,
five runs each way, alternated:

| | Without `span_idx` | With `span_idx` |
|---|---|---|
| Writing 175,200 rows, median | 7.6 s | 7.5 s |
| Table and indexes | 316,194,816 bytes | 317,358,080 bytes |
| Of which indexes | 111,075,328 bytes | 112,238,592 bytes |

The index is 1.2 MB here because B-tree deduplication stores one key per scope, metric and period length; the write
cost is inside the runs' spread (6.7 to 10.3 s). With every row's period length distinct, the index would be
7.1 MB, a quarter of the point index's 26.5 MB.

**3. What a deployed table needs, and how it gets it.** Only the index: the bound is computed from the rows, so a
table an earlier release wrote reads correctly as it stands. `AutoMigrate` builds the index at start-up with
`CREATE INDEX CONCURRENTLY IF NOT EXISTS`, which does not block writes, so it is safe beside a running writer and
beside a replica of the earlier release: 351 ms over the 175,200 rows above. The store then reads whether the index
is present and valid, and issues the bound only when it is. Without it the bound would cost more than it saves (the
longest period is then a scan of the table, 112 ms against 4 ms for the read it bounds), so a store without the
index reads as before and says so once, at start-up, through `Trace`, naming the index and the DDL. A `VerifyOnly`
deployment therefore need not act before it takes the release; it gains the bound when it builds the index and
restarts.

**4. The population read is affected, and gains.** It shares the clause, so its range is closed above as well:
a one-day read of one metric reads the asked day's heads on any day of the history. Its latest-period read was
already narrow and stays so.

## What changed

- `Sql.migration` gains `CREATE INDEX CONCURRENTLY IF NOT EXISTS <table>_span_idx`. Its statements already ran one
  at a time outside a transaction, which `CONCURRENTLY` requires.
- The period clause gains the two bounds when the read names a metric and the store found the index present and
  valid at construction. Every reader goes through that clause: the point and series reads, the full-history read
  (`IncludeSuperseded`), the subject-branch reads, and the population read's summary, method mix and top k.
- Construction reads `pg_index.indisvalid` for the index after the schema step, in both schema modes, and reports a
  missing or invalid index through `Trace`: `[PostgresFactStore] Index '<table>_span_idx' on table '<table>' is
  missing, or INVALID after a failed CONCURRENTLY build: …`.
- No public member moves. `ExplainQuery` and `ExplainPopulation` show the bound in the plans they return.

## Held live

`PostgresFactStoreTests.fs`, under `TOOLUP_TEST_POSTGRES`, on PostgreSQL 17.12:

- Over 8 subjects of 1,095 daily periods, a 30-day read of one series examines 32 rows, the window and the reads of
  the longest period, at the start, the middle and the end of the series (15, 17 and 15 buffers). The test holds
  the last 30 days to at most twice the window and to no more than the first 30. With the index dropped, the store
  started `VerifyOnly` names it at start-up, and the same middle read examines 577 rows; the planner answers
  either end of the history from the index that is narrow there, but no index is narrow in the middle. A one-day
  population read on the first day reads 12 to 15 buffers bounded and 123 without the index. `AutoMigrate` then
  builds the index on that table and the read is bounded again.
- Over two subjects holding days, weeks that start mid-week, thirty-day months, a 200-day period and a 400-day
  one, with a day and a 200-day period superseded and four rows deleted (both 400-day periods among them, so the
  bound tightens), 170 windows of 1, 2, 7, 30 and 75 days from before the history to after it answer the same
  facts, in the same order, with and without the bound: the point read, the full-history read and the subject
  branch read as of now and as of before the supersessions, and the population read as of both.
- Both tests were run once with the bound switched off in the store, and both failed: the last 30 days examined
  240 rows, and the bounded plan named no longest-period read.

## What a deployment does

Nothing, in either schema mode, and nothing reads differently: the phase is not consumer-facing.

- **`AutoMigrate`** (the default) builds the index at the first start of the release, without blocking writes. A
  table so large that the build outlasts the data source's command timeout is indexed out of band first, with the
  statement in the companion README; the migration's `IF NOT EXISTS` then finds it.
- **`VerifyOnly`** starts as before and reports the missing index at start-up; its reads cost what they cost
  before until it runs the statement in the companion README and restarts.
