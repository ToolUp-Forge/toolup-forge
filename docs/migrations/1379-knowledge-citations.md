# Phase 1379 — a grounded narrative cites knowledge for context

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A grounded narrative can say why a figure moved when the reason is written down in a declared
knowledge collection, citing the passage it read as a `knowledge:` reference. The grounding gate resolves the reference
like any declared reference, and refuses a figure whose only citation is one: every number is still a Fact's. Forge's
composition profile moves to `server-app-host` 7.11, with the optional `groundedNarrative` member `knowledgeReads`
(§P3.4) and two rules (§P4.98 `narrative-knowledge-undeclared`, §P4.99 `narrative-knowledge-forbidden`).

**What breaks.** One closed union gains a case:

- `ToolUp.Platform.Core`: `GroundingOffenceReason` gains `KnowledgeGroundsNoFigure of reference: string`. A match over
  the union that names every case adds the arm; `GroundingOffenceReason.describe` words it, so code that only describes
  a refusal needs nothing.

Everything else is new surface:

- `ToolUp.Platform.Core`: `NarrativeCitation.KnowledgeKind` (`"knowledge"`).
- `ToolUp.AI.Server`: `GroundedNarrativeRun.IGroundedNarrativeToolSource`, the tools a run adds for one narrative;
  `GroundedNarrativeRunner` takes the sources as a fourth constructor argument, and its three-argument constructor
  gives every narrative exactly the composition's tools; `KnowledgeToolName` and `knowledgeRule`.
  `GroundedNarratives.compose` gives each narrative the tools of every registered source.
- `ToolUp.KnowledgeBase.Server`: `KnowledgeCitableReference` (`KnowledgeReference`, `KnowledgeCitation.resolve`,
  `KnowledgeCitableReferenceKind`, `NarrativeKnowledgeReads`, `KnowledgeReads.problems` and `admitsSurface`,
  `KnowledgeReadsTool`, `KnowledgeReadsToolSource`) and `AICompose.withKnowledgeReads`. `AICompose.withCollections`
  also registers the `knowledge` citable reference kind once a collection is declared.

A narrative that reads no knowledge is given exactly the tools and instruction it was given before, and a composition at
profile 7.10 encodes byte for byte as before and keeps its verdict at 7.11.

## Adopting

1. Declare the collections first (`AICompose.withCollections`,
   [`1377-knowledge-collections.md`](1377-knowledge-collections.md)). A narrative cites only a collection's declared
   files: a collection holding only the users' uploads gives it nothing to cite.

2. Say what each narrative reads, by its run key, on the composition root:

   ```fsharp skip=fragment
   ServerApp.empty
   |> ToolUp.KnowledgeBase.Server.AICompose.withCollections [ policies ]
   |> GroundedNarratives.compose options [ dailyReport ]
   |> ToolUp.KnowledgeBase.Server.AICompose.withKnowledgeReads dailyReport.Key [ "policies" ]
   ```

   `withKnowledgeReads` sets one narrative's reads; a later call for the same narrative replaces them, and an empty list
   reads none.

3. **Check each collection's audience against the narrative's surface.** A `Public` collection may be read by any
   narrative. An `Authenticated` one may be read by a narrative published inside the deployment (`FactRetrieval`,
   `FactToolResult`, `FactNarrativePublication`, `FactBrowse`, `FactTeamPublication`), and not by one exported, sent by
   webhook, answered across a federation or emailed. A collection confined to roles, a relationship or a publication's
   readers may be read by none. A read that breaks this, names an undeclared collection, or names one with no files,
   refuses the start (`KnowledgeCollectionRefusedException`), naming the narrative and the collection.

4. **A match over `GroundingOffenceReason`** adds the `KnowledgeGroundsNoFigure` arm. Forge's own reporting words it as
   "a figure that cites a document rather than a recorded fact", and the learning loop counts it as an unreferenced
   figure.

## What a citation resolves to

`knowledge:<collection id>/<document id>@<version>#<locator>` is current while the composition declares the bytes of
that version of the document, and is stated as the document's file name; superseded when the document has a later
version, or the composition now pins other bytes for the file, naming the version that replaced it; withheld when the
collection's audience does not admit the principal the narrative runs as; unresolved otherwise. The grounding
certificate seals each cited passage as an admission of kind `knowledge`, beside the Facts.

Further reading: [`docs/platform/grounded-narratives.md`](../platform/grounded-narratives.md#knowledge-cited-for-context)
and [`docs/platform/composition-profile.md`](../platform/composition-profile.md).
