# Migration — Phase 1265: an ingestion run names the version it wrote

> **Valid as of SDK 0.45.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for source, additive on the wire. `IngestionRun` gains a field, so every full record literal
and every exhaustive pattern over it stops compiling until it names the field. Persisted run blobs and clients that
predate the field keep working.

## What changed

```fsharp
type IngestionRun =
    { ...
      ResultObjectId: string option
      /// The version of `ResultObjectId` this run wrote, as `IDataObjectStore.Save` returned it.
      ResultVersion: int option
      Error: IngestionError option
      JobId: Guid option }
```

`DataIngestor` records `Some dataObject.Version` from the `Save` that wrote the payload. `ResultVersion` is `None`
exactly when `ResultObjectId` is (a failed run), and on a run recorded before the field existed: the JSON codec reads
a missing member as `None`.

## Why

A reader that wanted the object a run wrote could only ask for the latest version, or infer one from the run's time
window. When a second ingestion of the same table wrote between the run and the read, the window held two versions
and the reader had to refuse. The run now names its own version, so the read is exact:

```fsharp
// Before: the latest version, or a guess from run.StartedAt .. run.CompletedAt.
// After:
match run.ResultObjectId, run.ResultVersion with
| Some objectId, Some version -> store.GetVersion(scopeId, objectId, version)
| _ -> // a failed run, or one recorded before this release: fall back as before
```

## What to change

- A full `IngestionRun` literal gains `ResultVersion = None` (or the version it records).
- A record pattern that names every field gains `ResultVersion = _`.
- A consumer that inferred the version from the time window prefers `ResultVersion` when it is `Some`, and keeps the
  window as the fallback for runs recorded earlier.

## Wire and surface

The generated MsgPack decoder reads the field positionally, so it sits between `ResultObjectId` and `Error`, and a
client older than this release cannot decode a run from a newer server: raise both sides together. The JSON encoder
and decoder name it, so a JSON reader that ignores unknown members is unaffected. The public-surface baseline for
`ToolUp.Platform.Core` is regenerated; the surface guard classes a record gaining a field as breaking.
