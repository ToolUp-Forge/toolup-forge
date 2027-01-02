// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform.Compose

open ToolUp.Platform
open ToolUp.Platform.Audit

open System
open System.Collections.Generic
open System.Net.Http
open System.Threading
open System.Threading.Tasks

// ─── Server-side egress policy: the enforcing half ───────────────────
//
// `EgressPolicyTypes.fs` (Core) holds the decision; this file holds
// everything that makes the decision bind: the `DelegatingHandler` that
// asks it before every outbound request and refuses with a typed,
// audited denial; the ambient calling-component carrier; the
// process-wide installation seam a composition root sets its policy on;
// and `PlatformHttpClient`, the one construction path every in-tree
// client is migrated onto.
//
// **Why a process-wide install rather than a container registration.**
// The in-tree clients this seam must cover are built from module-level
// `lazy (new HttpClient())` values inside companion projects — the AI
// providers, the auth validators, the notification sinks — at a point
// where no `IServiceProvider` exists and none is reachable (the module
// factory builds a fresh provider per `Resolve`; the config validators
// run before the container is built). A seam those clients can reach has
// to be ambient, exactly as `ConfigResolution.install` is for the
// configuration layer. The named `IHttpClientFactory` client registered
// by `ComposeRuntimeServices.registerPlatformHttpClient` consults the
// SAME installed binding, so a DI consumer and a static one answer to
// one policy rather than two.
//
// Compile position: after `DeploymentVerificationReport.fs` (this file
// PRODUCES the report's `EgressIntegrity`) and before
// `Compose/ComposeRuntimeServices.fs` (which registers the handler) —
// the same tier-order constraint `SeamAuthorityEnforcement.fs` records
// for its own report projection.

/// An outbound call the egress policy refused. Raised by the handler
/// BEFORE any socket opens, so a refused request never leaves the
/// process; carries the decision's three coordinates and the policy's
/// reason. The message is the reason, which names the ORIGIN and never
/// the URL.
type EgressDeniedException
    (componentId: ComponentId, destination: EgressDestination, surface: EgressSurface, reason: string) =
    inherit Exception(reason)

    /// The component the call was attributed to.
    member _.Component = componentId
    /// The refused destination — origin only.
    member _.Destination = destination
    /// The surface the client was created for.
    member _.Surface = surface
    /// The policy's own sentence.
    member _.Reason = reason

