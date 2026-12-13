# A delivery-completed record names the version the run wrote

> **Valid as of SDK 0.45.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Server: `DeliveryCompleted.DeliveredRun` gains `ResultVersion`. Rides the next release.

**Status:** source-breaking, by the surface guard's rule: a record gaining a field changes its constructor.

**Affected:** a delivery-completed callback that wants the exact object version a table's run wrote, and any code
that builds a `DeliveredRun` by a full record literal (a test double, a hand-built `Delivery`).

## What changes

`DeliveredRun` carries `ResultVersion: int option`, the version of `ResultObjectId` that the run wrote, as the
store's `Save` returned it. A callback reads the run's own result by `(ResultObjectId, ResultVersion)` instead of
inferring the version from a time window. It is `None` exactly where `ResultObjectId` is `None`: a table that did
not commit, or a refusal before any run was recorded. It is also `None` for a run recorded before
`IngestionRun.ResultVersion` existed.

## Consumer action

- A callback that only reads existing fields needs nothing.
- A full `DeliveredRun` literal adds `ResultVersion = None` (or the version the run wrote).
