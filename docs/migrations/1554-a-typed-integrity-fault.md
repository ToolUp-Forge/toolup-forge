# Migration — Phase 1554: the fact store names an integrity fault

> **Valid as of SDK 0.49.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking. `FactStoreError` gains a case, so an exhaustive match over it no longer compiles, and a stored
fact that does not read as its own fact, which every store used to answer as a `StorageFault`, now answers the new
case. A job that met such a fact used to be retried until its attempts ran out; it now ends once, naming the fact.

## The case

```fsharp skip=fragment
type FactStoreError =
    | MalformedDrafts of total: int * offenders: DraftDefect list
    | StorageFault of operation: string * reason: string
    | Refused of reason: string
    | IntegrityFault of factId: string * found: Refusal
```

`IntegrityFault` says the store holds a fact it cannot trust. `factId` is the id the store holds it under (the
blob's name, the row's `fact_id`, the quote's id), and `found` is the fact reader's refusal of the stored bytes
(`FactStoreCodec.read`): its class (`fact-id-mismatch` when the content does not give the id it states,
`shape-invalid` or `not-canonical` when the bytes are not a fact at all), where, and a sentence. Reading the same
bytes again gives the same refusal, so a retry cannot change the answer.

It is a fault, never an answer: `FactStoreError.isFault` is `true` for it as for `StorageFault`, so a caller that
raises a fault rather than reading it as nothing raises this one too. Whether a retry can help is a separate
question, answered by the new `FactStoreError.isTransient`: `true` for `StorageFault` only.

## Which detections map to it

| Where a store meets it | Before | Now |
|---|---|---|
| `BlobFactStore`: a fact blob the reader refuses | `StorageFault`, the blob named in the text | `IntegrityFault`, the id from the blob's name |
| `PostgresFactStore`: a row whose payload the reader refuses | `StorageFault`, no fact named | `IntegrityFault`, the row's `fact_id` |
| `DelegatedFactStore`: a recorded quote the reader refuses | `StorageFault("delegated quote", …)` | `IntegrityFault`, the quote's id |
| `DelegatedFactStore`: a fault of the inner store | passed through | passed through, so the inner store's `IntegrityFault` arrives as itself |

Every read member meets it, and so does a write that reads a stored fact first (an idempotent replay, the heads a
batch supersedes): the write answers the case instead of folding it into a `StorageFault`.

These stay `StorageFault`, because another attempt can end differently or because no fact is named:

- a download or a query that fails over storage that holds the data (an unreachable store, a timeout, a dropped table);
- a fact the blob census names whose blob no longer exists, met by an idempotent assert;
- a delegated table that cannot be read (its commit record, a run's rows or a chunk missing or unreadable): the
  table is not a stored fact and names none;
- a fact in a scope the fact id migration has not yet re-keyed: the legacy saved shape, under an id from before the
  canonical frame (`FactIdMigrationRead.awaitsMigration`). The scope is unmigrated, not damaged: a job keeps
  retrying it, and a read after the migration answers. The blob store reports it as `FactReadFault.FactUnmigrated`.
  A legacy-shape fact damaged so that its id no longer matches cannot be told from one, and reads the same way.

What no store detects on a read, and this phase does not invent:

- a computed or imported fact whose stored value is written over. Its id covers its subject, metric, period,
  method and inputs, not its value (a human-asserted fact's id does cover its value), so the bytes still read as
  that fact.
- a blob whose content reads as a fact but sits under another fact's name. `BlobFactStore.ExportScope` names it as
  unreadable and `MigrateIds` refuses a scope holding one; the query paths do not compare the two.
- a Postgres row whose `fact_id` column differs from its payload's id. The column is written as a projection of the
  payload and is never compared on a read.
- a supersession chain that does not link. Both platform stores answer a chain as the lineage's facts in
  transaction order and check no link.

## What a consumer adds

An exhaustive match over `FactStoreError` adds the case:

```fsharp skip=fragment
match error with
| MalformedDrafts _ -> …
| StorageFault(operation, reason) -> … // retry: the store could not be reached or timed out
| Refused reason -> …
| IntegrityFault(factId, found) -> …    // end: the store holds factId and it does not read as its own fact
```

A caller that decided "retry" with `FactStoreError.isFault` now also retries an integrity fault, which is the
behaviour this change ends: decide it with `FactStoreError.isTransient`. A caller that used `isFault` to tell a
fault from an answer keeps it.

## What the platform's callers do

- The grounded narrative data-arrival job ends a run whose fact read meets the case with `PermanentFailure`, naming
  the run and the fact; a `StorageFault` is still retried.
- The recompute job (`_facts.recompute.run`) ends with `RunFailure.Terminal` naming the fact for any error but a
  `StorageFault`, which stays `Retryable`.
- The coverage tools and the coverage narrative raise it as a fault (`isFault`), as they raise a storage fault.
- The answer planner and the delegated store's population read raise every error but `Refused`, so they raise it.
- Every other caller renders it with `FactStoreError.describe`, which names the fact and the refusal.
- A job handler that lets a fault escape as `FactStoreFault` is retried by the scheduler, which retries any
  exception; it is unchanged by this phase.

## What a deployment does

Nothing to compile against unless it matches `FactStoreError` itself. A deployment whose store holds a damaged fact
now sees it named once in each job's record instead of retried; repairing or removing it is the deployment's decision.
