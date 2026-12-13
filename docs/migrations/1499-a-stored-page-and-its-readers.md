# Phase 1499 — who reads a stored page

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** Nothing a consumer compiles against or a deployment serves. This page records, with tests that go
red if any of it moves (`PageDocumentStoreTests`, the "who reads a stored page" list), who is served a stored page
today, so that a deployment whose readers are a named reader group knows what it can and cannot do yet.

**Who reads a stored page today.** `PageDocumentStoreCompose.withPageDocumentStore` mounts the page route
(`GET /api/_pages/<module>/<page>`) and `PresentationCompose.withPageRequests` mounts the page-request route
(`POST /api/_facts/page-requests`). Neither declares a surface requirement, so a composed host runs both under the
strict fallback, `SurfaceRequirement.userOrTeam`: users and team members. Behind the gate the page store folds the
page for the caller's own scope, so a caller whose request resolved no scope is refused `403 scope-refused`.

**What a publication reader receives.** A principal admitted as a publication reader only (`Subject.PublicationReader`)
is refused both routes, `403 publication_reader_not_admitted`. A requirement does not change that: the surface gate
(`SurfaceEnforcement.evaluateAdmitted`) refuses a publication reader on every `/api` route, whatever the route
declares, including a requirement whose admit set names `PublicationReaderKind`. A reader also holds no storage scope
of its own, so the page store would refuse it even past the gate. A stored page cannot yet be served to a named reader
group; serving one needs the gate, the page store's read and the page-request route each to learn about the reader,
which is a design change of its own and not a requirement to declare.

**Declaring a requirement for a page's path, by hand.** A host composed in code can set the requirement one stored
page's route runs under through a module's exact override:

```fsharp
app
|> ServerApp.addModule (
    ServerModule.create "Pages"
    |> ServerModule.withRouteSurfaceRequirement "GET" (PageDocumentRoute.path page) SurfaceRequirement.authenticated
)
```

The override governs that page's path only; every other stored page keeps the fallback. The page-request route is one
path for every page's requests, so an override there governs all of them, and nothing names one page's.

**What breaks.** Nothing.
