// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform.Compose

open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs

open System
open System.Threading
open System.Threading.Tasks
open Giraffe
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection

// ─── Phase 112 — live-session compose surface ─────────────────────────
//
// `LiveSessionsCompose.withLiveSessions` follows the companion compose
// idiom (`withPublicRendering` / `withRenderCache`): a deployment that
// never calls it mounts no endpoint, registers no service, and
// allocates nothing (GP 11 / GP 13). When composed it:
//
//   - registers the `ILiveSessionHost` (the in-process default or a
//     caller-supplied distributed impl) as a DI singleton, and
//   - mounts the SSE subscribe endpoint at `{Route}/{sessionId}` under
//     scope isolation — the subscriber's frames come from the session
//     resolved INSIDE the caller's own scope partition, so a session id
//     leaked across tenants resolves to 404, never to frames (GP 4).
//
// **Rate limiting.** When an `IRateLimitStore` is registered (the
// Phase 56 substrate) and the options set a budget, each subscribe is
// counted per-scope per-minute; over-budget requests get the standard
// 429 + `Retry-After`. No store registered → no limiting. A store that
// fails is decided by `SubscribeStorePosture`: `FailOpen`
// (the default) admits the subscribe, `FailClosed` refuses it with 503
// and a `RateLimitRefused` audit row under the caller's scope.
//
// **Security headers.** The Phase 9j `SecurityHeadersMiddleware` is
// global (`OnStarting` fires for every response), so the live-session
// endpoint is covered with zero extra wiring — documented here so the
// coverage is explicit rather than incidental.

/// Options for `LiveSessionsCompose.withLiveSessions`.
type LiveSessionOptions = {
    /// Path prefix the SSE subscribe endpoint mounts under; a client
    /// subscribes to `GET {Route}/{sessionId}`.
    Route: string
    /// Per-scope concurrent-session cap enforced by the in-process
    /// default host's `OpenSession`. `None` = uncapped.
    MaxSessionsPerScope: int option
    /// Per-scope subscribe budget per minute, enforced via the
    /// registered `IRateLimitStore`. `None` = no budget.
    SubscribesPerMinutePerScope: int option
    /// What a subscribe does when the `IRateLimitStore` counting
    /// `SubscribesPerMinutePerScope` fails. `StorePosture.FailOpen` by
    /// default (scope isolation is unaffected either way).
    SubscribeStorePosture: StorePosture
    /// Override the host implementation (a distributed companion).
    /// `None` → `InMemoryLiveSessionHost` (single-instance default).
    Host: ILiveSessionHost option
}

module LiveSessionOptions =
    let defaults: LiveSessionOptions = {
        Route = "/api/live-sessions"
        MaxSessionsPerScope = None
        SubscribesPerMinutePerScope = None
        SubscribeStorePosture = StorePosture.FailOpen
        Host = None
    }

