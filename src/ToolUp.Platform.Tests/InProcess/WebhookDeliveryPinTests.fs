// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.WebhookDeliveryPinTests

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Secrets
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Tracing
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Jobs.WebhookDispatcher
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Testing

// ─── Webhook delivery connects only to the address it validated ──────
//
// A tenant names a webhook URL; the server connects to it. Every arm here
// stands a REAL loopback listener in for the internal service an attacker
// is aiming at, and asserts on what that listener saw: a connection count
// of zero is the claim, not the delivery's return value, because a client
// that reached the internal host and then failed reports failure too.
//
// The attacks, one arm each: a receiver that answers 302 to an internal
// address; a name that resolves public when validated and loopback when
// connected (DNS rebinding); an IPv4-mapped IPv6 literal; a name with
// several addresses, one of them private. And the two things that must
// still work: a receiver behind several addresses, the first of which
// refuses, is reached on the next; and a hostile response body costs a
// bounded read.

// ─── A loopback HTTP/1.1 responder ───────────────────────────────────

/// What a listener answers one request with, written to the raw stream.
type private Reply =
    | Ok200
    | Redirect of location: string
    /// A 500 that declares `declared` bytes of body and writes until the
    /// peer stops reading; the bytes it managed to write are counted.
    | HugeBody of declared: int64

/// A raw TCP responder on 127.0.0.1. Raw rather than Kestrel so that what
/// it counts is the connection itself: an arm asserting "never reached"
/// reads `Connections`, which moves before any HTTP is parsed.
type private Listener(reply: Reply) =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    do listener.Start()
    let cts = new CancellationTokenSource()
    let mutable connections = 0
    let mutable bodyBytesWritten = 0L

    let readHead (stream: Stream) (ct: CancellationToken) = task {
        let buffer = Array.zeroCreate<byte> 1
        let head = StringBuilder()
        let mutable reading = true

        while reading do
            let! n = stream.ReadAsync(buffer, 0, 1, ct)

            if n = 0 then
                reading <- false
            else
                head.Append(char buffer[0]) |> ignore

                if head.Length >= 4 && head.ToString(head.Length - 4, 4) = "\r\n\r\n" then
                    reading <- false

        let text = head.ToString()

        let contentLength =
            text.Split("\r\n")
            |> Array.tryPick (fun line ->
                let i = line.IndexOf ':'

                if
                    i > 0
                    && line.Substring(0, i).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                then
                    Some(int (line.Substring(i + 1).Trim()))
                else
                    None)
            |> Option.defaultValue 0

        let body = Array.zeroCreate<byte> contentLength
        let mutable read = 0

        while read < contentLength do
            let! n = stream.ReadAsync(body, read, contentLength - read, ct)
            read <- if n = 0 then contentLength else read + n
    }

    let write (stream: Stream) (text: string) (ct: CancellationToken) =
        let bytes = Encoding.ASCII.GetBytes text
        stream.WriteAsync(bytes, 0, bytes.Length, ct)

    let serve (client: TcpClient) = task {
        use client = client
        use stream = client.GetStream()

        try
            do! readHead stream cts.Token

            match reply with
            | Ok200 -> do! write stream "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" cts.Token
            | Redirect location ->
                do!
                    write
                        stream
                        $"HTTP/1.1 302 Found\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        cts.Token
            | HugeBody declared ->
                do!
                    write
                        stream
                        $"HTTP/1.1 500 Internal Server Error\r\nContent-Type: text/plain\r\nContent-Length: {declared}\r\nConnection: close\r\n\r\n"
                        cts.Token

                let chunk = Array.create 65536 (byte 'x')
                let mutable sent = 0L

                while sent < declared do
                    do! stream.WriteAsync(chunk, 0, chunk.Length, cts.Token)
                    sent <- sent + int64 chunk.Length
                    Interlocked.Exchange(&bodyBytesWritten, sent) |> ignore
        with _ ->
            // The peer hung up: for the huge body that is the point.
            ()
    }

    let accept = task {
        try
            while not cts.IsCancellationRequested do
                let! client = listener.AcceptTcpClientAsync(cts.Token)
                Interlocked.Increment(&connections) |> ignore
                serve client |> ignore
        with _ ->
            ()
    }

    member _.Port = (listener.LocalEndpoint :?> IPEndPoint).Port
    member _.Connections = Volatile.Read(&connections)
    member _.BodyBytesWritten = Interlocked.Read(&bodyBytesWritten)

    interface IDisposable with
        member _.Dispose() =
            cts.Cancel()
            listener.Stop()

