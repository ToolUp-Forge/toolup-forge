# Migration — Phase 1463: a method card's tool, fragment, validator and envelope are the package's generators

> **Valid as of SDK 0.45.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking. What the assistant reads about a registered method, and every check of a call, now come from
the four generators of the pinned `Fuaran.MethodCards` package: `ToolDefinition.generate`,
`PromptFragment.generate`, `Validator.validate` and `ResultEnvelope.generate`. Forge's own schema assembly, argument
checks, parameter hash and fragment entry text are gone. The pin does not move.

**Affected:** a deployment that registers a card of its own, or a view, and anything that reads its tool's
declaration, the method profile's text, a refusal's text or the method of a fact the card asserted; code that builds
a `RegisteredMethod` or calls the removed `MethodTool` functions. `evaluate_pipeline` declares and answers exactly as
before.

## What changes for the assistant

- **The description** is the card's summary followed by ` It answers: ` and the question it answers. A view's tool,
  whose card carries the view's description as both, reads that description twice.
- **Each argument's schema** is the generated JSON Schema property, spliced verbatim: a range is `minimum` /
  `maximum`, a default is `default`, an admitted set is `enum`, and the description is the parameter's meaning alone
  (it no longer repeats the range and the default). The `roles` argument is a closed object (`additionalProperties:
  false`), a many-column role an array with `minItems: 1`, and a declared seed is an argument of its own.
- **The method profile's entry** is the package's: one line per section (`Answers:`, `Assumes:`, `Applies when:`,
  `Does not apply when:`, `Choice:`, `Rules:`, `Say:`, `Never say:`), a last line pointing at `describe_method`,
  and the tool's grammar after it. An entry is written to the default budget of 1,600 characters: a section that
  does not fit is left out, and a card whose name, summary and last line alone exceed it is refused at registration
  as `CardInvalid` with the package's `FragmentOverBudget`. Shorten the summary.
- **A refusal reads as the specification's.** A missing, mistyped or unadmitted argument, a role the call does not
  bind and a judgement without its evidence are `MethodRefusal.Specification`, named as the specification names
  them (`MissingArgument`, `ArgumentMistyped`, `ArgumentNotAdmitted`, `MissingRole`, the judgement's condition, …)
  with the package's remedy and the path it is at (`call.minRows`, `call.roles.group`). They come back together,
  before any read.
- **A checked precondition holds.** After the read the validator runs again over the gated slice's data profile, so
  a condition's `Check` (rows, rows per unit, columns per role, missing share) refuses by the condition's name.
- **The answer carries the result envelope** under `envelope`: the method with its card hash, parameter hash and
  vintage (the gated slice's content address), the call as written, the warnings and the reading rules. It has no
  table, so it carries no figure.

## What changes for stored facts

The parameter hash of `Computed(card id, card version, parameter hash)` is now the content address of the call as the
validator resolved it (`Validator.paramHash`), where it was SHA-256 over the definition hash and the canonical
arguments. A fact a deployment's own card asserted before this release keeps its method and stays readable; the first
evaluation after the upgrade asserts its rows again under the new method. Neither a view (it asserts none) nor
`evaluate_pipeline` (it asserts under its pipeline hash) is affected.

## What a consumer does

1. **Re-read the tool lists and profile texts it pins.** A test that compares a card's declaration, its fragment
   entry or a refusal's text compares the package's output now; compare against `ToolDefinition.generate card` and
   `PromptFragment.generate card` rather than literal text where it can.
2. **Construct `RegisteredMethod` with its two new fields** `ToolDefinition` and `PromptFragment` (each a
   `Fuaran.Core.JVal`, before `Tool`), or take it from `MethodRegistry.register`, the only place one is made.
3. **Replace the removed functions.** `MethodTool.definitionOf card effects` becomes `MethodTool.declarationOf
   (ToolDefinition.generate card) effects`; `MethodTool.parameterHash` becomes `Validator.paramHash card resolved`;
   `MethodTool.schemaOf` and `MethodTool.parameterText` are the generated properties; `MethodTool.summaryOf` is gone
   with the answer it wrote. `MethodTool.profileOf slice` and `MethodTool.vintageOf slice` are new: a gated slice's
   data profile and content address.

## Verification

- The consumer's registration answers `Ok`, and its tool's declaration is the generated definition's properties after
  the slice arguments.
- Forge's `MethodCardCorpusTests` registers each card of the package's corpus and holds the four artefacts to the
  corpus files byte for byte.

## Rollback

Pin the previous ToolUp release. Facts asserted under the new parameter hash stay in the store under it.
