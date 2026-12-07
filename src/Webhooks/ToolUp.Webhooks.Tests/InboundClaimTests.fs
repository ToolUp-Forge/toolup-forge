module ToolUp.Webhooks.Tests.InboundClaimTests

// An inbound delivery is claimed only once it is handled: a handler that
// fails releases its claim, so the provider's retry is processed exactly
// once; the dedup key is the signed body, never an unsigned id header; and
// a scheme whose timestamp the signature does not cover is refused at
// compose. Both inbound routes are pinned: the generic receiver and the
// Stripe webhook.

open System
open System.Security.Cryptography
open System.Text
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Primitives
open Expecto
open ToolUp.Webhooks
open ToolUp.Webhooks.Server
open ToolUp.Stripe.Server

let private hexHmac (secret: string) (payload: string) : string =
    use h = new HMACSHA256(Encoding.UTF8.GetBytes secret)
    Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes payload)).ToLowerInvariant()

let private services =
    lazy (ServiceCollection().AddLogging().BuildServiceProvider() :> IServiceProvider)

/// Run one POST through `handler`; `(status, responseBody)`. The request and
/// response bodies are in-memory streams: nothing here touches the tree.
let private invoke (handler: Giraffe.Core.HttpHandler) (path: string) (headers: (string * string) list) (body: string) =
    let ctx = DefaultHttpContext()
    ctx.RequestServices <- services.Force()
    ctx.Request.Method <- "POST"
    ctx.Request.Path <- PathString path

    for name, value in headers do
        ctx.Request.Headers[name] <- StringValues value

    ctx.Request.Body <- new IO.MemoryStream(Encoding.UTF8.GetBytes body)
    let responseBody = new IO.MemoryStream()
    ctx.Response.Body <- responseBody

    handler (fun c -> Task.FromResult(Some c)) ctx
    |> Async.AwaitTask
    |> Async.RunSynchronously
    |> ignore

    ctx.Response.StatusCode, Encoding.UTF8.GetString(responseBody.ToArray())

// ── the generic receiver ─────────────────────────────────────────────

let private genericSecret = "generic-inbound-secret-of-32-bytes!"

/// A handler that throws on its first `failures` deliveries, then
/// acknowledges; counts every call and every acknowledgement.
type private FlakyHandler(failures: int) =
    let mutable calls = 0
    let mutable handled = 0
    member _.Calls = calls
    member _.Handled = handled

    interface IInboundWebhookHandler with
        member _.Kind = "github"

        member _.Handle _ = async {
            calls <- calls + 1

            if calls <= failures then
                return failwith "downstream unavailable"
            else
                handled <- handled + 1
                return Acknowledged
        }

let private genericRoutes (handler: IInboundWebhookHandler) =
    WebhookRoutes.routes
        WebhookScheme.gitHubStyle
        (fun _ -> async { return Some genericSecret })
        (InMemoryWebhookDedupStore())
        (WebhookRegistry.ofList [ handler ])

let private postGeneric routes (deliveryId: string) (body: string) =
    invoke
        routes
        "/webhooks/github"
        [
            "X-Hub-Signature-256", "sha256=" + hexHmac genericSecret body
            "X-GitHub-Delivery", deliveryId
        ]
        body

// ── the Stripe webhook ───────────────────────────────────────────────

let private stripeConfig: StripeConfig = {
    WebhookSecret = "whsec_inbound_claim_32_byte_minimum"
    ApiKey = "sk_test_unused"
}

let private stripeBody (eventId: string) =
    sprintf
        """{"id":"%s","type":"customer.subscription.updated","data":{"object":{"id":"sub_1","customer":"cus_1","status":"active"}}}"""
        eventId

let private postStripe routes (body: string) =
    let ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
    let signature = hexHmac stripeConfig.WebhookSecret (sprintf "%d.%s" ts body)
    invoke routes "/" [ "Stripe-Signature", sprintf "t=%d,v1=%s" ts signature ] body

/// A Stripe handler whose first `failures` calls fail through `fail`, then
/// succeed; counts every call and every success.
let private flakyStripe (failures: int) (fail: unit -> Result<unit, string>) =
    let calls = ref 0
    let handled = ref 0

    let handler _ (_: HttpContext) = task {
        calls.Value <- calls.Value + 1

        if calls.Value <= failures then
            return fail ()
        else
            handled.Value <- handled.Value + 1
            return Ok()
    }

    handler, calls, handled

/// A store that claims and cannot release: only the seam's first half.
type private ClaimOnlyStore() =
    let inner = InMemoryIdempotencyStore() :> IWebhookIdempotencyStore

    interface IWebhookIdempotencyStore with
        member _.TryClaim eventId = inner.TryClaim eventId

