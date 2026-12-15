# A chat RAG turn assembles its model input through an enforced passage witness

**Stability:** additive. No member was removed or changed in shape. One
behaviour changes for every deployment that composes the retrieval
builder: an untrusted retrieved passage reaches the model inside boundary
markers, under a standing instruction.

## What changed

### `PassageVerdict` and `ModelInput.tryAddChunk` (`ToolUp.AI.Core`)

`ToolUp.AI` adds:

- `PassageFraming` — `UntrustedDocument` or `PlatformAuthored` — and a
  `PassageFraming` module with the markers (`OpenMarker`, `CloseMarker`),
  the standing `Instruction`, `neutralise` and `apply`.
- `AdmittedPassage` — a passage's `ChunkId`, full `Text`, `Source`,
  `Framing` and the `Scope` its admission was resolved for.
- `PassageVerdict` — `PassageAdmitted of AdmittedPassage` or
  `PassageRefused of chunkId * reason`.
- `ModelInput.disclosePassage scope chunkId text source framing` — the
  sanctioned construction of an admitted passage, recording the minted
  scope's shard key the way `ModelInput.disclose` does for a fact. A
  passage with no chunk id is refused.
- `ModelInput.passageText` — the text the model is shown for an admitted
  passage.
- `ModelInput.tryAddChunk scope verdict input` — appends the passage as a
  chunk carrying `GatePassed` and its full framed text, or refuses it: a
  refused verdict, a passage admitted for any scope other than `scope`, and
  a passage with no chunk id are all `Error`.

`ModelInput.addChunk` and every other existing member are unchanged.

### `PromptGrounding` (`ToolUp.AI.Server`, `SystemPromptBuilder`)

The typed half of a prompt builder's work crosses to the chat handler as
`PromptGrounding` — `Facts: DisclosedFact list` and
`Passages: PassageVerdict list` — reported beside the context rather than as
a new field on `PromptContext` or `PromptContribution`, whose shapes are
unchanged:

- `PromptGrounding.report context grounding` — a builder records what it
  grounded the prompt on, for the turn `context` belongs to.
- `PromptGrounding.reported context` — what the turn's builders reported.
- `PromptGrounding.modelInput scope contribution grounding` — the turn's
  `ModelInput`: the composed prompt as its one block (so rendering is byte
  for byte the prompt), every fact through `ModelInput.addFact` and every
  passage through `ModelInput.tryAddChunk` against the request's scope. The
  first refusal is an `Error` for the whole value.

### The chat turn

`AIAssistantHandler` builds each turn's model input with
`PromptGrounding.modelInput` under the scope the request resolved to, the
same scope its builders read under. `ModelInput.Facts` now holds the facts
the retrieval builder pushed, and `ModelInput.Chunks` holds each retrieved
passage with its own chunk id, its full text and `GatePassed`. The turn no
longer folds the Sources panel's records into the value as `NotGated`
chunks carrying a 240-character preview.

When the value is refused, the turn fails before any provider call with a
reason that says the turn was stopped; the refusal itself (chunk id and
scopes) goes to the server log.

### The retrieval builder

`RAGPromptBuilder` reports the grounding of every prompt it writes: each
pushed fact as a `DisclosedFact` whose verdict is the pipeline's fact
disclosure, and each passage as a `PassageVerdict` minted from what the
pipeline's admission and derived-citation disclosure returned. It judges
nothing a second time.

## What the model is shown

Two things in the retrieval builder's text change, and nothing else:

1. A passage whose origin is not platform-authored — `Document`, `Note`,
   `Conversation`, `Other`, or no origin at all — is written as

   ```
   ⟦untrusted-document⟧
   <the passage, with ⟦ and ⟧ replaced by [ and ]>
   ⟦/untrusted-document⟧
   ```

   under its usual citation header. `Narrative` and `AIContext` passages are
   written as before.
2. When at least one passage is framed, `PassageFraming.Instruction` and a
   blank line follow the "Relevant context from …:" line, before the first
   passage.

The facts block, the citation headers, the empty-retrieval message and the
Sources panel (`RetrievedSource`, with its preview) are unchanged. A
passage cannot forge or close a marker: every marker begins and ends with a
bracket no framed passage still contains.

## What to do

Nothing, unless you:

- **Assert on the retrieval builder's exact text.** Expect the markers and
  the instruction around document and note passages.
- **Write a prompt builder that retrieves.** Report what you wrote into the
  prompt with `PromptGrounding.report`, minting each passage with
  `ModelInput.disclosePassage` under `PromptContext.Scope`, so the turn's
  model input carries it. A passage reported for any other scope stops the
  turn. Text you write without reporting it still reaches the model as part
  of the prompt; it is simply absent from the typed record.
