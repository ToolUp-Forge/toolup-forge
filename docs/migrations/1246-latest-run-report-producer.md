# Phase 1246 — a scheduled report sends what was published

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A scheduled report over a grounded narrative can now deliver the narrative its run last
published instead of running the model again. `GroundedNarrativeProducer.fromLatest` reads the newest
narrative carrying the run's tag, in the subscription job's resolved scope, and fills the template
placeholder with it: no model call, no new published version, and the email says what the page says.
A run with nothing published since the subscription last delivered is **skipped**: nothing is rendered,
persisted or sent, and the subscription records why. The delivered email links to the page the report is
read at when the deployment sets `ServerConfig.PublicBaseUrl`. `GroundedNarrativeProducer.create` keeps its
behaviour: a fresh run on every tick.

**What breaks.**

1. **`SubscriptionRunOutcome` gains a case**, `RunSkipped of at * reason * lastDelivered: string option`.
   A closed union gaining a case breaks every exhaustive `match` on it. Add the arm:

   ```fsharp skip=fragment
   match subscription.LastRun with
   | NeverRun -> …
   | RunSucceeded(at, key, version, deliveredTo) -> …
   | RunFailed(at, reason, terminal) -> …
   | RunSkipped(at, reason, _lastDelivered) -> … // nothing new: nothing was sent
   ```

   A skip is a success: its job row reads `Succeeded`, with `skipped: <reason>` as its warning.

2. **`ReportSubscriptionJobDeps` gains a field**, `PublicBaseUrl: string option`. A literal adds it:

   ```fsharp skip=fragment
   {
       // …every field you already set…
       PublicBaseUrl = config.PublicBaseUrl // or None: the email is unchanged
   }
   ```

Stored subscriptions read as before: no existing case changed shape.

**Behaviour that moves without a code change.** A run whose notification sink skipped every recipient was a
plain `Success`; it is now a success with a warning naming the count. A run whose recipients have no address
at all still fails terminally, as before.

## Choosing the producer

```fsharp skip=fragment
summaryRun |> GroundedNarrativeDefinition.withTags [ "monthly-summary" ]

GroundedNarrativeProducer.fromLatest
    "monthly-summary" "Monthly summary"
    narrativeStore "monthly-summary" "summary-template" "body"
|> ReportProducer.withReadAt "/insights/latest"
|> producers.Register
```

Use `fromLatest` when the narrative already runs on its own trigger (data arrival, a cadence, a
tolerance): the report then costs a read, matches the page, and is sent once per publication. Use `create`
only when the subscription itself is what should run the model.

## Other producers

Any producer may say the same through `ReportProducerRun`: `edition` (the identity of what it resolved; the
same edition as the last delivery is a skip), `readAt` (the page, as a path) and `skip` (nothing to deliver,
with a reason). A producer that says none of them is unchanged.

The full description is in [`docs/platform/reporting.md`](../platform/reporting.md) under "Scheduled
reports" and in [`docs/platform/grounded-narratives.md`](../platform/grounded-narratives.md) under "The
triggers".
