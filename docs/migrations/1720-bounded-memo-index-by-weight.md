# Migration — Phase 1720: the shared bounded index can be bounded by weight

> **Valid as of SDK 0.52.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive. New public surface on `ToolUp.Platform.Infra.BoundedMemoIndex`; no existing constructor, member
or behaviour changes. Ships in the release after 0.52.0.

**Affected:** nobody has to change anything. Code that builds a `BoundedMemoIndex(cap, recordOverCap)` keeps an index
bounded by count that drains in insertion order, exactly as before.

## What is new

| Surface | What it does |
|---|---|
| `BoundedMemoIndex(maxWeight, weigh, recordOverCap)` | an index whose entries' weights (`weigh value`, at least one each) stay within `maxWeight`, evicting the entry read or set longest ago. |
| `Weight` | the entries' weights together. Bounded by count, each entry weighs one, so it equals `Count`. |
| `MaxWeight` | the bound on `Weight`. Bounded by count, the cap. |

Bounded by weight, every read and write takes one lock and does constant work under it, a key set again counts its new
weight once, and an entry heavier than `maxWeight` on its own is not held and evicts nothing (the caller still has the
value it set). `MaxEntries` reads `Int32.MaxValue` on such an index, and `recordOverCap` is never called, since the
index evicts under its lock and never races past its bound.

## Inside the SDK

The delegated fact store's cache of decoded blocks moved from 16 blocks to a weight bound of 16 MiB of stored bytes,
at most 64 MiB decoded. See [the blocks a read holds](../platform/fact-tables.md#blocks-a-series-read-of-a-delegated-table).
