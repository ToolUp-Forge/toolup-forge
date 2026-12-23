// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Hosts.Tests.EdgeCacheAdapterTests

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Secrets
open ToolUp.MediaLibrary
open ToolUp.Hosts.EdgeCache
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose

// `ToolUp.Hosts.EdgeCache`: the HTTP purge adapter and the callback URL signer,
// each proving its seam from outside the SDK. The seam's own surface (the
// no-op, the headers, the retry, the telemetry) is held in the Platform pack.

/// A stub `HttpMessageHandler` recording the request and returning a
/// fixed status. The purge adapter's whole job is "build the right
/// request, classify the response", so this is what a test needs to see.
type private StubHandler(status: HttpStatusCode) =
    inherit HttpMessageHandler()

    member val LastRequest: HttpRequestMessage option = None with get, set
    member val LastBody: string = "" with get, set

    override this.SendAsync(request, _: CancellationToken) : Task<HttpResponseMessage> = task {
        this.LastRequest <- Some request

        match request.Content with
        | null -> this.LastBody <- ""
        | content ->
            let! body = content.ReadAsStringAsync()
            this.LastBody <- body

        return new HttpResponseMessage(status)
    }

type private StubSecretStore(value: string option) =
    interface ISecretStore with
        member _.GetSecret(_, _) = async { return value }
        member _.SetSecret(_, _, _) = async { return Ok() }
        member _.DeleteSecret(_, _) = async { return Ok() }
        member _.ListKeys(_) = async { return [] }

let private renderBody (request: EdgePurgeRequest) =
    match request with
    | PurgeRequestPaths paths -> sprintf "{\"paths\":[%s]}" (paths |> List.map (sprintf "\"%s\"") |> String.concat ",")
    | PurgeRequestPrefix prefix -> sprintf "{\"prefix\":\"%s\"}" prefix
    | PurgeRequestTags tags -> sprintf "{\"tags\":[%s]}" (tags |> List.map (sprintf "\"%s\"") |> String.concat ",")

let private baseConfig () =
    HttpEdgeCacheConfig.create "test-edge" (Uri "https://cdn.test/v1/purge") renderBody

