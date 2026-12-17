# Migration — Phase 1741: a collection names the publication readers who may see it cited

> **Valid as of SDK 0.53.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive in the profile, narrowing at the runtime. The composition profile moves to `server-app-host` 8.18.
One optional member, one compose step and one start-up check are added. A composition valid at 8.17 encodes byte for
byte as before and keeps its verdict. One runtime behaviour narrows: a passage of an `Authenticated` knowledge
collection is now withheld from a reader admitted only by a publication, where it was shown. Ships in the release after
0.53.0.

**Affected:** a deployment that publishes narratives citing a knowledge collection on `Publication` pages; an evaluator
that reduces a composition to a forge host; a tool that reads `spec/` pinned at 8.17.

## What changes

- **The runtime narrows.** A reader the host admits only as a publication's reader (`Admission = PublicationReader`)
  sees a cited passage of a `Public` collection, and of an `Authenticated` one only where the collection names that
  reader for the page's publishing scope. Every other passage is withheld and named, never its text. Before, the
  `knowledge` citation kind judged every reader as a member, so such a reader was shown every `Authenticated`
  collection's passages on a publication page. A user of the application who reads the page is judged by the
  collection's audience, as before.
- **`AICompose.withCitedTo collectionId readers`** (`ToolUp.KnowledgeBase.Server`) sets the publication readers a
  declared collection's passages may be cited to, one `PublicationReaderGrant` (`{ PublishingScope; Role }`) each. A
  later call for the same collection replaces its readers, and an empty list names none. A reader holds a role as the
  page's gate reads one: asserted by the identity provider, or granted for that scope. Roles are compared exactly as
  written.
- **The start is refused** (`KnowledgeCollectionRefusedException`) when a named collection is not declared, is not
  `Authenticated`, holds the users' uploads, or names a reader twice or by something that is not a name.
- **Naming a reader admits it to nothing else.** It keeps its `403` on every `/api` route. Retrieval, listing, opening,
  preview, download and search of the collection still refuse it. A cited passage is the page's text and carries no
  link into the collection.
- **The profile** gains `knowledgeCollection.citedTo` (§P3.21), an array of `{ "publishingScope": NAME, "reader": NAME }`,
  only beside `audience` `authenticated` and only on a collection with no `uploads` source (§P4.94). §P4.99 admits such
  a collection on a narrative serving `publication` pages only when it names every reader of every page, for that
  page's scope. A `public` page, an email digest and a surface that leaves the deployment stay refused. §P2.7 now says
  that a publication's reader need not be an app user, and may be one.

## Why the scope is named

One role can read two scopes' publications. A reader holds a role from its identity provider for every scope, or by a
grant for one scope. A collection naming the bare role for one scope's page would be cited on the other scope's page
too, to readers its owner never named. So each entry names the scope beside the role.

## What a deployment does

If a publication page cites an `Authenticated` collection and its readers should keep seeing those passages, name them:

```fsharp
ServerApp.empty
|> AICompose.withCollections collections
|> AICompose.withCitedTo "policies" [ { PublishingScope = boardScopeId; Role = "board-readers" } ]
```

Otherwise there is nothing to do. The passage is withheld and named on the page.

## What an evaluator does

Reduce each collection's `citedTo` to `AICompose.withCitedTo`, binding each object's `publishingScope` name to the
scope identifier the deployment gives it.

## What a tool does

Raise the pin from 8.17 to 8.18. The registry gains one member and one shape. The manifest gains one accepting vector
and ten refusing ones. No class is added.
