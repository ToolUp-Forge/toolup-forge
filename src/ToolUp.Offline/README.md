# ToolUp.Offline

Offline-first / Progressive Web App support for ToolUp Platform applications.

A field worker loses signal. They keep working. Their edits are saved on the device, and the moment
connectivity returns they are sent to the server — with the time the user actually made them, not
the time the network came back. Where someone else changed the same record in the meantime, the user
is shown both versions and picks.

Three packages, composed independently:

| Package | Tier | What it carries |
|---|---|---|
| `ToolUp.Offline.Core` | shared | `QueuedMutation` / `SyncOutcome` / `RetryPolicy` / `SyncStatus`, and the `IOfflineSyncApi` wire contract. Fable-safe. |
| `ToolUp.Offline.Server` | server | The replay handler — routes queued mutations through `IEntityStore.Save` with last-writer-wins conflict detection, plus audit provenance through the entity store's audit log. |
| `ToolUp.Offline.Client` | browser | Service-worker + PWA-manifest boot, the IndexedDB queue, the drain-on-reconnect coordinator, and the conflict-resolver / status-badge components. |

## Off by default

`ClientConfig.Shell.Offline` defaults to `NoOffline`. Under that value nothing happens: no service worker
is registered, no IndexedDB database is opened, no manifest is linked, no install prompt appears, no
badge is mounted. A deployment that upgrades and does not opt in is byte-for-byte unchanged
(GP 11 + GP 13).

## What is cached, what is queued

| Request | Behaviour offline |
|---|---|
| App shell (HTML, JS, CSS, images) | Served from cache. The app boots with no network at all. |
| `GET /api/*` | Network first; the last successful response is served when the network fails. Stale data, clearly better than an error page. |
| `POST` / `PUT` / `DELETE` `/api/*` | The request fails and the page **queues the mutation** in IndexedDB. The user is told it is saved on the device. |
| `/api/IOfflineSyncApi/*` | Never cached, never queued — these are the endpoints that run when the network returns. |

Queued mutations live **only on the client** until they are applied or discarded. The server holds
no per-client pending state.

### Mergeable payloads — queued, but never conflicted

One payload class does not want the conflict machinery at all: a **CRDT update**. Updates commute,
so a backlog replayed in any order converges, and there is no base version for one to be stale
against. Riding one through `IOfflineSyncApi` would at best waste a round trip and at worst park a
perfectly mergeable edit in conflict UI the user cannot meaningfully answer.

So the queue carries a reserved `EntityType` namespace, `toolup.mergeable/<channel>`
(`MergeablePayload.entityTypeFor`). On a drain pass the coordinator recognises the marker and hands
the payload to whatever the deployment registered under that channel name, instead of replaying it
through the sync API:

```fsharp skip=fragment
SyncCoordinator.startRouted
    [ { Channel = "crdt"; CatchUp = session.Resync; Replay = publishDirect } ]
    queue
    api
    config
```

Three properties follow, and they are the whole point:

- **Catch-up runs first.** Each registered channel's `CatchUp` runs at the head of the pass, before
  that channel's backlog and before the ordinary entity drain — so a held update lands on a document
  that already holds everything the other participants did while this tab was dark.
- **The channels are independent of the entity queue.** A channel whose transport is down parks its
  own backlog and nothing else; a server that refuses `IOfflineSyncApi` says nothing about them.
- **A marked payload with no registered channel stays `Pending`** — it is never quietly replayed as a
  last-writer-wins entity write, which is the corruption the marker exists to prevent. Register the
  channel and the backlog drains.

Nothing in this companion knows what a CRDT is, and nothing in the co-editing substrate knows there
is a queue: the marker is a string, the handler is two functions over `byte[]`, and the deployment
is the adapter. See [`docs/platform/co-editing.md`](../../docs/platform/co-editing.md) for the other
half of the wiring and `samples/MinimalClient/CrdtOfflineCoEditSample.fs` for the worked example.

## Conflict resolution UX

v1 is **last-writer-wins with an explicit user choice.** There is no automatic merge — CRDT-based
merge is a deliberate follow-up, not a gap this release papers over.

When a queued mutation replays, the server compares the version the offline edit was based on
against the version it now holds:

- **They match** — the edit applies. The user sees nothing; it simply saved.
- **They differ** — someone else changed the record. The mutation is parked, and
  `OfflineConflictResolver` shows both documents side by side with three choices:
  - **Keep mine** — the offline edit is rebased onto the server's current version and replayed.
  - **Keep theirs** — the offline edit is discarded.
  - **Decide later** — the conflict stays parked and the status badge keeps reporting it.

