# Migration: an inbound webhook is claimed only once it is handled

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for an implementer of `IWebhookDedupStore`, for an exhaustive match on `WebhookError`, and for a deployment whose signing secret is under 32 bytes; additive for the Stripe webhook.

**Consumer action:** a custom `IWebhookDedupStore` adds `Release`. A custom Stripe
`IWebhookIdempotencyStore` should also implement `IWebhookIdempotencyRelease`. A generic scheme
that pairs a `TimestampHeader` with a `BodyOnly` payload is refused when the route is composed.

## Why

Both inbound routes claimed an event before the handler ran and never gave the claim back. When a
handler failed, the route answered 500 and the provider retried, but the retry was answered
"ok (replay)" and the event was never processed. The generic route also keyed dedup on an unsigned
id header, so a captured delivery sent again under a fresh id was processed again. A
`TimestampHeader` read beside a `BodyOnly` payload left the freshness timestamp unsigned.

## What moved

- `IWebhookDedupStore` gains `Release: kind * eventId -> Async<unit>`. `InMemoryWebhookDedupStore`
  implements it. When the handler throws, `WebhookRoutes.routes` releases the claim and answers
  `500 "handler error"`, so the retry is processed.
- The generic route's dedup key is `WebhookVerifier.dedupKey`: `sha256:` and the digest of the
  signed body. It never uses the `EventIdHeader` value. Naming an `EventIdHeader` still turns route
  dedup on. `VerifiedWebhook.EventId` is still filled from the header, for correlation only. Two
  distinct deliveries with byte-identical bodies now dedup against each other.
- `WebhookScheme.validate` refuses `TimestampHeader` with `BodyOnly`, and `WebhookRoutes.routes`
  throws `ArgumentException` at compose for such a scheme. Use `TimestampDotBody` so the signature
  covers the timestamp, or `NoTimestamp`.
- Stripe: the new `IWebhookIdempotencyRelease` (`Release: eventId -> Async<unit>`) sits beside
  `IWebhookIdempotencyStore`, and `InMemoryIdempotencyStore` implements both. When the handler
  returns `Error` or throws, the route releases the claim if the store implements the release
  interface. If it does not, the route keeps the claim and logs that Stripe's retry will be answered
  as a replay. `DurableIdempotencyStore` does not implement the release interface yet.

## What to change

`WebhookVerifier.verifyWith` now refuses a signing secret under 32 bytes (UTF-8) with the new
`WebhookError.SecretTooShort`, before any signature is computed, and `WebhookRoutes.routes`
answers it with a 500 logged at Error, never a 401 or 400 that blames the sender. A deployment
whose secret is shorter fails every delivery until it rotates to a secret of 32 bytes or more. An
exhaustive match on `WebhookError` adds the case. Base64 signatures are now compared
byte-for-byte; hex signatures are still compared without regard to case.

## A process that dies mid-handler

A claim held by a process that dies before its handler returns is never released. The in-memory
stores lose the claim with the process, so the provider's retry is processed. A durable store keeps
the claim, so the retry is answered as a replay. Such a store should expire a claim whose handler
never finished. For Stripe, the reconciliation job corrects the subscription state a lost event left.

## The consumer edit

```fsharp skip=fragment
type MyDedupStore(...) =
    interface IWebhookDedupStore with
        member _.TryClaim(kind, key) = ...
        member _.Release(kind, key) = ... // delete the claim; a no-op when absent
```
