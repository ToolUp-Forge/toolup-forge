# Migration — Phase 1646: a block drawn through a view cites its view

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking in source and on the stored record. `BlockProvenance` gains a last field,
`ViewCitations: string list option`, and `PageResolution` gains a last field,
`ViewCitations: string list`, so a full record literal of either no longer compiles. Added:
`BlockProvenance.viewCitations`. A block stored before this release still reads, on the server and
in the browser, and is not refused anywhere.

**Ships in:** ToolUp.AI.Wire, ToolUp.Facts.Presentation, ToolUp.Facts.Presentation.Server (next
release).

## What changes

A chart or table drawn through a registered view had no citation at all: a point read through a
view has no fact id, so `BlockProvenance.FactIds` held nothing for it, and a door that judges a
block's citations had nothing to judge. A reader the view's disclosure rule refuses was therefore
never refused there.

Now the block records the `view:` reference of each point it drew, the same reference
`ViewRegistry.citationOf` mints for a grounded narrative and `render_chart` / `render_table` already
returned in their text. It names the view's version, the column, the read and the point, so the
view's citation kind reads the point again for whoever the block is judged for.

- **`BlockProvenance.ViewCitations`** holds those references, each once, in the order read.
  `Some []` is a block that drew through no view. `None` is a block with none recorded: one stored
  before this release, or one rebuilt where a view's references cannot be minted (the browser).
- **`Provenance.citations`** returns the block's fact citations, then its view citations, each
  once, in the order served. A block with no view cites exactly what it cited before. A block with
  `None` cites its facts alone.
- **`render_chart` and `render_table`** set the references on the block they return.
- **`PageResolution.ViewCitations`** carries them for a presentation request over a view (empty
  otherwise), and the resolution's canonical JSON names them as `viewCitations` when there are any,
  so a layout proposal block, which can mix table reads and view reads, cites both.
- **The conversation export** of a table block lists each view citation as a `| View | ... |` row
  after its facts.

Why the reference is stored rather than recovered from the stored request: the request names the
view and its arguments and nothing more. It never names the view's version or the point, both of
which a view citation must name, and a layout proposal block's request names no view at all.

A point the view mints no reference for is not cited: a withheld point, a point with no number, and
a bucket of a series read at a coarser period grain. A presentation request never reads at a coarser
grain, so the last does not arise for a block today.

## The one-line fix

A full literal adds the field:

```fsharp skip=fragment
let provenance: BlockProvenance = {
    Kind = "table"
    Request = requestJson
    FactIds = factIds
    Withheld = []
    TableId = "daily-trade"
    Metric = "revenue"
    Period = "2026-10-26"
    ViewCitations = Some []                 // drew through no view
}
```

A full `PageResolution` literal adds `ViewCitations = []`.

## Stored blocks

A conversation stored before this release has no `ViewCitations` member. The server's
conversation reader and the browser's decoder both read it as `None`, so the block draws as
before and cites its facts alone. Its view, if it read one, cannot be recovered, and it is not
refused for that.

A writer of this release adds the member to every block it stores (`"ViewCitations":[]` for a
block over a table), and to the block event on the AI event stream. A reader of an earlier
release that decodes such a block with a strict codec ignores the unknown member; the platform's
own readers do.