The resolver renders both documents as text by default, because the SDK has no schema knowledge of
your entity. Pass `RenderDocument` to render your own record shape instead.

`OfflineStatusBadge` is a fixed-position pill reporting `Offline` / `Syncing` / `N conflicts`. It
renders **nothing** when everything is online and settled — a permanent "Online" indicator teaches
users to ignore the element that matters when it changes.

## Quick start

**1. Copy the reference service worker.** `examples/offline-sw.js` ships in the client package under
`contentFiles/`. Put it at the root of your public assets so it is served from `/offline-sw.js` and
can claim the whole origin. It is a template — read it and adjust `PRECACHE_URLS` for your shell.

**2. Turn offline on in your client config.**

```fsharp skip=fragment
{ ClientConfig.create handlers with
    Shell.Offline =
        EnabledOffline {
            OfflineConfig.defaults with
                CacheVersion = "2026-08-31"  // bump per release to evict old caches
                Manifest =
                    Some {
                        PwaManifest.defaults with
                            Name = "Site Inspections"
                            ShortName = "Inspect"
                            ThemeColor = "#1e40af"
                    }
        } }
```

**3. Boot it, and start the coordinator.**

```fsharp skip=fragment
open ToolUp.Offline.Client

let queue = OfflineQueue.create "inspections-offline"
let api = SyncCoordinator.defaultProxy ()

async {
    let! _ = ServiceWorkerRegistration.boot config.Offline

    match config.Offline with
    | EnabledOffline offlineConfig ->
        SyncCoordinator.start queue api offlineConfig |> ignore
    | NoOffline -> ()
}
|> Async.StartImmediate
```

**4. Register a replay adapter per entity type, server-side.** The wire carries bytes; only the
module that owns the record knows its shape, so it supplies the typed adapter:

```fsharp skip=fragment
open ToolUp.Offline.OfflineSyncHandler

// Who may replay a write to an inspection: here the platform's Owner/Admin write gate.
let mayWriteInspections: OfflineReplayAuthorizer =
    fun request -> WriteGate.requireDescribed teams "inspections" "edit inspections offline" request.Access

let options =
    OfflineSyncOptions.defaults
    |> OfflineSyncOptions.withReplays [ OfflineEntityReplay.ofJson<Inspection> "Inspection" mayWriteInspections ]

// Compose once (a registration without an authorizer is refused here), then mount
// alongside your other APIs:
let offline = offlineSyncApi entityStore options
makeApi offline
```

An entity type with no registered adapter is **rejected**, never guessed at. Every adapter carries an
authorizer, asked once per replayed save or delete with the caller's `AccessContext`; a refused
mutation is **rejected** and the rest of its batch goes on.

## Audit

The entity store records the audit row, not the handler: compose the store with an `IAuditLog`
(`BlobEntityStore`'s `auditLog` argument, or the SQL companion's) and every applied replay records **one**
`EntityCreated` / `EntityUpdated` / `EntityDeleted` row carrying the **applying user's id** and, in its
`Replay` provenance, the mutation's **original enqueue time** beside the **application time** and the
queue's mutation id. An inspection edited at 09:14 in a tunnel and synced at 11:02 is audited as one row:
made at 09:14 by the person who made it, landed at 11:02. There is no second row to suppress. A store
composed without an audit log records nothing, as for a live write.

[`TECHNICAL_GUIDE.md`](TECHNICAL_GUIDE.md) §4 has the worked example and
why the row's own `OccurredAt` is the application time rather than the origination time.

## Requirements and limits

- **Secure origin.** Service workers require HTTPS (or `localhost`). On an insecure origin
  `ServiceWorkerRegistration.boot` returns `WorkerUnsupported` and offline caching does not engage;
  the queue still works.
- **IndexedDB.** Unavailable in some private-browsing modes and locked-down webviews. The queue then
  falls back to an in-memory implementation and **warns to the console** — offline edits made in
  that session are lost if the tab closes before reconnecting.
- **Sign-out must clear both.** Call `IOfflineQueue.Clear` and
  `ServiceWorkerRegistration.unregister` — a queue left populated replays one user's writes under
  the next user's credentials, and a worker left registered serves the previous user's cached
  responses.

## Out of scope (deliberately)

- Real-time multi-device sync. Edits sync when **that** client reconnects; no peer-to-peer, no live
  cursors.
- CRDTs. v1 is last-writer-wins with the explicit conflict UI described above.
- The `BackgroundSync` API. v1 polls, plus `online` and `visibilitychange` triggers.
- A mobile-native client. PWA is as close to mobile as the SDK goes.

## Licence

Apache-2.0. See [LICENSE](../../LICENSE).
