# Migration — Phase 1592: a fact-table run names its delivery

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for a consumer that builds a `FactTableRunOptions` or a `RunOptions` with a record literal, since
each gains a field. Behaviour changes only for a run that declares a delivery.

## Why

Within one unit of work the delivery trigger groups commits into deliveries and fires each watched run once per
delivery, over the delivery's newest period. It took a run's declared inputs as the delivery's identity. That holds
while every run of a delivery declares the same inputs. A producer that declares one input per period, which content
addressing recommends, had each period treated as a delivery of its own, and each enqueued a triggered run: a
delivery of a report day with two comparison days enqueued three. A run can now name the delivery it belongs to, and
the trigger groups by that name.

Making the unit of work itself the delivery, with no new field, was not chosen: a request that commits two
deliveries would then fire once.

## What changed

- `FactTableRunOptions.Delivery: string option` (`ToolUp.Facts.Server`), set with the new
  `FactTableRunOptions.withDelivery`. `FactTableRunOptions.none` sets it `None`, and `isNone` is false for a run that
  sets it. A blank delivery, or one carrying a control character, is refused at `OpenRun` with
  `FactTableRunOptionsRefused`, as every other declaration is.
- `RunOptions.Delivery: string option` (`ToolUp.Platform.Core`), the record form. `RunOptions.empty` sets it `None`,
  and a run record stored before the field existed reads `None`. Both platform writers keep it, since both build the
  record through `FactTableRunOptions.toRun` and read it back through `ofRun`. It enters no fact.
- `DeliveryTrigger.key` returns the declared delivery, after an `@`, when a run declares one, and the declared
  inputs otherwise, so a named delivery never shares a key with one its inputs name. `DeliveryTrigger.change` names
  it in the job's idempotency key, and tells a named delivery's correction from the delivery it corrects by the
  inputs of its newest period's runs. `firing`, the history rule, the per-commit path of a run with no options and
  the tolerance trigger are unchanged.

## What a consumer changes

- **A record literal** of `FactTableRunOptions` adds `Delivery = None`; one of `RunOptions` adds
  `RunOptions.Delivery = None`. A consumer that builds options with the builders
  (`FactTableRunOptions.none |> withInputs … |> forSlice …`) compiles unchanged.
- **A producer that declares one input per period** names its delivery on every run of it:

```fsharp skip=fragment
FactTableRunOptions.none
|> FactTableRunOptions.withInputs [ inputHashOf day ]
|> FactTableRunOptions.forSlice day
|> FactTableRunOptions.withDelivery "daily-report"
```

  A producer that opened its comparison-period runs as history loads only to stop the extra runs can open them as
  ordinary runs of the named delivery instead.
- **A producer that declares nothing new sees no change**: its runs group by their declared inputs exactly as
  before, and a run with no options keeps the per-commit trigger.

During a rolling upgrade, a replica of an earlier release reads no delivery from a record, so a unit it completes
groups by inputs as before: name deliveries once every replica runs this release.