/// The ambient calling-component carrier — the same `AsyncLocal` shape
/// `FactPurposeContext` uses for the claimed purpose. A module's handler
/// claims its `ComponentId` for the async chain it runs on; the egress
/// handler reads it at decision time. Unclaimed chains — platform-owned
/// work, a companion resolving its own client — are attributed to
/// `EgressPolicy.platformComponent`, so a decision always has a subject.
[<RequireQualifiedAccess>]
module EgressComponentContext =

    let private claimed = AsyncLocal<ComponentId option>()

    /// The component the current async chain claims, if any.
    let tryCurrent () : ComponentId option =
        match claimed.Value with
        | Some c -> Some c
        | _ -> None

    /// The component outbound calls on the current chain are attributed
    /// to — the claimed one, or the platform.
    let current () : ComponentId =
        tryCurrent () |> Option.defaultValue EgressPolicy.platformComponent

    /// Claim a component for the current async chain (flows into child
    /// asyncs, never into siblings or parents).
    let claim (componentId: ComponentId) : unit = claimed.Value <- Some componentId

    /// Clear the current chain's claim.
    let clear () : unit = claimed.Value <- None

    /// Run `body` with `componentId` claimed, restoring the prior claim
    /// afterwards — the shape a module handler wraps its outbound work in.
    let runAs (componentId: ComponentId) (body: unit -> Async<'T>) : Async<'T> = async {
        let prior = claimed.Value
        claimed.Value <- Some componentId

        try
            return! body ()
        finally
            claimed.Value <- prior
    }

/// The ambient payload-label carrier. The same `AsyncLocal`
/// shape `EgressComponentContext` above uses, and for the same reason: an
/// `HttpRequestMessage` has nowhere to carry a disclosure label, and the
/// surfaces that KNOW a payload's lineage (a report render, a
/// notification dispatch, a webhook emission, a fact export) are several
/// frames above the handler that decides.
///
/// A surface that has computed a label claims it for the async chain its
/// outbound work runs on — `runLabelled`, the shape a handler wraps its
/// emission in — and the egress handler reads it at decision time. An
/// unclaimed chain reads `Unlabelled`, which is exactly true of it:
/// nobody computed a lineage for whatever is about to leave. Under the
/// permit-all default and under an advisory grant signature that costs
/// nothing (GP 11); under a profile that makes declaration mandatory it
/// is the refusal `EgressPolicy.requireClearedLabel` raises.
[<RequireQualifiedAccess>]
module EgressLabelContext =

    let private claimed = AsyncLocal<EgressLabel option>()

    /// The label the current async chain claims, if any.
    let tryCurrent () : EgressLabel option =
        match claimed.Value with
        | Some label -> Some label
        | _ -> None

    /// The label outbound calls on the current chain carry — the claimed
    /// one, or `Unlabelled` for a chain nobody labelled.
    let current () : EgressLabel =
        tryCurrent () |> Option.defaultValue EgressLabel.unlabelled

    /// Claim a label for the current async chain (flows into child
    /// asyncs, never into siblings or parents).
    let claim (label: EgressLabel) : unit = claimed.Value <- Some label

    /// Clear the current chain's claim, returning it to `Unlabelled`.
    let clear () : unit = claimed.Value <- None

    /// Claim the JOIN of `label` with whatever the chain already carries,
    /// so a payload assembled from several labelled sources ends up
    /// carrying all of them. `Unlabelled` is absorbing in that join
    /// (`EgressLabel.join` says why), so folding in an uncomputed source
    /// makes the whole chain uncomputed rather than silently dropping it.
    let joinIn (label: EgressLabel) : unit =
        claimed.Value <- Some(EgressLabel.join (current ()) label)

    /// Run `body` with `label` claimed, restoring the prior claim
    /// afterwards — the shape an emitting surface wraps its outbound work
    /// in.
    let runLabelled (label: EgressLabel) (body: unit -> Async<'T>) : Async<'T> = async {
        let prior = claimed.Value
        claimed.Value <- Some label

        try
            return! body ()
        finally
            claimed.Value <- prior
    }

/// The ambient route egress grant. A module route that
/// declared an egress grant (or a `Pure` effect envelope, which permits no
/// outbound call) claims it for the async chain its handler runs on, with
/// the route it belongs to; `EgressEnforcement.check` then refuses any
/// origin outside it even where the installed policy would permit. The
/// grant NARROWS the policy and never widens it: a call must clear both.
/// An unclaimed chain carries no route grant, which is every chain that
/// is not a declared route (GP 11).
[<RequireQualifiedAccess>]
module EgressRouteContext =

    let private claimed = AsyncLocal<(string * EgressGrant) option>()

    /// The route (`METHOD /path`) and its grant the current chain claims,
    /// if any.
    let tryCurrent () : (string * EgressGrant) option =
        match claimed.Value with
        | Some routeGrant -> Some routeGrant
        | _ -> None

    /// Claim `grant` for `route` on the current async chain, returning the
    /// prior claim so the caller can restore it.
    let claim (route: string) (grant: EgressGrant) : (string * EgressGrant) option =
        let prior = claimed.Value
        claimed.Value <- Some(route, grant)
        prior

    /// Restore a claim `claim` returned.
    let restore (prior: (string * EgressGrant) option) : unit = claimed.Value <- prior

/// The installed policy and everything a denial leaves behind: the
/// bounded since-boot ledger the deployment verification report reads,
/// and the `EgressDenied` audit row.
[<RequireQualifiedAccess>]
module EgressEnforcement =

    /// Scope every `EgressDenied` row is recorded under — the reserved
    /// cross-tenant platform scope, as the field-classification egress
    /// gate uses. A denial happens outside any request's config scope;
    /// the payload's component carries attribution.
    let Scope: AuditScope = AuditScope.PlatformScope

    /// How many refusals the in-process ledger retains. The since-boot
    /// COUNT is kept separately and never truncates, so a long-running
    /// deployment cannot present as quiet by outliving its own ledger.
    [<Literal>]
    let DenialRetention = 200

    // Module-level mutable state, justified: the binding must be
    // reachable from clients built with no container in hand (header
    // note), and a denial ledger is by nature process-wide. All writes
    // go through `gate`; reads of `binding` are a single reference read.
    // (a) — compose-time process-lifetime egress binding, audit sink, and
    // denial counter; egress tests reset via EgressEnforcement.reset.
    let private gate = obj ()
    let mutable private binding: EgressPolicyBinding = EgressPolicy.permitAllBinding
    let mutable private auditLog: IAuditLog = NoOpAuditLog()
    let private denials = Queue<EgressDenialRecord>()
    let mutable private denialsSinceBoot = 0

    /// Install the policy every platform client consults from now on. A
    /// composition root calls this once, before or during composition,
    /// with `EgressPolicy.bind`'s result; nothing installed means the
    /// permit-all default (GP 11). Later installs replace earlier ones —
    /// the last word is the composition's.
    let install (policyBinding: EgressPolicyBinding) : unit =
        lock gate (fun () -> binding <- policyBinding)

    /// The binding in force.
    let current () : EgressPolicyBinding = binding

    /// Bind the audit log denials are recorded to. Called by
    /// `ComposeRuntimeServices.registerPlatformHttpClient` with the
    /// composition's `IAuditLog`; until then a denial is ledgered and
    /// raised but not audited.
    let bindAudit (log: IAuditLog) : unit = lock gate (fun () -> auditLog <- log)

    /// Every refusal since boot, retained or not.
    let denialCount () : int = lock gate (fun () -> denialsSinceBoot)

    /// The retained refusals, oldest first.
    let recentDenials () : EgressDenialRecord list =
        lock gate (fun () -> denials |> List.ofSeq)

    /// Return to the uninstalled state: permit-all, no audit log, an empty
    /// ledger. A test seam — a process that composed once has no reason
    /// to call it.
    let reset () : unit =
        lock gate (fun () ->
            binding <- EgressPolicy.permitAllBinding
            auditLog <- NoOpAuditLog()
            denials.Clear()
            denialsSinceBoot <- 0)

    let private ledger (record: EgressDenialRecord) : IAuditLog =
        lock gate (fun () ->
            denials.Enqueue record
            denialsSinceBoot <- denialsSinceBoot + 1

            while denials.Count > DenialRetention do
                denials.Dequeue() |> ignore

            auditLog)

    /// Ask the installed policy about one outbound call on behalf of the
    /// ambient component — then, on a declared route, whether the
    /// route's own grant admits the origin — and on a deny leave the trail: one ledger entry,
    /// one `EgressDenied` audit row (best-effort, per `IAuditLog.Record`'s
    /// contract), and the typed exception for the caller to raise. Nothing
    /// here opens a connection.
    let check (destination: EgressDestination) (surface: EgressSurface) : Async<Result<unit, EgressDeniedException>> = async {
        let componentId = EgressComponentContext.current ()
        let label = EgressLabelContext.current ()

        let verdict =
            match binding.Policy.Decide(componentId, destination, surface, label), EgressRouteContext.tryCurrent () with
            | EgressVerdict.Permit, Some(route, grant) when not (EgressGrant.permits grant destination) ->
                EgressVerdict.Deny(
                    sprintf
                        "egress from component %s on route %s to origin %s (%s surface) is outside the route's declared egress grant %s"
                        (ComponentId.value componentId)
                        route
                        (EgressDestination.origin destination)
                        (EgressSurface.label surface)
                        (EgressGrant.render grant)
                )
            | policyVerdict, _ -> policyVerdict

        match verdict with
        | EgressVerdict.Permit -> return Ok()
        | EgressVerdict.Deny reason ->
            let origin = EgressDestination.origin destination
            let surfaceLabel = EgressSurface.label surface

            let log =
                ledger {
                    DeniedComponent = componentId
                    DeniedOrigin = origin
                    DeniedSurface = surfaceLabel
                    DeniedLabel = EgressLabel.render label
                    DeniedReason = reason
                }

            do!
                log.Record(
                    Scope,
                    AuditSubject.system "EgressEnforcement",
                    AuditEvent.EgressDenied {
                        Component = ComponentId.value componentId
                        Origin = origin
                        Surface = surfaceLabel
                        Reason = reason
                    }
                )
                |> AuditRow.bestEffort

            return Error(EgressDeniedException(componentId, destination, surface, reason))
    }

    /// Project the installed binding and the ledger onto the deployment
    /// verification report's tier-neutral mirror. `profileLabel` is
    /// `CompositionProfile.label` — passed as a value because the report
    /// compiles before the profile and this file compiles between them.
    /// Everything else is DERIVED from what is installed: a root cannot
    /// overstate its coverage by passing a flattering number.
    let deploymentVerificationEvidence (profileLabel: string) : EgressIntegrity =
        let installed = current ()

        {
            EgressProfile = profileLabel
            EgressPosture = installed.Posture
            EgressComponents =
                installed.Grants
                |> Map.toList
                |> List.map (fun (componentId, grant) -> {
                    EgressComponent = componentId
                    EgressDeclaredGrant = grant
                })
                |> List.sortWith (fun a b ->
                    String.CompareOrdinal(ComponentId.value a.EgressComponent, ComponentId.value b.EgressComponent))
            EgressDenials = recentDenials ()
            EgressDenialsSinceBoot = denialCount ()
            EgressLabelVocabulary = DisclosurePolicyRefSnapshot.Version
        }

/// How the egress handler treats a redirect its primary handler answers.
[<RequireQualifiedAccess>]
type internal RedirectMode =
    /// The primary handler hands every 3xx back, so this handler does too:
    /// the caller walks its own redirects, and each hop it sends is a
    /// request this handler judges.
    | PassThrough
    /// The primary handler would have followed redirects itself, below
    /// the policy. It no longer does; this handler follows them instead,
    /// judging each hop, at most `limit` hops. `credentialed` is a primary
    /// that answers authentication challenges with configured credentials,
    /// which a redirect to another origin must not reach.
    | Follow of limit: int * credentialed: bool

/// The redirect takeover: a redirect the primary handler follows by itself
/// never meets the policy, so a primary configured to follow redirects has
/// that switched off and the egress handler follows them instead, hop by
/// hop, under the same policy and the same audit as the first request.
[<RequireQualifiedAccess>]
module internal EgressRedirects =

    // Primaries already taken over, with the mode they follow under: a
    // primary shared by two clients is switched off by the first, and the
    // second must still follow rather than read the switched-off flag as
    // the caller's own choice. Weak keys, so a disposed primary is not
    // held alive by having once been taken over.
    let private takenOver =
        System.Runtime.CompilerServices.ConditionalWeakTable<HttpMessageHandler, RedirectMode>()

    let private gate = obj ()

    let rec private primaryOf (handler: HttpMessageHandler) : HttpMessageHandler =
        match handler with
        | :? DelegatingHandler as delegating when not (isNull delegating.InnerHandler) ->
            primaryOf delegating.InnerHandler
        | primary -> primary

    let private takeOver (primary: HttpMessageHandler) (switchOff: unit -> unit) (mode: RedirectMode) =
        try
            switchOff ()
        with :? InvalidOperationException as started ->
            raise (
                InvalidOperationException(
                    "The primary handler under the egress policy follows redirects itself and has already sent a request, so its redirects cannot be judged. Give the platform client a primary handler of its own, or one constructed with AllowAutoRedirect = false.",
                    started
                )
            )

        takenOver.Add(primary, mode)
        mode

    /// Record that `primary` hands 3xx back because the egress handler follows
    /// its redirects. The takeover itself does this; a test double that cannot
    /// follow redirects is adopted the same way.
    let adopt (primary: HttpMessageHandler) (limit: int) : unit =
        lock gate (fun () -> takenOver.AddOrUpdate(primary, RedirectMode.Follow(limit, false)))

    /// The mode for the chain below an egress handler, taking the primary
    /// over when it follows redirects. Called once per egress handler, at its
    /// first request, because a client factory assigns the inner handler
    /// after construction.
    let resolve (inner: HttpMessageHandler) : RedirectMode =
        match inner with
        | null -> RedirectMode.PassThrough
        | inner ->
            let primary = primaryOf inner

            lock gate (fun () ->
                match takenOver.TryGetValue primary with
                | true, mode -> mode
                | _ ->
                    match primary with
                    | :? HttpClientHandler as h when h.AllowAutoRedirect ->
                        let credentialed = not (isNull h.Credentials) || h.UseDefaultCredentials

                        takeOver
                            primary
                            (fun () -> h.AllowAutoRedirect <- false)
                            (RedirectMode.Follow(h.MaxAutomaticRedirections, credentialed))
                    | :? SocketsHttpHandler as h when h.AllowAutoRedirect ->
                        takeOver
                            primary
                            (fun () -> h.AllowAutoRedirect <- false)
                            (RedirectMode.Follow(h.MaxAutomaticRedirections, not (isNull h.Credentials)))
                    | _ -> RedirectMode.PassThrough)

    // The request headers a hop to ANOTHER origin keeps. Everything else (a
    // vendor's API-key header, a cookie, a signature) was meant for the origin
    // that redirected, and is not carried to one it named.
    let private crossOriginHeaders =
        set [
            "accept"
            "accept-charset"
            "accept-encoding"
            "accept-language"
            "cache-control"
            "pragma"
            "user-agent"
        ]

    let private sameOrigin (a: Uri) (b: Uri) =
        Uri.Compare(a, b, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) = 0

    /// Where a response redirects to, or `None` when it is not a redirect
    /// this handler follows: not one of 300, 301, 302, 303, 307, 308; no
    /// `Location`; a target that is not http(s); or https to http. A
    /// relative `Location` is resolved against the hop that answered it.
    let target (request: HttpRequestMessage) (response: HttpResponseMessage) : Uri option =
        match int response.StatusCode with
        | 300
        | 301
        | 302
        | 303
        | 307
        | 308 ->
            match response.Headers.Location with
            | null -> None
            | location ->
                let next =
                    if location.IsAbsoluteUri then
                        location
                    else
                        Uri(request.RequestUri, location)

                if next.Scheme <> Uri.UriSchemeHttp && next.Scheme <> Uri.UriSchemeHttps then
                    None
                elif
                    request.RequestUri.Scheme = Uri.UriSchemeHttps
                    && next.Scheme = Uri.UriSchemeHttp
                then
                    None
                else
                    Some next
        | _ -> None

    /// Whether a hop to `next` may be taken at all under `mode`: a
    /// credentialed primary is not led to another origin.
    let mayFollow (mode: RedirectMode) (request: HttpRequestMessage) (next: Uri) : bool =
        match mode with
        | RedirectMode.PassThrough -> false
        | RedirectMode.Follow(_, credentialed) -> not credentialed || sameOrigin request.RequestUri next

    /// Rewrite `request` in place for the hop to `next`, as the transport's
    /// own redirect handling does: 300, 301 and 302 turn a POST into a GET,
    /// 303 turns anything but GET or HEAD into a GET, and the body goes with
    /// the method; 307 and 308 keep both. `Authorization` is dropped on every
    /// hop, and a hop to another origin keeps only the content-neutral
    /// headers above.
    let rewrite (request: HttpRequestMessage) (status: int) (next: Uri) : unit =
        let toGet =
            match status with
            | 300
            | 301
            | 302 -> request.Method = HttpMethod.Post
            | 303 -> request.Method <> HttpMethod.Get && request.Method <> HttpMethod.Head
            | _ -> false

        if toGet then
            request.Method <- HttpMethod.Get
            request.Content <- null

            if request.Headers.TransferEncodingChunked = Nullable true then
                request.Headers.TransferEncodingChunked <- Nullable false

        request.Headers.Authorization <- null

        if not (sameOrigin request.RequestUri next) then
            for name in [ for header in request.Headers -> header.Key ] do
                if not (crossOriginHeaders.Contains(name.ToLowerInvariant())) then
                    request.Headers.Remove name |> ignore

        request.RequestUri <- next

/// The handler in front of every platform-issued client. Consults the
/// installed policy with the ambient component and the surface it was
/// constructed for; a permit forwards the request untouched (byte-for-
/// byte — no header, no rewrite), a deny raises `EgressDeniedException`
/// before the inner handler is reached, so the request never leaves the
/// process and no partial response exists.
///
/// **Every redirect hop is a request it judges.** A primary handler that
/// follows redirects by itself is switched to handing them back, at this
/// handler's first request, and this handler follows them: each hop is
/// asked of the policy and audited exactly as the first request is, up to
/// the primary's own redirect limit, and a refused hop raises
/// `EgressDeniedException` before anything is sent to it. A primary that
/// already hands redirects back (a caller that walks them itself) is left
/// as it is, and the 3xx reaches the caller.
///
/// A request whose URI is not absolute is forwarded as-is: `HttpClient`
/// has already applied `BaseAddress` by the time a handler sees it, so
/// the only way to arrive here relative is with no base at all, and the
/// inner handler's own refusal of that is the behaviour a caller had
/// before this handler existed.
type EgressPolicyHandler(surface: EgressSurface) =
    inherit DelegatingHandler()

    let modeGate = obj ()
    let mutable redirectMode: RedirectMode voption = ValueNone

    /// The `EgressSurface.Other` handler — for the named
    /// `IHttpClientFactory` client and any caller with no better label.
    /// An explicit secondary constructor rather than an optional
    /// argument, which the public-API gate would read as a removal.
    new() = new EgressPolicyHandler(EgressSurface.Other)

    /// The surface every request through this handler is attributed to.
    member _.Surface = surface

    static member private DestinationOf(uri: Uri) : EgressDestination option =
        match uri with
        | null -> None
        | uri when not uri.IsAbsoluteUri -> None
        | uri -> EgressDestination.ofParts uri.Scheme uri.Host (if uri.IsDefaultPort then None else Some uri.Port)

    member private this.RedirectMode: RedirectMode =
        match redirectMode with
        | ValueSome mode -> mode
        | ValueNone ->
            lock modeGate (fun () ->
                match redirectMode with
                | ValueSome mode -> mode
                | ValueNone ->
                    let mode = EgressRedirects.resolve this.InnerHandler
                    redirectMode <- ValueSome mode
                    mode)

    // `base` cannot be named inside the task builder's closure, so the
    // forward is a member of its own.
    member private _.Forward
        (request: HttpRequestMessage, cancellationToken: CancellationToken)
        : Task<HttpResponseMessage> =
        base.SendAsync(request, cancellationToken)

    member private _.ForwardSync
        (request: HttpRequestMessage, cancellationToken: CancellationToken)
        : HttpResponseMessage =
        base.Send(request, cancellationToken)

    /// The next hop to judge after `response`, when `mode` follows it within
    /// its limit: the 3xx is disposed and `request` rewritten for the hop.
    /// `None` when `response` is the answer the caller gets.
    static member private NextHop
        (mode: RedirectMode, request: HttpRequestMessage, response: HttpResponseMessage, followed: int)
        : EgressDestination option =
        let limit =
            match mode with
            | RedirectMode.Follow(limit, _) -> limit
            | RedirectMode.PassThrough -> 0

        match EgressRedirects.target request response with
        | Some next when followed < limit && EgressRedirects.mayFollow mode request next ->
            match EgressPolicyHandler.DestinationOf next with
            | None -> None
            | Some nextDestination ->
                let status = int response.StatusCode
                response.Dispose()
                EgressRedirects.rewrite request status next
                Some nextDestination
        | _ -> None

    override this.SendAsync
        (request: HttpRequestMessage, cancellationToken: CancellationToken)
        : Task<HttpResponseMessage> =
        match EgressPolicyHandler.DestinationOf request.RequestUri with
        | None -> this.Forward(request, cancellationToken)
        | Some destination ->
            let mode = this.RedirectMode

            let rec hop (destination: EgressDestination) (followed: int) : Task<HttpResponseMessage> = task {
                let! verdict = EgressEnforcement.check destination surface |> Async.StartAsTask

                match verdict with
                | Error denied -> return raise denied
                | Ok() ->
                    let! response = this.Forward(request, cancellationToken)

                    match EgressPolicyHandler.NextHop(mode, request, response, followed) with
                    | Some next -> return! hop next (followed + 1)
                    | None -> return response
            }

            hop destination 0

    override this.Send(request: HttpRequestMessage, cancellationToken: CancellationToken) : HttpResponseMessage =
        match EgressPolicyHandler.DestinationOf request.RequestUri with
        | None -> base.Send(request, cancellationToken)
        | Some destination ->
            let mode = this.RedirectMode

            let rec hop (destination: EgressDestination) (followed: int) : HttpResponseMessage =
                match EgressEnforcement.check destination surface |> Async.RunSynchronously with
                | Error denied -> raise denied
                | Ok() ->
                    let response = this.ForwardSync(request, cancellationToken)

                    match EgressPolicyHandler.NextHop(mode, request, response, followed) with
                    | Some next -> hop next (followed + 1)
                    | None -> response

            hop destination 0

/// The platform client factory — the ONE construction path for an
/// outbound `HttpClient` in this codebase. Every `create` puts an
/// `EgressPolicyHandler` in front of exactly the primary handler
/// `new HttpClient()` would have used, so under the permit-all default a
/// client from here behaves as a hand-constructed one: same connection
/// pool per client, same defaults, one extra pass-through hop. The one
/// difference is redirects: the egress handler follows them in place of the
/// primary, so every hop is judged, and a hop to another origin carries no
/// `Authorization` and only content-neutral headers.
///
/// The honest limit, stated where a reader will meet it: a client
/// constructed by hand anywhere else never meets the handler. In this
/// tree that is a documented hatch; making it a compile-time finding is
/// the TUA002 analyser rule.
[<RequireQualifiedAccess>]
module PlatformHttpClient =

    /// The named `IHttpClientFactory` client `registerPlatformHttpClient`
    /// registers — `factory.CreateClient PlatformHttpClient.Name` from any
    /// DI consumer, attributed to the `ModuleHandler` surface.
    [<Literal>]
    let Name = "toolup-platform"

    /// Put the egress handler in front of a caller-supplied primary
    /// handler — for a client that needs its own transport (a Docker
    /// socket, a redirect-refusing `HttpClientHandler`, a test stub). A
    /// primary that follows redirects has that switched off at the first
    /// request, and the egress handler follows them, judging each hop; so
    /// the primary must not have sent a request on its own before then. A
    /// redirect-refusing primary keeps handing the 3xx to the caller.
    let wrap (surface: EgressSurface) (inner: HttpMessageHandler) : HttpMessageHandler =
        new EgressPolicyHandler(surface, InnerHandler = inner) :> HttpMessageHandler

    /// The handler chain `create` uses: the egress handler over a fresh
    /// `HttpClientHandler` — the primary `new HttpClient()` constructs.
    let handler (surface: EgressSurface) : HttpMessageHandler = wrap surface (new HttpClientHandler())

    /// A client equivalent to `new HttpClient()` with the egress handler
    /// in front. Set `BaseAddress` / `Timeout` on the result exactly as
    /// before.
    let create (surface: EgressSurface) : HttpClient = new HttpClient(handler surface)

    /// A client equivalent to `new HttpClient(inner)` with the egress
    /// handler in front of `inner`.
    let createWith (surface: EgressSurface) (inner: HttpMessageHandler) : HttpClient =
        new HttpClient(wrap surface inner)