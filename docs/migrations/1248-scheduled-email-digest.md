# Phase 1248 — a scheduled email can carry a digest of declared sections

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A report subscription may declare a **digest**: which sections of the narrative its producer
delivers go into the email body, in order, and a character cap, plus further producers whose narrative joins the email
only when it has published since the subscription last delivered. Every figure a digest carries is checked at a new
disclosure surface, `FactEmail`, which a policy must name. A subscription without a digest sends exactly the email it
sent before.

**What breaks.**

1. **`FactEgressSurface` gains `FactEmail`.** A closed union gaining a case breaks every exhaustive `match` on it. Add
   the arm, and decide it as an audience wider than the requester:

   ```fsharp skip=fragment
   match surface with
   | FactRetrieval | FactToolResult | FactExport | FactBrowse -> …
   | FactNarrativePublication | FactWebhook | FactPeerEgress | FactTeamPublication -> …
   | FactEmail -> … // a figure in an email body: closed unless a policy names it
   ```

   A disclosure policy that lists its permitted surfaces denies at `FactEmail` until you add it, deliberately: a
   deployment that permits a download has not decided to send figures through a mail provider. The pinned vocabulary
   (`DisclosurePolicyRefSnapshot`) lists `"Email"` and moves to `1248.1`; a tier that mirrors the snapshot updates its
   mirror in the same step.

2. **The subscription records gain `Digest: ReportDigest option`**: `ReportSubscription`, `NewReportSubscription` and
   `StandingReportSubscription`. A record literal adds the field; `None` keeps today's email:

   ```fsharp skip=fragment
   { DisplayName = "Daily trading summary"; …; Format = Markdown; Digest = None }
   ```

   Stored subscriptions read as before, with no digest.

3. **`ReportProducerDescriptor` gains `Sections: string list`**, the sections a digest may name. `ReportProducer.create`
   sets it empty; a literal adds it.

4. **`SubscriptionError` gains `DigestSectionUndeclared` and `InvalidDigest`.** An exhaustive `match` adds the arms;
   `SubscriptionError.toMessage` already renders both.

## Declaring a digest

```fsharp skip=fragment
GroundedNarrativeProducer.fromLatest "daily-trading" "Daily trading" narratives "daily-trading" "daily" "body"
|> ReportProducer.withSections (dailyDefinition.Sections |> List.map _.Id)
|> producers.Register

{ subscription with
    Digest =
        Some {
            Sections = [ "summary"; "risks" ]
            MaxCharacters = 4000
            Further = [ { ProducerKey = "what-moved"; SubjectPrefix = Some "Moved:" } ]
        } }
```

A section the producer does not declare is refused at create, at update, and, for a standing subscription, at
startup. A producer of your own takes part by declaring its sections and noting the narrative it delivers
(`ReportProducerRun.narrative`) inside its resolve; both grounded producers already do.

To let figures leave in the email, add `FactEmail` to the disclosure policy that governs them. Without it, the digest
carries the prose and replaces each figure with the marker naming its policy. A deployment that composes no
disclosure gate withholds every cited figure.

The full description is in [`docs/platform/reporting.md`](../platform/reporting.md) under "A digest: what leaves the
platform, and what decides it". The composition profile registers the same at `server-app-host` 7.7
([`spec/composition-profile.md`](../../spec/composition-profile.md), §P3.14, §P4.89, §P4.90).
