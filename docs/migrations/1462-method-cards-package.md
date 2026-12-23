# Migration — Phase 1462: the method card is the published `Fuaran.MethodCards` package's

> **Valid as of SDK 0.45.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking. Forge's mirror of the card (`MethodCard` and its parts, in `ToolUp.Facts.Core`) is gone. The
method registry, the method tools, the method profile, `ViewRegistry.card` and `PipelineCard.cardOf` take and build
`Fuaran.MethodCards.Card`, the .NET reference implementation of the
[method card specification](https://github.com/Fuaran-Data/fuaran-method-cards), pinned once as
`FuaranMethodCardsVersion` (0.1.0). A deployment that registers no method of its own is unaffected: the pipeline card
and the view cards answer exactly as before, and the tool schema the assistant reads for each is unchanged.

**Affected:** a deployment or component that builds a card in code, matches on `MethodRegistrationRefusal` or
`MethodRefusal`, or reads `MethodCall.Method`, `RegisteredMethod` or `MethodBinding`.

## The pin

| Property in `Directory.Packages.props` | Package | Version | Its Fuaran floors |
|---|---|---|---|
| `FuaranMethodCardsVersion` | `Fuaran.MethodCards` | 0.1.0 | `Fuaran.Core.Wire` and `Fuaran.Core.ContentAddress` 0.46.0, `Fuaran.Facts` 0.3.0 |

The floors are the Core and Facts pins forge already holds, so no other pin moves and every restore graph still holds
one `Fuaran.Core` version.

## What a consumer does

1. **Open `Fuaran.MethodCards` and rename the types.** `MethodCard` becomes `Card`; `MethodIdentity`, `MethodMeaning`,
   `MethodApplicability`, `MethodCondition`, `MethodAlternative`, `MethodChoice`, `MethodSignature`,
   `MethodParameter`, `MethodOutputs`, `MethodTable`, `MethodColumn`, `MethodDiagnostic`, `MethodInterpretation`,
   `MethodPresentation` and `MethodExample` drop the `Method` prefix; `MethodDeterminism` becomes `Determinism`.
2. **Complete the identity.** It gains `Binding` (`Kernel` for a published kernel, `Routine` for a host's own routine)
   and `Exactness` (an option). `Seeded` is now `SeededReplayable`. The version is three dot-separated numbers
   (`"1"` becomes `"1.0.0"`), and the definition hash is a content address, `sha256:` and 64 lower-case hex digits;
   the evaluator's `DefinitionHash` must equal it.
3. **Type each parameter.** `Schema` (a JSON Schema text) and `Range` become `Type: ParameterType`: `Integer (min,
   max)` or `Number (min, max)` with optional bounds, `Boolean`, or `String admitted` (an empty list admits any
   string). `Default` is a `DefaultValue` of the parameter's kind, not JSON text. Argument names are a lower-case
   letter followed by letters and digits (`min_rows` becomes `minRows`), and `roles` is reserved.
4. **Move a data role to the signature.** `Role` leaves the parameter: the signature's `Roles` lists each role
   (`RoleSpec`), and a card that declares any gets one `roles` argument mapping each role to its columns. The
   signature also carries `Seed` (an option).
5. **Name a judgement's argument, evidence and condition.** `Judgement` becomes `Judgement (parameter, evidence,
   condition)`: a call that sets the parameter without the evidence argument is refused under the condition.
6. **Give each condition its check.** A `Condition` carries `Check: Check option` (`MinRows`, `MinRowsPer`,
   `MinColumns`, `MaxMissingPercent`); `None` keeps it a named statement, as before.
7. **Move the asserted metrics to the evaluator.** `Outputs.Facts` is gone; list them in `MethodEvaluator.Asserts`
   (`RegisteredMethod.Asserts` and `MethodBinding.Asserts` carry them). A diagnostic may carry `Bands`, each reading
   a value from a threshold up.
8. **Write an example call as a value.** `Example.Call` is a `Fuaran.Core.JVal`; `Fuaran.MethodCards.Wire.read`
   reads one from JSON text.
9. **Update matches over the refusals.**
   - `MethodRegistrationRefusal` loses `NoId`, `ToolNameInvalid`, `DuplicateParameter`, `DuplicateCondition` and
     `SchemaDoesNotDecode`, which the specification's rules now decide, and gains `CardInvalid (methodId, refusal)`,
     carrying the package's `Refusal` with the path of the rule broken (`card.identity.version`,
     `card.signature.toolName`, …). `DefaultDoesNotFit` now names a default of another kind than its parameter.
   - `MethodRefusal` gains `Specification (methodId, refusal)`, the specification's own refusal of a call (an
     argument outside its bounds is `ArgumentOutOfRange` at `call.<name>`).
10. **Other signatures.** `MethodTool.definitionOf card effects` (the parameter list is derived from the card),
    `MethodTool.effectsOf asserts`, `MethodTool.schemaOf parameter` (total: a typed parameter always has a schema),
    and `MethodProfile.describe registeredMethod`.

```fsharp skip=fragment
open Fuaran.MethodCards

let meanCard: Card = {
    Identity = {
        Id = "acme.subject_mean"; Version = "1.0.0"; DefinitionHash = "sha256:…"; Binding = Binding.Routine
        Package = "Acme.Analytics"; Determinism = Determinism.Pinned; Exactness = None
    }
    …
    Signature = {
        ToolName = "subject_mean"
        Parameters = [
            { Name = "minRows"; Meaning = "The fewest rows a subject may have."
              Type = ParameterType.Integer(Some 1, Some 10); Required = false; Default = Some(DefaultValue.Integer 2) }
        ]
        Roles = []; Seed = None; Refusals = []
    }
    …
}

let meanEvaluator: MethodEvaluator = { DefinitionHash = "sha256:…"; Checks = Map.empty; Asserts = [ "subject_mean" ]; Evaluate = … }
```

## What does not change

- **The tool the assistant reads.** A typed parameter derives the schema its schema text declared (an integer, a
  number, a boolean, a string or an enumeration), with its range and default in the description. The pipeline card
  keeps `evaluate_pipeline`'s own declaration of `pipeline` and `assert`, which the specification has no type for.
- **Facts under the card's identity.** `Computed(card id, card version, parameter hash)`, the hash over the
  definition hash and the canonical arguments, defaults included. A view's and the pipeline card's definition hash
  gains the `sha256:` prefix and nothing else; neither feeds a stored fact (a view asserts none, and
  `evaluate_pipeline` asserts under `Computed(operation, version, pipeline hash)`), so no stored fact's identity
  moves. A card of a deployment's own whose definition hash changes to meet the specification names a new
  parameter hash for its facts from then on.

## Verification

- `dotnet build` of the consumer's solution, and its registration answering `Ok`: a card the specification refuses
  is now `CardInvalid`, naming the path to fix.
- `CardCodec.write card |> CardCodec.read` gives the card back, and `CardHash.ofCard card` is the hash
  `ToolDefinition.generate card` cites.

## Rollback

Pin the previous ToolUp release. The mirror and the package cannot be mixed: a card is one type or the other.
