// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.PresenceMount

open Feliz
open Fable.SimpleJson
open ToolUp.Platform

// ─── Shell auto-mount for presence + soft-locks ──────────────────────
//
// The batteries-included client half. `PresenceContext.provider` left the
// DEPLOYMENT to mount it, keep it fresh, and run a heartbeat; this module
// does all three so a deployment gets a live "who's here / what's locked"
// context by setting a config flag and nothing else.
//
// **What it reuses rather than reinvents:**
//   * the pump is `PresenceClient.startPump`, the same timer
//     `PresenceClient.start` runs on, generalised over what a beat returns
//     so both callers share one implementation;
//   * the context is `PresenceContext.provider`, unchanged: module views
//     read it through the hooks that already shipped;
//   * the transport is `IPresenceApi` (see the decision record in
//     `Shared/PresenceTypes.fs`).
//
// **Opt-in, and it pays nothing when off (GP 13 / GP 11).** The shell
// mounts this only under `ClientConfig.Shell.Presence = FeatureMode.Enabled`, whose
// default is `FeatureMode.Disabled`. That is a SEPARATE flag from the server's
// `ServerConfig.Presence` on purpose: an existing deployment that already
// enabled the server substrate and hand-mounts its own client wiring must
// not silently acquire a second heartbeat in every browser tab because it
// upgraded the SDK.
//
// **It sends only where the server serves the API.** The server says so on
// `PlatformInfo.PresenceServed`, and the shell hands the answer here
// (`setServerPresence`). Until it is in, nothing is sent; where the API is
// not served, nothing is sent at all and one console message names the two
// settings; where the server cannot say (or its answer could not be read),
// the heartbeat runs as it always did. The provider is mounted in every
// case, so the views beneath keep their place in the tree when the answer
// arrives, and with nothing sent its value is the empty one the hooks read
// outside any provider.
//
// **Failure posture: silent.** Presence is awareness, not function. Every
// call below is wrapped so a failed beat neither blanks the roster nor
// raises — a deployment must not show an error banner because a
// who's-here poll lost a round trip.

let private log = Logger.forCategory "client.presence"

/// Proxy over the platform presence API. Built once at module load, like
/// `AdminHome`'s `homeApi` — construction is closures only, no network,
/// so a deployment that never mounts the component pays nothing.
let private presenceApi: IPresenceApi =
    Api.makeProxy<IPresenceApi> (
        routeBuilder = PresenceApi.routeBuilder,
        customOptions = UserSession.withRequestHeaders
    )

/// What this tab knows of whether the server serves the presence API, and
/// who is waiting to hear it: this module's one ambient mutable (`state`
/// below), the per-tab twin of `NotificationClient`'s stream answer.
type private ServerPresenceState = {
    /// `None` until the shell hands over the server's answer.
    Answer: ApiServed option
    /// The mounted roots, re-rendered when the answer changes.
    Listeners: (int * (ApiServed option -> unit)) list
    NextListenerId: int
    /// One-shot guard: "the server does not serve presence" is logged once
    /// per page.
    NotServedLogged: bool
}

let private fresh = {
    Answer = None
    Listeners = []
    NextListenerId = 0
    NotServedLogged = false
}

let mutable private state = fresh

let private publish (answer: ApiServed option) =
    state <- { state with Answer = answer }

    for _, listener in state.Listeners do
        listener answer

/// The server's answer (`PlatformInfo.PresenceServed`, as `Client.presenceServed`
/// reads it). Set by the shell, through a signal, each time platform info is
/// read; it outlives sign-out and sign-in, since what a deployment serves does
/// not change with who is signed in.
let internal setServerPresence (answer: ApiServed) : unit = publish (Some answer)

/// Platform info could not be read. With no answer yet in, the heartbeat
/// runs as it did before the shell asked (`ApiServed.NotKnown`); an answer
/// already read stands.
let internal serverPresenceUnreadable () : unit =
    if state.Answer.IsNone then
        publish (Some ApiServed.NotKnown)