// ─── The composed subsystem ──────────────────────────────────────────

let private scopeId = "scope-webhook-pin"

let private permissiveRateLimiter =
    { new IRateLimiter with
        member _.Wait(_key) = async { return Proceed }
    }

/// The webhook subsystem exactly as `compose` builds it, with the receiver's
/// loopback address on the operator allowlist, so the arm measures what
/// the CLIENT does with the receiver's answer rather than the URL guard.
let private composedDispatcher (allowedHosts: string list) =
    let config = {
        ServerConfig.defaults with
            Webhooks = FeatureMode.Enabled
            SecurityPosture = {
                ServerConfig.defaults.SecurityPosture with
                    WebhookUrlAllowedHosts = allowedHosts
            }
    }

    let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage

    match
        ComposeJobs.buildWebhookSubsystem
            config
            storage
            (InMemoryEventStore.InMemoryEventStore() :> IEventStore)
            Logger.silent
            (NoOpActivitySink() :> IActivitySink)
            (Fakes.TestSecretStore() :> ISecretStore)
            (fun () -> permissiveRateLimiter)
            (InProcessDistributedLock.create ())
    with
    | Some(registry, _, dispatcher, _) -> registry, dispatcher :> IWebhookDispatcher
    | None -> failwith "webhooks are enabled, so the subsystem is built"

let private subscriptionAt (url: string) : WebhookSubscription = {
    SubscriptionId = Guid.NewGuid()
    ScopeId = scopeId
    TargetUrl = url
    SecretRef = ""
    Secret = Some "legacy-inline-signing-secret"
    EventTypes = []
    Status = WebhookStatus.Active
    CreatedBy = "tests"
    CreatedAt = DateTime.UtcNow
    ConsecutiveFailures = 0
    PreviousSecretRef = None
    PreviousSecret = None
    PreviousSecretExpiresAt = None
}

/// Fire the composed dispatcher's test delivery at `url`.
let private testFire (allowedHosts: string list) (url: string) : Async<Result<WebhookTestResult, string>> = async {
    let registry, dispatcher = composedDispatcher allowedHosts
    let sub = subscriptionAt url
    let! _ = registry.CreateSubscription sub
    return! dispatcher.TestFire(scopeId, sub.SubscriptionId)
}

let private composedTests =
    testList "the composed delivery client" [

        testCase "a receiver's redirect to an internal host is not followed"
        <| fun _ ->
            use internalHost = new Listener(Ok200)

            use receiver =
                new Listener(Redirect $"http://localhost:{internalHost.Port}/latest/meta-data")

            let result =
                testFire [ "127.0.0.1" ] $"http://127.0.0.1:{receiver.Port}/hook"
                |> Async.RunSynchronously

            Expect.equal receiver.Connections 1 "the receiver itself was reached"
            Expect.equal internalHost.Connections 0 "the redirect target was never connected to"

            match result with
            | Ok(r: WebhookTestResult) ->
                Expect.equal r.StatusCode (Some 302) "the 302 is the receiver's answer, recorded as such"
            | Error e -> failtestf "the test fire ran: %s" e

        testCase "a two-hundred-and-fifty-six-mebibyte error body is not read past the excerpt"
        <| fun _ ->
            let declared = 256L * 1024L * 1024L
            use receiver = new Listener(HugeBody declared)

            let result =
                testFire [ "127.0.0.1" ] $"http://127.0.0.1:{receiver.Port}/hook"
                |> Async.RunSynchronously

            match result with
            | Ok(r: WebhookTestResult) ->
                Expect.equal r.StatusCode (Some 500) "the status is recorded"

                let error = defaultArg r.Error ""
                Expect.stringStarts error "HTTP 500: xxxx" "the excerpt is the start of the body"

                Expect.isLessThanOrEqual
                    error.Length
                    (String.length "HTTP 500: " + 257)
                    "the excerpt is 256 characters and an ellipsis"
            | Error e -> failtestf "the test fire ran: %s" e

            // Loopback socket buffers let the receiver run ahead of a reader
            // that has stopped by a few MiB at most; a client that buffered
            // the whole body made it write all of it.
            Thread.Sleep 500

            Expect.isLessThan
                receiver.BodyBytesWritten
                (32L * 1024L * 1024L)
                "the client stopped reading long before the end"
    ]

