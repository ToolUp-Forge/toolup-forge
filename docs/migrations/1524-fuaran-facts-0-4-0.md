# Migration — Phase 1524: `Fuaran.Facts` 0.4.0

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for a consumer, through the `Fuaran.Facts` dependency floor crossing a `0.x` minor (`0.3.0` →
`0.4.0`) and `FactDocument` gaining its tenth union case. Forge's own public `ToolUp.*` surface does not move.

## The pin

| Property in `Directory.Packages.props` | Package | From | To |
|---|---|---|---|
| `FuaranFactsVersion` | `Fuaran.Facts` | 0.3.0 | 0.4.0 |

`Fuaran.Facts` 0.4.0 depends on `Fuaran.Core.Text` and `Fuaran.Core.Unit` at `0.46.0` (the same `Fuaran.Core`
floor as 0.3.0), and `Fuaran.MethodCards` 0.1.0 floors `Fuaran.Facts` at `0.3.0`, which `0.4.0` satisfies. No
other Fuaran pin moves, and every restore graph holds one `Fuaran.Facts` (`0.4.0`), one `Fuaran.Core` (`0.46.0`)
and one `Fuaran.Compute` (`0.50.1`).

The Fact wire specification conformance leg (`FactSpecConformance`) advances its corpus pin from revision 1.3
(`1d29ce13e18f0b54a5de5a67bbe8badcc60fd976`) to revision 1.4 (`bd9075c4b1cf68b06c1cfe98d9ed6ee7b06c23ab`), the
revision `Fuaran.Facts` 0.4.0 certifies against.

## What changed in `Fuaran.Facts` 0.4.0

- **Breaking (`FS0025`):** `Fuaran.Facts.FactDocument` gains a tenth union case,
  `ModelledFactDocument of ModelledFact` (Fact wire specification v1, revision 1.4, §9.6 / §11). Any exhaustive
  pattern match over `FactDocument` in a consumer must handle `ModelledFactDocument`.
- **Behaviour:** `FactWire.readFactText` (and the new byte reader `FactWire.readFact`) checks `kind = "fact"`
  before validating the record body; a malformed document carrying another kind (such as `"modelled-fact"`) is
  refused with `RefusalClass.KindUnknown` rather than a body-level refusal class.
- **Unchanged closed vocabulary:** `RefusalClass` stays closed at its 22 codes, so no exhaustive match on
  `RefusalClass` breaks.
- **Additive:** `ModelledFact`, `ModelRunMode`, `ModelProvenance`, `ModelUncertainty`, `ModelledFactWire`,
  `FactWire.readFact`, and a 64-level JSON nesting-depth guard (`RefusalClass.ShapeInvalid` on deeper inputs).
  Existing observed `Fact` types, ids, lineage digests, rendering and legacy reads are unchanged.

## What a consumer does

1. **Raise its own `Fuaran.Facts` pin from `0.3.0` to `0.4.0`.** A consumer pinning `0.3.0` below forge's `0.4.0`
   floor is refused at restore under `NU1605` (downgrade) or lifted to `0.4.0`.
2. **Add the `ModelledFactDocument` arm to any exhaustive match on `Fuaran.Facts.FactDocument`.** Code that reads
   observed facts through `FactWire.readFactText` / `FactStoreCodec.read` does not match on `FactDocument` and
   recompiles unchanged.
3. **Check callers relying on a body-level refusal class from `FactWire.readFactText` on a non-`"fact"` document.**
   Those now receive `RefusalClass.KindUnknown`.

## Verification

- `dotnet build` of the consumer's solution completes with zero `NU1603`/`NU1605` warnings and zero `FS0025`
  errors.
- Every `obj/project.assets.json` resolves a single `Fuaran.Facts` version (`0.4.0`) beside one `Fuaran.Core`
  (`0.46.0`) and one `Fuaran.Compute` (`0.50.1`). In this repository, `dotnet run --project Build.fsproj --
  VerifyFuaranOneVersionPerFamily` checks the solution graphs.

## Rollback

Pin the previous ToolUp release together with `Fuaran.Facts` `0.3.0`. Mixing this ToolUp release with
`Fuaran.Facts` `0.3.0` is refused at restore.
