namespace ToolUp.Stripe.Server

open System.Collections.Generic

/// Seam for webhook event-id deduplication.
///
/// Stripe delivers webhooks **at least once** — a network blip on the
/// `200` acknowledgement causes redelivery, so the same event id can
/// arrive more than once. The handler claims each event id through this
/// seam; a replay that loses the claim short-circuits to `200` without
/// re-invoking the consumer handler.
///
/// **Single fused operation (`TryClaim`).** A separate
/// `HasSeen` + `Record` pair leaves a check-then-record race a
/// distributed store must close atomically; `TryClaim` returns whether
/// THIS caller won the claim, so the atomicity lives in one method the
/// implementation owns.
///
/// Six-rule portability audit (GP 12) — fully expanded in
/// [the durable-store migration](../../docs/migrations/142-webhook-idempotency-store.md):
///   1. Identity by value      — the event id is a `string`.
///   2. Async at every boundary — `TryClaim` returns `Async<bool>`.
///   3. Retry/supervision as data — no callbacks; the bool is the result.
///   4. Stateless between calls — a claim is derived only from the
///                                event id + backing store; nothing is
///                                assumed to survive in memory between
///                                calls (the durable impl honours this).
///   5. No cross-shard ordering — dedup is per-event-id; no ordering
///                                across event ids is promised.
///   6. Precision at lower bound — n/a (no time semantics).
///
/// **The claim-key namespace.** The keys this store sees are
/// not all Stripe event ids. Two producers share it, and they are kept
/// apart by a prefix convention rather than by hope:
///
///   * `evt_…` — a real Stripe event id, claimed once per delivery by the
///     webhook handler. Unprefixed, because it is Stripe's own id space.
///   * `recon:<customerId>:<status>:<yyyyMMddHH>` — a reconcile-sourced
///     correction (`Reconciliation.idempotencyKey`). A reconcile reads
///     state rather than receiving an event, so it has no event id to
///     claim; the `recon:` prefix keeps the synthesised key out of
///     Stripe's id space, so a correction can never consume a real
///     event's claim or be consumed by one. The trailing UTC-hour bucket
///     is what makes the key claimable more than once: a standing
///     divergence is re-applied hourly, while a burst of ticks inside one
///     hour applies once.
///
/// A third producer adds a third prefix. The rule is only that Stripe's
/// own ids stay unprefixed and everything synthesised is prefixed.
type IWebhookIdempotencyStore =
    /// Atomically claim `eventId`. Returns `true` when THIS caller won
    /// the claim (first time the id is seen); `false` when the id was
    /// already claimed (a replay).
    abstract TryClaim: eventId: string -> Async<bool>

/// The release half of an `IWebhookIdempotencyStore`: drop a claim whose
/// handler failed, so Stripe's retry of that event is processed instead
/// of answered as a replay. The webhook route releases through this when
/// the store implements it; a store that does not keeps the claim, and
/// the route logs the event as lost to retries. Releasing an id that is
/// not claimed is a no-op.
///
/// A process that dies while the handler runs never releases. The
/// in-memory store forgets the claim with the process, so the retry is
/// processed; a durable store keeps it, so it should expire a claim whose
/// handler never finished. A deployment that composes the reconciliation
/// job (`BillingReconciler`) has it correct the subscription state such
/// an event left.
type IWebhookIdempotencyRelease =
    abstract Release: eventId: string -> Async<unit>

/// **Dev-only** in-memory LRU idempotency store — the registered
/// default. Dedup state lives in this process only: it is lost on
/// restart and does not span instances. A multi-instance deployment
/// composes a durable store (see
/// [the durable-store migration](../../docs/migrations/142-webhook-idempotency-store.md)'s
/// `DurableIdempotencyStore`) instead.
///
/// Bounded to `capacity` entries (default 10,000); the oldest claim is
/// evicted when the bound is exceeded, so a long-running process does
/// not grow without limit. Eviction means an event id older than the
/// last `capacity` distinct ids could be reprocessed — acceptable for
/// the dev default; the durable store has no such bound.
type InMemoryIdempotencyStore(?capacity: int) =
    let cap = defaultArg capacity 10_000
    let gate = obj ()
    let seen = Dictionary<string, LinkedListNode<string>>()
    let order = LinkedList<string>()

    interface IWebhookIdempotencyStore with
        member _.TryClaim(eventId: string) : Async<bool> = async {
            return
                lock gate (fun () ->
                    if seen.ContainsKey eventId then
                        false
                    else
                        let node = order.AddLast eventId
                        seen[eventId] <- node

                        if seen.Count > cap then
                            let oldest = order.First

                            if not (isNull oldest) then
                                order.RemoveFirst()
                                seen.Remove oldest.Value |> ignore

                        true)
        }

    interface IWebhookIdempotencyRelease with
        member _.Release(eventId: string) : Async<unit> = async {
            lock gate (fun () ->
                match seen.TryGetValue eventId with
                | true, node ->
                    order.Remove node
                    seen.Remove eventId |> ignore
                | _ -> ())
        }