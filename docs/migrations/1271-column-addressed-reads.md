# Column-addressed reads: `IDatasetStore.ReadColumns`

> **Valid as of SDK 0.46.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Server (`ToolUp.Platform.Server.Infra`): `IDatasetStore.ReadColumns`, the column read
types, `DatasetColumnRead`, `IColumnarDatasetCodec`, and `VirtualDatasetReader.ReadColumns`.
ToolUp.DataSources.Parquet: `ParquetDatasetCodec` implements `IColumnarDatasetCodec`. Rides the next release.

**Status:** source-breaking for an implementer of `IDatasetStore` outside forge, by the surface guard's rule: an
interface gaining a member is a member every implementer must add. Additive for every caller.

**Affected:** a class or object expression that implements `IDatasetStore`. Code that only calls a store needs
nothing; `ReadPage` is unchanged.

## What changes

`ReadColumns(scopeId, datasetId, version, query)` reads the named columns of one vintage as typed arrays, one
`DatasetColumnData` per column (`Values`, a `DatasetColumnValues` case per dtype, and a `Present` mask, `true` where
the row is present), positionally aligned, with the row count, the first row's offset and the version's content
hash. A `DatasetColumnQuery` names columns by name or by role and takes an optional row window. Each column equals
the same column of `ReadPage` over the same rows.

`BlobDatasetStore` answers over the columns' own bytes when the data-object store serves content ranges and the
composed codec implements `IColumnarDatasetCodec` (the Parquet codec does: the footer and the named columns' chunks
are fetched, nothing else). Otherwise, or when ranged reads are refused at runtime (the encryption decorator), it
downloads the version once, decodes it and projects the columns, which is what a `ReadPage` costs.

Refusals: an unknown column, or a role no column carries, is `SchemaMismatch` naming it and the available set; a
read wider than `DatasetColumnRead.MaxCells` (ten million cells, rows times columns, sized from the version's
recorded row count) is `InvalidPage` naming the cap, before any content is read; an empty column list or a
malformed row window is `InvalidPage`.

## Consumer action

- An `IDatasetStore` implementer adds `ReadColumns`. With no faster route, answer it over the rows it already
  decodes, so it refuses and answers as the default store does:

  ```fsharp
  member _.ReadColumns(scopeId, datasetId, version, query) = async {
      match! this.GetVersion(scopeId, datasetId, version) with
      | Error e -> return Error e
      | Ok v ->
          match DatasetColumnRead.resolve v.Schema query with
          | Error e -> return Error e
          | Ok indices ->
              match DatasetColumnRead.window v.RowCount indices.Length query with
              | Error e -> return Error e
              | Ok(offset, count) ->
                  let! rows = (* the version's decoded rows *)
                  return Ok(DatasetColumnRead.project v.Schema indices offset count (Some v.ContentHash) rows)
  }
  ```

- A custom codec that can decode single columns from byte ranges implements `IColumnarDatasetCodec.DecodeColumns`;
  any `Error` it returns makes the store fall back to the whole decode.
