# A grounded narrative cites a published model output as `mfact:`

> **Valid as of SDK 0.49.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Facts.Server (`ModelledFactCitation`, `IModelledFactCitationKind`,
`ModelledFactCitationCheck`, `ModelledFactCitationRefusal`). Additive.

**Affected:** a deployment that composes a modelled fact store and publishes grounded narratives. Nothing changes
for a deployment that composes none: the gate refuses `mfact:` as a kind nobody registered, as it did before.
No existing signature moves, and no offence or resolution case is added.

## What changes

**1. A modelled figure is cited as `mfact:<modelled fact id>`.** When an `IModelledFactStore` is composed
(`FactsCompose.withModelledFactStore`, or `PostgresModelledFactStoreCompose.withPostgresModelledFactStore`), the
fact tier's narrative grounding gate reads each `mfact:` reference again: from the store in the caller's scope, as
its own record (its id recomputed from its members, the model's provenance among them), through the composed
disclosure gate at the narrative's surface by the record's own classification, and at the value stated, at the
precision it is stated to. `ModelledFactCitation.reference` writes the reference for a record.

```fsharp skip=fragment
InlineSpan.Metric("Modelled revenue", "1.25m", Some(ModelledFactCitation.reference published))
```

**2. The kinds never stand in for each other.** A modelled fact id cited bare, as a Fact, and a Fact id cited as
`mfact:`, are both refused as `UnresolvedReference`. Before this change a modelled figure had no citation at all and
could only be refused.

**3. The certificate seals it apart from the Facts.** `CertifyWith` seals each cited modelled fact as an admission of
kind `modelled-fact` with the model's provenance and the value as rendered. Its id is not among the certificate's
cited Fact ids.

## What to do

Nothing, unless you publish model outputs and want narratives to state them. If you do, compose a modelled fact
store beside the fact tier, publish the records, and give the model the references to cite (the `mfact:` reference
of each record it may state). A deployment that wires `FactNarrativeGroundingGate` by hand adds
`ModelledFactCitation.kind store disclosure` to the kinds it passes.

A ModelledFact's classification is now enforced at the narrative's surface. A record published `Restricted` or
`Internal` is withheld wherever the disclosure gate would withhold a Fact so classified.