module LiveSessionHandler =

    /// SSE event name live-session frames ride under — the client shim
    /// `addEventListener`s this one name.
    [<Literal>]
    let FrameEventName = "live-frame"

    /// The partition a validated principal's live sessions are opened
    /// under: its active team when present, else its user id (the team
    /// resolver's `StorageScope.ScopeId` is the team id; the user
    /// resolver's is the user id). The rest of the resolution — the
    /// `CookieRequired` refusal, the `?userId=` mismatch audit, the
    /// `QueryParamFallback` fallback — is `SseScopeResolution`'s, the one
    /// resolver every SSE endpoint uses.
    let private partitionOf (access: AccessContext) : string =
        access.TeamId |> Option.defaultValue access.UserId

    let private write429 (ctx: HttpContext) (retryAfterSeconds: int) (message: string) = task {
        ctx.Response.StatusCode <- 429
        ctx.Response.Headers["Retry-After"] <- string retryAfterSeconds
        ctx.Response.ContentType <- "text/plain; charset=utf-8"
        do! ctx.Response.WriteAsync message
        return Some ctx
    }

    /// The SSE subscribe endpoint: `GET {Route}/{sessionId}`. Non-match
    /// paths skip to the next handler. Unknown session (or a session id
    /// from another scope — structurally indistinguishable) → 404. A
    /// connect with no validated principal under `CookieRequired` → 401.
    let handler (sseAuthMode: SseAuthMode) (options: LiveSessionOptions) (host: ILiveSessionHost) : HttpHandler =
        let prefix = options.Route.TrimEnd('/') + "/"

        fun (_next: HttpFunc) (ctx: HttpContext) ->
            let path = ctx.Request.Path.Value

            if
                not (HttpMethods.IsGet ctx.Request.Method)
                || not (path.StartsWith(prefix, StringComparison.Ordinal))
            then
                skipPipeline
            else
                task {
                    let sessionId = path.Substring(prefix.Length).Trim('/')

                    if String.IsNullOrEmpty sessionId || sessionId.Contains '/' then
                        return! skipPipeline
                    else
                        match SseScopeResolution.resolveWith partitionOf sseAuthMode ctx with
                        | SseScopeResolution.SseUnauthenticated ->
                            do! SseScopeResolution.refuseUnauthenticated ctx
                            return Some ctx
                        | SseScopeResolution.SseScope scopeId ->

                            // Per-scope subscribe budget via the Phase 56
                            // substrate, when both the store and a budget are
                            // present.
                            let! verdict = task {
                                match options.SubscribesPerMinutePerScope with
                                | None -> return None
                                | Some budget ->
                                    match ctx.RequestServices.GetService(typeof<IRateLimitStore>) with
                                    | :? IRateLimitStore as store ->
                                        let key = InboundComposite $"live-sessions:%s{scopeId}"
                                        let! result = store.IncrementAndCheck(key, PerMinute, budget)
                                        let verdict = RateLimitVerdict.ofResult options.SubscribeStorePosture result

                                        match verdict, ctx.RequestServices.GetService(typeof<ILogger>) with
                                        | RateLimitVerdict.AdmittedOnStoreFailure reason, (:? ILogger as l) ->
                                            l.Warn
                                                $"Live-session subscribe budget store failed for scope %s{scopeId}; admitting (StorePosture.FailOpen): %s{reason}"
                                        | _ -> ()

                                        return Some verdict
                                    | _ -> return None
                            }

                            match verdict with
                            | Some(RateLimitVerdict.Answered(Admission.Deny retryAfter)) ->
                                return!
                                    write429
                                        ctx
                                        (RateLimitedError.retryAfterSeconds retryAfter)
                                        $"Live-session subscribe budget exceeded for scope %s{scopeId}."
                            | Some(RateLimitVerdict.RefusedOnStoreFailure reason) ->
                                do!
                                    RateLimitVerdict.auditRefusal
                                        (ToolUp.Platform.Config.Background.auditLogOf ctx)
                                        scopeId
                                        "live-sessions:subscribe"
                                        reason

                                ctx.Response.StatusCode <- 503
                                ctx.Response.ContentType <- "text/plain; charset=utf-8"
                                do! ctx.Response.WriteAsync "Live-session subscribe budget unavailable."
                                return Some ctx
                            | None
                            | Some(RateLimitVerdict.Answered(Admission.Admit _))
                            | Some(RateLimitVerdict.AdmittedOnStoreFailure _) ->
                                // Every byte after the headers goes through ONE
                                // writer: a bounded single-reader
                                // queue drained by a loop that awaits each write
                                // and flush — `SSEConnectionManager`'s
                                // `ConnectionWriter`, reused rather than copied.
                                // The handler is asynchronous now,
                                // but awaiting it does not remove the need for
                                // the queue: two concurrent pushes, and the
                                // keepalive below, are still separate writers,
                                // and Kestrel refuses a write issued while
                                // another is in flight. The queue is what makes
                                // them one; the handler only enqueues.
                                let logger =
                                    match ctx.RequestServices.GetService(typeof<ILogger>) with
                                    | :? ILogger as l -> Some l
                                    | _ -> None

                                // Ends the keepalive wait below: the client
                                // disconnecting (`RequestAborted`), or the writer
                                // dying on a failed write or a full queue.
                                use ended = CancellationTokenSource.CreateLinkedTokenSource ctx.RequestAborted

                                // Set once this handler ends the subscription
                                // itself; a writer stopped by us is not a fault.
                                let stopping = ref 0
                                let reported = ref 0
                                let firstFault: exn ref = ref null

                                let endSubscription (fault: string option) =
                                    match fault with
                                    | Some reason when
                                        Volatile.Read(&stopping.contents) = 0
                                        && not ctx.RequestAborted.IsCancellationRequested
                                        && Interlocked.Exchange(&reported.contents, 1) = 0
                                        ->
                                        let detail =
                                            match Volatile.Read(&firstFault.contents) with
                                            | null -> ""
                                            | ex -> $": %s{ex.GetType().Name}: %s{ex.Message}"

                                        logger
                                        |> Option.iter (fun l ->
                                            l.Warn
                                                $"Live session %s{sessionId} (scope %s{scopeId}): %s{reason}%s{detail}; the subscription is ended.")
                                    | _ -> ()

                                    try
                                        ended.Cancel()
                                    with :? ObjectDisposedException ->
                                        ()

                                // Opens once the SSE headers and the ready comment
                                // are on the wire, so a frame published between
                                // `Subscribe` and that point waits in the queue
                                // instead of writing a body ahead of the headers.
                                let opened =
                                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                let response = SseConnectionSink.fromHttpResponse ctx.Response ctx.RequestAborted

                                let sink =
                                    { new IConnectionSink with
                                        member _.DisconnectToken = ctx.RequestAborted

                                        member _.WriteFrame(bytes, ct) = async {
                                            try
                                                do! opened.Task.WaitAsync(ct) |> Async.AwaitTask
                                                do! response.WriteFrame(bytes, ct)
                                            with ex ->
                                                Interlocked.CompareExchange(&firstFault.contents, ex, null) |> ignore
                                                return raise ex
                                        }
                                    }

                                let writer =
                                    ConnectionWriter(
                                        sink,
                                        ConnectionWriterDefaults.QueueCapacity,
                                        ConnectionWriterDefaults.PerWriteTimeoutMs,
                                        fun () -> endSubscription (Some "a frame write failed")
                                    )

                                // A disconnecting client stops the writer at once —
                                // its queue is dropped and an in-flight write is
                                // cancelled — without waiting for this handler to
                                // wake and unsubscribe.
                                use _ = ctx.RequestAborted.Register(fun () -> writer.Stop())

                                let enqueue (bytes: byte[]) =
                                    if not (writer.TryEnqueue bytes) then
                                        endSubscription (Some "the frame queue is full")

                                // Subscribe inside the caller's own scope
                                // partition — a cross-scope session id resolves
                                // to None here, structurally (GP 4).
                                let writeFrame (payload: string) = async {
                                    if not ctx.RequestAborted.IsCancellationRequested then
                                        enqueue (SSE.namedFrame FrameEventName payload)
                                }

                                let stopWriter () = task {
                                    Volatile.Write(&stopping.contents, 1)
                                    writer.Stop()
                                    do! writer.Completion
                                }

                                let! subscription = host.Subscribe(scopeId, sessionId, writeFrame)

                                match subscription with
                                | None ->
                                    do! stopWriter ()
                                    ctx.Response.StatusCode <- 404
                                    ctx.Response.ContentType <- "text/plain; charset=utf-8"
                                    do! ctx.Response.WriteAsync "Unknown live session."
                                    return Some ctx
                                | Some subscriptionId ->
                                    try
                                        do! SSE.writeReadyResponse ctx.Response
                                        opened.TrySetResult() |> ignore

                                        // Keepalives ride the same queue as frames,
                                        // so they cannot interleave with one either.
                                        while not ended.IsCancellationRequested do
                                            do! Task.Delay(15000, ended.Token)
                                            enqueue SSE.keepaliveBytes
                                    with
                                    | :? OperationCanceledException -> ()
                                    | ex ->
                                        Interlocked.CompareExchange(&firstFault.contents, ex, null) |> ignore
                                        endSubscription (Some "opening the stream failed")

                                    Volatile.Write(&stopping.contents, 1)
                                    do! host.Unsubscribe(scopeId, sessionId, subscriptionId)
                                    do! stopWriter ()
                                    return Some ctx
                }

