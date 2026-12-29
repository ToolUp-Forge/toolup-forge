# Migration — Phase 1779: a delegated table's cells have taint nodes

**Status:** breaking. `HeldFactRow` gains a field. One interface and five types are added to `ToolUp.Facts.Core`, and
`DisclosurePolicyRefSnapshot` lists `unknown-derivation` and moves to `1779.1`: a tier that mirrors the snapshot updates
its copy. No stored record changes.

**Affected:** code that builds a `HeldFactRow` itself, which must now say how the figure's derivation is found (below);
and a deployment that delegates a fact table (`FactsComposeOptions.DelegateFacts`) and composes a disclosure policy that
walks taint. Under a policy that cannot taint (`DisclosureTaintConfig.isTaintInert`) nothing is read, judged or audited
differently.

## What was wrong

A delegated table's row becomes a stored fact only when something quotes it. The disclosure gate judged a row nobody had
quoted by its id, in an index that held no node for it, and the walk reads a figure with no node as one derived from
nothing. So, under a policy that walks taint:

- a contributing party's access row was not written for the party's own figures;
- a restriction carried by the inputs of the run that wrote the row was not inherited, and the figure was shown where
  the same figure stored as a fact is withheld;
- the same held for a figure of a past run, which the store reconstructs and records beside its log.

And a row that had been quoted was withheld for its own column's policy: a commit leaves one record per column, which
produces the run's token, and each quoted row names that token, so the column's policy came back to the row as though
the row were derived from it. The same figure written by the default writer was shown.

## Where a cell's node comes from

**From the cell.** The fact a quote of the cell mints is known without minting it: its classification, its operation and
its evidence, the run's declared inputs among them. The node is that fact's node. Nothing is stored for a cell.

**Not from its column's record.** The record a commit leaves for a column names the run's token and nothing else, so it
does not hold the run's inputs, and a node made from it would inherit nothing. It does hold the class the column was
committed under, which nothing else does.

**A cell is not derived from its own run's records.** The cell and the record are both what the run wrote. The store
takes the edge between them out of a judged cell's node, for a quoted cell and an unquoted one alike, and takes out no
other: whatever else produced the token stays upstream of the cell. A figure derived from the run as a whole, which names
the token as an input, inherits from the records exactly as before.

**A cell keeps the class it was committed under.** A stored fact keeps its class when a later release declares its column
under another. A cell is judged under both: the class in its column's record, and the class declared now, so the stricter
wins. **Lowering a column's declared class does not release history committed under the older one.** Where the older class
is a policy the declaration no longer names, the record also stays upstream of the cell, so a propagating policy withholds
it even at a surface that policy permits. To release a period, deliver it again. A cell asked for by its id is also held to
the class it was quoted under.

**A column whose record is missing**, because the refresh that follows a commit failed, leaves nothing that says the class
its cells were committed under, so they are withheld as `unknown-derivation` until the period is delivered again.

**A cell committed at an older schema version holds both versions**, the one in its column's record and the one declared
now, so a routine limited to either (`DeclassificationRoutine.Versions`) clears nothing at it. The default writer's fact
keeps the version it was computed at, and is not cleared at the later one either. A stored figure derived from a quoted cell
is not covered: the walk from it reads the quote as it is stored, at the version declared when it was quoted.

**A fact the default writer stored before its table was delegated is no cell.** It carries the same form of run token and
has no column record. It is judged as it is stored. The default writer's own record of the run (`_fact-tables/runs/`) says
which writer ran it, so keep those records when a table is delegated: without one the fact is withheld as
`unknown-derivation`.

**A run that names a fact nobody holds a node for** (`fact:<id>` among its declared inputs) leaves its cells' derivation
unknown, and they are withheld. Every stored fact has a node, one derived from nothing included. An unquoted cell and a
past quote have none, and an id does not say which table to look in, so quote a cell while it is current before a run
names it.

**Each figure is judged for itself.** A cell's node and classes are used for that cell alone, so its verdict, and that of
a figure derived from it, are the same whichever others are judged in the same call.

## What the row entry carries

The gate asks the store by id, and an id does not say which table, subject or period to look in. A held row therefore
says how its derivation is found:

```fsharp
type HeldFactRow = {
    FactId: string
    Metric: string
    Disclosure: Disclosure
    Derivation: FigureDerivation // new
}

type FigureDerivation =
    | Fact of Fact                // the fact, evidence included
    | Place of FigurePlace        // where the store finds it: a subject or one above it, and a period or a window
    | Node of DisclosureTaintNode // what it was derived from, for a record a fact store does not keep
    | Unknown                     // the caller cannot say
```

