# Phase 1308 — offline replay writes only the entity it names

**Ships in:** ToolUp.Offline.Server and ToolUp.Platform.Server, the next release. Additive on the public surface:
`ToolUp.Platform.Jobs.BlobCrdtLimits.MaxPayloadBytes` is new, and no member is removed, renamed or retyped. The
behaviour below is a refusal where there used to be a write.

**Affected:** a deployment that mounts `offlineSyncApi`, and a consumer module that writes to the durable co-editing
store (`ServerConfig.CrdtDocuments = PersistentCrdtDocuments _`).

## What changes

**A replayed save writes only the entity its mutation names.** The handler hands each replay adapter a store that
admits a write to the mutation's own `(EntityType, EntityId)` and nothing else. A payload whose `Id` or `Type`
differs from the mutation's is answered `Rejected`, naming both, and nothing is written; the rest of the batch
applies as before. This holds for every adapter, `OfflineEntityReplay.ofJson` and a hand-written one alike, and
for a write through `Save` as well as `SaveIfVersion`. Before, a mutation queued for `Inspection/e1` could carry a
payload for `Inspection/e2` and write it.

**The durable co-editing store refuses three things it used to accept**, each with `ArgumentException` before
anything is read or written:

- a `CrdtDocRef` whose `DocId` or `Scope` is empty, `.` or `..`. Percent-encoding leaves `.` as it is, so those
  ids reached the blob name as path steps. An id that only contains a dot (`doc.v1`, `..doc`) or a `/` is an
  ordinary document, and its stored blobs resolve as before;
- an `Append` payload over `BlobCrdtLimits.MaxPayloadBytes` (4 MiB);
- a `Compact` merged base over the same cap.

Its per-document gates now leave memory when the last operation on the document finishes, so a long-running
process no longer keeps one gate for every document it has ever touched.

## What to change

Nothing, for a client that queues a mutation whose payload is the entity it names, and for a module whose
co-editing payloads and document ids are already inside the rules above. A module that can produce a payload
over 4 MiB splits it, or compacts more often so a merged base stays under the cap; it can read the cap as
`BlobCrdtLimits.MaxPayloadBytes`. A client that sees a new `Rejected` naming two entities was queueing a payload
under the wrong id: queue it under the payload's own id.

## Not in this release

Registering an offline replay adapter does not yet require an authorizer for its entity type; every caller who
resolves to a scope may still replay a write to any registered type in it. That change alters
`OfflineEntityReplay.ofJson`'s signature and is planned for a later release, with its own note.