/// What this tab knows now: `None` until the answer is in.
let internal serverPresence () : ApiServed option = state.Answer

/// Return to a fresh tab's state: no answer, no listener, the one message
/// not yet logged. The shell never calls it; a test that drives several
/// answers in one process does.
let internal resetServerPresence () : unit = state <- fresh

let private onServerPresence (listener: ApiServed option -> unit) : unit -> unit =
    let id = state.NextListenerId

    state <- {
        state with
            Listeners = state.Listeners @ [ id, listener ]
            NextListenerId = id + 1
    }

    fun () ->
        state <- {
            state with
                Listeners = state.Listeners |> List.filter (fun (other, _) -> other <> id)
        }

/// Whether a root sends anything on `answer`: where the API is served, and
/// where the server cannot say, as before; never while the answer is not yet
/// in, nor where it is not served.
let internal sendsOn (answer: ApiServed option) : bool =
    match answer with
    | Some ApiServed.Served
    | Some ApiServed.NotKnown -> true
    | Some ApiServed.NotServed
    | None -> false

let private reportNotServed () =
    if not state.NotServedLogged then
        state <- { state with NotServedLogged = true }

        log.Warn
            "ClientConfig.Shell.Presence is on but this server does not serve presence (ServerConfig.Presence is off): no heartbeat is sent, and the roster and locks stay empty"

/// Announce presence at `location` and return the fresh roster. `None`
/// on any failure — the caller leaves the previous roster in place rather
/// than blanking it, so a single dropped request does not make the whole
/// team appear to vanish.
let private beat (api: IPresenceApi) (location: PresenceLocation) : Async<PresencePeer list option> = async {
    try
        let! roster = api.Heartbeat location
        return Some roster
    with _ ->
        return None
}

/// Re-read the authoritative roster. Used as the response to a
/// `_platform.presence` event — see the fold note in the component.
let private reread (api: IPresenceApi) : Async<PresencePeer list option> = async {
    try
        let! roster = api.Roster()
        return Some roster
    with _ ->
        return None
}

/// Fold one `_platform.lock` event into the lease map.
let private applyLockEvent (event: LockEvent) (locks: Map<string, LockLease>) : Map<string, LockLease> =
    let key = EntityLockRef.toKey event.Lease.Ref

    match event.Change with
    | LockChange.Taken -> Map.add key event.Lease locks
    | LockChange.Released
    | LockChange.Expired -> Map.remove key locks

