module ToolUp.Platform.Jobs.WebhookDispatcher

open System
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Channels
open Microsoft.Extensions.Hosting
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.Secrets
open ToolUp.Platform.Infra.Tracing
open ToolUp.Platform.Infra
open ToolUp.Platform.Config

// ─── Public surface ──────────────────────────────────────────────

/// What the webhook dispatcher could not do, as data.
[<RequireQualifiedAccess>]
type WebhookDispatchError =
    /// `Dispatch` did not enqueue the event: the bounded queue was full.
    /// The event will not be delivered to any subscription; a
    /// `WebhookEventDropped` row records the gap.
    | Dropped of scopeId: string * eventId: Guid * eventType: string * queueCapacity: int
    /// One delivery attempt's delivery-log row was not written. The
    /// delivery itself stands (the receiver has the event); the operator's
    /// record of it is missing. `reason` is the delivery log's account.
    | DeliveryLogWriteFailed of scopeId: string * subscriptionId: Guid * deliveryId: Guid * reason: string

module WebhookDispatchError =
    /// The error as one sentence, for a log line.
    let describe (error: WebhookDispatchError) : string =
        match error with
        | WebhookDispatchError.Dropped(scopeId, eventId, eventType, capacity) ->
            $"event %O{eventId} (%s{eventType}, scope %s{scopeId}) was dropped: the dispatch queue is full (capacity %d{capacity})"
        | WebhookDispatchError.DeliveryLogWriteFailed(scopeId, subscriptionId, deliveryId, reason) ->
            $"delivery %O{deliveryId} to subscription %O{subscriptionId} (scope %s{scopeId}) stands, but its delivery-log row was not written: %s{reason}"

/// Server-internal dispatcher. The post-write hook installed in
/// `compose` calls `Dispatch` for every event written to
/// `IEventStore`; the admin UI's `IWebhookApi.TestFire` calls
/// `TestFire`. Not exposed through any ToolUp.Remoting surface.
type IWebhookDispatcher =
    /// Enqueue an event for fan-out to every active subscription
    /// in the event's scope whose `EventTypes` filter accepts the
    /// type. Answers once the event is enqueued — actual delivery runs
    /// on the background worker. The queue is bounded; when it is full
    /// the event is not enqueued and the answer is
    /// `WebhookDispatchError.Dropped` (back-pressure: better to skip than
    /// to OOM), after the drop has been logged and its
    /// `WebhookEventDropped` audit row written.
    abstract Dispatch: event: ModuleEvent -> Async<Result<unit, WebhookDispatchError>>

    /// Synthesise a `WebhookTest` event and run a single delivery
    /// attempt to the named subscription. Returns the first-attempt
    /// outcome — no retries on test-fires. Used by the admin UI's
    /// "Test fire" button so an admin can verify wiring without
    /// triggering a real event.
    abstract TestFire: scopeId: string * subscriptionId: Guid -> Async<Result<WebhookTestResult, string>>

// ─── Internal types ──────────────────────────────────────────────

/// One unit of work on the dispatcher's queue. The event is matched
/// against every active subscription for its scope at dequeue time
/// (not enqueue time) so subscription edits made between enqueue and
/// dispatch take effect on the same event.
type private DispatchTask = { Event: ModuleEvent }

/// Record one delivery attempt in the delivery log. A failed write is
/// `WebhookDispatchError.DeliveryLogWriteFailed` (Phase 1064
/// stopped discarding it). It never fails the delivery — the receiver
/// already has the event, and the log is the operator's record of it, not
/// the delivery — so the delivery paths carry it to their end, where
/// `reportDispatchErrors` logs and counts it.
let internal recordDelivery
    (deliveryLog: IWebhookDeliveryLog)
    (scopeId: string)
    (delivery: WebhookDelivery)
    : Async<Result<unit, WebhookDispatchError>> =
    async {
        match! deliveryLog.Record(scopeId, delivery) with
        | Ok() -> return Ok()
        | Error reason ->
            return
                Error(
                    WebhookDispatchError.DeliveryLogWriteFailed(
                        scopeId,
                        delivery.SubscriptionId,
                        delivery.DeliveryId,
                        reason
                    )
                )
    }

/// The one place a delivery path's `WebhookDispatchError`s end: each is
/// logged at Warning, carrying the `best-effort-write` marker for a
/// delivery-log row, and every delivery-log failure is counted on
/// `failures`.
let internal reportDispatchErrors (logger: ILogger) (failures: int64 ref) (errors: WebhookDispatchError list) =
    for error in errors do
        match error with
        | WebhookDispatchError.DeliveryLogWriteFailed _ ->
            Interlocked.Increment(&failures.contents) |> ignore

            logger.Warn
                $"[WebhookDispatcher] event=delivery_log_write_failed best-effort-write {WebhookDispatchError.describe error}"
        | WebhookDispatchError.Dropped _ ->
            logger.Warn $"[WebhookDispatcher] event=queue_full {WebhookDispatchError.describe error}"

[<Literal>]
let private QueueCapacity = 1024

[<Literal>]
let private SignatureHeader = "X-ToolUp-Signature"

[<Literal>]
let private SourceModule = "_platform.webhooks"

[<Literal>]
let private TestEventType = "WebhookTest"

let private deliveryTimeout = TimeSpan.FromSeconds 30.0

/// Phase 968 — the dequeue loop's wait after a failed read. The loop used
/// to read again at once, so a read that failed on every call spun a core
/// and wrote one error line per call (pinned at 824,719 lines in 1.6 s).
/// The wait doubles from `DequeueBackoffInitial` per consecutive failure
/// up to `DequeueBackoffCap`, resets on the first read that answers, and
/// is cut short by the stopping token — the shape the ingestion drain loop
/// took in Phase 964.
let private DequeueBackoffInitial = TimeSpan.FromMilliseconds 100.0

/// The ceiling `DequeueBackoffInitial` doubles towards (Phase 968).
let private DequeueBackoffCap = TimeSpan.FromSeconds 10.0

/// The wait after the `failures`-th consecutive failed read (1-based):
/// `DequeueBackoffInitial` doubled per earlier failure, capped at
/// `DequeueBackoffCap` (Phase 968).
let private dequeueBackoffAfter (failures: int) : TimeSpan =
    let doublings = min (max (failures - 1) 0) 30
    let ms = DequeueBackoffInitial.TotalMilliseconds * Math.Pow(2.0, float doublings)
    TimeSpan.FromMilliseconds(min ms DequeueBackoffCap.TotalMilliseconds)

