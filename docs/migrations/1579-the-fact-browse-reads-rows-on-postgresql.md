# Migration — Phase 1579: the fact browse reads rows on PostgreSQL

**Status:** additive. The row form of the series read, `IFactSeriesRowRead`, and the row it returns,
`FactSurfaceRow`, become public in `ToolUp.Facts.Server`, so a fact store in another package can answer the
browse's series read from its own rows. `PostgresFactStore` implements it. `AutoMigrate` adds two nullable
columns to the fact table without rewriting a row. What every read returns is unchanged.

## What was measured

PostgreSQL 17.12. One sku of a daily table, 1,095 facts written through the table writer, then the browse's
series read of the last N days through the platform's disclosure gate, the median of nine reads:

| Points | Elapsed | Allocated | Stored facts decoded |
|---|---|---|---|
| 30 | 11.4 ms | 1,379 KB | 30 |
| 364 | 45.3 ms | 16,569 KB | 364 |
| 1,095 | 51.8 ms | 47,869 KB | 1,095 |

About 45 KB is allocated for each point, nearly all of it the decode of the point's stored fact. The read goes
through `IFactStore.Query` because the seam that lets the browse answer from rows was internal to the facts
server assembly: the blob store could implement it and the PostgreSQL store, in another package, could not, so
the browse read every point as a whole fact.

A batch of 1,095 facts written with `AssertBatch` took 171.9 ms (median of five); a stored row averaged 881 bytes,
of which the payload was 569.

## Decision

**1. A row's disclosure and period label are columns, filled at write; a row an earlier release wrote is read
from its payload and never rewritten.** The table gains

```sql
ALTER TABLE <table> ADD COLUMN IF NOT EXISTS disclosure text NULL;
ALTER TABLE <table> ADD COLUMN IF NOT EXISTS period_label text NULL;
```

`disclosure` is `Disclosure.toString` of the fact's classification and `period_label` its `Period.Label`. Every
write fills both, from the same read-back of the payload every other column is projected from, so a column cannot
say something the fact does not. The value needs no column: a scalar head's value is the `magnitude` column the
table already carries (exactly as the blob store's surface rebuilds it), and a head that is not a scalar has no
magnitude and is read from its payload.

The row read selects the member columns, the two new ones and, only where a row needs it, the payload. A row whose
`disclosure` is null was written by an earlier release: the column is never null for a row this release writes,
because every fact has a classification. That row, and a head that is not a scalar, are decoded from their
payload; every other row is answered from its columns, with no fact decoded.

What it costs:

- **A write** carries two short text values more per row. Measured as above: see "What was measured after".
- **The table** grows by the two values: a classification name and a label such as `2026-03-14`, about 20 bytes
  on a row of 881.
- **A deployed table** gains two nullable columns with no default. PostgreSQL records that in the catalogue and
  rewrites no row; the statement takes the table's exclusive lock for that moment. Rows already stored keep null
  columns and are read from their payload, as they are today, so a deployed table reads correctly with no
  conversion, and its rows answer from their columns as they are superseded by new writes. A role without DDL
  rights (`VerifyOnly`) runs the two statements from the companion README; until it does, the store reads and
  writes as the release before this one did, reports the columns through `Trace` at start-up, and the browse reads
  through `Query`.

Considered and not taken: **the three read out of the payload in the database** (`payload::jsonb`). It needs no
write and no column, but every read parses every row's whole payload in the database, and the SQL would have to
know two stored encodings (the specification's and the legacy saved shape) and keep knowing them as the encoding
moves; a value read that way still has to be decoded in .NET from a fragment no public reader takes. The column
costs a write a few bytes once and the read nothing.

**2. The seam keeps its names and namespace and moves beside the contract.** `IFactSeriesRowRead` and
`FactSurfaceRow` move from `BlobFactStore.fs` and `FactSurface.fs` into `IFactStore.fs`, in `ToolUp.Facts`, and
become public, with `FactSurfaceRow.ofFact` (the projection the blob store's surface fold used privately). The blob
store's implementation and the composed history pack's test double compile unchanged. The seam's contract is
stated for any store: the rows `Query` would return as facts for the query, in the same order, or `None` where the
store cannot answer identically; a store may decline any query. The release class is what the surface guard
reports: two types and one module added, nothing moved or removed, so **additive**.

The row is a record, so a field added to it later is a breaking change; that is the cost of a public record, and
it is the shape the browse already reads.

**What the row read does not check.** A fact read through `Query` is checked to be the fact its content address
names. A row answered from columns is not: the columns were projected from the payload when it was written, as the
blob store's surface rows were projected from the facts they summarise. A payload written over after the fact is
found by every read that decodes it, and not by this one.
