# Every citation kind is judged at the knowledge-base commit and at retrieval

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Core, ToolUp.Platform.Server, ToolUp.Facts.Presentation, ToolUp.Facts.Server,
ToolUp.KnowledgeBase.Server, ToolUp.RAG.Server (next release). Breaking only for code that builds a full
`KnowledgeApiDeps` with a disclosure gate (the field's type moves), and for a narrative whose chart binds a reference
the reader may not see (it is now refused where it used to pass).

**Affected:** a deployment whose narratives cite anything but a bare Fact id — an authorised calculation (`calc:`), a
forecast (`fcst:`), a published model output (`mfact:`), a view point (`view:`) or a knowledge passage
(`knowledge:`) — and commits them to the knowledge base or retrieves them; and any narrative whose chart
`Component` binds references through its `factRefs` prop.

## The one-line fix

A full `KnowledgeApiDeps` literal that sets a gate wraps it:

```fsharp skip=fragment
DisclosureGate = Some(CitationDisclosure.ofFactGate factGate, scope)   // Facts judged as before
```

`DisclosureGate = None` compiles and behaves as before for a narrative citing only Facts.

## What changes

1. **The citation algebra (ToolUp.Platform.Core, `NarrativeFacts`).** `CitationRef` reads every reference a
   narrative cites as one of seven kinds: `Fact` (a bare id), `Calc`, `Forecast`, `ModelledFact`, `View`,
   `Knowledge` and `Session` (`session:<session id>:<commitment>`). A reference of any other kind does not parse, and
   each door below refuses it. `CitationRef.encodeMetadata` / `decodeMetadata` write and read the citations a chunk
   carries under `_factRefs` losslessly; a chunk indexed before carries a bare comma-separated Fact list, which still
   reads as Facts.
2. **Chart bindings are citations.** `NarrativeFacts.factRefs` (and `factRefsInSection`, `cites`) now include each
   `Component`'s `factRefs` binding, wherever the chart sits. `redactDeniedFacts` drops a denied binding from the
   chart's `factRefs` and names it in a `withheld` prop, keeping the chart and its other props; a chart with no
   permitted binding left loses its `factRefs` prop. The tool-result, report and public-rendering doors that redact
   through this walk therefore now also withhold a chart's denied bindings.
3. **One gate for every kind (ToolUp.Platform.Server).** `ICitationDisclosureGate.Disclose` judges a list of
   citations at a surface and answers a `CitationVerdict` each: `Disclosable`, `Withheld policyRef`, `Superseded`,
   `Unresolved`, `KindUncomposed kind` or `SessionVerifierUncomposed`. `CitationDisclosure.ofFactGate` judges Facts
   through an `IFactDisclosureGate` and no other kind; `CitationDisclosure.withSessions` routes `Session` citations to
   an `ISessionCitationVerifier`. No verifier ships: with none composed, every session citation fails closed.
4. **The fact tier registers it (ToolUp.Facts.Server).** Its narrative grounding gate is the `ICitationDisclosureGate`:
   a Fact is judged by the disclosure gate, a calculation derived again, a forecast fitted or scored again (a
   declassification routine the inputs' owners accepted admits it, exactly as at publication), a model output, a view
   point and a knowledge passage read again by their kinds — the same judgement the grounding check makes.
5. **The two doors use it.** The knowledge-base narrative commit (ToolUp.KnowledgeBase.Server) refuses a narrative
   citing anything not `Disclosable` at `FactNarrativePublication`, naming each reference and why, and stamps the
   citations of each chunk with `encodeMetadata`. Retrieval (ToolUp.RAG.Server) judges every citation a chunk carries
   at `FactRetrieval` and drops the chunk unless all are `Disclosable`; `RetrievalPipeline` takes the gate as
   `?citationDisclosure`, which `RAGCompose` passes whenever the fact tier is composed. With no gate composed at
   either door a chunk or narrative citing only Facts passes as before; one citing any other kind is refused.
6. **Block provenance.** `Provenance.citations` (ToolUp.Facts.Presentation) reads a block's served fact ids as
   citations, for a door that judges a block as it judges a narrative.

## Adopting it

Nothing, for a deployment that composes the fact tier: `FactsCompose` registers the gate and both doors find it. A
deployment that composes a session store and wants a narrative to cite a session's query registers an
`ISessionCitationVerifier`; the fact tier decorates its gate with it.
