module ToolUp.Webhooks.Tests.WebhookSubstrateTests

open System
open System.Security.Cryptography
open System.Text
open Expecto
open ToolUp.Webhooks
open ToolUp.Webhooks.Server
open ToolUp.Platform.Jobs

// ─── the generic inbound-webhook receiver substrate ──────────
//
// Proves the scheme-driven verifier and the registry/dedup contracts:
//   (1) a valid Stripe-style (t=,v1=) signature verifies;
//   (2) a valid GitHub-style (sha256= over body) signature verifies +
//       extracts the dedup event id;
//   (3) a tampered body / wrong secret → SignatureMismatch (fail-closed);
//   (4) an out-of-window timestamp → TimestampDrift;
//   (5) a missing/malformed signature header → MissingSignature/MalformedHeader;
//   (6) the registry rejects duplicate kinds;
//   (7) the in-memory dedup store claims once, rejects the redelivery.

let private hexHmac (secret: string) (payload: string) : string =
    use h = new HMACSHA256(Encoding.UTF8.GetBytes secret)
    Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes payload)).ToLowerInvariant()

/// A fixed clock inside the Stripe-style freshness window for `ts`.
let private clockAt (ts: int64) =
    DateTimeOffset.FromUnixTimeSeconds(ts + 10L)

/// Signing secrets at the verifier's 32-byte floor or above.
let private stripeSecret = "whsec_test_secret_of_at_least_32_bytes"

let private gitHubSecret = "github-webhook-secret-of-32-bytes!"

/// A body-only scheme whose signature is Base64 (Shopify-style).
let private base64Scheme: WebhookScheme = {
    WebhookScheme.gitHubStyle with
        SignatureHeader = "X-Signature"
        SignaturePrefix = None
        Encoding = Base64
        EventIdHeader = None
}

let private base64Hmac (secret: string) (payload: string) : string =
    use h = new HMACSHA256(Encoding.UTF8.GetBytes secret)
    Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes payload))

let private headerMap (pairs: (string * string) list) : string -> string option =
    let m = Map.ofList pairs
    fun k -> m.TryFind k

