# Migration — the boot verdict's audit row carries the verification level

> **Valid as of the next release (0.55.0 draft).** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for code that builds `CompositionVerificationRecordedPayload` as a full record literal; additive on the wire. Rows already stored decode unchanged.

## What changed

`CompositionVerificationRecordedPayload` gains two fields, `Level: string option` and `LevelProvenance: string option`.

- `Level` is the verification level the boot was credited with, as the stable `VerificationLevel.label`: `attributed`, `isolated-signer` or `runtime-quoted`. On a below-floor refusal it is the level actually observed; the floor is named in `Findings`.
- `LevelProvenance` is where it came from: `declared` by the sealed record, `inferred` from a schema that carried no level, or `observed` by a runtime attestor.
- Both are `None` when no sealed record verified (no record, a failed seal, a retirement). They are then omitted from the stored row, so such a row is byte-identical to its earlier form, and a row written before the fields existed decodes with both `None`.

## What to do

A consumer that constructs the payload as a full literal adds `Level = None` and `LevelProvenance = None` (or the values it has). A consumer that only reads audit rows needs no change; an old row still decodes.
