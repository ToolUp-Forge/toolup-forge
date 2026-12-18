# Presence starts only where the server provides it

> **Valid as of SDK 0.54.0.** This page records the release it shipped in; it is not rewritten as the API moves.

## What changes

An app that sets `ClientConfig.Shell.Presence = FeatureMode.Enabled` against a server that does not
serve the presence API sends no presence request, and says once, in the console, that
`ServerConfig.Presence` is off.

- **The server says whether it serves presence.** `PlatformInfo` gains `PresenceServed: bool option`.
  `Some true` where `ServerConfig.Presence` mounts `IPresenceApi` (`BuildRouteHandlers.presenceMounted`,
  the predicate the route is mounted on) or a handler the deployment appended with what it serves
  (`DescribedHandler`) serves it; `Some false` where nothing the composition mounts serves it; `None`
  ("not known") where a handler the server cannot read is mounted, a module serves it, or the routes
  were composed without `ServerApp`. The answer is the composition's, the same for every caller.
- **The shell's presence mount waits for the answer.** Until platform info is read, nothing is sent.
  On "not served" the heartbeat, the roster re-read and the departure are never sent, the hooks read an
  empty roster and no locks (what they read with no provider), and one warning is logged per page,
  naming both settings. On "served" and on "not known" the mount runs as before. Where platform info
  cannot be read, it also runs as before; an answer already read stands.
- **The departure is sent only after a heartbeat.** A mount that never announced does not leave.
- **The views beneath are not rebuilt.** The provider is mounted in every case, so a module keeps its
  state when the answer arrives.
- **A deployment that serves presence itself** with `ServerConfig.Presence` off is still sent its
  heartbeat: a described handler makes the answer "served", a raw one "not known".
- **One raw handler anywhere makes the answer "not known".** A module's `ServerModule.withHandlers`
  routes, or any handler appended without a description, could serve the presence API, so a
  composition with one is sent the heartbeat as before, and a failed request is what it shows. Describe
  those handlers (`ServerModule.withGuardedApi`, `DescribedHandler`) for a definite answer.
- **A route added by middleware is not seen.** A deployment that serves `IPresenceApi` only from
  `ServerApp.withPreMiddleware` or `withPostMiddleware`, with `ServerConfig.Presence` off and no raw
  handler, is answered "not served", and its shell stops sending the heartbeat. Serve the API through a
  described handler instead, as under "Presence wiring of your own" below.

## What breaks, and the edit

Each is a record gaining a field or a function gaining a parameter. A record built with `{ … with … }`
from an existing value compiles unchanged.

| Was | Now |
|---|---|
| `{ RequiresAuth = …; FileManagementMounted = …; NotificationsMounted = … } : PlatformInfo` | add `PresenceServed = …` (`None` keeps the client's behaviour as it was) |
| `PlatformApiHandler.platformInfoApiHandler config fileApiMounted notificationsMounted` | `… notificationsMounted presenceMounted` (`BuildRouteHandlers.presenceMounted config`) |

## Presence wiring of your own

A deployment that mounts `IPresenceApi` itself, with the server setting off, describes the handler so the
answer is "served":

```fsharp skip=fragment
app
|> ServerApp.addContribution (
    Contribution.describedRoutes owner [ DescribedHandler.makeApi myPresenceApi ] // named as IPresenceApi
)
```

Appended raw, the answer is "not known" and the shell sends as it did before this change.
