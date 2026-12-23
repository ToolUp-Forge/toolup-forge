# Phase 1308 — offline replay writes only the entity it names

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Offline.Server and ToolUp.Platform.Server, the next release. **Breaking** on the public
surface of ToolUp.Offline.Server: `OfflineEntityReplay` gains a required `Authorize` field, `OfflineEntityReplay.ofJson`
takes the authorizer as a second argument, and `offlineSyncApi` validates its options once at composition and returns
the per-request handler (`offlineSyncApi store options ctx` still reads the same in F#). `OfflineReplayAuthorizer`,
`OfflineReplayRequest` and `OfflineSyncOptions.validate` are new, as is `ToolUp.Platform.Jobs.BlobCrdtLimits.MaxPayloadBytes`.
The rest of the behaviour below is a refusal where there used to be a write.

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

## Every replay adapter names who may write its entity type

`OfflineEntityReplay` carries an `Authorize: OfflineReplayAuthorizer`, a function from an `OfflineReplayRequest`
(the caller's `AccessContext`, the scope, the entity type and id, and the `MutationOp`) to
`Async<Result<unit, string>>`. The handler asks it before every replayed save or delete of that type; an `Error`
becomes a `Rejected` outcome carrying the reason, nothing is written, and the rest of the batch goes on. Before, every
caller who resolved to a scope could replay a write to any registered type in it.

`OfflineSyncOptions.validate` refuses, with `ArgumentException`, a registration set with an adapter that has no
authorizer, a blank entity type, or two adapters for one type (the second would have silently shadowed the first,
and with it whichever authorizer it carried). `offlineSyncApi` runs it once when the API is composed, so a
misregistration fails at startup rather than on the first replay.

**To change:** pass an authorizer to every `OfflineEntityReplay.ofJson<'T> "<Type>"` call, and set `Authorize` on
every hand-written adapter. The platform's Owner/Admin rule in this shape is `WriteGate.requireDescribed` over the
entity type's surface:

```fsharp skip=fragment
let mayWriteInspections: OfflineReplayAuthorizer =
    fun request -> WriteGate.requireDescribed teams "inspections" "edit inspections offline" request.Access

OfflineEntityReplay.ofJson<Inspection> "Inspection" mayWriteInspections
```

An adapter that should admit every authenticated caller says so explicitly, `fun _ -> async { return Ok () }`; there
is no default, because a type nobody has said may be written offline is not written.
