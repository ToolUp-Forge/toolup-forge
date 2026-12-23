# Migration — Phase 1626: `Fuaran.DB` 0.7.0 and `Fuaran.Facts` 0.4.1

> **Valid as of SDK 0.50.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for a consumer, through the `Fuaran.DB` dependency floor crossing a `0.x` minor (`0.6.0` →
`0.7.0`): the policy admits less, and two closed unions gain a case. Forge's own public `ToolUp.*` surface does not
move, and no forge code path changes behaviour (see [What forge itself does](#what-forge-itself-does)).

## The pins

| Property in `Directory.Packages.props` | Package | From | To |
|---|---|---|---|
| `FuaranDbVersion` | `Fuaran.DB` | 0.6.0 | 0.7.0 |
| `FuaranFactsVersion` | `Fuaran.Facts` | 0.4.0 | 0.4.1 |

Both releases are built on the floors forge already pins: `Fuaran.DB` 0.7.0 on `Fuaran.Core.*` `0.46.0` and
`Fuaran.Compute.DataFrame` `0.50.1`, `Fuaran.Facts` 0.4.1 on `Fuaran.Core.Text` and `Fuaran.Core.Unit` `0.46.0`. No
other pin moves, and every restore graph holds one `Fuaran.DB` (`0.7.0`), one `Fuaran.Facts` (`0.4.1`), one
`Fuaran.Core` (`0.46.0`) and one `Fuaran.Compute` (`0.50.1`). The Fact wire specification conformance leg
(`FactSpecConformance`) and the `checks` workflow move together from revision 1.4
(`bd9075c4b1cf68b06c1cfe98d9ed6ee7b06c23ab`) to revision 1.5 (`51993f524c87b30914ee38c7906af392d6d0be70`), the
revision `Fuaran.Facts` 0.4.1 certifies against.

## What the policy now refuses

`Policy.admit` classifies these expressions inside a `Derive` over a column granted `Aggregate` or `Keyed` as an
exposure of that column, and refuses the pipeline **at the `Derive` step** with `DB-GRANT-AGGREGATE-ONLY` (an
`Aggregate` grant) or `DB-GRANT-KEY-ONLY` (a `Keyed` grant):

- a `Case` whose condition compares, tests membership of or otherwise branches on the column, and a `Case` with a
  non-null `else` branch or more than one branch over it (`Case([ Binary(Gt, Col "salary", …), Lit 1 ], Lit 0)`);
- comparisons and predicates; string slicing and inspection (`Substr`, `IndexOf`, `Length`, `Replace`); clamps
  (`Least`, `Greatest`); interpolation (`Interpolate*`); modulo (`Mod`); and `Coalesce`.

Two further shapes are refused that 0.6.0 admitted:

- **A column whose lineage cannot be resolved** (a name absent from the flow with no rest to take it from):
  `DB-GRANT-LINEAGE-UNRESOLVED`, a new code, where 0.6.0 read it as carrying no lineage.
- **`Mean` or `Sum` over a `Keyed` column inside a `GroupBy` keyed by that same column**:
  `DB-GRANT-KEY-IN-RESULT` / `DB-GRANT-KEY-GRAIN`, since a group of one returns the key's value.

The pipeline check, the policy and the lowering now name a second and later colliding join column `_right_2`,
`_right_3`, … where 0.6.0 overwrote `_right`, so a grant on the second joined column is enforced; and the policy
combines `MinGroupSize` across the model and the tables read by the strictest floor.

**What stays admitted:** an aggregate over the column itself (`GroupBy([ k ], [ Sum "salary" ])`, floored by the
group size); a presence test (`IsNull`) inside a `Case` condition under a `Keyed` grant; and a single-branch,
null-guarded copy `Case([ w, Col "salary" ], Lit Null)`, floored by its non-null contributors.

## The two widened unions

A host that matches exhaustively on either union gains one arm (`FS0025` is an error under forge's settings):

- `Fuaran.DB.PolicyRefusal.UnresolvedColumnLineage of site: PolicySite * column: string`;
- `Fuaran.DB.Provider.Construct.DecimalOperator of op: BinOp * left: (int * int) * right: (int * int)`, which
  `Lowering` asks a dialect about for arithmetic over a `DecimalType` operand. A dialect of the host's own decides
  in its `refuses` whether it computes that product exactly; a refused one splits to the host.

## The row cap on every lowered statement

`FoldSplit.lower` now caps every admitted statement at the admitted `MaxRows` at the SQL boundary, early split
prefixes and unordered limits included. A host that lowers through a dialect of its own therefore renders a
statement that carries its row limit (`FETCH NEXT` / `LIMIT`) where 0.6.x rendered none, and a statement hash
recorded on 0.6.x does not match its 0.7.0 text. The dialects' parameter conversions return a typed `Error`, never
an exception, for a malformed date, an out-of-range timestamp, a decimal past 28 digits and a non-finite float.

## The fact reader

`Fuaran.Facts` 0.4.1 refuses a duplicate member name at any depth of any document it reads, the legacy saved shape
included (`shape-invalid`), and refuses a non-canonical member or map-key order in a specification document even
when it carries unknown extension members (`not-canonical`). No public type, signature or valid document reading
changes. Forge's writer emits the specification's canonical encoding with no repeated key, so every fact it stored
reads back as it did: the `Fact kernel`, `Fact wire specification` and fact-store contract lists hold that.

## What forge itself does

Forge checks a module's dataset model with `ModelRules.check`, its views and joins with `PipelineCheck.check`, and
projects it with `ModelProjection.project` under row-level grants. It calls neither `Policy.admit` nor the provider,
so the tightening reaches no forge path. The `_right_2` naming reaches a host's view only where its pipeline joins in
a column name the rows already carry as `_right`; such a view now names the later column `_right_2`. Forge's gate holds the released behaviour by admitting through `Policy.admit` over a model
forge registers: a branch on an aggregate-only column is refused with `DB-GRANT-AGGREGATE-ONLY`, and the aggregate
over it is admitted.

## What a consumer does

1. **Raise its own pins to `Fuaran.DB` `0.7.0` and `Fuaran.Facts` `0.4.1`**, with every `Fuaran.DB.*` package it
   takes at `0.7.0`. A lower pin is refused at restore (`NU1605`) or lifted.
2. **Add the new arm to any exhaustive match on `PolicyRefusal` or `Construct`.**
3. **Re-run the pipelines it admits through `Policy.admit`.** A derivation that branches on an aggregate-only or
   key-only column is refused at its step: aggregate the column instead, or hold the derivation to a null-guarded
   copy.
4. **A host with its own dialect re-baselines recorded statement text and hashes**, which now carry the row cap.

## Verification

The consumer's solution builds with zero `NU1603`/`NU1605` warnings and zero `FS0025` errors, and every
`obj/project.assets.json` resolves the single versions above.

## Rollback

Pin the previous ToolUp release together with `Fuaran.DB` `0.6.0` and `Fuaran.Facts` `0.4.0`. Mixing this ToolUp
release with the older packages is refused at restore.
