# Migration — Phase 1557: the fact store makes the integrity checks it names

> **Valid as of SDK 0.49.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking in behaviour, additive in surface. No type changes shape: every check below reports the
existing `FactStoreError.IntegrityFault of factId * found: Refusal`
([Phase 1554](1554-a-typed-integrity-fault.md)). What changes is what a store reports it for. A stored record
held under one id whose content is another record, a supersession chain whose links do not join, and a modelled
fact the reader refuses each used to read as an answer or as a `StorageFault`; each now reads as
`IntegrityFault`, and a job that meets one ends once instead of being retried.

## The checks each store makes

Each check compares what a read already holds. None reads anything more, so none grows with the size or the
history of the store.

| Check | Store | On which read | `factId` | `found` |
|---|---|---|---|---|
| A stored fact is the fact its key names | `BlobFactStore` | every read that downloads a fact blob: `Get`, `Query`, `QueryWithCompetition`, `QuerySupersessionChain`, the heads a population read downloads, and a write that reads a stored fact first | the id the blob's name holds | `fact-id-mismatch` at `$.id`, naming the record the content is |
| | `PostgresFactStore` | every payload read (each selects the row's `fact_id` with its payload) | the row's `fact_id` | as above |
| | `DelegatedFactStore` | a recorded quote | the quote's id | as above |
| | `BlobModelledFactStore` | every record read: `Get`, `Query`, and a publish that reads what is stored | the id the blob's name holds | as above |
| | `PostgresModelledFactStore` | every row read (each selects the row's `modelled_fact_id` with its payload) | the row's id | as above |
| A supersession chain links | `BlobFactStore`, `PostgresFactStore` | `QuerySupersessionChain` | the first fact whose link breaks | the kernel's verdict over the chain (`Fuaran.Facts.History.checkAt`): `supersedes-unknown`, `supersedes-not-head`, `supersedes-missing` or `supersedes-not-later`, at `chain.facts[i]` |
| | `DelegatedFactStore` | `QuerySupersessionChain` | the inner store's, passed through | the inner store's |
| A modelled record reads | `BlobModelledFactStore`, `PostgresModelledFactStore` | every record read | the id the record is held under | the modelled reader's refusal (`ModelledFactWire`): an observed fact planted among modelled ones is `kind-unknown` |

The chain check is the kernel's history law over the lineage the read has already assembled: the first fact
supersedes nothing, each later one supersedes exactly the fact before it, at a strictly later `AsOf`. The walk reads
both records of every link, so it costs one comparison per link of the chain it answers.

## What a job does with it

`FactStoreError.isTransient` already answers the retry question (`StorageFault` only). What was missing is the
fault that arrives as an exception rather than as an `Error`: the grounded narrative run reads facts through
callers with no failure channel (the grounding gate, the calculations, the certificate), which raise
`FactStoreFault`, and the in-process scheduler retries any exception a handler lets escape. The grounded narrative
data-arrival job now catches a `FactStoreFault` raised by the run as well as by its own reads: an integrity fault
ends the job once (`PermanentFailure`, naming the run and the fact) and a storage fault is retried
(`TransientFailure`), as a returned fault already was.

## What stays undetected, and why

- **A link on a point read.** `Get`, `Query`, `QueryWithCompetition` and `QueryPopulation` answer heads and do not
  hold the predecessor; checking a head's link would read its predecessor, and checking it fully would read the
  chain. That cost grows with history, so the check is not made there: a chain whose links are damaged still
  answers its heads on those reads, and is named only by `QuerySupersessionChain`.
- **A delegated table's commit records.** A commit record holds the run it made current and the period entries it
  replaced and wrote; it names no predecessor, so there is no link to compare.
- **A delegated table's artefacts.** A commit record, a run's rows or a chunk that is missing or does not parse is
  still a `StorageFault` naming the table: it is not a stored fact and names none, the table reader folds a
  download failure and an unparseable artefact into one failure, and a missing chunk can be a reader racing the
  orphan sweep, which another attempt passes.
- **A delegated run's content digest.** Checking it reads every chunk of the table, where a period read reads one.
- **A value written over in place**, as [Phase 1554](1554-a-typed-integrity-fault.md) records: a computed fact's
  id does not cover its value.
- **A fact in a scope the id migration has not re-keyed** stays a `StorageFault` naming the migration
  (`FactIdMigrationRead.awaitsMigration`), as before.
- **A full-store scan.** Nothing here reads a record it was not asked for; damage nobody reads stays unread.

## One behaviour to know: a forked lineage

The Postgres store serialises writers of one lineage, so its chains stay linear across replicas. The blob store
takes no lineage lock: two replicas that write different facts into one lineage at the same moment can each
supersede the same head. That fork used to read as a chain of both; `QuerySupersessionChain` now answers it as
`IntegrityFault` naming the later fact (`supersedes-not-head`). Which fact the lineage should keep is the
deployment's decision, as repairing any damaged fact is.

## What a consumer changes

Nothing to compile against: no case was added. A caller that matched `StorageFault` to catch a misplaced record,
a broken chain or a refused modelled record now meets `IntegrityFault` for them, and decides retry with
`FactStoreError.isTransient`, as [Phase 1554](1554-a-typed-integrity-fault.md) describes.

A store of its own can make the same checks through the new `FactIntegrity` module in `ToolUp.Facts.Server`:
`heldUnder` (a fact read from under an id, or the fault naming it), `misplaced` (the refusal it reports) and
`chain` (a lineage held to the history law, or the fault naming the first fact whose link breaks). The contract
packs hold an implementation to them: `IFactStoreContract.integrityFaultTests` and
`IModelledFactStoreContract.integrityFaultTests`, each over a harness that can write a stored record over
(`Rewrite`, which replaces the observed pack's `Damage`).