let tests =
    testList "WebhookSubstrate (Phase 238)" [
        test "stripe-style valid signature verifies" {
            let secret = stripeSecret
            let body = """{"id":"evt_1","type":"x"}"""
            let ts = 1_700_000_000L
            let signature = hexHmac secret (sprintf "%d.%s" ts body)
            let header = headerMap [ "Stripe-Signature", sprintf "t=%d,v1=%s" ts signature ]

            let result =
                WebhookVerifier.verifyWith (clockAt ts) WebhookScheme.stripeStyle "billing" secret body header

            match result with
            | Ok v ->
                Expect.equal v.Kind "billing" "kind preserved"
                Expect.equal v.Timestamp (Some ts) "timestamp parsed"
            | Error e -> failtestf "expected Ok, got %A" e
        }

        test "github-style valid signature verifies + extracts event id" {
            let secret = gitHubSecret
            let body = """{"action":"opened"}"""
            let signature = "sha256=" + hexHmac secret body

            let header =
                headerMap [ "X-Hub-Signature-256", signature; "X-GitHub-Delivery", "delivery-42" ]

            let result =
                WebhookVerifier.verifyWith DateTimeOffset.UtcNow WebhookScheme.gitHubStyle "push" secret body header

            match result with
            | Ok v -> Expect.equal v.EventId (Some "delivery-42") "event id from header"
            | Error e -> failtestf "expected Ok, got %A" e
        }

        test "tampered body fails closed with SignatureMismatch" {
            let secret = gitHubSecret
            let body = """{"action":"opened"}"""
            let signature = "sha256=" + hexHmac secret body
            let header = headerMap [ "X-Hub-Signature-256", signature ]

            let result =
                WebhookVerifier.verify WebhookScheme.gitHubStyle "push" secret "TAMPERED" header

            Expect.equal result (Error SignatureMismatch) "tampered body rejected"
        }

        test "stale stripe timestamp → TimestampDrift" {
            let secret = stripeSecret
            let body = "{}"
            let ts = 1_700_000_000L
            let signature = hexHmac secret (sprintf "%d.%s" ts body)
            let header = headerMap [ "Stripe-Signature", sprintf "t=%d,v1=%s" ts signature ]
            // Clock 10 minutes after ts — outside the 5-minute window.
            let lateClock = DateTimeOffset.FromUnixTimeSeconds(ts + 600L)

            let result =
                WebhookVerifier.verifyWith lateClock WebhookScheme.stripeStyle "billing" secret body header

            match result with
            | Error(TimestampDrift _) -> ()
            | other -> failtestf "expected TimestampDrift, got %A" other
        }

        test "missing signature header → MissingSignature" {
            let result =
                WebhookVerifier.verify WebhookScheme.gitHubStyle "push" gitHubSecret "{}" (headerMap [])

            Expect.equal result (Error MissingSignature) "absent header rejected"
        }

        test "malformed stripe header → MalformedHeader" {
            let header = headerMap [ "Stripe-Signature", "garbage-no-elements" ]

            let result =
                WebhookVerifier.verify WebhookScheme.stripeStyle "billing" stripeSecret "{}" header

            Expect.equal result (Error MalformedHeader) "unparseable header rejected"
        }

        test "a secret under 32 bytes is refused before any signature is computed" {
            let secret = String('k', 31)
            let body = """{"action":"opened"}"""
            let header = headerMap [ "X-Hub-Signature-256", "sha256=" + hexHmac secret body ]

            let result =
                WebhookVerifier.verify WebhookScheme.gitHubStyle "push" secret body header

            Expect.equal result (Error(SecretTooShort 32)) "a 31-byte secret is a misconfiguration"
        }

        test "a 32-byte secret is accepted" {
            let secret = String('k', 32)
            let body = """{"action":"opened"}"""
            let header = headerMap [ "X-Hub-Signature-256", "sha256=" + hexHmac secret body ]

            let result =
                WebhookVerifier.verify WebhookScheme.gitHubStyle "push" secret body header

            Expect.isOk result "the floor is inclusive"
        }

        test "a Base64 signature verifies byte-for-byte" {
            let body = """{"order":1}"""
            let header = headerMap [ "X-Signature", base64Hmac gitHubSecret body ]

            let result = WebhookVerifier.verify base64Scheme "orders" gitHubSecret body header

            Expect.isOk result "the exact Base64 signature verifies"
        }

        test "a Base64 signature with one letter's case flipped is rejected" {
            let body = """{"order":1}"""
            let signature = base64Hmac gitHubSecret body
            let i = signature |> Seq.findIndex Char.IsLetter

            let flipped =
                let c = signature[i]

                let swapped =
                    if Char.IsUpper c then
                        Char.ToLowerInvariant c
                    else
                        Char.ToUpperInvariant c

                signature.Substring(0, i) + string swapped + signature.Substring(i + 1)

            let result =
                WebhookVerifier.verify base64Scheme "orders" gitHubSecret body (headerMap [ "X-Signature", flipped ])

            Expect.equal result (Error SignatureMismatch) "Base64 is case-sensitive"
        }

        test "an upper-case hex signature still verifies" {
            let body = """{"action":"opened"}"""
            let signature = "sha256=" + (hexHmac gitHubSecret body).ToUpperInvariant()

            let result =
                WebhookVerifier.verify
                    WebhookScheme.gitHubStyle
                    "push"
                    gitHubSecret
                    body
                    (headerMap [ "X-Hub-Signature-256", signature ])

            Expect.isOk result "hex is case-insensitive"
        }

        test "registry rejects duplicate kinds" {
            let mk kind =
                { new IInboundWebhookHandler with
                    member _.Kind = kind
                    member _.Handle _ = async { return Acknowledged }
                }

            match WebhookRegistry.tryOfList [ mk "a"; mk "a" ] with
            | Error _ -> ()
            | Ok _ -> failtest "expected duplicate-kind rejection"
        }

        test "in-memory dedup claims once then rejects redelivery" {
            let store = InMemoryWebhookDedupStore() :> IWebhookDedupStore
            let first = store.TryClaim("k", "evt_1") |> Async.RunSynchronously
            let second = store.TryClaim("k", "evt_1") |> Async.RunSynchronously
            Expect.isTrue first "first claim succeeds"
            Expect.isFalse second "redelivery rejected"
        }
    ]