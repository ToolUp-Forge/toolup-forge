# Migration — Phase 1778: the disclosure gate reads only the taint ancestry of what it judges

**Status:** additive. No signature or record changes. One interface and one function are added to `ToolUp.Facts.Core`,
and `PostgresFactStore` gains two indexes. No table, column or stored row changes.

**Affected:** a deployment that composes a taint-walking disclosure policy over `PostgresFactStore`. Under `AutoMigrate`
there is nothing to do. Under `VerifyOnly`, build the two indexes below to get the faster check. A host that supplies
its own fact store may offer the new read; one that does not is read as before.

## What changes

A check used to read the disclosure-taint index of the whole scope to judge one fact, so its cost grew with every
unrelated fact the scope held. It now reads the nodes of the facts it judges and of everything they were derived from.
Verdicts, crossings and audit rows are the same: the walk over the ancestry answers what the walk over the whole index
answers.

## The capability

```fsharp
type IDisclosureTaintAncestrySource =
    inherit IDisclosureTaintIndexSource
    abstract ReadTaintAncestry:
        scope: ResolvedScope * factIds: string list * inputs: string list -> Async<DisclosureTaintIndex option>
```

- **`factIds`** are the facts judged. **`inputs`** are evidence inputs of figures the store holds no node for, such as a
  member of a population that nothing has quoted; what produced each of them is part of the answer.
- **`Some index`** holds the node of every fact in the closure: each id asked for, each fact named by, or producing, an
  input asked for, and so on upwards. It may hold more, since a node the walk does not reach decides nothing.
  `DisclosureTaintIndex.ancestry` is the exact closure over an index in hand, and is what the contract compares with.
- **An id the store holds no fact for has no node in the answer**, exactly as it has none in the whole index.
- **`None`** means the store cannot say that its answer would be complete. A store never answers with part of an
  ancestry: a missing producer would look like a fact derived from nothing, which is an admission.

**How the gate chooses.** It asks for the ancestry when the store offers it, and reads the whole index when the store
does not, or answers `None`. A failure is raised as before and judges nothing. The capability inherits the whole-index
read, so a store that offers the one always offers the other.

## How PostgreSQL answers

The read is one statement, so one snapshot. From a fact it goes to the inputs in the fact's node (`<table>_taint`), and
from an input to the fact it names and to the facts that produced it. Each step is a probe by key.

A producer is found through two indexes, each over an expression of the row itself:

| Index | Over | Finds |
|---|---|---|
| `<table>_prod_idx` | the fact table | the facts whose stored payload is a series of that version |
| `<table>_taint_prod_idx` | `<table>_taint` | the nodes that record that version as produced, whose fact's row may be gone |

**There is no separate record of who produced what, so there is none to be missing or stale.** PostgreSQL keeps an index
for every row, whoever wrote it: this release, an earlier one, `toolup facts migrate`, or an operator's own `INSERT` or
`COPY`, whatever columns it names. Nothing is filled in after an upgrade, and the first check of a scope is as short as
the next.

- **A row whose version cannot be told is in every answer.** The expressions recognise the two encodings the store has
  written, from the first character. A payload laid out another way, or a version holding a quote, a backslash or a
  control character, is taken as a producer of whatever is asked for. That costs time in a scope that holds many such rows
  and hides nothing. A fact whose version holds a NUL and that has inputs of its own sends every check of its scope to
  the whole index for as long as it is stored.
- **Versions are compared by their first 500 characters**, which bounds the key. Two alike that far add a fact to an
  answer; the walk then compares them whole. PostgreSQL refuses an index entry of more than about 2,700 bytes, so in a
  scope whose id is longer than some 680 bytes the write of a fact with a long version in four-byte characters fails.
- **The answer is `None`, and the check reads the whole index**, when a fact it reaches is stored and has no node, when
  one of the nodes holds an input the statement did not meet, or when the ancestry is longer than 10,000 rows (below).
  `None` is also the answer while either index is missing or invalid.
- **The whole-index read records every missing node, as before, and now answers only from nodes that one snapshot shows
  to be every stored fact's.** It used to take the nodes in a second statement, so one deleted between the two was
  missing from that check. It records and reads again, as many times as a write is attempted, and then raises.

So nodes may be deleted to have them recorded again, as
[the page on routine versions](1537-routine-version-narrowing.md) says to, while hosts run.

**What the check rests on.** For every row the store writes, the ancestry is that of the whole index: no figure the whole
index refuses is admitted through it. Both trust a node that is there. `<table>_taint` is the store's own: a node edited
by hand is believed by either read.

**One difference, for a row that cannot be read as its own.** A stored fact that cannot be read as its own (altered
outside the store so that it no longer reads or no longer gives its id, or still awaiting the id migration), and which has
no node, makes the whole-index read raise, so it used to stop every check of its scope. The ancestry read leaves it out
unless it reaches it, so a fact derived from what an altered row produced before is judged without it. A check that reaches
the row raises, and so does one that falls back to the whole index for another reason, such as an ancestry over the bound
below. The id covers a value only where the fact is asserted by a person, so an altered value of a computed or imported
fact is believed by both reads while the altered text still reads as a fact. Neither read is a check of the table's
integrity.

## What it costs and saves

Measured on one workstation against a local PostgreSQL 17, one scope of 60,061 facts, half of them derived from one
restricted source, three evidence inputs each:

| | Before | After |
|---|---|---|
| A check of one fact, median of 21 | 271 ms, 168 MB allocated | 4.3 ms, 0.08 MB |
| A check of twenty facts, median of 21 | 271 ms, 169 MB | 8.4 ms, 0.63 MB |
| The first check of a scope | 731 ms | 50 ms |
| 60,000 facts written in batches of 5,000, two runs | 5.2 and 5.3 s | 5.7 and 5.8 s |
| One fact written, median of 60, two runs | 1.1 and 1.2 ms | 1.1 and 1.3 ms |

**A long ancestry is left to the whole index.** A row of the walk, a fact or a version, costs about as much as a whole
fact costs the whole-index read. On scopes of 60,000 facts the two took the same time at 48,000 to 57,000 rows. The read
therefore ends at 10,000 rows, a fifth of that, and answers `None`; a request that already names more is not walked at all.
The figure is a constant of the store and not an option: it only ever decides which read answers.

| Facts upstream of the one judged, of 60,000 | Rows | A check before | After |
|---|---|---|---|
| 364 | 1,456 | 332 ms | 12 ms |
| 1,093 | 4,372 | 336 ms | 27 ms |
| 3,280 | 13,120, over the bound | 337 ms | 334 ms |
| all of them | 240,000, over the bound | 425 ms | 444 ms |

A walk given up costs 40 to 55 ms and 7 to 8 MB beside the whole read. In a small scope that is the larger part: a check
whose ancestry is all of a scope of 2,400 facts, just within the bound, takes 48 ms where it took 13.

The first start under `AutoMigrate` builds both indexes, which took 1.2 s on that table. Writes continue meanwhile.

## A `VerifyOnly` deployment

Without the indexes the store writes and reads as it did, and names what is missing once, at first use, through `Trace`.
To build them, run the two statements `Sql.taintAncestry` gives for the fact table, after `Sql.migration`, each on its
own and outside a transaction block. Take them from the function and not from a copy: a check uses an index only when its
expression is the one the store asks with. The application's role needs no new grant. Restart the hosts afterwards.

## Rolling back, and running two releases at once

An earlier release ignores the indexes, and PostgreSQL keeps them for the rows it writes. Drop them once no host of this
release runs. A running host that loses one answers the same, but each step of its walk then scans the table, until the
host is restarted.