let private httpEdgeCacheTests =
    testList "HttpEdgeCache (ToolUp.Hosts.EdgeCache)" [
        testCaseAsync "a path purge POSTs the deployment's rendered body to the configured endpoint"
        <| async {
            let handler = new StubHandler(HttpStatusCode.OK)
            use client = new HttpClient(handler)
            let edge = HttpEdgeCache.create client None (baseConfig ())

            let! result = edge.PurgePaths [ "/a"; "/b" ]
            Expect.equal result (Ok()) "accepted"

            let request = Expect.wantSome handler.LastRequest "a request was sent"
            Expect.equal request.Method HttpMethod.Post "method"
            Expect.equal (request.RequestUri.ToString()) "https://cdn.test/v1/purge" "endpoint"
            Expect.equal handler.LastBody "{\"paths\":[\"/a\",\"/b\"]}" "the deployment's own body shape"
        }

        testCaseAsync "an empty path purge sends NOTHING and succeeds"
        <| async {
            let handler = new StubHandler(HttpStatusCode.OK)
            use client = new HttpClient(handler)
            let edge = HttpEdgeCache.create client None (baseConfig ())

            let! result = edge.PurgePaths []
            Expect.equal result (Ok()) "purging nothing succeeds"
            Expect.isNone handler.LastRequest "and costs no call"
        }

        testCaseAsync "an UNDECLARED verb answers PurgeNotSupported rather than sending a request"
        <| async {
            // The default config declares neither prefix nor tag
            // support, because most purge APIs offer neither and a
            // silent success would read as "the tagged objects are
            // gone".
            let handler = new StubHandler(HttpStatusCode.OK)
            use client = new HttpClient(handler)
            let edge = HttpEdgeCache.create client None (baseConfig ())

            let! prefix = edge.PurgePrefix "/a/"
            let! tags = edge.PurgeTags [ "t" ]

            Expect.equal prefix (Error(PurgeNotSupported "PurgePrefix")) "prefix"
            Expect.equal tags (Error(PurgeNotSupported "PurgeTags")) "tags"
            Expect.isNone handler.LastRequest "no request was sent for either"
        }

        testCaseAsync "declaring support makes the verb reach the endpoint"
        <| async {
            let handler = new StubHandler(HttpStatusCode.OK)
            use client = new HttpClient(handler)

            let edge =
                baseConfig ()
                |> HttpEdgeCacheConfig.withPrefixSupport
                |> HttpEdgeCacheConfig.withTagSupport
                |> HttpEdgeCache.create client None

            let! prefix = edge.PurgePrefix "/api/media/hls/abc/"
            Expect.equal prefix (Ok()) "prefix accepted"
            Expect.equal handler.LastBody "{\"prefix\":\"/api/media/hls/abc/\"}" "prefix body"

            let! tags = edge.PurgeTags [ "media-abc" ]
            Expect.equal tags (Ok()) "tags accepted"
            Expect.equal handler.LastBody "{\"tags\":[\"media-abc\"]}" "tag body"
        }

        testCaseAsync "the credential is read from ISecretStore on EVERY call and sent as a bearer token"
        <| async {
            let handler = new StubHandler(HttpStatusCode.OK)
            use client = new HttpClient(handler)

            let edge =
                baseConfig ()
                |> HttpEdgeCacheConfig.withCredential {
                    SecretContainer = "_platform"
                    SecretName = "cdn_purge_token"
                    Scheme = EdgeBearerToken
                }
                |> HttpEdgeCache.create client (Some(StubSecretStore(Some "s3cret") :> ISecretStore))

            let! result = edge.PurgePaths [ "/a" ]
            Expect.equal result (Ok()) "accepted"

            let request = Expect.wantSome handler.LastRequest "a request was sent"

            let auth =
                match request.Headers.TryGetValues "Authorization" with
                | true, values -> values |> Seq.head
                | _ -> ""

            Expect.equal auth "Bearer s3cret" "the rotated secret rides every call"
        }

        testCaseAsync "an API-key scheme uses the configured header name"
        <| async {
            let handler = new StubHandler(HttpStatusCode.OK)
            use client = new HttpClient(handler)

            let edge =
                baseConfig ()
                |> HttpEdgeCacheConfig.withCredential {
                    SecretContainer = "_platform"
                    SecretName = "cdn_purge_token"
                    Scheme = EdgeApiKeyHeader "X-Purge-Key"
                }
                |> HttpEdgeCache.create client (Some(StubSecretStore(Some "abc123") :> ISecretStore))

            let! _ = edge.PurgePaths [ "/a" ]
            let request = Expect.wantSome handler.LastRequest "a request was sent"

            let key =
                match request.Headers.TryGetValues "X-Purge-Key" with
                | true, values -> values |> Seq.head
                | _ -> ""

            Expect.equal key "abc123" "the API-key header"
        }

        testCaseAsync "an ABSENT credential is refused before the call, not sent unauthenticated"
        <| async {
            let handler = new StubHandler(HttpStatusCode.OK)
            use client = new HttpClient(handler)

            let edge =
                baseConfig ()
                |> HttpEdgeCacheConfig.withCredential {
                    SecretContainer = "_platform"
                    SecretName = "cdn_purge_token"
                    Scheme = EdgeBearerToken
                }
                |> HttpEdgeCache.create client (Some(StubSecretStore None :> ISecretStore))

            match! edge.PurgePaths [ "/a" ] with
            | Error(PurgeRejected detail) -> Expect.stringContains detail "cdn_purge_token" "names the missing secret"
            | other -> failtestf "expected a rejection, got %A" other

            Expect.isNone handler.LastRequest "and nothing left the process"
        }

        testCaseAsync "4xx is a REJECTION and 5xx is a TRANSPORT failure — the retry policy depends on the difference"
        <| async {
            let rejecting = new StubHandler(HttpStatusCode.Forbidden)
            use rejectingClient = new HttpClient(rejecting)
            let rejectingEdge = HttpEdgeCache.create rejectingClient None (baseConfig ())

            match! rejectingEdge.PurgePaths [ "/a" ] with
            | Error(PurgeRejected detail) -> Expect.stringContains detail "403" "the status survives into the error"
            | other -> failtestf "expected a rejection, got %A" other

            let failing = new StubHandler(HttpStatusCode.BadGateway)
            use failingClient = new HttpClient(failing)
            let failingEdge = HttpEdgeCache.create failingClient None (baseConfig ())

            match! failingEdge.PurgePaths [ "/a" ] with
            | Error(PurgeTransportFailure detail) -> Expect.stringContains detail "502" "the status survives"
            | other -> failtestf "expected a transport failure, got %A" other
        }

        testCase "it declares the propagation contract it was configured with"
        <| fun () ->
            use client = new HttpClient(new StubHandler(HttpStatusCode.OK))

            let edge =
                baseConfig ()
                |> HttpEdgeCacheConfig.withPropagation (PurgeEventualWithin(TimeSpan.FromMinutes 5.0))
                |> HttpEdgeCache.create client None

            Expect.equal edge.Propagation (PurgeEventualWithin(TimeSpan.FromMinutes 5.0)) "declared, not assumed"

            Expect.equal
                (HttpEdgeCache.create client None (baseConfig ())).Propagation
                PurgeEventualUnbounded
                "and the default promises nothing"
    ]

