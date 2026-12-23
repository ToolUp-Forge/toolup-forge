# The assistant reads published model outputs through tools of their own

> **Valid as of SDK 0.49.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Facts.Server (`ModelledFactQueryTool`, `FactsCompose.withModelledFactTools`,
`ModelledFactDisclosure`); forge's composition profile `server-app-host` 8.7 (the `modelledFacts` node). Additive.

**Affected:** a deployment that composes a modelled fact store and wants its assistant to state model outputs. Nothing
changes for any other: the tools are declared only by the builder or the profile node that asks for them, and no
existing signature moves.

## What changes

**1. Two tools read the modelled fact store and nothing else.** `query_modelled_facts` answers a metric's published
records, filtered by subject, model, model version, run mode, period and as-of time. Each record carries its `mfact:`
reference, its value as rendered, the model's provenance (model, version, spec hash, dataset vintage, provider), its run
mode and its uncertainty where the model stated one. `list_modelled_fact_models` lists the model versions and run modes
that published, with the metrics their reader may see. Neither is given the fact store, so an observed figure never
comes back from them, and `query_facts` never returns a modelled one.

**2. Every record is judged for its reader.** Each record passes the fact tier's disclosure gate at the tool-result
surface, by its own classification. A withheld record is listed by its id and the restricting policy, never its value
or reference. `ModelledFactDisclosure.check` is the judgement, shared with the `mfact:` citation check.

**3. One builder declares them.** `FactsCompose.withModelledFactTools` declares both tools beside the fact tools, once.
It composes no store: compose one with `FactsCompose.withModelledFactStore` or the Postgres companion.

```fsharp skip=fragment
app |> FactsCompose.withOptions options |> FactsCompose.withModelledFactStore |> FactsCompose.withModelledFactTools
```

**4. A composition can say so.** Profile 8.7 adds the `modelledFacts` node, whose `backend` (`blob` or `postgres`)
and `assistantTools` reduce to the builders above. Tools stand only over the `ai` or `rag` layer and a fact tier.

## What to do

Nothing, unless your assistant should state model outputs. If it should, compose a modelled fact store, call
`FactsCompose.withModelledFactTools` (or declare `modelledFacts` with `assistantTools` `"true"`), and publish the records.
A figure the tools return is cited as its `mfact:` reference in a grounded narrative. The same builder registers the
`mfact:` reference kind, so the assistant's answer gate verifies a modelled figure stated in a chat answer against the
record its reference names ([facts.md](../platform/facts.md#a-modelled-figure-in-a-chat-answer)).
