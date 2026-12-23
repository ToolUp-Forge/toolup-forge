# 1529 — A grounded narrative cites an uploaded document: an uploads collection becomes citable

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

## Decision

**A citation into an uploads collection carries its own pin: the content hash of the bytes it read.** A passage of a
files collection is cited as before, `knowledge:<collection id>/<document id>@<version>#<locator>`, because the
composition pins those bytes. A passage of an uploaded document is cited as
`knowledge:<collection id>/<document id>@<version>~<content hash>#<locator>`, where the content hash is the 64
lower-case hexadecimal digits of the SHA-256 of the raw uploaded bytes, exactly as the upload recorded it
(`KnowledgeDocument.ContentHash`). Each source has one spelling: a hash in a reference to a files collection, or none in
a reference to an uploads collection, does not resolve.

**What a citation into an upload resolves to.**

| The collection holds | The citation is |
|---|---|
| a live uploaded document of that id, at that version, with that recorded hash | **current** (while its passage is one the version holds), stated as the document's file name |
| a live uploaded document of that id under other bytes (a versioned re-upload: same id, later version, new hash) | **superseded**, naming the version that replaced it with its hash |
| no live uploaded document of that id (it was removed, or never there) | **unresolved** |
| anything, for a reader its audience does not admit | **withheld**, naming the collection |

A removed document resolves **unresolved**, not superseded: the knowledge base keeps no record of a removed document,
so "superseded" could not be told from a reference to a document that never existed. The gate refuses an unresolved
citation exactly as it refuses a superseded one, so a citation of replaced or removed bytes is never silently current.
Under the knowledge base's default upload policy (no versioning) a file uploaded again under its name is a new
document with a new id: a citation of the earlier document stays current while that document is kept, and becomes
unresolved when it is removed.

**Membership is by scope, as retrieval already decides it; no collection tag is added.** A composition declares at most
one uploads collection, and the upload path writes each caller's documents to their own scope's container. A document
is a member of the uploads collection for a narrative when it is in the knowledge container of the scope the narrative
runs in, is live, is an uploaded file (not a note and not a stored narrative), and carries the content hash its upload
recorded. An upload made with document dedup switched off records no hash, so it pins nothing and is not cited. This is
the membership the retrieval admission already applies (a team or user match is admitted through the uploads
collection), so nothing a caller may retrieve moves. The knowledge tool reads the container of the scope the run carries;
the reference kind, which is given the run's scope id alone, reads the team container and the user container that id
names (`VectorScope.container`), the two renderings of the one shard the id keys, and a document there matches only by
its id and its recorded hash.

**An uploads collection is citable by default: the narrative's `knowledgeReads` is the declared member.** A narrative
cites an uploaded passage only when its own `knowledgeReads` names the uploads collection, which is already an
explicit, per-narrative declaration. A second switch on the collection would say the same thing twice, and every check
that guards the read already applies to it unchanged. The composition profile moves to `server-app-host` 8.3: §P4.98
admits a read of any declared collection, files or uploads, and §P3.4 states the pinned reference. No member, token or
refusal class is added; a composition valid at 8.2 is valid at 8.3 with the same verdict, and one refused at 8.2 only
because a narrative read an uploads collection is admitted.

**What the earlier ruling protected, and how this keeps it.** Phase 1379 cited only a collection's declared files, for
two reasons: a citation is sealed into the grounding certificate and must name bytes a reader can find again, and the
reference kind is given a scope id from which a knowledge container could not then be derived reliably. It also never
widened a collection's audience.

- *Sealed bytes.* The pin moves from the composition into the citation. The recorded hash names the exact bytes the
  passage was read from, and the resolver admits only a document whose recorded hash equals it, so a sealed citation
  still names bytes a reader can verify. What changes is who keeps them: the user's knowledge base, not the
  composition, so they can be removed. That is the system effect this phase accepts, and a removed document never
  resolves current.
- *The container.* The kind derives the scope's containers through the platform's own projections of the scope id,
  confined to the one shard that id keys, and reads nothing else; the tool reads the scope the run carries.
- *The audience.* No admission is added. The start check (`KnowledgeReads.admitsSurface`, §P4.99) judges an uploads
  collection exactly as a files collection, and the resolver and the tool judge the reader with
  `KnowledgeCollection.admits`, as before. A narrative reads only the uploads of the scope it runs in and is published
  to.
- *Numbers.* A passage still grounds no figure: a number whose only citation is a `knowledge:` reference is refused
  (`KnowledgeGroundsNoFigure`), whichever source it names.

## What changes

Nothing breaks. Forge's composition profile moves to `server-app-host` 8.3, and `ToolUp.KnowledgeBase.Server` gains:

- `PinnedKnowledgeReference` (`render`, `cite`, `tryParse`, `version`): the reference to a passage of an uploaded
  document, with the content hash it pins.
- `KnowledgeCitation.uploaded`, `resolveUpload` and `uploadsIn`; `KnowledgeCollection.hasFiles` and `hasUploads`.

Two behaviours widen. `KnowledgeCitation.citable` now returns any declared collection, an uploads one included, and
`KnowledgeReads.problems` no longer refuses a read of an uploads collection, so `AICompose.withKnowledgeReads` over one
starts where it was refused before. A files collection reads, cites and resolves exactly as before.

## Adopting

1. **Name the uploads collection in the narrative's reads.** The composition declares at most one uploads collection
   (`KnowledgeCollectionSource.Uploads`):

   ```fsharp skip=fragment
   ServerApp.empty
   |> ToolUp.KnowledgeBase.Server.AICompose.withCollections [ policies; teamDocuments ]
   |> GroundedNarratives.compose options [ dailyReport ]
   |> ToolUp.KnowledgeBase.Server.AICompose.withKnowledgeReads dailyReport.Key [ "policies"; "team-documents" ]
   ```

2. **Check the collection's audience against the narrative's surface**, as for a files collection: an `Authenticated`
   uploads collection admits a narrative published inside the deployment, and refuses the start of one exported,
   sent by webhook, answered across a federation or emailed.

3. **Keep document dedup on** (the default). An upload pins its bytes only when its content hash is recorded; a
   deployment that composed `withDocumentDedup false` records none, and its uploads are not offered to a narrative.

4. **A composition at profile 8.2** encodes byte for byte as before. An evaluator that mirrors the profile's rules adds
   §P4.98's widening (an `uploads` collection is a declared collection a narrative may read) and the pinned reference
   form of §P3.4.

Further reading: [`docs/platform/grounded-narratives.md`](../platform/grounded-narratives.md#uploaded-documents-cited-for-context).