let private callbackSignerTests =
    let scope: StorageScope = {
        ScopeId = "u1"
        Container = "team-a"
        Persist = true
    }

    let frozen = DateTimeOffset(2026, 8, 28, 12, 0, 0, 500, TimeSpan.Zero)

    testList "CallbackUrlSigner (ToolUp.Hosts.EdgeCache)" [
        testCaseAsync "hands the callback the item, the scope, the resource path and the absolute unsigned URL"
        <| async {
            let mutable seen: DelegatedSignRequest option = None

            let signer =
                CallbackUrlSignerConfig.create "cb" "https://media.example.test/" (fun request -> async {
                    seen <- Some request
                    return Ok(request.UnsignedUrl + "?sig=abc")
                })
                |> CallbackUrlSigner.createWith (fun () -> frozen)

            let! result = signer.SignUrl(MediaId "vid1", scope, TimeSpan.FromHours 1.0)
            Expect.equal result (Ok "https://media.example.test/api/media/stream/vid1?sig=abc") "the signed URL"

            let request = Expect.wantSome seen "the callback ran"
            Expect.equal request.MediaId "vid1" "item"
            Expect.equal request.ScopeId "u1" "scope id — a signer can bind the tenant"
            Expect.equal request.Container "team-a" "container"
            Expect.equal request.ResourcePath "/api/media/stream/vid1" "resource path"

            Expect.equal
                request.UnsignedUrl
                "https://media.example.test/api/media/stream/vid1"
                "the base URL's trailing slash is not doubled"
        }

        testCaseAsync "the expiry is rounded DOWN to the declared precision, never up"
        <| async {
            // Rounding up would silently extend the grant past what the
            // caller asked for. `frozen` carries 500ms so the rounding
            // is observable at all.
            let mutable seen: DelegatedSignRequest option = None

            let capture (request: DelegatedSignRequest) = async {
                seen <- Some request
                return Ok "https://signed"
            }

            let second =
                CallbackUrlSignerConfig.create "cb" "https://media.example.test" capture
                |> CallbackUrlSigner.createWith (fun () -> frozen)

            let! _ = second.SignUrl(MediaId "vid1", scope, TimeSpan.FromSeconds 30.0)
            let atSecond = (Expect.wantSome seen "callback ran").ExpiresAt

            Expect.equal
                atSecond
                (DateTimeOffset(2026, 8, 28, 12, 0, 30, TimeSpan.Zero))
                "the 500ms is dropped, not carried up"

            let minute =
                CallbackUrlSignerConfig.create "cb" "https://media.example.test" capture
                |> CallbackUrlSignerConfig.withTtlPrecision SignedUrl.TtlMinute
                |> CallbackUrlSigner.createWith (fun () -> frozen)

            let! _ = minute.SignUrl(MediaId "vid1", scope, TimeSpan.FromSeconds 90.0)
            let atMinute = (Expect.wantSome seen "callback ran").ExpiresAt

            Expect.equal
                atMinute
                (DateTimeOffset(2026, 8, 28, 12, 1, 0, TimeSpan.Zero))
                "12:01:30.5 floors to 12:01, which is EARLIER than asked — never later"

            Expect.isTrue (atMinute <= frozen + TimeSpan.FromSeconds 90.0) "the grant never outlives the request"
        }

        testCaseAsync "a signer can sign a different resource — the HLS master manifest"
        <| async {
            let mutable seen: DelegatedSignRequest option = None

            let signer =
                CallbackUrlSignerConfig.create "cb" "https://media.example.test" (fun request -> async {
                    seen <- Some request
                    return Ok request.UnsignedUrl
                })
                |> CallbackUrlSignerConfig.withResourcePath (fun id ->
                    sprintf "/api/media/hls/%s/index.m3u8" (MediaId.value id))
                |> CallbackUrlSigner.create

            let! _ = signer.SignUrl(MediaId "vid1", scope, TimeSpan.FromHours 1.0)

            Expect.equal
                (Expect.wantSome seen "callback ran").ResourcePath
                "/api/media/hls/vid1/index.m3u8"
                "the deployment chooses what is signed"
        }

        testCaseAsync "a FAILING callback is an error — never a silent fall-through"
        <| async {
            let signer =
                CallbackUrlSignerConfig.create "cb" "https://media.example.test" (fun _ -> async {
                    return Error "the signing key is unavailable"
                })
                |> CallbackUrlSigner.create

            match! signer.SignUrl(MediaId "vid1", scope, TimeSpan.FromHours 1.0) with
            | Error(KeyResolutionFailed detail) ->
                Expect.stringContains detail "cb" "the failing signer names itself"
                Expect.stringContains detail "signing key is unavailable" "and carries the reason"
            | other -> failtestf "expected a failure, got %A" other
        }

        testCaseAsync "a THROWING callback becomes the same typed error"
        <| async {
            let signer =
                CallbackUrlSignerConfig.create "cb" "https://media.example.test" (fun _ -> async {
                    return failwith "boom"
                })
                |> CallbackUrlSigner.create

            match! signer.SignUrl(MediaId "vid1", scope, TimeSpan.FromHours 1.0) with
            | Error(KeyResolutionFailed detail) -> Expect.stringContains detail "boom" "the exception message survives"
            | other -> failtestf "expected a failure, got %A" other
        }

        testCase "it declares its TTL precision (GP 12 rule 6)"
        <| fun () ->
            let signer =
                CallbackUrlSignerConfig.create "cb" "https://x" (fun _ -> async { return Ok "u" })
                |> CallbackUrlSigner.create

            Expect.equal signer.TtlPrecision SignedUrl.TtlSecond "the default is second precision"
            Expect.equal signer.Name "cb" "and it names itself"
    ]

let private stubbedHttpEdge () : IEdgeCache =
    // A 200-answering stub, so the contract pack measures the ADAPTER's
    // behaviour rather than a network. Prefix and tag support declared,
    // so the pack sees the supported shape of each verb; the unsupported
    // shape is asserted in the adapter's own list above.
    let client = new HttpClient(new StubHandler(HttpStatusCode.OK))

    baseConfig ()
    |> HttpEdgeCacheConfig.withPrefixSupport
    |> HttpEdgeCacheConfig.withTagSupport
    |> HttpEdgeCache.create client None

let tests =
    testList "EdgeCache (Phase 472)" [
        httpEdgeCacheTests
        callbackSignerTests
        IEdgeCacheContract.tests "HttpEdgeCache" stubbedHttpEdge
    ]