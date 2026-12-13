# Migration — Phase 1539: a history load enqueues no narrative runs

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for a consumer that builds a `FactTableRunOptions` or a `RunOptions` with a record literal, since
each gains a field. Behaviour changes only for a run opened as a history load.

## The decision

A deployment that loads old periods into a watched table in date order makes each period, as it arrives, the newest
the table holds. The delivery trigger fires the newest period of a delivery when no earlier run stated a newer one,
so every loaded period fired, and every tolerance trigger watching the table asked again after each one. A load of
old periods is not news. Two shapes were weighed.

**(a) A run option that marks the run as a history load.** The producer that opens the run says what it is doing,
and both triggers read the mark from the run's record.

- *What a consumer changes.* The code that opens a history run adds `|> FactTableRunOptions.asHistory` to its
  options. Nothing else changes: a run opened without the mark fires exactly as before.
- *Whether a consumer built on the last release compiles.* Yes, when it builds options with the builders
  (`FactTableRunOptions.none |> withInputs … |> forSlice …`), which is every use in this repository's samples and
  docs. A record literal of `FactTableRunOptions` or `RunOptions` adds `History = false`.
- *Who acts.* The code that opens the runs. Where a packaged module opens them, the history route reaches a
  deployment through the module's release, and the host then calls it.

**(b) A bound a trigger declares on how old a period it fires for.**

- *Relative to the newest period the table holds,* it does not separate a history load from a delivery: loaded in
  date order, every period is the newest the table holds when it arrives, so every one is inside any such bound.
- *Relative to the clock,* it fires for every loaded period inside the bound (a load ending yesterday under a
  seven-day bound still enqueues seven days of runs), it silences a real delivery that arrives later than the bound
  and every deployment whose data lags the clock (a fixed demonstration dataset never fires), and it makes the
  trigger read the clock. The profile, its registry, surface binding and fixtures would move, and every evaluator
  that mirrors the profile would follow.
- *What a consumer changes.* The host declares the bound on each narrative; nothing in the code that opens runs.
  A consumer built on the last release compiles when the bound is an optional member.
- *Who acts.* The host's composition alone.

**A correction of an old period arriving on an ordinary day** fires nothing today, under either shape: it is a
restatement of an earlier period, and the table already holds a newer one. Neither shape changes that. A correction
of the newest period fires under both, including a correction of a period that was itself loaded as history, since
the correction is not marked.

**Chosen: (a).** It states the intent where it is known, it meets the acceptance exactly (a load enqueues nothing,
however recent its periods), it needs no clock, and it adds no store operation: the mark rides the run's record,
which the delivery trigger already reads. The shape (b) that could stop the load does so only approximately and
changes when real deliveries fire. The run's options are kept on its record as `RunOptions`, forge's own type in
`ToolUp.Platform.Core`, released on the same version line as `ToolUp.Facts.Server`, so keeping the mark there
needs no change to a type another package owns.

**Where the mark is kept.** `FactTableRunOptions.History`, projected onto the run record's `RunOptions.History` when
the run opens (`FactTableRunOptions.toRun`) and read back from the record when the run commits
(`FactTableRunOptions.ofRun`). Both platform writers keep it the same way, since both build the record through
those two functions. A record written before the field existed reads as not a history load.

**Release class:** breaking — a record gains a field on two packages' surfaces (`ToolUp.Facts.Server`,
`ToolUp.Platform.Core`), as the surface guard classifies it.

## What changed

- `FactTableRunOptions.History: bool`, set with the new `FactTableRunOptions.asHistory`. `FactTableRunOptions.none`
  sets it `false`, and `isNone` is false for a run that sets it.
- `RunOptions.History: bool` (`ToolUp.Platform.Core`), the record form. `RunOptions.empty` sets it `false`, and a run
  record stored before the field existed reads `false`.
- The delivery trigger reads the mark from the run's record when it observes the commit. A run so marked enqueues
  nothing, and the trigger logs at Warning, per run the table names, that the run was opened as a history load.
- A tolerance trigger reads the mark from the run's record when a commit of its table moved, and does not ask about a
  table a unit moved only through history runs; it logs why the same way. A unit that also commits an unmarked run
  asks about that run's table as before.
- Both platform writers keep the mark: each builds the record through `FactTableRunOptions.toRun` and reads it back
  through `ofRun`. A third-party `IFactTableWriter` keeps it the same way when it builds its record through those
  functions, as the contract asks of every writer.

## Public surface

- New fields: `FactTableRunOptions.History` (`ToolUp.Facts.Server`), `RunOptions.History` (`ToolUp.Platform.Core`).
- New: `FactTableRunOptions.asHistory`.

A record literal of either type adds `History = false`. A consumer that builds its options with the builders compiles
unchanged.

## What a deployment does

Nothing, unless it loads history. To load past periods without enqueueing a narrative run for each, open each run of
the load as a history load, in date order, and finish the load before the first ordinary delivery:

```fsharp skip=fragment
let loaded =
    FactTableRunOptions.none
    |> FactTableRunOptions.withInputs [ inputHash ]
    |> FactTableRunOptions.forSlice day
    |> FactTableRunOptions.asHistory

let! run = writer.OpenRun(scope, "sku-sales", options = loaded)
```

Where a packaged module opens the runs, the module offers the history route and the host calls it; the host's
trigger declarations do not change. A delivery of the newest period after the load fires as before; a delivery of a
period older than the newest the load brought fires nothing, as any restatement of an earlier period does. During a
rolling upgrade, a replica of an earlier release reads no mark, so a history run it commits fires as a delivery did:
start the load once every replica runs this release.
