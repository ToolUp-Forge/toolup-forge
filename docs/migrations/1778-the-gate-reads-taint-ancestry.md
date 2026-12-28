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
  and hides nothing.
- **Versions are compared by their first 500 characters**, which bounds the key. Two alike that far add a fact to an
  answer; the walk then compares them whole.
- **The answer is `None`, and the check reads the whole index**, when a fact it reaches is stored and has no node, or when
  one of the nodes holds an input the statement did not meet. The whole-index read records every missing node, as before.
  `None` is also the answer while either index is missing or invalid.

So nodes may be deleted to have them recorded again, as
[the page on routine versions](1537-routine-version-narrowing.md) says to, while hosts run.

**What the check rests on.** The ancestry is that of the whole index: no figure the whole index refuses is admitted
through it. Both trust a node that is there. `<table>_taint` is the store's own: a node edited by hand is believed by
either read.

## What it costs and saves

Measured on one workstation against a local PostgreSQL 17, one scope of 60,061 facts, half of them derived from one
restricted source, three evidence inputs each:

| | Before | After |
|---|---|---|
| A check of one fact, median of 21 | 268 ms, 169 MB allocated | 4.2 ms, 0.08 MB |
| A check of twenty facts, median of 21 | 271 ms, 169 MB | 7.9 ms, 0.64 MB |
| The first check of a scope | 749 ms | 54 ms |
| 60,000 facts written in batches of 5,000, two runs | 5.0 and 5.1 s | 5.1 and 6.0 s |
| One fact written, median of 60, two runs | 1.1 and 1.1 ms | 1.3 and 1.1 ms |

**A check whose ancestry is the whole scope is slower than it was**: over 60,000 facts that all lie upstream of the one
judged, 1.36 s and 418 MB against 0.42 s and 269 MB. The walk probes by key for every fact, where the whole-index read
scans once. The read pays while the ancestry is a small part of its scope.

The first start under `AutoMigrate` builds both indexes, which took 1.1 s on that table. Writes continue meanwhile.

## A `VerifyOnly` deployment

Without the indexes the store writes and reads as it did, and names what is missing once, at first use, through `Trace`.
To build them, run the two statements `Sql.taintAncestry` gives for the fact table, after `Sql.migration`, each on its
own and outside a transaction block. Take them from the function and not from a copy: a check uses an index only when its
expression is the one the store asks with. The application's role needs no new grant. Restart the hosts afterwards.

## Rolling back, and running two releases at once

An earlier release ignores the indexes, and PostgreSQL keeps them for the rows it writes. Drop them at any time once no
host of this release runs; a running host that loses one answers the same, more slowly, until it is restarted.
