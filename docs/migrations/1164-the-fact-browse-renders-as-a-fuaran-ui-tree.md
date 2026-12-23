# The fact browse renders as a Fuaran-UI tree

> **Valid as of SDK 0.42.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** the 0.43.0 draft. `ToolUp.Facts.Client` only; no public signature changes.

**Affected:** a deployment that composes the fact browse (`FactBrowseView.create` or `appendFactBrowseModule`). The
module id, its pages and routes, its `FactBrowseLinks` topic subscriptions and every link into it are unchanged, so
nothing has to be edited. Read this if you test the browse's markup, or if you resolve instructions against it.

## What changed

The Tables page and the Table page are authored as Fuaran-UI trees and lowered through the shell's tree seam, which
loads the renderer on demand. The Rows page is unchanged.

- **The table select.** Both pages carry a select named `table`: one option per listed table, the selected table
  chosen, and `OpenTable tableId` on a change. On the Tables page choosing a table also shows the Table page, as the
  listing's links did; on the Table page it opens the chosen table in place. The listing's per-row links are gone: the
  select is the one way to open a table from the browse, so it is the one control an instruction addresses.
- **The listing** is a static table with a "Latest run" column carrying the latest run's outcome and reason, which the
  Feliz listing showed only as a hover title. The freshness cell is a pill in the standing's tone, with its own words.
- **The Table page** shows each declared column's description in a "Description" column rather than beneath the metric
  id with a hover title. The population figures are tiles; the run history is unchanged and stays React inside the
  tree.
- **While the renderer chunk loads**, each page shows the seam's placeholder (`role="status"`, `aria-busy`), and a chunk
  that fails shows the module boundary's error with its Reload button.

## What a resolver reads now

Nothing declares a field on the browse. A host derives the select's affordance from the tree
(`Fuaran.UI.Operability.derive`): it is named `table`, its value space is the listed table ids, and it answers
`set table to {value}`, `change table to {value}`, `what is table`, `open {value}`, `open the {value} table` and
`show the {value} table`. [What the fact browse lets a resolver set](../platform/facts.md#what-the-fact-browse-lets-a-resolver-set-phase-1162)
has the whole surface.

## Since then: a day, and descriptions as aliases

Both were ruled in and built after this page shipped, in the 0.44.0 draft:

- **Descriptions are on the listing.** `FactTableListing.Description` carries a table's description (at most
  `FactBrowseApi.MaxListingDescriptionLength` characters, under the detail's rule), and the `table` select offers each
  listed description as an alias of its table.
- **A day control is on the Table page.** The select named `day` offers the days the table has a committed run on
  (`FactTableDetail.RunDays`). Choosing one reads the detail (`IFactBrowseApi.GetTableAsOf`) and the drill-down
  (`FactRowQuery.AsOfDay`) as of the close of that day. A day the table cannot answer is refused.

`FactTableListing`, `FactTableDetail`, `FactRowQuery` and `IFactBrowseApi` each gained a member, so a literal or a
fake of any of them adds `Description = None`, `RunDays = []` with `AsOfDay = None`, `AsOfDay = None`, or
`GetTableAsOf`.

## What to do

- **Nothing**, if you compose the browse and do not test its markup.
- **A test that mounts `FactBrowseView.tablesView` or `FactBrowseView.TablePage`** sees the loading placeholder on its
  first mount. Mount once, let the chunk arrive, then mount again; the second mount draws the tree. Markup assertions
  that read the per-row link buttons, the column description's `title` attribute or the listing's freshness `title`
  move to the select, the "Description" column and the "Latest run" column.
- **A host that routed "open the … table" through `FactBrowseLinks.OpenTableTopic`** can keep doing so; the topic sets
  the same selection the select does.

## Rollback

Pin the previous `ToolUp.Facts.Client`. The model, the API and the topics did not change, so nothing else moves with it.
