# Migration — Phase 1779: a delegated table's cells have taint nodes

**Status:** breaking. `HeldFactRow` gains a field. One interface and three types are added to `ToolUp.Facts.Core`. No
stored record changes.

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
does not hold the run's inputs, and a node made from it would inherit nothing.

**A cell is not derived from its own run's records.** The cell and the record are both what the run wrote. The store
takes the edge between them out of a judged cell's node, for a quoted cell and an unquoted one alike, and takes out no
other: whatever else produced the token stays upstream of the cell. A figure derived from the run as a whole, which names
the token as an input, inherits from the records exactly as before.

**A column whose record is missing** changes nothing about its cells: the record held nothing their nodes need. The run's
declared inputs are kept by the table, and a read of them that fails fails the check.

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

The gate hands the figures to a store that offers `IDisclosureTaintFigureSource`, whose answer holds a node for each cell
it finds. A store that does not offer it is read as before.

**A figure with no node is refused.** Where the gate walks taint and a figure it would otherwise show has no node (the
store holds none, and the row carries neither the fact nor the node), it is withheld under `unknown-derivation`. It was
shown before. A row built from a fact, or read from a store that holds the fact, always has one.

## What a consumer changes

Code that builds the record adds the field. Prefer the constructors, which take what the read returned:

| The figure came from | Build the row with |
|---|---|
| `IFactStore.Get`, `Query` | `HeldFactRow.ofFact fact` (unchanged) |
| `IFactSeriesRowRead`, `IFactSliceRowRead` | `HeldFactRow.ofSurfaceRow metric row` |
| `IFactBucketRowRead` | `HeldFactRow.ofContributor metric bucket contributor` |
| a record of the host's own | a literal, with `Derivation = FigureDerivation.Node node` |

`Derivation = FigureDerivation.Unknown` compiles everywhere and is judged by what the store holds under the id: right for
a stored fact, and a refusal for a delegated cell under a policy that walks taint.

## What a reader sees change, under a policy that walks taint

- An unquoted cell, or a past figure, whose run's inputs are restricted is withheld where it was shown.
- A quoted cell withheld only for its own column's policy, or for another column's of the same table, is shown where that
  policy permits, as the default writer's stored fact is.
- A contributing party has an access row for each cell of its own shown, quoted or not.
- A published model output (`IModelledFactStore`) inherits the restrictions of the inputs its evidence names, which the
  walk did not reach before.

## What it costs

Nothing is stored, and nothing is read where the configuration cannot taint. Where it can, a check of cells reads their
rows from the table again (the period blocks the read met, usually still cached) and asks the store beneath for the
ancestry of the cells and of their runs' inputs. That ancestry holds the records of each run the cells came from, one per
delegated column, so over PostgreSQL a check of cells from several thousand runs passes 10,000 rows and is answered from
the whole index, as it is for stored facts.