// ─── The classifier ──────────────────────────────────────────────────

let private classOf (text: string) =
    AddressClass.classify (IPAddress.Parse text)

let private classifierTests =
    testList "AddressClass.classify" [
        for text, expected in
            [
                "8.8.8.8", AddressClass.Public
                "2606:4700:4700::1111", AddressClass.Public
                "0.0.0.0", AddressClass.Unspecified
                "::", AddressClass.Unspecified
                "127.0.0.1", AddressClass.Loopback
                "127.200.0.9", AddressClass.Loopback
                "::1", AddressClass.Loopback
                "10.1.2.3", AddressClass.PrivateNetwork
                "172.16.0.1", AddressClass.PrivateNetwork
                "172.31.255.255", AddressClass.PrivateNetwork
                "172.32.0.1", AddressClass.Public
                "192.168.1.1", AddressClass.PrivateNetwork
                "100.64.0.1", AddressClass.SharedAddressSpace
                "100.127.255.255", AddressClass.SharedAddressSpace
                "100.128.0.1", AddressClass.Public
                "169.254.10.10", AddressClass.LinkLocal
                "fe80::1", AddressClass.LinkLocal
                "169.254.169.254", AddressClass.CloudMetadata
                "168.63.129.16", AddressClass.CloudMetadata
                "100.100.100.200", AddressClass.CloudMetadata
                "fd00:ec2::254", AddressClass.CloudMetadata
                "fd12:3456::1", AddressClass.UniqueLocal
                "fec0::1", AddressClass.SiteLocal
                "224.0.0.1", AddressClass.Multicast
                "239.255.255.250", AddressClass.Multicast
                "ff02::1", AddressClass.Multicast
                "255.255.255.255", AddressClass.Broadcast
                "240.0.0.1", AddressClass.Reserved
                "192.0.0.170", AddressClass.Reserved
                "192.0.2.1", AddressClass.Reserved
                "198.18.0.1", AddressClass.Reserved
                "198.51.100.1", AddressClass.Reserved
                "203.0.113.1", AddressClass.Reserved
                "2001:db8::1", AddressClass.Reserved
                "100::1", AddressClass.Reserved
                "::127.0.0.1", AddressClass.Reserved
                "2002:7f00:1::1", AddressClass.TransitionTunnel
                "2001:0:4136:e378::1", AddressClass.TransitionTunnel
                "64:ff9b:1::a00:1", AddressClass.TransitionTunnel
                "192.88.99.1", AddressClass.TransitionTunnel
                // IPv4 carried in IPv6 is the IPv4 address it carries.
                "::ffff:127.0.0.1", AddressClass.Loopback
                "::ffff:169.254.169.254", AddressClass.CloudMetadata
                "::ffff:10.0.0.1", AddressClass.PrivateNetwork
                "::ffff:8.8.8.8", AddressClass.Public
                "64:ff9b::7f00:1", AddressClass.Loopback
                "64:ff9b::a9fe:a9fe", AddressClass.CloudMetadata
                "64:ff9b::808:808", AddressClass.Public
            ] do
            test $"{text} is {expected}" { Expect.equal (classOf text) expected text }

        test "a label names the range, never an address" {
            for addressClass in
                [
                    AddressClass.Loopback
                    AddressClass.CloudMetadata
                    AddressClass.PrivateNetwork
                    AddressClass.LinkLocal
                ] do
                let label = AddressClass.label addressClass
                Expect.isFalse (label.Contains "127.0.0.1" || label.Contains "169.254.169.254") label
        }

        test "several public addresses pass; one private among them does not" {
            let cdn = [ IPAddress.Parse "104.16.0.1"; IPAddress.Parse "104.16.0.2" ]
            Expect.isNone (AddressClass.firstNonPublic cdn) "a CDN name with several public answers"

            let mixed = cdn @ [ IPAddress.Parse "10.0.0.7" ]

            Expect.equal
                (AddressClass.firstNonPublic mixed |> Option.map snd)
                (Some AddressClass.PrivateNetwork)
                "the private answer is found wherever it sits"
        }
    ]

// ─── The URL check ───────────────────────────────────────────────────

let private answering (addresses: string list) =
    fun (_: string) -> addresses |> List.map IPAddress.Parse |> Array.ofList