let tests =
    testList "InboundClaim (Phase 1297)" [
        test "generic: a failed handler's delivery is processed on retry, exactly once" {
            let handler = FlakyHandler 1
            let routes = genericRoutes handler
            let body = """{"action":"opened","number":1}"""

            Expect.equal (postGeneric routes "d-1" body) (500, "handler error") "the failed delivery is a 500"
            Expect.equal (postGeneric routes "d-1" body) (200, "ok") "the provider's retry is processed"
            Expect.equal (postGeneric routes "d-1" body) (200, "ok (replay)") "a later redelivery is a replay"
            Expect.equal handler.Calls 2 "the handler ran for the failure and the retry, never the replay"
            Expect.equal handler.Handled 1 "the event was handled exactly once"
        }

        test "generic: a configured secret under 32 bytes is a 500, never blamed on the sender" {
            let handler = FlakyHandler 0
            let shortSecret = String('k', 31)

            let routes =
                WebhookRoutes.routes
                    WebhookScheme.gitHubStyle
                    (fun _ -> async { return Some shortSecret })
                    (InMemoryWebhookDedupStore())
                    (WebhookRegistry.ofList [ handler ])

            let body = """{"action":"opened","number":9}"""

            let response =
                invoke
                    routes
                    "/webhooks/github"
                    [
                        "X-Hub-Signature-256", "sha256=" + hexHmac shortSecret body
                        "X-GitHub-Delivery", "d-short"
                    ]
                    body

            Expect.equal (fst response) 500 "a short secret is a deployment misconfiguration"
            Expect.equal handler.Calls 0 "the handler never ran"
        }

        test "generic: a captured delivery re-sent under a fresh delivery id is a replay" {
            let handler = FlakyHandler 0
            let routes = genericRoutes handler
            let body = """{"action":"opened","number":2}"""

            Expect.equal (postGeneric routes "d-original" body) (200, "ok") "the delivery is handled"
            Expect.equal (postGeneric routes "d-forged" body) (200, "ok (replay)") "a fresh unsigned id is no new key"
            Expect.equal handler.Handled 1 "the replay never reached the handler"
        }

        test "generic: the dedup key is the signed body's digest, not the delivery id" {
            let verified id = {
                Kind = "github"
                Body = "{}"
                Timestamp = None
                EventId = Some id
            }

            Expect.equal
                (WebhookVerifier.dedupKey (verified "a"))
                (WebhookVerifier.dedupKey (verified "b"))
                "the unsigned id does not reach the key"

            Expect.stringStarts (WebhookVerifier.dedupKey (verified "a")) "sha256:" "the key names its digest"
        }

        test "generic: a scheme whose timestamp is outside the signature is refused at compose" {
            let unsigned = {
                WebhookScheme.gitHubStyle with
                    Timestamp = TimestampHeader "X-Timestamp"
                    MaxDriftSeconds = Some 300L
            }

            Expect.isError (WebhookScheme.validate unsigned) "a BodyOnly scheme cannot sign its timestamp header"

            Expect.throwsT<ArgumentException>
                (fun () ->
                    WebhookRoutes.routes
                        unsigned
                        (fun _ -> async { return Some genericSecret })
                        (InMemoryWebhookDedupStore())
                        (WebhookRegistry.ofList [ FlakyHandler 0 ])
                    |> ignore)
                "the route refuses the scheme at compose"

            Expect.isOk (WebhookScheme.validate WebhookScheme.gitHubStyle) "the GitHub preset composes"
            Expect.isOk (WebhookScheme.validate WebhookScheme.stripeStyle) "the Stripe preset composes"

            Expect.isOk
                (WebhookScheme.validate {
                    WebhookScheme.stripeStyle with
                        Timestamp = TimestampHeader "X-Timestamp"
                })
                "a timestamp header under TimestampDotBody is signed"
        }

        test "generic: the in-memory dedup store releases a claim" {
            let store = InMemoryWebhookDedupStore() :> IWebhookDedupStore

            let claim () =
                store.TryClaim("k", "e") |> Async.RunSynchronously

            store.Release("k", "unclaimed") |> Async.RunSynchronously
            Expect.isTrue (claim ()) "first claim"
            Expect.isFalse (claim ()) "held"
            store.Release("k", "e") |> Async.RunSynchronously
            Expect.isTrue (claim ()) "claimable again once released"
        }

        test "stripe: a handler Error releases the claim, so the retry is processed exactly once" {
            let handler, calls, handled =
                flakyStripe 1 (fun () -> Error "downstream unavailable")

            let routes = Routes.stripeWebhook stripeConfig handler
            let body = stripeBody "evt_claim_error"

            Expect.equal (postStripe routes body) (500, "handler error") "the failed event is a 500"
            Expect.equal (postStripe routes body) (200, "ok") "Stripe's retry is processed"
            Expect.equal (postStripe routes body) (200, "ok (replay)") "a later redelivery is a replay"
            Expect.equal calls.Value 2 "the handler ran for the failure and the retry"
            Expect.equal handled.Value 1 "the event was handled exactly once"
        }

        test "stripe: a handler that throws releases the claim too" {
            let handler, _, handled = flakyStripe 1 (fun () -> failwith "boom")
            let routes = Routes.stripeWebhook stripeConfig handler
            let body = stripeBody "evt_claim_throw"

            Expect.equal (postStripe routes body) (500, "handler error") "the throw is a 500"
            Expect.equal (postStripe routes body) (200, "ok") "Stripe's retry is processed"
            Expect.equal handled.Value 1 "handled exactly once"
        }

        test "stripe: a store that cannot release keeps the claim (the stated, logged loss)" {
            let handler, calls, _ = flakyStripe 1 (fun () -> Error "downstream unavailable")

            let routes =
                Routes.stripeWebhookWith
                    (WebhookOptions.create () |> WebhookOptions.withStore (ClaimOnlyStore()))
                    stripeConfig
                    handler

            let body = stripeBody "evt_claim_only"
            Expect.equal (postStripe routes body) (500, "handler error") "the failed event is a 500"
            Expect.equal (postStripe routes body) (200, "ok (replay)") "without release the retry reads as a replay"
            Expect.equal calls.Value 1 "the handler is not re-run"
        }

        test "stripe: the in-memory idempotency store releases a claim" {
            let store = InMemoryIdempotencyStore()

            let claim () =
                (store :> IWebhookIdempotencyStore).TryClaim "evt_r" |> Async.RunSynchronously

            let release id =
                (store :> IWebhookIdempotencyRelease).Release id |> Async.RunSynchronously

            release "evt_unclaimed"
            Expect.isTrue (claim ()) "first claim"
            Expect.isFalse (claim ()) "held"
            release "evt_r"
            Expect.isTrue (claim ()) "claimable again once released"
        }
    ]