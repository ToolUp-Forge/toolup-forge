// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AI.Client.Tests.NotificationClientTests

// ─── Phase 117 — NotificationClient identity lifecycle ──────────────
//
// Exercises the Platform.Client `NotificationClient` reconnect/reset
// surface under Node (the module lives in Platform.Client, reached
// transitively — same Phase 110 precedent as `ClientHostBridgeTests`).
//
// The browser substrate is stubbed before any module under test runs:
// `globalThis.EventSource` is a recording fake (constructor URL +
// `close()` tracking + manually fireable `onerror`), and
// `globalThis.window.localStorage` is a Map-backed shim so
// `UserSession.getUserId` / `getAuthToken` behave normally.
//
// Cases are ORDER-DEPENDENT: `NotificationClient` is a per-tab
// singleton (module-level connection state by design), so each case
// continues from the previous one's state — the same way one browser
// tab would experience the sequence anonymous boot → sign-in →
// token refresh → server blip → sign-out.

open Fable.Core
open Fable.Core.JsInterop
open Fable.SimpleJson
open ToolUp.Platform
open ToolUp.AI.Client.Tests.NodeTest

// ─── Browser-substrate stubs (installed before first use) ───────────

[<Emit("""(() => {
    class FakeEventSource {
        constructor(url) {
            this.url = url;
            this.readyState = 0;
            this.closed = false;
            this.onerror = null;
            this.onopen = null;
            this._listeners = {};
            FakeEventSource.instances.push(this);
        }
        addEventListener(name, handler) {
            (this._listeners[name] = this._listeners[name] || []).push(handler);
        }
        close() {
            this.closed = true;
            this.readyState = 2;
        }
    }
    FakeEventSource.instances = [];
    globalThis.EventSource = FakeEventSource;
    const store = new Map();
    globalThis.window = globalThis.window || {};
    globalThis.window.localStorage = {
        getItem: (k) => (store.has(k) ? store.get(k) : null),
        setItem: (k, v) => { store.set(k, String(v)); },
        removeItem: (k) => { store.delete(k); },
    };
})()""")>]
let private installBrowserStubs () : unit = jsNative

[<Emit("globalThis.EventSource.instances.length")>]
let private instanceCount () : int = jsNative

[<Emit("globalThis.EventSource.instances[$0].url")>]
let private urlAt (i: int) : string = jsNative

[<Emit("globalThis.EventSource.instances[$0].closed")>]
let private closedAt (i: int) : bool = jsNative

[<Emit("globalThis.EventSource.instances[$0].readyState = 2")>]
let private markFatallyClosed (i: int) : unit = jsNative

[<Emit("globalThis.EventSource.instances[$0].onerror(null)")>]
let private fireError (i: int) : unit = jsNative

[<Emit("globalThis.window.localStorage.setItem($0, $1)")>]
let private setStorage (key: string) (value: string) : unit = jsNative

[<Emit("globalThis.window.localStorage.removeItem($0)")>]
let private removeStorage (key: string) : unit = jsNative

// Storage keys mirror the private constants in `UserSession.fs` — the
// localStorage wire shape is a stable contract (cookie name doc note
// there) so duplicating the strings here is the same manual-sync rule
// the notification kinds follow.
[<Literal>]
let private userIdKey = "toolup-user-id"

[<Literal>]
let private tokenKey = "toolup-auth-token"

[<Literal>]
let private tokenUserIdKey = "toolup-token-user-id"

/// A custom notice's payload, decoded by a listener under Fable.
type ProbePayload = { Name: string; Count: int }

let private publish (notification: Notification) =
    NotificationClient.publishLocal (NotificationEnvelope.create "notification-client-tests" notification)

let private probe (key: string) (payload: ProbePayload) =
    publish (Notification.CustomNotification(key, Json.serialize payload))