/// The dispatcher's dequeue loop: read one item, hand it to `handle`,
/// repeat until the stopping token fires or the queue is closed for good.
///
/// Phase 968 — two failure shapes, told apart by the reader's
/// `Completion`. A COMPLETED channel raises on every read and will never
/// yield again, so the loop ends, logging the close once (as an error when
/// the channel was completed with one). Any other failed read is treated
/// as transient: the loop backs off (see `dequeueBackoffAfter`) and logs
/// once when a streak starts, once when it reaches the cap, and once when
/// it ends — never once per failure.
let internal runDequeueLoop
    (logger: ILogger)
    (reader: ChannelReader<'T>)
    (handle: 'T -> unit)
    (stoppingToken: CancellationToken)
    =
    task {
        let mutable closed = false
        let mutable consecutiveFailures = 0
        let mutable backoff = TimeSpan.Zero

        while not stoppingToken.IsCancellationRequested && not closed do
            if backoff > TimeSpan.Zero then
                try
                    do! Tasks.Task.Delay(backoff, stoppingToken)
                with :? OperationCanceledException ->
                    ()

            if not stoppingToken.IsCancellationRequested then
                try
                    let! item = reader.ReadAsync(stoppingToken).AsTask()

                    if consecutiveFailures > 0 then
                        logger.Info(
                            sprintf
                                "[WebhookDispatcher] event=dequeue_loop_recovered failures=%d: the queue answered again; the dequeue loop's backoff is reset."
                                consecutiveFailures
                        )

                        consecutiveFailures <- 0
                        backoff <- TimeSpan.Zero

                    handle item
                with
                | :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
                | ex when reader.Completion.IsCompleted ->
                    closed <- true

                    if reader.Completion.IsFaulted || reader.Completion.IsCanceled then
                        logger.Error(
                            "[WebhookDispatcher] event=dequeue_loop_closed: the queue was closed with an error; the dequeue loop has ended and no further events will be delivered.",
                            Some ex
                        )
                    else
                        logger.Info(
                            "[WebhookDispatcher] event=dequeue_loop_closed: the queue was closed; the dequeue loop has ended."
                        )
                | ex ->
                    consecutiveFailures <- consecutiveFailures + 1
                    let previous = backoff
                    backoff <- dequeueBackoffAfter consecutiveFailures

                    if consecutiveFailures = 1 then
                        logger.Error(
                            sprintf
                                "[WebhookDispatcher] event=dequeue_loop_error backoff_ms=%.0f: unexpected error reading the dispatch queue; the dequeue loop backs off, doubling to %.0f ms, until a read succeeds. Repeat failures are not logged one by one."
                                backoff.TotalMilliseconds
                                DequeueBackoffCap.TotalMilliseconds,
                            Some ex
                        )
                    elif backoff = DequeueBackoffCap && previous <> DequeueBackoffCap then
                        logger.Error(
                            sprintf
                                "[WebhookDispatcher] event=dequeue_loop_backoff_capped failures=%d backoff_ms=%.0f: the dispatch queue is still failing; the dequeue loop now retries at the cap."
                                consecutiveFailures
                                backoff.TotalMilliseconds,
                            Some ex
                        )
    }

// ─── HMAC ────────────────────────────────────────────────────────

/// Webhook signature emission + verification. The header value uses
/// Stripe's convention of `sha256=<hex>` so admins recognise the
/// format. During a Phase 235 secret-rotation grace window the
/// subscription has both a current and a previous secret, so the header
/// carries *both* signatures comma-separated (`sha256=<new>,sha256=<old>`);
/// a receiver still configured with the old secret finds a matching
/// signature and keeps verifying, while one updated to the new secret
/// matches the other. Once the grace window closes only the current
/// signature is emitted and the old secret stops verifying.
module WebhookSignature =
    /// HMAC-SHA256 over the raw POST body using `secret` as the key,
    /// rendered as `sha256=<lowerhex>`.
    let private signOne (secret: string) (body: byte[]) : string =
        use hmac = new HMACSHA256(Encoding.UTF8.GetBytes secret)
        let hash = hmac.ComputeHash body
        let hex = Convert.ToHexString(hash).ToLowerInvariant()
        $"sha256={hex}"

    /// Build the `X-ToolUp-Signature` header value: one `sha256=<hex>`
    /// per accepted secret, comma-joined. Order is current-first. The
    /// dispatcher resolves the accepted secret VALUES from `ISecretStore`
    /// immediately before calling this (Phase 6d.A) — the subscription
    /// record no longer carries the plaintext to sign with.
    let headerFor (secrets: string list) (body: byte[]) : string =
        secrets |> List.map (fun s -> signOne s body) |> String.concat ","

    /// Receiver-side verification: does `headerValue` (the comma-joined
    /// signature header the dispatcher emitted) contain a signature
    /// matching HMAC-SHA256(`secret`, `body`)? Constant-time compare per
    /// candidate. External receivers reimplement this in their own
    /// stack; the SDK exposes it for same-deployment receivers + tests.
    let verifies (secret: string) (body: byte[]) (headerValue: string) : bool =
        let expected = signOne secret body |> Encoding.UTF8.GetBytes

        headerValue.Split ','
        |> Array.exists (fun candidate ->
            let candidateBytes = candidate.Trim() |> Encoding.UTF8.GetBytes

            candidateBytes.Length = expected.Length
            && CryptographicOperations.FixedTimeEquals(
                ReadOnlySpan<byte>(candidateBytes),
                ReadOnlySpan<byte>(expected)
            ))

// ─── Rate-limit key ──────────────────────────────────────────────

// Phase 9v — derive the `IRateLimiter` bucket key from the destination
// URL's host. Provider strings are namespaced `"webhook:<host>"` so
// connector descriptors (`"api.strava.com"`, `"openai"`) and webhook
// descriptors don't accidentally share a bucket when both happen to
// target the same host — webhook receivers and vendor APIs have
// unrelated quota shapes. Falls back to the raw target URL on parse
// failure; `WebhookSubscription` validates URLs at creation, so the
// fallback is defence-in-depth, not a hot path.
let private rateLimitKeyFor (sub: WebhookSubscription) : RateLimitKey =
    let host =
        match Uri.TryCreate(sub.TargetUrl, UriKind.Absolute) with
        | true, uri -> uri.Host
        | false, _ -> sub.TargetUrl

    {
        ScopeId = sub.ScopeId
        Provider = "webhook:" + host
        SubKey = None
    }

// ─── Outbound JSON ───────────────────────────────────────────────

/// Outbound payloads target third-party receivers (Slack, Zapier,
/// customer ingestion) — not the Fable admin UI — so use plain
/// bare `System.Text.Json` camelCase rather than `FableConverters`.
/// Receivers can document the wire format from the camelCase shape;
/// the persisted delivery log uses `FableConverters` separately.
let private outboundJsonOptions =
    let opts = JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase)

    opts.Converters.Add(System.Text.Json.Serialization.JsonStringEnumConverter())
    opts

let private serialiseOutbound (payload: WebhookDeliveryPayload) : byte[] =
    let dto = {|
        deliveryId = payload.DeliveryId
        subscriptionId = payload.SubscriptionId
        deliveredAt = payload.DeliveredAt.ToUniversalTime().ToString("o")
        attempt = payload.Attempt
        event = {|
            id = payload.Event.Id
            occurredAt = payload.Event.OccurredAt.ToUniversalTime().ToString("o")
            scopeId = payload.Event.ScopeId
            sourceModule = payload.Event.SourceModule
            eventType = payload.Event.EventType
            payload = payload.Event.Payload
        |}
    |}

    System.Text.Json.JsonSerializer.Serialize(dto, outboundJsonOptions)
    |> Encoding.UTF8.GetBytes

// ─── Audit-event payloads ────────────────────────────────────────

/// Persisted audit-event payloads use `FableConverters` because the
/// admin UI deserialises them via ToolUp.Remoting/SimpleJson.
let private auditJsonOptions = PlatformJson.options

let private toAuditJson (value: 'T) =
    JsonSerializer.Serialize(value, auditJsonOptions)

// ─── Single-attempt HTTP delivery ────────────────────────────────

/// How many characters of a failed delivery's response body the delivery
/// log keeps.
[<Literal>]
let private ExcerptChars = 256

/// The most bytes read from a failed delivery's response body: enough for
/// `ExcerptChars` of four-byte UTF-8 and the one more character that says
/// there was more. Nothing past it is read.
[<Literal>]
let private ExcerptBytes = 1028

/// The first `ExcerptChars` characters of a response body, with an ellipsis
/// when the body ran on, read from at most `ExcerptBytes` bytes of it.
let private readExcerpt (response: HttpResponseMessage) (ct: CancellationToken) : Async<string> = async {
    use! stream = response.Content.ReadAsStreamAsync ct |> Async.AwaitTask
    let buffer = Array.zeroCreate<byte> ExcerptBytes
    let mutable filled = 0
    let mutable ended = false

    while not ended && filled < ExcerptBytes do
        let! n = stream.ReadAsync(buffer, filled, ExcerptBytes - filled, ct) |> Async.AwaitTask

        if n = 0 then ended <- true else filled <- filled + n

    let text = Encoding.UTF8.GetString(buffer, 0, filled)

    return
        if text.Length > ExcerptChars then
            text.Substring(0, ExcerptChars) + "…"
        else
            text
}

/// Run one POST attempt. Returns a `WebhookDeliveryOutcome` —
/// `Success` for any 2xx, `Failure` for everything else (including
/// network errors and timeouts). Never throws.
let private deliverOnce
    (httpClient: HttpClient)
    (sub: WebhookSubscription)
    (signingSecrets: string list)
    (payload: WebhookDeliveryPayload)
    : Async<WebhookDeliveryOutcome> =
    async {
        let body = serialiseOutbound payload
        // Phase 235 / 6d.A — sign with every secret the grace window
        // accepts (current + unexpired previous). The values are resolved
        // from `ISecretStore` by the caller immediately before this call
        // and passed in; the accepted set is evaluated per attempt so a
        // grace window that closes mid-retry-loop drops the old secret.
        let signature = WebhookSignature.headerFor signingSecrets body
        let stopwatch = System.Diagnostics.Stopwatch.StartNew()

        try
            use req = new HttpRequestMessage(HttpMethod.Post, sub.TargetUrl)
            req.Content <- new ByteArrayContent(body)
            req.Content.Headers.ContentType <- Headers.MediaTypeHeaderValue "application/json"
            req.Headers.TryAddWithoutValidation(SignatureHeader, signature) |> ignore

            req.Headers.TryAddWithoutValidation("X-ToolUp-Delivery-Id", payload.DeliveryId.ToString "N")
            |> ignore

            req.Headers.TryAddWithoutValidation("X-ToolUp-Event-Type", payload.Event.EventType)
            |> ignore

            use cts = new CancellationTokenSource(deliveryTimeout)

            // Headers first: the body is the receiver's to size, so it is
            // never buffered whole (a success's is not read at all).
            use! response =
                httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                |> Async.AwaitTask

            stopwatch.Stop()
            let status = int response.StatusCode

            if response.IsSuccessStatusCode then
                return WebhookDeliveryOutcome.Success(status, stopwatch.ElapsedMilliseconds)
            else
                let! excerpt = readExcerpt response cts.Token

                return
                    WebhookDeliveryOutcome.Failure(
                        Some status,
                        $"HTTP {status}: {excerpt}",
                        stopwatch.ElapsedMilliseconds
                    )
        with
        | :? OperationCanceledException ->
            stopwatch.Stop()
            return WebhookDeliveryOutcome.Failure(None, "Timeout", stopwatch.ElapsedMilliseconds)
        | ex ->
            stopwatch.Stop()
            return WebhookDeliveryOutcome.Failure(None, ex.Message, stopwatch.ElapsedMilliseconds)
    }

// ─── Background dispatcher service ───────────────────────────────

/// What every webhook dispatcher is built over.
type WebhookDeps = {
    Registry: IWebhookRegistry
    DeliveryLog: IWebhookDeliveryLog
    EventStore: IEventStore
    /// The delivery client. `compose` builds it over
    /// `WebhookUrlValidator.deliveryHandler`, which follows no redirect and
    /// connects only to an address it classified; a client built any other
    /// way carries neither guarantee.
    HttpClient: HttpClient
    RetryPolicy: WebhookRetryPolicy
    Logger: ILogger
    ActivitySink: IActivitySink
    /// Resolves a subscription's signing secret from encrypted-at-rest
    /// storage immediately before HMAC signing. The subscription blob
    /// carries only a `SecretRef`; the plaintext never lands in blob
    /// storage. Resolved per delivery, never cached beyond the request.
    SecretStore: ISecretStore
    /// Resolved lazily because the limiter is constructed downstream of
    /// the dispatcher in `compose` (it depends on the post-webhook
    /// event-store decorator chain). By the time the `BackgroundService`'s
    /// `ExecuteAsync` runs, compose has populated it.
    GetRateLimiter: unit -> IRateLimiter
    /// The SSRF policy (the operator allowlist from
    /// `ServerConfig.SecurityPosture.WebhookUrlAllowedHosts`), re-applied before
    /// each delivery, as at registration.
    UrlPolicy: WebhookUrlValidator.WebhookUrlPolicy
}

/// The dispatcher's optional collaborators, as one record: a capability is
/// a field, never another construction path.
type WebhookOptions = {
    /// The cross-instance lease for the failure-state read-modify-write
    /// (see the type docstring). `None` is `InProcessDistributedLock.shared`,
    /// the instance `compose` registers when the deployment composes no
    /// other, so a hand-constructed dispatcher and a composed one contend on
    /// one table.
    DistributedLock: IDistributedLock option
}

[<RequireQualifiedAccess>]
module WebhookOptions =

    /// No optional collaborator: the single-instance dispatcher.
    let defaults: WebhookOptions = { DistributedLock = None }

/// `BackgroundService` that owns the in-process dispatch queue and the
/// retry / dead-letter / auto-disable state machine.
///
/// **Single-instance limitation (Phase 9c follow-up).** The queue is
/// in-process; running multiple silos with the same registry would
/// each consume the post-write hook and double-dispatch. Documented
/// in `TECHNICAL_GUIDE.md`; replacing with a durable queue (Akka,
/// Orleans Reminders, EventGrid) is the Phase 9c migration path.
///
/// **There is no mutual exclusion around DELIVERY or RETRY, and that is
/// intended.** `ExecuteAsync` dequeues an event and starts its
/// fan-out without awaiting, so deliveries to independent subscriptions
/// never head-of-line-block each other and a subscription whose endpoint
/// is timing out through its whole retry ladder cannot stall the queue
/// for every other subscriber; pacing is the retry loop's own
/// `Async.Sleep`. So this dispatcher holds no delivery-path
/// `SemaphoreSlim` to migrate onto `IDistributedLock` — a spec that
/// assumes one is describing a different subsystem. What multi-instance
/// operation needs for the DELIVERY half is the durable queue above (so
/// one replica owns an event) rather than a lease over a lock this file
/// does not take; `MultiInstanceAdminCoherenceValidator` warns when
/// `ReplicaCount > 1` and webhooks are composed.
///
/// **The FAILURE-STATE half is different, and Phase 16a leases it.** The
/// retry ladder's terminal step is a read-modify-write over shared,
/// blob-backed subscription state: read `ConsecutiveFailures` from the
/// snapshot this delivery started with, write `n + 1`, and flip the
/// subscription to `Disabled` (plus one `WebhookSubscriptionAutoDisabled`
/// audit row) when the threshold is crossed. `IWebhookRegistry` documents
/// that surface as last-write-wins, so two deliveries whose ladders end
/// concurrently — two events to the same failing subscription on one
/// replica, or the same subscription reached from two `WorkerOnly` /
/// `DispatcherOnly` silos — both read `n` and both write `n + 1`. The
/// counter stalls, so a persistently-failing receiver is never
/// auto-disabled; and when the threshold IS crossed by both, the
/// auto-disable fires TWICE, emitting two audit rows for one transition.
/// That is the same class `BlobBackedPlatformAdminStore`'s write lock was
/// migrated for in Phase 9i, so it takes the same shape here: a lease on
/// the injected `IDistributedLock`, with the counter re-read INSIDE the
/// lease so the increment is against current state rather than the
/// dispatch-time snapshot (the job scheduler's `dispatchFrom` re-reads
/// for the same reason).
///
/// This leases the failure-state transition, **not tick election**, which
/// is the scheduler's own (chapter 13).
type WebhookDispatcherService internal (deps: WebhookDeps, options: WebhookOptions) =
    inherit BackgroundService()

    let registry = deps.Registry
    let deliveryLog = deps.DeliveryLog
    let eventStore = deps.EventStore
    let httpClient = deps.HttpClient
    let retryPolicy = deps.RetryPolicy
    let logger = deps.Logger
    let activitySink = deps.ActivitySink
    let secretStore = deps.SecretStore
    let getRateLimiter = deps.GetRateLimiter
    let urlPolicy = deps.UrlPolicy

    /// The lease seam for the failure-state critical section.
    let failureStateLock =
        options.DistributedLock |> Option.defaultValue InProcessDistributedLock.shared

    /// Lock id for one subscription's failure-state transition.
    /// Namespaced (GP 12 rule 5 promises no ordering across ids, so a
    /// shared store must not let two subsystems collide) and keyed by
    /// scope AND subscription id: the same `Guid` in another scope is a
    /// different subscription, and two subscriptions in one scope must
    /// not serialise against each other.
    let failureStateLockId (sub: WebhookSubscription) =
        sprintf "toolup:webhook-failure-state:%s:%O" sub.ScopeId sub.SubscriptionId

    /// Lease TTL for a failure-state hold. Deliberately SHORT relative to
    /// the scheduler's one-hour dispatch lease, because the critical
    /// section is different in kind: two or three registry round-trips
    /// with no `Async.Sleep` inside it, taken *after* the retry ladder has
    /// already finished. A minute is generous for that and still reclaims
    /// promptly from a holder that died mid-transition.
    let failureStateLeaseTtl = TimeSpan.FromMinutes 1.0

    /// Run `body` holding the subscription's failure-state lease.
    /// `withLease` waits for the lease, releases on every exit path
    /// including exceptions, and re-raises with the stack intact.
    ///
    /// **Waiting rather than skipping is the correct branch here**, and it
    /// is the opposite of what a tick-election call site wants. A loser
    /// that skipped would DROP its increment, which is the very
    /// lost-update this lease exists to prevent; the scheduler's
    /// `dispatchFrom` waits for the same reason. Fail-fast `TryAcquire`
    /// belongs where the losing caller has nothing left to do.
    let withFailureStateLease (sub: WebhookSubscription) (body: unit -> Async<'T>) : Async<'T> =
        DistributedLock.withLease failureStateLock (failureStateLockId sub) failureStateLeaseTtl (fun _lease -> body ())

    /// Phase 1025 — every event fan-out in flight. Each is started through
    /// `Background.start`, so a fan-out that throws (the registry's
    /// `ListSubscriptions` store IO failing is the observed instance) is
    /// logged and that one event's fan-out is lost, rather than taking the
    /// host down; `StopAsync` cancels the set and waits for it within the
    /// host's shutdown window.
    let fanOuts = Background.DrainSet()

    /// `Wait`, not `DropWrite`: under `DropWrite` a full channel's
    /// `TryWrite` still answers `true` (it discards the item it was handed),
    /// so `Dispatch` could never see the queue was full and a dropped event
    /// vanished unlogged. `Dispatch` only ever calls `TryWrite`, which never
    /// waits, so `Wait` changes nothing but the answer: `false` when full.
    let queue =
        Channel.CreateBounded<DispatchTask>(
            BoundedChannelOptions(QueueCapacity, FullMode = BoundedChannelFullMode.Wait, SingleReader = true)
        )

    /// Phase 1064 — delivery-log writes that answered `Error`.
    let deliveryLogWriteFailures = ref 0L

    /// Record one attempt in the delivery log, adding a row that was not
    /// written to `errors` — the delivery path's own list, which it hands
    /// back to `reportDispatchErrors` when it ends.
    let recordInto (errors: ResizeArray<WebhookDispatchError>) (scopeId: string) (delivery: WebhookDelivery) = async {
        match! recordDelivery deliveryLog scopeId delivery with
        | Ok() -> ()
        | Error error -> errors.Add error
    }

    let emitAudit (scopeId: string) (eventType: string) (payload: 'T) = async {
        let failed (detail: string) (ex: exn option) =
            logger.Error(
                $"[WebhookDispatcher] event=audit_write_failed eventType={eventType} payloadType={typeof<'T>.Name} scope={scopeId}{detail}",
                ex
            )

        try
            let evt = Events.create scopeId SourceModule eventType (toAuditJson payload)

            match! eventStore.Write evt with
            | Ok() -> ()
            | Error error -> failed $": {EventStoreError.describe error}" None
        with ex ->
            failed "" (Some ex)
    }

    /// Phase 6d.A — resolve one signing-secret VALUE from `ISecretStore`,
    /// falling back to the legacy inline value when the ref is unset (a
    /// pre-migration blob) or the store has no entry for it (defensive —
    /// e.g. a blob rewritten with a ref before the secret write landed).
    /// Never caches the resolved value.
    let resolveRefOrInline (reference: string) (inlineValue: string option) : Async<string option> = async {
        if String.IsNullOrEmpty reference then
            return inlineValue
        else
            let! resolved = secretStore.GetSecret(WebhookSecretRef.Scope, WebhookSecretRef.keyOf reference)

            match resolved with
            | Some _ -> return resolved
            | None -> return inlineValue
    }

    /// Resolve the current + grace-window-previous signing secrets for a
    /// subscription (Phase 6d.A). Returns `(current, previous)`; `current`
    /// is `None` only for a structurally-broken subscription (no ref, no
    /// inline value). Emits one `WebhookSecretAccessed` audit row per
    /// resolve for forensic completeness — never carrying a secret value.
    let resolveSigningSecrets (sub: WebhookSubscription) : Async<string option * string option> = async {
        let! current = resolveRefOrInline sub.SecretRef sub.Secret

        let! previous = resolveRefOrInline (sub.PreviousSecretRef |> Option.defaultValue "") sub.PreviousSecret

        do!
            emitAudit sub.ScopeId WebhookEventTypes.SecretAccessed {|
                SubscriptionId = sub.SubscriptionId
                SecretRef = sub.SecretRef
                GraceWindowSecretPresent = Option.isSome previous
            |}

        return current, previous
    }

    /// The signing secret VALUES a delivery at instant `now` should carry:
    /// always the resolved current secret, plus the grace-window previous
    /// secret while `PreviousSecretExpiresAt` is unexpired. Current-first,
    /// mirroring `WebhookSubscription.acceptedSecretRefs`.
    let acceptedSecretsAt
        (now: DateTime)
        (sub: WebhookSubscription)
        (current: string)
        (previous: string option)
        : string list =
        match previous, sub.PreviousSecretExpiresAt with
        | Some p, Some expiresAt when now < expiresAt -> [ current; p ]
        | _ -> [ current ]

    /// Run the retry loop for one subscription/event pair. Records
    /// every attempt to the delivery log; on dead-letter emits a
    /// `WebhookDeliveryFailed` audit event and bumps
    /// `ConsecutiveFailures`; flips the subscription to `Disabled`
    /// (and emits `WebhookSubscriptionAutoDisabled`) once
    /// `DisableAfterConsecutiveFailures` is hit.
    let runDeliveryInner (errors: ResizeArray<WebhookDispatchError>) (sub: WebhookSubscription) (event: ModuleEvent) = async {
        let recordDelivery = recordInto errors

        // Phase 6d.A — resolve the signing secret(s) from ISecretStore ONCE
        // per delivery (audited), then re-derive the accepted set per
        // attempt from the resolved values so a grace window that closes
        // mid-retry-loop still drops the old secret without a second store
        // read. A structurally-broken subscription (no ref, no inline
        // value) can't be signed — dead-letter it with a clear reason.
        let! currentSecretOpt, previousSecretOpt = resolveSigningSecrets sub

        match currentSecretOpt with
        | None ->
            let err =
                "no signing secret resolvable — SecretRef points at no ISecretStore entry and no legacy inline secret is present"

            do!
                recordDelivery sub.ScopeId {
                    DeliveryId = Guid.NewGuid()
                    SubscriptionId = sub.SubscriptionId
                    EventId = Some event.Id
                    Attempt = 1
                    AttemptedAt = DateTime.UtcNow
                    Outcome = WebhookDeliveryOutcome.DeadLettered err
                }

            do!
                emitAudit sub.ScopeId WebhookEventTypes.DeliveryFailed {|
                    SubscriptionId = sub.SubscriptionId
                    EventId = event.Id
                    EventType = event.EventType
                    FinalError = err
                |}

            logger.Error(
                $"[WebhookDispatcher] event=secret_unresolvable subscriptionId={sub.SubscriptionId} scope={sub.ScopeId}: {err}",
                None
            )
        | Some currentSecret ->

            let mutable attempt = 1
            let mutable finalOutcome = WebhookDeliveryOutcome.DeadLettered "no attempts run"

            // Phase 9l — child activity per (subscription, event) pair so
            // the trace tree shows one webhook delivery span (including
            // every retry) under whichever ancestor wrote the event. The
            // delivery span covers the full retry loop so an OTel viewer
            // shows "webhook foo: 3 attempts, 4.2s" as one node rather
            // than three independent dispatches.
            let deliveryActivityOpt =
                activitySink.StartActivity(sprintf "webhook %s" event.EventType, None)

            // Phase 9v — `Refused` from the limiter is a platform-side
            // throttling decision, not a receiver-health signal. Distinguish
            // it from delivery failures so the post-loop dead-letter path
            // can skip the ConsecutiveFailures bump and auto-disable (a
            // healthy receiver shouldn't get auto-disabled because the
            // operator's long-window quota happened to be exhausted).
            let mutable wasRateLimitRefused = false

            try
                while attempt <= retryPolicy.MaxAttempts do
                    let delay = WebhookRetryPolicy.delayFor retryPolicy attempt

                    if delay > TimeSpan.Zero then
                        do! Async.Sleep delay

                    let payload: WebhookDeliveryPayload = {
                        DeliveryId = Guid.NewGuid()
                        SubscriptionId = sub.SubscriptionId
                        Event = event
                        DeliveredAt = DateTime.UtcNow
                        Attempt = attempt
                    }

                    // Phase 9v — gate per outbound POST on `IRateLimiter`.
                    // `Proceed` / `DelayedBy` (held inside `Wait` until the
                    // short window opens up) admit the delivery normally;
                    // `Refused` (long-window quota exhausted) records a
                    // failure row and exits the retry loop — retries inside
                    // the same window would only re-refuse.
                    let! rateLimitDecision = (getRateLimiter ()).Wait(rateLimitKeyFor sub)

                    match rateLimitDecision with
                    | Refused reason ->
                        let outcome =
                            WebhookDeliveryOutcome.Failure(None, sprintf "Rate-limit refused: %s" reason, 0L)

                        do!
                            recordDelivery sub.ScopeId {
                                DeliveryId = payload.DeliveryId
                                SubscriptionId = sub.SubscriptionId
                                EventId = Some event.Id
                                Attempt = attempt
                                AttemptedAt = payload.DeliveredAt
                                Outcome = outcome
                            }

                        finalOutcome <- outcome
                        wasRateLimitRefused <- true
                        attempt <- retryPolicy.MaxAttempts + 1 // exit
                    | Proceed
                    | DelayedBy _ ->
                        // Accepted signing set evaluated at this attempt's
                        // delivery instant (grace window may close mid-loop).
                        let signingSecrets =
                            acceptedSecretsAt payload.DeliveredAt sub currentSecret previousSecretOpt

                        let! outcome = deliverOnce httpClient sub signingSecrets payload

                        do!
                            recordDelivery sub.ScopeId {
                                DeliveryId = payload.DeliveryId
                                SubscriptionId = sub.SubscriptionId
                                EventId = Some event.Id
                                Attempt = attempt
                                AttemptedAt = payload.DeliveredAt
                                Outcome = outcome
                            }

                        finalOutcome <- outcome

                        match outcome with
                        | WebhookDeliveryOutcome.Success _ ->
                            // Reset the consecutive-failure counter on success
                            // so a recovered receiver flips the subscription
                            // back out of the auto-disable trigger zone.
                            //
                            // Phase 16a — the outer guard reads the
                            // dispatch-time snapshot and stays OUTSIDE the
                            // lease deliberately: a healthy subscription
                            // (the overwhelming majority of deliveries) is
                            // already at 0 and must not pay an acquire, a
                            // re-read, or a write for a no-op (GP 13). A
                            // stale `0` that races an increment is caught
                            // by the NEXT failure's re-read inside the
                            // lease, which is the only place the counter is
                            // ever derived from.
                            if sub.ConsecutiveFailures > 0 then
                                do!
                                    withFailureStateLease sub (fun () -> async {
                                        let! fresh = registry.GetSubscription(sub.ScopeId, sub.SubscriptionId)

                                        match fresh with
                                        | Some f when f.ConsecutiveFailures > 0 ->
                                            let! _ =
                                                registry.SetConsecutiveFailures(sub.ScopeId, sub.SubscriptionId, 0)

                                            ()
                                        | _ -> ()
                                    })

                            attempt <- retryPolicy.MaxAttempts + 1 // exit
                        | _ -> attempt <- attempt + 1

                match finalOutcome with
                | WebhookDeliveryOutcome.Success _ -> return ()
                | _ ->
                    // Dead-letter: record one more row marking the terminal
                    // state and emit the audit event. Then update the
                    // consecutive-failure counter and possibly auto-disable.
                    let finalError =
                        match finalOutcome with
                        | WebhookDeliveryOutcome.Failure(_, msg, _) -> msg
                        | _ -> "unknown"

                    do!
                        recordDelivery sub.ScopeId {
                            DeliveryId = Guid.NewGuid()
                            SubscriptionId = sub.SubscriptionId
                            EventId = Some event.Id
                            Attempt = retryPolicy.MaxAttempts
                            AttemptedAt = DateTime.UtcNow
                            Outcome = WebhookDeliveryOutcome.DeadLettered finalError
                        }

                    do!
                        emitAudit sub.ScopeId WebhookEventTypes.DeliveryFailed {|
                            SubscriptionId = sub.SubscriptionId
                            EventId = event.Id
                            EventType = event.EventType
                            FinalError = finalError
                        |}

                    // Phase 9v — rate-limit refusals don't count toward
                    // auto-disable. The substrate already emitted its own
                    // `RateLimitRefused` audit row from inside `Wait`, so
                    // the operator has visibility into the throttle event
                    // without the subscription being penalised.
                    if not wasRateLimitRefused then
                        // Phase 16a — read-modify-write over shared
                        // subscription state, held under the
                        // subscription's failure-state lease. Both halves
                        // are inside it: the counter is RE-READ here
                        // rather than derived from `sub` (the
                        // dispatch-time snapshot, by now as old as the
                        // whole retry ladder), and the auto-disable
                        // decision is made from the value this delivery
                        // actually wrote. Outside the lease the two
                        // concurrent ladders described on the type both
                        // read `n`, both write `n + 1`, and the counter
                        // never reaches the threshold.
                        do!
                            withFailureStateLease sub (fun () -> async {
                                let! fresh = registry.GetSubscription(sub.ScopeId, sub.SubscriptionId)

                                // A subscription deleted while its ladder
                                // ran has no state to advance. Its absence
                                // is not an error — `DeleteSubscription`
                                // is idempotent by contract — so this is
                                // silent, matching how the delivery paths
                                // already treat a vanished target.
                                match fresh with
                                | None -> ()
                                | Some current ->
                                    let newCount = current.ConsecutiveFailures + 1

                                    let! _ = registry.SetConsecutiveFailures(sub.ScopeId, sub.SubscriptionId, newCount)

                                    // The status re-read makes the
                                    // auto-disable idempotent as well as
                                    // exclusive: a subscription an admin
                                    // (or a lease-holder ahead of us)
                                    // already moved out of `Active` must
                                    // not be re-disabled, and must not
                                    // emit a second
                                    // `SubscriptionAutoDisabled` row for
                                    // one transition.
                                    if
                                        newCount >= retryPolicy.DisableAfterConsecutiveFailures
                                        && current.Status = WebhookStatus.Active
                                    then
                                        let! _ =
                                            registry.UpdateStatus(
                                                sub.ScopeId,
                                                sub.SubscriptionId,
                                                WebhookStatus.Disabled
                                            )

                                        do!
                                            emitAudit sub.ScopeId WebhookEventTypes.SubscriptionAutoDisabled {|
                                                SubscriptionId = sub.SubscriptionId
                                                ConsecutiveFailures = newCount
                                            |}
                            })
            finally
                deliveryActivityOpt |> Option.iter _.Dispose()
    }

    /// SSRF re-validation wrapper around `runDeliveryInner`. A host that
    /// resolved to a public IP at registration may since have been repointed
    /// at 127.0.0.1 / 169.254.169.254 (cloud IMDS); re-resolving and
    /// re-classifying here refuses it before any attempt. A name repointed
    /// between this check and the connection is refused by the delivery
    /// transport's own connect step (`WebhookUrlValidator.deliveryHandler`),
    /// which counts as a failed attempt. A refusal here dead-letters immediately
    /// (re-resolution would only re-fail) and emits the standard DeliveryFailed
    /// audit; it does NOT bump ConsecutiveFailures — a platform-side block is
    /// not a receiver-health signal (mirrors the rate-limit-refused treatment).
    ///
    /// Answers the `WebhookDispatchError`s the delivery met on its way —
    /// the delivery-log rows it could not write.
    let runDelivery (sub: WebhookSubscription) (event: ModuleEvent) = async {
        let errors = ResizeArray<WebhookDispatchError>()
        let recordDelivery = recordInto errors

        match WebhookUrlValidator.check urlPolicy sub.TargetUrl with
        | Ok() -> do! runDeliveryInner errors sub event
        | Error refusal ->
            let blocked =
                sprintf "SSRF policy refused target at delivery (DNS rebinding guard): %s" refusal.Reason

            do!
                recordDelivery sub.ScopeId {
                    DeliveryId = Guid.NewGuid()
                    SubscriptionId = sub.SubscriptionId
                    EventId = Some event.Id
                    Attempt = 1
                    AttemptedAt = DateTime.UtcNow
                    Outcome = WebhookDeliveryOutcome.DeadLettered blocked
                }

            do!
                emitAudit sub.ScopeId WebhookEventTypes.DeliveryFailed {|
                    SubscriptionId = sub.SubscriptionId
                    EventId = event.Id
                    EventType = event.EventType
                    FinalError = blocked
                |}

            logger.Warn
                $"[WebhookDispatcher] event=ssrf_blocked_at_delivery subscriptionId={sub.SubscriptionId} scope={sub.ScopeId}: {refusal.Detail}"

        return List.ofSeq errors
    }

    /// Match an event against every active subscription in its scope.
    /// Per-scope listing is the cheap path — we don't scan
    /// `ListAllActive` here because the event's scope is already
    /// known.
    let dispatchToScope (event: ModuleEvent) = async {
        let! subs = registry.ListSubscriptions event.ScopeId

        let matches =
            subs
            |> List.filter (fun s -> s.Status = WebhookStatus.Active)
            |> List.filter (WebhookSubscription.acceptsEventType event.EventType)

        // Run each subscription's delivery loop concurrently —
        // independent endpoints shouldn't queue behind each other.
        let! errors = matches |> List.map (fun s -> runDelivery s event) |> Async.Parallel
        reportDispatchErrors logger deliveryLogWriteFailures (errors |> Seq.concat |> List.ofSeq)
    }

    /// Phase 1064 — how many delivery-log writes have answered `Error` since
    /// the dispatcher started. Each one is also logged at Warning with the
    /// `best-effort-write` marker (`reportDispatchErrors`).
    member internal _.DeliveryLogWriteFailures =
        Interlocked.Read(&deliveryLogWriteFailures.contents)

    interface IWebhookDispatcher with
        member _.Dispatch(event) = async {
            if queue.Writer.TryWrite { Event = event } then
                return Ok()
            else
                let dropped =
                    WebhookDispatchError.Dropped(event.ScopeId, event.Id, event.EventType, QueueCapacity)

                reportDispatchErrors logger deliveryLogWriteFailures [ dropped ]

                // Gap audit #7 — emit a structured audit row so the
                // gap is visible in the audit trail when operators
                // query by subscription. Without this row, "why did
                // subscription X miss event Y?" investigations have
                // no signal that the queue was the cause.
                do!
                    emitAudit event.ScopeId "WebhookEventDropped" {|
                        EventId = event.Id
                        EventType = event.EventType
                        SourceModule = event.SourceModule
                        ScopeId = event.ScopeId
                        QueueCapacity = QueueCapacity
                        Reason = "queue_full"
                    |}

                return Error dropped
        }

        member _.TestFire(scopeId, subscriptionId) = async {
            match! registry.GetSubscription(scopeId, subscriptionId) with
            | None -> return Error "Subscription not found."
            | Some sub ->
                let testEvent: ModuleEvent = {
                    Id = Guid.NewGuid()
                    OccurredAt = DateTime.UtcNow
                    ScopeId = sub.ScopeId
                    SourceModule = SourceModule
                    EventType = TestEventType
                    Payload = """{"message":"Test fire from ToolUp admin UI"}"""
                }

                let payload: WebhookDeliveryPayload = {
                    DeliveryId = Guid.NewGuid()
                    SubscriptionId = sub.SubscriptionId
                    Event = testEvent
                    DeliveredAt = DateTime.UtcNow
                    Attempt = 1
                }

                // Phase 9v — gate the test fire on `IRateLimiter` for
                // the same reason production deliveries gate: an admin
                // pressing "Test fire" during a quota-exhausted window
                // should observe the throttle, not burst past it.
                let! rateLimitDecision = (getRateLimiter ()).Wait(rateLimitKeyFor sub)

                // Phase 6d.A — resolve the signing secret(s) from
                // ISecretStore (audited) before the test fire leaves the
                // process, exactly as production deliveries do.
                let! currentSecretOpt, previousSecretOpt = resolveSigningSecrets sub

                let! outcome = async {
                    // Delivery-time SSRF re-validation (same DNS-rebinding guard
                    // as runDelivery) before the test fire leaves the process.
                    match WebhookUrlValidator.check urlPolicy sub.TargetUrl with
                    | Error refusal ->
                        logger.Warn
                            $"[WebhookDispatcher] event=ssrf_blocked_at_test_fire subscriptionId={sub.SubscriptionId} scope={sub.ScopeId}: {refusal.Detail}"

                        return
                            WebhookDeliveryOutcome.Failure(
                                None,
                                sprintf
                                    "SSRF policy refused target at delivery (DNS rebinding guard): %s"
                                    refusal.Reason,
                                0L
                            )
                    | Ok() ->
                        match currentSecretOpt with
                        | None ->
                            return
                                WebhookDeliveryOutcome.Failure(
                                    None,
                                    "no signing secret resolvable — SecretRef points at no ISecretStore entry and no legacy inline secret is present",
                                    0L
                                )
                        | Some currentSecret ->
                            match rateLimitDecision with
                            | Refused reason ->
                                return WebhookDeliveryOutcome.Failure(None, sprintf "Rate-limit refused: %s" reason, 0L)
                            | Proceed
                            | DelayedBy _ ->
                                let signingSecrets =
                                    acceptedSecretsAt payload.DeliveredAt sub currentSecret previousSecretOpt

                                return! deliverOnce httpClient sub signingSecrets payload
                }

                // Record the test-fire row so admins see it in the log
                // (event id None — the synthesised event isn't written
                // to IEventStore, so there's nothing to correlate to).
                // The fire stands whether or not its row is written, so a
                // failed row is reported, not answered.
                let errors = ResizeArray<WebhookDispatchError>()

                do!
                    recordInto errors sub.ScopeId {
                        DeliveryId = payload.DeliveryId
                        SubscriptionId = sub.SubscriptionId
                        EventId = None
                        Attempt = 1
                        AttemptedAt = payload.DeliveredAt
                        Outcome = outcome
                    }

                reportDispatchErrors logger deliveryLogWriteFailures (List.ofSeq errors)

                let result =
                    match outcome with
                    | WebhookDeliveryOutcome.Success(status, latency) -> {
                        DeliveryId = payload.DeliveryId
                        StatusCode = Some status
                        LatencyMs = latency
                        Error = None
                      }
                    | WebhookDeliveryOutcome.Failure(status, error, latency) -> {
                        DeliveryId = payload.DeliveryId
                        StatusCode = status
                        LatencyMs = latency
                        Error = Some error
                      }
                    | WebhookDeliveryOutcome.DeadLettered err -> {
                        DeliveryId = payload.DeliveryId
                        StatusCode = None
                        LatencyMs = 0L
                        Error = Some err
                      }

                return Ok result
        }

    override _.ExecuteAsync(stoppingToken: CancellationToken) =
        // Fire each task without awaiting; deliveries to independent
        // subscriptions shouldn't head-of-line-block each other. The retry
        // loop's own Async.Sleep handles pacing. Phase 1025 — through
        // `Background.start` under `fanOuts`, never a bare `Async.Start`.
        runDequeueLoop
            logger
            queue.Reader
            (fun (task: DispatchTask) ->
                Background.start
                    fanOuts
                    logger
                    $"[WebhookDispatcher] event=dispatch_unhandled eventId={task.Event.Id} eventType={task.Event.EventType} scope={task.Event.ScopeId}: this event's fan-out failed and is lost"
                    (dispatchToScope task.Event))
            stoppingToken

    member private _.StopBase(cancellationToken: CancellationToken) = base.StopAsync cancellationToken

    /// Phase 1025 — cancel, then drain, as `InProcessJobScheduler` does
    /// (Phase 869). Every fan-out in flight observes cancellation through
    /// its async context (a retry ladder's `Async.Sleep` ends at once), the
    /// dequeue loop stops, and the stop then waits for the fan-outs to end
    /// within the host's shutdown window. One that outlives the window is
    /// reported, never waited on past it.
    override this.StopAsync(cancellationToken: CancellationToken) =
        task {
            fanOuts.Cancel()
            do! this.StopBase cancellationToken
            let! drained = fanOuts.WaitAsync cancellationToken

            if not drained then
                logger.Warn(
                    sprintf
                        "[WebhookDispatcher] event=fan_outs_undrained_at_shutdown count=%d — the host's shutdown window closed before these cancelled fan-outs ended"
                        fanOuts.Count
                )
        }
        :> Tasks.Task

// ─── The factory ─────────────────────────────────────────────────

/// The webhook dispatcher over `deps`, with `options`' collaborators. The
/// one way to build one.
let create (deps: WebhookDeps) (options: WebhookOptions) : WebhookDispatcherService =
    new WebhookDispatcherService(deps, options)