module LiveSessionsCompose =

    /// Compose scope-isolated live sessions onto a `ServerApp`:
    ///
    /// ```
    /// ServerApp.create config modules
    /// |> LiveSessionsCompose.withLiveSessions (fun o ->
    ///     { o with SubscribesPerMinutePerScope = Some 30 })
    /// |> ServerApp.run
    /// ```
    ///
    /// Registers the `ILiveSessionHost` singleton (server-side code
    /// resolves it from DI to open sessions and push frames) and mounts
    /// the SSE subscribe endpoint. Not calling this composes nothing —
    /// no endpoint, no service, no allocation (GP 11 / GP 13).
    /// **Adds** one handler, and its registration through `ServerApp.addServiceConfig`.
    let withLiveSessions (configure: LiveSessionOptions -> LiveSessionOptions) (app: ServerApp) : ServerApp =
        let options = configure LiveSessionOptions.defaults

        let host =
            options.Host
            |> Option.defaultWith (fun () -> LiveSessionHost.createInMemory options.MaxSessionsPerScope)

        let registerHost (services: IServiceCollection) =
            services.AddSingleton<ILiveSessionHost>(host)

        {
            app with
                Extensions =
                    ComposeExtensions.addHandlers
                        [
                            DescribedHandler.route (
                                LiveSessionHandler.handler app.Config.SecurityPosture.SseAuthMode options host
                            )
                        ]
                        app.Extensions
        }
        |> ServerApp.addServiceConfig registerHost