let private urlCheckTests =
    testList "WebhookUrlValidator.check" [

        test "a refusal names the class and the tenant's host, and only the detail names the address" {
            match
                WebhookUrlValidator.checkWith
                    (answering [ "10.20.30.40" ])
                    WebhookUrlValidator.WebhookUrlPolicy.empty
                    "https://hooks.tenant.test/in"
            with
            | Ok() -> failtest "a private answer is refused"
            | Error refusal ->
                Expect.stringContains refusal.Reason "hooks.tenant.test" "the tenant's own host"
                Expect.stringContains refusal.Reason (AddressClass.label AddressClass.PrivateNetwork) "the class"
                Expect.isFalse (refusal.Reason.Contains "10.20.30.40") "the resolved address is not echoed"
                Expect.stringContains refusal.Detail "10.20.30.40" "the operator's detail has it"
        }

        test "a name with several answers, one of them private, is refused" {
            let result =
                WebhookUrlValidator.checkWith
                    (answering [ "104.16.0.1"; "104.16.0.2"; "169.254.169.254" ])
                    WebhookUrlValidator.WebhookUrlPolicy.empty
                    "https://cdn.tenant.test/in"

            Expect.isError result "every answer is judged"
        }

        test "a name behind several public addresses passes" {
            let result =
                WebhookUrlValidator.checkWith
                    (answering [ "104.16.0.1"; "104.16.0.2" ])
                    WebhookUrlValidator.WebhookUrlPolicy.empty
                    "https://cdn.tenant.test/in"

            Expect.isOk result "a CDN receiver registers"
        }

        test "an IPv4-mapped IPv6 literal for loopback is refused as loopback" {
            match
                WebhookUrlValidator.validate WebhookUrlValidator.WebhookUrlPolicy.empty "http://[::ffff:127.0.0.1]/in"
            with
            | Ok() -> failtest "the mapped literal is loopback"
            | Error reason ->
                Expect.stringContains reason (AddressClass.label AddressClass.Loopback) "named as loopback"
        }
    ]

// ─── The delivery transport ──────────────────────────────────────────

/// A resolver that answers a literal as itself and every name with
/// `addresses`: the attacker's DNS, at connection time.
let private resolvingTo (addresses: string list) =
    fun (host: string) (_: CancellationToken) ->
        match IPAddress.TryParse(host.Trim('[', ']')) with
        | true, literal -> Task.FromResult [| literal |]
        | _ -> Task.FromResult(addresses |> List.map IPAddress.Parse |> Array.ofList)

/// POST through a delivery handler; the outcome, or the failure's message.
let private post (handler: Net.Http.HttpMessageHandler) (url: string) : Result<int, string> =
    use client = new Net.Http.HttpClient(handler)

    try
        use response =
            client.PostAsync(url, new Net.Http.StringContent "{}").GetAwaiter().GetResult()

        Ok(int response.StatusCode)
    with ex ->
        Error ex.Message

