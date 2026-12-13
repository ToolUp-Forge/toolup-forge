# Migration — Phase 1464: a method card registers from its canonical wire text

> **Valid as of SDK 0.45.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive. Nothing existing moves: `MethodRegistry.register` and `FactsComposeOptions.Methods` are
unchanged. New: `MethodRegistry.registerWithTexts`, `MethodCardSource`, `MethodCardText` and `MethodIntakeRefusal`.

**Affected:** a deployment that registers method cards a producer ships as wire JSON (a file, an embedded resource
of the producer's package, or a string), instead of building each card in code.

## Registering a card from its text

Name where the card is, the hash you cite it by, and what runs it, and register it beside the cards built in code:

- `MethodCardSource.File path`, `MethodCardSource.Resource(assembly, name)` or `MethodCardSource.Text text`.
- `Hash`: the card's content address (`sha256:<64 hex>`), copied from the producer's published card. It is the
  `card.hash` of the tool definition generated from the card, and what `Fuaran.MethodCards.CardHash.ofText` prints for
  its text.
- `Bind`: `fun card -> MethodTool.bind card evaluator`, or a `MethodTool.ofSpecTool` binding.

`MethodRegistry.registerWithTexts bindings texts` gives the `MethodProfile` that `FactsComposeOptions.Methods` takes,
exactly as `MethodRegistry.register bindings` does. With no texts it is `register` with its refusals wrapped.

## What is refused

Everything together, nothing registered, each as a `MethodIntakeRefusal` with a name (`MethodIntakeRefusal.name`)
and a sentence (`MethodIntakeRefusal.describe`):

- `Unreadable`: the file or resource cannot be read.
- `Specification`: the package refuses the text, by the specification's own name: `Malformed` (not a card) or
  `CardInvalid` (a rule broken), with the path.
- `HashMismatch`: the card read is not the card cited. A changed byte of anything the card says moves its hash;
  layout does not, so a pretty-printed file registers as its canonical text does.
- `Registration`: any `MethodRegistrationRefusal`, over the in-code cards and the cards read from text together (a
  repeated id or tool name, a definition hash the evaluator does not implement, …).

## Not in this change

A registry that discovers cards, reads a feed or fetches a remote: a deployment names each source.
