# Each subject level of a fact table is a column of its slice and its dataset model

> **Valid as of SDK 0.46.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Facts.Shared and ToolUp.Facts.Server, the next release after 0.46.0. Additive on the public
surface: no member is removed, renamed or retyped.

**Affected:** a consumer reading a fact table's slice (`querySlice`, `evaluate_pipeline`, a view, the fact browse), a
dataset model whose relations should join two tables on a level they share, and a deployment whose subject hierarchy
names a level like a column its table already has.

## What a consumer sees

1. **New columns in every served slice.** After `subject_path`, one string column per level of the table's subject
   hierarchy, from the root down to the table's own level, named by the level and holding that level's member id (null
   when a row sits above the level). Every existing column keeps its name, type, value and its order relative to the
   others; only their positions after `subject_path` shift by the number of levels.
2. **New columns in every dataset model.** A modelled table's columns are its slice's, so the level columns are model
   columns at the table's existence class. A relation between two tables on a level both carry
   (`On = [ "site", "site"; … ]`) is admitted where it was refused `DB-JOIN-DANGLING`; a relation on a level only one
   of them carries is still refused. `DatasetModelRegistry.LevelsOf table` names a table's levels, and
   `describe_dataset_model` lists them on each table as `levels`.
3. **A view reads a key directly.** A view may filter, group or join on a level column; nothing needs to split
   `subject_path` on `>` to find a site or a region.
4. **A refusal at startup for a colliding level.** A level named like a fixed column (`row`, `subject`,
   `subject_path`, `period_from`, `period_to`, `period_label`), like a metric the table carries or a column under one
   (`m`, `m/…`), or like an earlier level of its hierarchy is refused by the structural preflight
   `fact-table-level-columns` (rule `fact-table-level-column-collision`), and by `DatasetModelRegistry.register` for a
   modelled table. Nothing is renamed.

## What to change

Nothing, unless one of these holds:

- **A pipeline or a view passes the whole slice through into a fixed shape** (no `project`, or a reader that takes
  columns by position): it now sees the level columns too. Project the columns it wants by name.
- **A view parses `subject_path`** to find a key: it may read the level column instead. The parse still works.
- **The startup refuses `fact-table-level-column-collision`:** rename the level in the `SubjectDefinition`, or the
  metric, so the two no longer share a name.

New surface: `FactBrowseSlice.buildWithLevels`, `tableLevels`, `levelCollisions`, `describeCollision`, `fixedColumns`
and the `FactSliceLevelCollision` union (ToolUp.Facts.Shared); `FactTableLevelColumns`, `FactTableLevelCollision`,
`FactTableLevelColumnsValidator` and `DatasetModelRegistry.LevelsOf` (ToolUp.Facts.Server). `FactBrowseSlice.build`
is unchanged and builds a slice with no level columns.
