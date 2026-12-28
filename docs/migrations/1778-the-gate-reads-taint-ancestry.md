# Migration — Phase 1778: the disclosure gate reads only the taint ancestry of what it judges

**Status:** additive. No signature or record changes. One interface and one function are added to `ToolUp.Facts.Core`,
and `PostgresFactStore` gains two tables, a column and a partial index beside its fact table.

**Affected:** a deployment that composes a taint-walking disclosure policy over `PostgresFactStore`. Under `AutoMigrate`
there is nothing to do. Under `VerifyOnly`, provision the relations below to get the faster check. A host that supplies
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

## What PostgreSQL holds

| Relation | Holds |
|---|---|
| `<table>_taint_edge` | a row for each input of each node, and for each data-object version a node produced |
| `<table>_taint_scope` | the scopes whose edges are complete for every fact stored before the column below existed |
| `<table>.taint_indexed` | `true` where the writer recorded the fact's node and edges with it, `false` where the writer knew nothing of them, null for a fact stored before the column |
| `<table>_unindexed_idx` | a partial index of the `false` rows, which is empty while every writer records edges |

An input and a produced version are matched by the SHA-256 of their text, which bounds the key whatever its length. Two
texts that met on one digest would add a node to an answer, never remove one.

**The read is one statement, so one snapshot.** It walks upwards from the ids asked for: from a fact to the facts its
inputs name, and to the facts that produced them. Each step probes an index by key. It answers `None`, and the check
reads the whole index, when:

- the scope is not marked complete, or holds a row whose `taint_indexed` is `false`;
- a fact it reaches is stored, or has an edge, and has no node;
- a node's recorded inputs are not the inputs in the node.

In the last two cases the scope's mark is removed as well, so its edges are rebuilt.

**Filling the edges.** The first whole-index read of a scope records them from its nodes, in one transaction that ends
by marking the scope. There is no separate job. Until that transaction commits, checks read the whole index as before,
so an interrupted migration leaves a slower check and never a wrong one, and the next read starts the fill again. A read
that finds another filling the same scope does not wait for it. Rows written later by an earlier release, or copied in
by `toolup facts migrate`, read `false` and are filled the same way, on their own. `toolup facts migrate --ids` removes
the scope's mark in the transaction that moves its nodes.

## What it costs and saves

Measured on one workstation against a local PostgreSQL 17, one scope of 60,061 facts, half of them derived from one
restricted source, three evidence inputs each:

| | Before | After |
|---|---|---|
| A check of one fact, median of 21 | 402 ms, 169 MB allocated | 3.0 ms, 0.05 MB |
| A check of twenty facts, median of 21 | 385 ms, 169 MB | 5.9 ms, 0.63 MB |
| The scope's first check, which records its edges once | 893 ms | 4.9 s |
| 60,000 facts written in batches of 5,000 | 8.7 s | 12.4 s |
| One fact written, median of 60 | 2.7 ms | 3.0 ms |
| Beside a fact table of 125 MB and 29 MB of nodes | | 57 MB of edges |

A scope written by this release from its start pays the first check too: only a whole-index read marks a scope.

## A `VerifyOnly` deployment

Without the relations the store writes and reads as it did, and names what is missing once, at first use, through
`Trace`. To provision them, run the statements `Sql.migration` and `Sql.taintAncestry` give for the fact table, and
grant the application's role `SELECT, INSERT, DELETE` on the two new tables:

```sql
CREATE TABLE IF NOT EXISTS toolup_facts_taint_edge (
    scope text NOT NULL, fact_id text NOT NULL, produces boolean NOT NULL, key bytea NOT NULL, named text NULL,
    PRIMARY KEY (scope, fact_id, produces, key));
CREATE INDEX IF NOT EXISTS toolup_facts_taint_prod_idx
    ON toolup_facts_taint_edge (scope, key, fact_id) WHERE produces;
CREATE TABLE IF NOT EXISTS toolup_facts_taint_scope (scope text NOT NULL PRIMARY KEY);
ALTER TABLE toolup_facts ADD COLUMN IF NOT EXISTS taint_indexed boolean NULL, ALTER COLUMN taint_indexed SET DEFAULT false;
CREATE INDEX CONCURRENTLY IF NOT EXISTS toolup_facts_unindexed_idx ON toolup_facts (scope) WHERE NOT taint_indexed;
```

The `ALTER TABLE` rewrites no row. Give the column its default in the same statement, as here: the store ignores the
column without it, because rows from a writer that does not know the column would then read as already covered.

## Rolling back, and running two releases at once

An earlier release ignores all of it. The rows it writes read `false`, and the next whole-index read by this release
fills their edges. To remove the relations, stop every host on this release first: a running one found them at its first
use and writes to them. Then drop the two tables, the column and its index.