The gate hands the figures to a store that offers `IDisclosureTaintFigureSource`, whose answer (`FigureTaint`) is the
index and, beside it, each cell it finds, with its node and classes. A store that does not offer it is read as before. A
decorator of your own over a delegated store must offer it and hand it on: behind one that hides it, a quoted cell is
judged by the class its row carries, and the class it was committed under is not looked up.

**A figure with no node is refused.** Where the gate walks taint and a figure it would otherwise show has no node (the
store holds none, and the row carries neither the fact nor the node), it is withheld under `unknown-derivation`. It was
shown before. A stored fact of a metric no table is delegated for always has one. These have one unless something named
above is missing: a cell of a delegated table, quoted or not (its column's record, or a fact its run names); a fact the
default writer stored before its table was delegated (that writer's record of the run); and a record no fact store keeps,
whose node is the one its row carries (a fact it names as `fact:<id>`).

## What a consumer changes

Code that builds the record adds the field. Prefer the constructors, which take what the read returned:

| The figure came from | Build the row with |
|---|---|
| `IFactStore.Get`, `Query` | `HeldFactRow.ofFact fact` (unchanged) |
| `IFactSeriesRowRead`, `IFactSliceRowRead` | `HeldFactRow.ofSurfaceRow metric row` |
| `IFactBucketRowRead` | `HeldFactRow.ofContributor metric bucket contributor` |
| a record of the host's own | a literal, with `Derivation = FigureDerivation.Node node` |

`Derivation = FigureDerivation.Unknown` compiles everywhere and is judged by what the store holds under the id: right for
a stored fact, and a refusal for an unquoted delegated cell under a policy that walks taint. A quoted one is then judged by
the class the row carries, and the class it was committed under is not looked up.

## What a reader sees change, under a policy that walks taint

- An unquoted cell, or a past figure, whose run's inputs are restricted is withheld where it was shown.
- A quoted cell withheld only for its own column's policy, or for another column's of the same table, is shown where that
  policy permits, as the default writer's stored fact is.
- A contributing party has an access row for each cell of its own shown, quoted or not.
- A cell committed under a stricter class than its column has now is withheld, quoted or not.
- A published model output (`IModelledFactStore`) inherits from three things, none of which the walk reached before: a
  fact its evidence names, by its bare id or as `fact:<id>`; the fact that produced a version its evidence names; and the
  fact that produced its `DatasetVintageHash`. One whose evidence is empty and whose vintage no fact produced inherits
  nothing, as a stored fact with that evidence does.
- In that evidence `fact:<id>` always names a fact, and the output is withheld where nobody holds it. A bare id of 64 hex
  digits may be a digest of something else (a value hash is one, and `Publish` accepts any), so it names a fact only where
  the store holds it; one the store does not hold inherits nothing and withholds nothing. An unquoted cell is such an id:
  name it as `fact:<id>`, or quote it first.

## What does not change

- **A stored figure derived from a cell that has no node inherits nothing from that cell.** The cell is one nothing has
  quoted, or a quote of a past run. Quote a current cell before deriving a figure from it.
- **Under a configuration that cannot taint, a cell is judged by the class its column has now.** Nothing about its history
  is read there, so a class lowered since a commit does release that commit's cells. A cell quoted before the class was
  lowered and asked for by its id keeps the class it was stored with.
- **A row a later commit replaced is judged only where it was quoted while it was current**, where the gate walks taint: by
  that stored fact, under its class. The rest are withheld, since the current table no longer holds them. A quote of a past
  run, asked for by id, is judged.

## What it costs

Nothing is stored, and nothing is read where the configuration cannot taint. Where it can, a check of cells reads their
rows from the table again (the period blocks the read met, usually still cached), asks the store beneath for the ancestry
of the cells and of their runs' inputs, and reads each run's record of a judged column that carries no policy, to tell
`Surfaceable` from `Internal`. A row with a stored fact that its table does not hold costs one read of that fact, and a
stored fact with no column record one read of the default writer's record of its run. That ancestry holds the records of
each run the cells came from, one per delegated column, so over PostgreSQL a check of cells from several thousand runs
passes 10,000 rows and is answered from the whole index, as it is for stored facts.