let private transportTests =
    testList "WebhookUrlValidator.deliveryHandler" [

        testCase "a name that resolved public when validated and loopback when connected is refused at the socket"
        <| fun _ ->
            use internalHost = new Listener(Ok200)
            let url = $"http://rebind.tenant.test:{internalHost.Port}/in"

            // Validation sees the public answer ...
            Expect.isOk
                (WebhookUrlValidator.checkWith
                    (answering [ "93.184.216.34" ])
                    WebhookUrlValidator.WebhookUrlPolicy.empty
                    url)
                "the first answer passes the URL check"

            // ... and the connection is asked for after the record changed.
            let log = Logger.recording ()

            let handler =
                WebhookUrlValidator.deliveryHandlerWith
                    (resolvingTo [ "127.0.0.1" ])
                    WebhookUrlValidator.WebhookUrlPolicy.empty
                    (log :> ILogger)

            match post handler url with
            | Ok status -> failtestf "the internal host answered %d" status
            | Error message ->
                Expect.stringContains message (AddressClass.label AddressClass.Loopback) "the refusal names the class"
                Expect.isFalse (message.Contains "127.0.0.1") "and never the address"

            Expect.equal internalHost.Connections 0 "the internal listener was never connected to"
            Expect.isTrue (log.Contains "127.0.0.1") "the operator's log has the address"

        testCase "a refusal at the socket names no channel, since push delivery runs on the same transport"
        <| fun _ ->
            use internalHost = new Listener(Ok200)

            let refusalOf (addresses: string list) =
                let handler =
                    WebhookUrlValidator.deliveryHandlerWith
                        (resolvingTo addresses)
                        WebhookUrlValidator.WebhookUrlPolicy.empty
                        Logger.silent

                match post handler $"http://push.tenant.test:{internalHost.Port}/in" with
                | Ok status -> failtestf "the host answered %d" status
                | Error message -> message

            for message in [ refusalOf [ "127.0.0.1" ]; refusalOf [] ] do
                Expect.stringContains message "push.tenant.test" "the refusal names the host"

                Expect.isFalse
                    (message.Contains("webhook", StringComparison.OrdinalIgnoreCase))
                    $"the refusal is channel-neutral: {message}"

            Expect.equal internalHost.Connections 0 "the internal listener was never connected to"

        testCase "an IPv4-mapped IPv6 literal for loopback is refused at the socket"
        <| fun _ ->
            use internalHost = new Listener(Ok200)

            let handler =
                WebhookUrlValidator.deliveryHandler WebhookUrlValidator.WebhookUrlPolicy.empty Logger.silent

            match post handler $"http://[::ffff:127.0.0.1]:{internalHost.Port}/in" with
            | Ok status -> failtestf "the internal host answered %d" status
            | Error message -> Expect.stringContains message (AddressClass.label AddressClass.Loopback) "loopback"

            Expect.equal internalHost.Connections 0 "the internal listener was never connected to"

        testCase "a name with several answers, one of them private, is refused at the socket"
        <| fun _ ->
            use internalHost = new Listener(Ok200)

            let handler =
                WebhookUrlValidator.deliveryHandlerWith
                    (resolvingTo [ "93.184.216.34"; "127.0.0.1" ])
                    WebhookUrlValidator.WebhookUrlPolicy.empty
                    Logger.silent

            Expect.isError (post handler $"http://mixed.tenant.test:{internalHost.Port}/in") "refused"
            Expect.equal internalHost.Connections 0 "the internal listener was never connected to"

        testCase "a redirect is the receiver's answer, not a second request"
        <| fun _ ->
            use internalHost = new Listener(Ok200)

            use receiver =
                new Listener(Redirect $"http://127.0.0.1:{internalHost.Port}/internal")

            let handler =
                WebhookUrlValidator.deliveryHandler { AllowedHosts = [ "127.0.0.1" ] } Logger.silent

            Expect.equal (post handler $"http://127.0.0.1:{receiver.Port}/in") (Ok 302) "the 302 is returned"
            Expect.equal internalHost.Connections 0 "the redirect target was never connected to"

        testCase "a receiver behind several addresses is reached on the first that accepts"
        <| fun _ ->
            // The listener is IPv4 only, so the IPv6 answer refuses the
            // connection and the next answer is tried. Allowlisted, because
            // the listener is on loopback: this arm measures the fallback.
            use receiver = new Listener(Ok200)

            let handler =
                WebhookUrlValidator.deliveryHandlerWith
                    (resolvingTo [ "::1"; "127.0.0.1" ])
                    { AllowedHosts = [ "cdn.tenant.test" ] }
                    Logger.silent

            Expect.equal (post handler $"http://cdn.tenant.test:{receiver.Port}/in") (Ok 200) "delivered"
            Expect.equal receiver.Connections 1 "on the second address"

        testCase "a configured proxy is connected to; the request's own host is the proxy's to resolve"
        <| fun _ ->
            use proxy = new Listener(Ok200)

            let handler =
                WebhookUrlValidator.deliveryHandlerWith
                    (resolvingTo [ "127.0.0.1" ])
                    WebhookUrlValidator.WebhookUrlPolicy.empty
                    Logger.silent

            handler.Proxy <- WebProxy($"http://127.0.0.1:{proxy.Port}")
            handler.UseProxy <- true

            Expect.equal (post handler "http://receiver.tenant.test/in") (Ok 200) "delivered through the proxy"
            Expect.equal proxy.Connections 1 "the proxy was the one connection"
    ]

[<Tests>]
let tests =
    testSequencedGroup "webhook-delivery-pin"
    <| testList "Webhook delivery connects only to the address it validated" [
        classifierTests
        urlCheckTests
        transportTests
        composedTests
    ]