# Migration — Phase 1645: the AI narrative tools judge every citation kind

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking in behaviour. No signature changes: the narrative tools' public entry point
(`NarrativeTools.builtInTools`) is unchanged and `api-baselines/ToolUp.AI.Server.approved.txt` does not move. A
deployment whose assistant reads narratives that cite anything, or that composes an `IFactDisclosureGate` without
the fact tier, must read this page.

## What changes

The assistant's narrative tools (`list_narratives`, `get_narrative`, `get_narrative_section` and
`publish_narrative`) now judge every citation a narrative carries through the composed `ICitationDisclosureGate`,
each kind by its own authority: a Fact, a calculation (`calc:`), a forecast (`fcst:`), a modelled fact
(`mfact:`), a view point (`view:`), a knowledge passage (`knowledge:`) and a session commitment (`session:`).
Until now they judged Facts alone, through `IFactDisclosureGate`, and handed the model every other kind unjudged.

1. **A narrative reaches the model only when every citation it carries is cleared** for the reader at the
   `FactToolResult` surface. `get_narrative` and `get_narrative_section` answer a narrative that is not cleared
   exactly as they answer an id that does not exist ("No narrative with that id is visible to this scope…"), and
   `list_narratives` does not list it. A citation the gate gives no verdict for, a kind with no resolver composed,
   and a reference of no citable kind are each not cleared.
2. **A withheld Fact no longer yields a redacted copy.** The tools used to serve the narrative with each denied
   fact's value replaced by a policy-naming marker and a `withheldFacts` list naming the fact and its policy. The
   narrative is now kept back whole, and the answer names no citation and no policy: the model learns only that
   the narrative is not visible to this reader.
3. **With no disclosure gate composed (neither an `ICitationDisclosureGate` nor an `IFactDisclosureGate`), nothing
   can clear a citation.** A narrative citing anything is
   neither listed nor served; a narrative citing nothing is listed and served as before. Previously, with no fact
   gate, every narrative was served whole.
4. **`publish_narrative` judges every kind at `FactNarrativePublication`.** A narrative with a citation not cleared
   for publication is refused, and the refusal no longer names the facts and policies that refused it.
5. **The tools read `ICitationDisclosureGate`, else a composed `IFactDisclosureGate` judging Facts alone**
   (`CitationDisclosure.composedIn`, the gate every report and page door reads). The fact tier registers both
   whenever it is composed (`FactsCompose`), so a deployment composing the fact tier needs no change to its
   composition.

`list_narratives` judges the narratives it lists before it returns them, so it may return fewer entries than
`limit` when some are kept back.

## Why

A narrative's citations are a disclosure egress whatever their kind. The knowledge-base commit and retrieval
already judged every kind through the citation gate; the assistant's tools were the door that still handed a
restricted calculation, forecast, model output, view point or knowledge passage to the model. Naming the citation
or the policy in a refusal tells the model what the reader may not see, so the refusal reads as an absent
narrative instead.

## What to do

- **A deployment composing the fact tier.** Nothing to compose. Expect narratives citing a kind the fact tier has
  no resolver for (a `view:` reference with no view kind registered, a `knowledge:` reference with no knowledge
  kind) to be kept from the assistant until that kind is composed.
- **A deployment registering an `IFactDisclosureGate` by hand, without the fact tier.** Nothing to compose: the
  tools wrap it with `CitationDisclosure.ofFactGate`, so a Fact is judged through it as before and every other kind
  is kept from the assistant until an `ICitationDisclosureGate` that judges it is registered.
- **A deployment with no disclosure gate at all.** Narratives that cite nothing are unaffected. Narratives that
  cite figures are kept from the assistant until a gate is composed.
- **Code or prompts that read `withheldFacts` from a `get_narrative` or `get_narrative_section` result.** The
  field is gone; a narrative with a withheld citation is not served.