/// Owns the heartbeat pump, the SSE subscription and the context value.
/// `moduleId` is the shell's active module — it becomes the peer's
/// location descriptor, so other members see *where* each collaborator is
/// rather than merely that they are online. `api` is the transport; the
/// shell passes the platform proxy.
[<ReactComponent>]
let private PresenceRoot (api: IPresenceApi) (moduleId: string) (children: ReactElement) =
    let peers, setPeers = React.useState ([]: PresencePeer list)
    let locks, setLocks = React.useStateWithUpdater (Map.empty: Map<string, LockLease>)
    let answer, setAnswer = React.useState (fun () -> serverPresence ())
    // Whether a beat was ever sent: a root that sent none has nothing to leave.
    let beaten = React.useRef false

    // Follow the server's answer; one handed over between the first render
    // and this subscription is read here.
    React.useEffectOnce (fun () ->
        let stop = onServerPresence setAnswer
        setAnswer (serverPresence ())
        FsReact.createDisposable stop)

    let sends = sendsOn answer

    React.useEffect (
        (fun () ->
            if answer = Some ApiServed.NotServed then
                reportNotServed ()),
        [| box answer |]
    )

    // The pump, keyed on the active module and on whether anything is sent.
    // A navigation tears down the interval and starts a new one, whose
    // immediate first beat carries the new location — so a move shows up at
    // once instead of at the end of the current heartbeat window.
    //
    // Note the no-op `leave`: departure is owned by the unmount effect
    // below. Folding it in here would announce Left-then-Joined on every
    // single module change, which is fan-out noise for a peer that never
    // actually went anywhere.
    React.useEffect (
        (fun () ->
            if sends then
                let dispose =
                    PresenceClient.startPump
                        (fun () ->
                            beaten.current <- true
                            beat api (PresenceLocation.ofModule moduleId))
                        (fun () -> async { return () })
                        PresenceApi.heartbeatIntervalMs
                        (function
                         | Some roster -> setPeers roster
                         | None -> ())

                FsReact.createDisposable dispose
            else
                FsReact.createDisposable ignore),
        [| box moduleId; box sends |]
    )

    // Depart once, on real unmount only, and only if this root announced.
    React.useEffectOnce (fun () ->
        FsReact.createDisposable (fun () ->
            if beaten.current then
                Async.StartImmediate(
                    async {
                        try
                            do! api.Leave()
                        with _ ->
                            ()
                    }
                )))

    // Live updates off the reserved `_platform.*` keys the presence
    // substrate publishes, through the notification stream; listened to only
    // while this root sends.
    //
    // The two keys are handled deliberately differently:
    //
    //   * **Presence — signal, not payload.** The event is treated as
    //     "the roster changed" and answered with a re-read. The server's
    //     roster is the only thing that knows which peers have aged out
    //     of the heartbeat window, so folding join/move/leave events
    //     client-side would drift: a peer that stopped beating emits no
    //     departure event at all, and a client fold would show them
    //     present indefinitely. Re-reading cannot drift.
    //   * **Locks — payload.** There is no "list the locks in this scope"
    //     operation on `IEntityLockStore`, so the fan-out is the only
    //     source for a lease taken by somebody else, and the payload has
    //     to be parsed. A parse failure skips that event and leaves the
    //     lease map alone, which degrades to exactly the documented
    //     no-provider behaviour ("nothing locked") rather than to a
    //     wrong answer. The holder's own view is unaffected either way —
    //     `useEntityLock` renders from its own acquire outcome, not from
    //     this map.
    React.useEffect (
        (fun () ->
            if sends then
                let dispose =
                    NotificationClient.subscribe (fun envelope ->
                        match envelope.Notification with
                        | Notification.CustomNotification(key, _) when key = CollaborationTopics.Presence ->
                            Async.StartImmediate(
                                async {
                                    match! reread api with
                                    | Some roster -> setPeers roster
                                    | None -> ()
                                }
                            )
                        | Notification.CustomNotification(key, json) when key = CollaborationTopics.Lock ->
                            try
                                let event = Json.parseAs<LockEvent> json
                                setLocks (applyLockEvent event)
                            with _ ->
                                ()
                        | _ -> ())

                FsReact.createDisposable dispose
            else
                FsReact.createDisposable ignore),
        [| box sends |]
    )

    // Memoised so a shell re-render that changed neither the roster nor
    // the lease map does not push a new context value through every
    // consumer of it.
    let value =
        React.useMemo (
            (fun () -> { Peers = peers; Locks = locks }: PresenceContext.PresenceContextValue),
            [| box peers; box locks |]
        )

    PresenceContext.provider value children

/// Wrap `children` in a live presence + soft-lock context. Called by the
/// shell under `ClientConfig.Shell.Presence = FeatureMode.Enabled`; a deployment on
/// the default `FeatureMode.Disabled` never reaches this and renders byte-for-byte
/// as before. Nothing is sent until the server's answer is in, nor where it
/// does not serve the API; the provider is mounted either way.
///
/// A deployment that mounts `PresenceContext.provider` itself — the
/// hand-wired path, which stays supported — keeps working with
/// this on: React context resolves to the nearest provider, so the
/// deployment's own nested provider wins for the views beneath it.
let mount (activeModuleId: string) (children: ReactElement) : ReactElement =
    PresenceRoot presenceApi activeModuleId children

/// `mount` over the transport `api`, for a test that counts what is sent.
let internal mountWith (api: IPresenceApi) (activeModuleId: string) (children: ReactElement) : ReactElement =
    PresenceRoot api activeModuleId children