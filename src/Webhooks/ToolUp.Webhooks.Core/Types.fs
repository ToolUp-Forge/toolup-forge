namespace ToolUp.Webhooks

/// Encoding of the signature value on the wire.
type SignatureEncoding =
    /// Lower-case hex (Stripe, GitHub `sha256=` hex, most SaaS).
    | HexLower
    /// Base64 (Shopify, some Slack-style schemes).
    | Base64

/// How the signed payload bytes are assembled before HMAC.
type SignedPayload =
    /// HMAC over the raw request body only (GitHub, Shopify, most SaaS).
    | BodyOnly
    /// HMAC over `"{timestamp}.{body}"` (Stripe-style). Requires a
    /// timestamp source.
    | TimestampDotBody

/// Where the freshness timestamp is read from.
type TimestampSource =
    /// No timestamp; freshness is not checked.
    | NoTimestamp
    /// A dedicated header carrying a unix-seconds integer.
    | TimestampHeader of header: string
    /// Embedded in the signature header as a `t=` element alongside the
    /// signature element (Stripe-style `t=...,v1=...`).
    | EmbeddedInSignatureHeader

/// Vendor-neutral HMAC-SHA256 verification scheme expressed entirely as
/// data — a deployment configures one of these per integration rather
/// than re-rolling signature code. Covers the two dominant shapes:
/// simple `HMAC(body)` in a header (optionally with a separate
/// timestamp header for freshness) and Stripe-style `t=,v1=`.
type WebhookScheme = {
    /// Header carrying the signature (e.g. `Stripe-Signature`,
    /// `X-Hub-Signature-256`).
    SignatureHeader: string
    /// For `EmbeddedInSignatureHeader`: the comma-separated element key
    /// holding the signature value (e.g. `"v1"`). Ignored for the
    /// simple shape. The timestamp element is always `"t"` (Stripe).
    SignatureElementKey: string
    /// Literal prefix stripped from the signature value before compare
    /// (e.g. `"sha256="`). `None` = no prefix.
    SignaturePrefix: string option
    Encoding: SignatureEncoding
    SignedPayload: SignedPayload
    Timestamp: TimestampSource
    /// Freshness window in seconds; `None` disables the drift check.
    MaxDriftSeconds: int64 option
    /// Header carrying the provider's delivery / event id, surfaced on
    /// `VerifiedWebhook.EventId` for correlation. Naming one also turns
    /// on redelivery dedup in the route; the dedup key is then the
    /// digest of the signed body (`WebhookVerifier.dedupKey`), never this
    /// header's value, because no scheme signs the header: a captured
    /// delivery re-sent under a fresh id must still read as a replay.
    /// `None` = no route-level dedup.
    EventIdHeader: string option
}

module WebhookScheme =
    /// Stripe-style: `Stripe-Signature: t=...,v1=<hex>`, payload
    /// `t.body`, 5-minute window. Pass the `Stripe-Signature` header.
    let stripeStyle: WebhookScheme = {
        SignatureHeader = "Stripe-Signature"
        SignatureElementKey = "v1"
        SignaturePrefix = None
        Encoding = HexLower
        SignedPayload = TimestampDotBody
        Timestamp = EmbeddedInSignatureHeader
        MaxDriftSeconds = Some 300L
        EventIdHeader = None
    }

    /// GitHub-style: `X-Hub-Signature-256: sha256=<hex>` over the raw
    /// body, no timestamp, dedup by the `X-GitHub-Delivery` header.
    let gitHubStyle: WebhookScheme = {
        SignatureHeader = "X-Hub-Signature-256"
        SignatureElementKey = ""
        SignaturePrefix = Some "sha256="
        Encoding = HexLower
        SignedPayload = BodyOnly
        Timestamp = NoTimestamp
        MaxDriftSeconds = None
        EventIdHeader = Some "X-GitHub-Delivery"
    }

    /// Refuse a scheme whose freshness timestamp the signature does not
    /// cover: a `TimestampHeader` with a `BodyOnly` payload lets anyone
    /// who captured a delivery re-send it with a fresh timestamp, so its
    /// freshness window protects nothing. Such a scheme uses
    /// `TimestampDotBody` (the timestamp is signed) or `NoTimestamp`
    /// (no freshness is claimed). `WebhookRoutes.routes` applies this at
    /// compose. The delivery id is never signed and needs no refusal:
    /// the route keys dedup on the signed body instead (see
    /// `EventIdHeader`).
    let validate (scheme: WebhookScheme) : Result<unit, string> =
        match scheme.Timestamp, scheme.SignedPayload with
        | TimestampHeader header, BodyOnly ->
            Error(
                sprintf
                    "the timestamp header '%s' is outside the signature (BodyOnly payload), so a captured delivery can be replayed with a fresh timestamp; sign it with TimestampDotBody or use NoTimestamp"
                    header
            )
        | _ -> Ok()

/// A signature-verified, in-window inbound webhook ready for dispatch.
type VerifiedWebhook = {
    /// Integration kind (the registry key), taken from the route.
    Kind: string
    /// The raw request body (verified intact).
    Body: string
    /// The freshness timestamp, when the scheme supplied one.
    Timestamp: int64 option
    /// The provider's delivery / event id from `EventIdHeader`, when
    /// present. Read from an unsigned header: correlation only, never a
    /// dedup or authorisation key.
    EventId: string option
}

/// A handler's verdict on a verified delivery.
type WebhookAck =
    /// Processed (or accepted for async processing). Route returns 200.
    | Acknowledged
    /// Deliberately not acted on (e.g. an event type this handler
    /// ignores). Still a 200 — the delivery was valid, just a no-op.
    | Ignored of reason: string

/// A registered receiver for one integration `Kind`. Stateless between
/// invocations (GP 12 rule 4): all state arrives in the `VerifiedWebhook`,
/// so a distributed dispatcher can host it.
type IInboundWebhookHandler =
    /// The integration kind this handler receives (the route segment +
    /// registry key). Identity by value (GP 12 rule 1).
    abstract Kind: string
    /// Handle a verified delivery. Async at the boundary (rule 2).
    abstract Handle: VerifiedWebhook -> Async<WebhookAck>

/// Idempotent dedup seam. `TryClaim` returns `true` the first time a
/// `(kind, key)` pair is seen and `false` while it is claimed, so the
/// route acks a redelivery without re-invoking the handler. A claim is
/// kept only once the delivery is handled: when the handler throws, the
/// route calls `Release`, so the provider's retry is processed rather
/// than answered as a replay. A process that dies while the handler runs
/// never releases. An in-process store forgets the claim with the process,
/// so the retry is processed; a durable store keeps it, so it should
/// expire a claim whose handler never finished, or the delivery is
/// answered as a replay on every retry. Stateless between calls (GP 12
/// rule 4) — a distributed impl may serve successive calls from
/// different nodes.
type IWebhookDedupStore =
    abstract TryClaim: kind: string * eventId: string -> Async<bool>
    /// Drop a claim this caller won, so the pair can be claimed again.
    /// Releasing a pair that is not claimed is a no-op.
    abstract Release: kind: string * eventId: string -> Async<unit>