let tests =
    installBrowserStubs ()

    let mutable disposeSubscription: (unit -> unit) option = None

    testList "NotificationClient identity lifecycle (Phase 117)" [
        testCase "anonymous connect carries ?userId= as the per-session marker" (fun () ->
            setStorage userIdKey "anon-a"
            UserSession.configure AnonymousKind

            disposeSubscription <- Some(NotificationClient.subscribe ignore)

            Expect.equal (instanceCount ()) 1 "first subscribe opens exactly one EventSource"
            Expect.equal (urlAt 0) "/api/notifications?userId=anon-a" "anonymous handshake uses the query-param marker")

        testCase
            "sign-in transition closes the old stream and reopens under the new identity via cookie handshake"
            (fun () ->
                // Simulate what `UserSession.setAuthToken` persists (the JWT
                // cookie write needs `document`, which Node doesn't have;
                // the localStorage half is what `getUserId` / `getAuthToken`
                // read).
                setStorage tokenKey "fake.jwt.token"
                setStorage tokenUserIdKey "user-b"
                UserSession.configure UserKind

                NotificationClient.reconnect ()

                Expect.isTrue (closedAt 0) "the previous user's stream is closed on identity transition"
                Expect.equal (instanceCount ()) 2 "a fresh EventSource is opened for the new identity"
                Expect.equal (urlAt 1) "/api/notifications" "token present → cookie handshake, no ?userId= in the URL")

        testCase "same-identity reconnect (token refresh) does not cycle the stream" (fun () ->
            NotificationClient.reconnect ()

            Expect.equal (instanceCount ()) 2 "no new EventSource for a same-user token refresh"
            Expect.isFalse (closedAt 1) "the live stream is untouched")

        testCase "one fatal close schedules a retry instead of latching; reconnect recovers immediately" (fun () ->
            // Pre-117 behaviour: first fatal close set a permanent
            // give-up latch (logged as \"404\"). Now it consumes one
            // bounded-retry attempt — and an auth-driven reconnect
            // cancels the pending timer and recovers at once.
            markFatallyClosed 1
            fireError 1

            Expect.equal (instanceCount ()) 2 "no instant reopen — the retry waits out its backoff delay"

            NotificationClient.reconnect ()

            Expect.equal
                (instanceCount ())
                3
                "reconnect after a fatal close opens a fresh EventSource (no permanent latch)"

            Expect.equal (urlAt 2) "/api/notifications" "recovered stream keeps the cookie handshake")

        testCase "sign-out reset closes the stream and does not reopen by itself" (fun () ->
            removeStorage tokenKey
            removeStorage tokenUserIdKey
            UserSession.configure AnonymousKind

            NotificationClient.reset ()

            Expect.isTrue (closedAt 2) "the signed-out user's stream is closed"
            Expect.equal (instanceCount ()) 3 "reset never reopens — the next subscribe/reconnect does"

            // Leave the singleton quiescent for any later test module:
            // drop the handler registered in case 1.
            match disposeSubscription with
            | Some dispose ->
                dispose ()
                disposeSubscription <- None
            | None -> ())

        testCase
            "a listener turns a matching notice into its message, any other into nothing, and stops when disposed"
            (fun () ->
                let got = ResizeArray<string>()

                let listener =
                    NotificationClient.listen "notification-client-tests.refreshed" (fun envelope ->
                        match envelope.Notification with
                        | Notification.DataRefreshed("Things", scope) -> Some scope
                        | _ -> None)

                Expect.equal listener.Site "notification-client-tests.refreshed" "the label is the author's"

                let running = listener.Start got.Add
                publish (Notification.DataRefreshed("Things", "first"))
                publish (Notification.DataRefreshed("Other", "unrelated"))
                publish (Notification.CustomNotification("Things", "{}"))
                publish (Notification.DataRefreshed("Things", "second"))
                running.Dispose()
                publish (Notification.DataRefreshed("Things", "after"))

                Expect.equal (List.ofSeq got) [ "first"; "second" ] "the matching notices, until disposed")

        testCase
            "a custom-notice listener decodes its payload, drops a malformed one, hears the next and ignores another key"
            (fun () ->
                let got = ResizeArray<ProbePayload>()

                let listener =
                    NotificationClient.listenCustom "notification-client-tests.probe" "Tests.Probe" id

                Expect.equal listener.Site "notification-client-tests.probe" "the label is the author's"

                let running = listener.Start got.Add
                probe "Tests.Probe" { Name = "one"; Count = 1 }
                publish (Notification.CustomNotification("Tests.Probe", "{not json"))
                probe "Other.Key" { Name = "other"; Count = 9 }
                probe "Tests.Probe" { Name = "two"; Count = 2 }
                running.Dispose()
                probe "Tests.Probe" { Name = "late"; Count = 3 }

                Expect.equal
                    (List.ofSeq got)
                    [ { Name = "one"; Count = 1 }; { Name = "two"; Count = 2 } ]
                    "each well-formed notice under its key, decoded as its record, until disposed"

                Expect.equal (got |> Seq.sumBy _.Count) 3 "the decoded payload is the record, not a bare object"

                // Leave the singleton quiescent for any later test module.
                NotificationClient.reset ())

        // Phase 1442 — the stream follows the server's answer. Each case
        // counts from the instances already made, and the last leaves the
        // answer at `Served`, which opens exactly as a fresh tab does.
        testCase
            "while the shell waits for the server's answer, a subscriber opens nothing and still hears local notices"
            (fun () ->
                let before = instanceCount ()
                let heard = ResizeArray<NotificationEnvelope>()
                NotificationClient.setServerStream NotificationClient.ServerStream.Awaited
                let dispose = NotificationClient.subscribe heard.Add

                Expect.equal (instanceCount ()) before "nothing is requested while the answer is not in"
                publish (Notification.DataRefreshed("Things", "local"))
                Expect.equal heard.Count 1 "a local notice still reaches the subscriber"

                NotificationClient.setServerStream NotificationClient.ServerStream.Assumed

                Expect.equal
                    (instanceCount ())
                    (before + 1)
                    "an answer that could not be read opens the stream as today"

                dispose ()
                NotificationClient.reset ())

        testCase "the answer 'served' opens the stream for a subscriber that waited" (fun () ->
            let before = instanceCount ()
            NotificationClient.setServerStream NotificationClient.ServerStream.Awaited
            let dispose = NotificationClient.subscribe ignore

            Expect.equal (instanceCount ()) before "waiting"
            NotificationClient.setServerStream NotificationClient.ServerStream.Served
            Expect.equal (instanceCount ()) (before + 1) "served: opened once"

            dispose ()
            NotificationClient.reset ())

        testCase "the answer 'not served' never opens it, on a reconnect, a new subscriber or a later wait" (fun () ->
            let before = instanceCount ()
            let heard = ResizeArray<NotificationEnvelope>()
            NotificationClient.setServerStream NotificationClient.ServerStream.NotServed
            let dispose = NotificationClient.subscribe heard.Add

            NotificationClient.reconnect ()
            let second = NotificationClient.subscribe ignore
            NotificationClient.setServerStream NotificationClient.ServerStream.Awaited
            NotificationClient.setServerStream NotificationClient.ServerStream.Assumed

            Expect.equal (instanceCount ()) before "no request to a server that serves no stream"
            publish (Notification.DataRefreshed("Things", "local"))
            Expect.equal heard.Count 1 "a local notice still reaches the subscriber"

            NotificationClient.setServerStream NotificationClient.ServerStream.Served
            Expect.equal (instanceCount ()) (before + 1) "a later answer that it is served opens it"

            second ()
            dispose ()
            NotificationClient.reset ())
    ]