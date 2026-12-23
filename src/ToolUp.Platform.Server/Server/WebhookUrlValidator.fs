module ToolUp.Platform.Jobs.WebhookUrlValidator

open ToolUp.Platform
open ToolUp.Platform.Infra

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks

// ─── Webhook URL SSRF defence ────────────────────────────────────────
//
// `WebhookDispatcher` issues authenticated POST requests to tenant-supplied
// URLs. Without a guard, any tenant can register a webhook pointing at the
// host's internal services (loopback, the cloud instance-metadata service,
// private ranges) and read them back through the delivery log. HMAC payload
// signing proves origin to the receiver; it does not stop the server being
// the SSRF vehicle.
//
// Two guards, one classifier (`AddressClass`):
//
//   * `check` / `validate` — at registration and again before each
//     delivery: an absolute http(s) URI whose host resolves only to public
//     addresses.
//   * `deliveryHandler` — the transport delivery runs on. Its connect step
//     resolves the host itself, classifies every address it may connect to,
//     and connects only to those; so a name that resolved public when
//     validated and private when connected (DNS rebinding) is refused at
//     the socket. Redirects are not followed: a receiver's 3xx is its
//     answer, recorded as a failed delivery, never a second request.
//
// A host the operator names in `WebhookUrlAllowedHosts` skips the address
// checks in both guards (an internal staging receiver, a mock host).
// Every refusal names the address CLASS and the tenant's own host, never a
// resolved address, so a refusal cannot be used to map internal DNS; the
// address goes to the operator's log.

/// Configurable allowlist + behavioural knobs. `Hosts` are matched
/// case-insensitively against the URL's host component (`Uri.Host`).
/// Empty list = allowlist disabled (every host runs through full
/// IP-range checks). Matching is exact-host, not pattern — the
/// operator names exactly the internal hosts they intend to reach.
type WebhookUrlPolicy = { AllowedHosts: string list }

module WebhookUrlPolicy =
    let empty: WebhookUrlPolicy = { AllowedHosts = [] }

/// A refused webhook URL. `Reason` is what the tenant is told: it names the
/// host they supplied and the class of address it reached, never the
/// address. `Detail` is the operator's: it adds the resolved address, and
/// belongs in a log, never in a response or the delivery log.
type WebhookUrlRefusal = { Reason: string; Detail: string }

let private isHostAllowed (policy: WebhookUrlPolicy) (host: string) : bool =
    policy.AllowedHosts
    |> List.exists (fun allowed -> String.Equals(allowed, host, StringComparison.OrdinalIgnoreCase))

let private plainRefusal (reason: string) = { Reason = reason; Detail = reason }

let private withAddress (reason: string) (address: IPAddress) (addressClass: AddressClass) = {
    Reason = reason
    Detail = sprintf "%s (resolved address %s, class %A)" reason (string address) addressClass
}

let private addressRefusal (host: string) (address: IPAddress) (addressClass: AddressClass) =
    withAddress
        (sprintf
            "TargetUrl host '%s' resolves to %s. Webhook URLs must point at routable public addresses to prevent SSRF against internal services. If this is an intentional internal target (staging deployment, internal mock), add the host to ServerConfig.SecurityPosture.WebhookUrlAllowedHosts."
            host
            (AddressClass.label addressClass))
        address
        addressClass

/// The refusal the delivery transport's connect step raises. Web Push runs on
/// the same transport as webhook delivery, so it names no channel.
let private connectRefusal (host: string) (address: IPAddress) (addressClass: AddressClass) =
    withAddress
        (sprintf
            "host '%s' resolves to %s. Outbound delivery connects only to routable public addresses, to prevent SSRF against internal services."
            host
            (AddressClass.label addressClass))
        address
        addressClass

/// `check` over a caller-supplied resolver — the seam a test uses to answer
/// a name the way an attacker's DNS would.
let internal checkWith
    (resolve: string -> IPAddress[])
    (policy: WebhookUrlPolicy)
    (url: string)
    : Result<unit, WebhookUrlRefusal> =
    if String.IsNullOrWhiteSpace url then
        Error(plainRefusal "TargetUrl is empty")
    else
        match Uri.TryCreate(url, UriKind.Absolute) with
        | false, _ -> Error(plainRefusal (sprintf "TargetUrl '%s' is not a valid absolute URI" url))
        | true, uri ->
            if uri.Scheme <> Uri.UriSchemeHttp && uri.Scheme <> Uri.UriSchemeHttps then
                Error(
                    plainRefusal (
                        sprintf "TargetUrl scheme '%s' is not permitted; webhook URLs must use http or https" uri.Scheme
                    )
                )
            elif isHostAllowed policy uri.Host then
                Ok()
            else
                try
                    let addresses = resolve uri.Host

                    if Array.isEmpty addresses then
                        Error(plainRefusal (sprintf "TargetUrl host '%s' did not resolve to any IP address" uri.Host))
                    else
                        // Refuse if ANY resolved address is not public: a
                        // connection may be made to any of them.
                        match AddressClass.firstNonPublic addresses with
                        | Some(address, addressClass) -> Error(addressRefusal uri.Host address addressClass)
                        | None -> Ok()
                with ex ->
                    Error(plainRefusal (sprintf "TargetUrl host '%s' resolution failed: %s" uri.Host ex.Message))

/// Check a tenant-supplied webhook URL against the SSRF policy: an absolute
/// http(s) URI whose host resolves only to public addresses, or a host the
/// operator allowlisted. Resolves DNS synchronously (expect 10–500 ms for a
/// previously-unseen name).
let check (policy: WebhookUrlPolicy) (url: string) : Result<unit, WebhookUrlRefusal> =
    checkWith Dns.GetHostAddresses policy url

/// `check`, answering only the tenant-facing reason.
let validate (policy: WebhookUrlPolicy) (url: string) : Result<unit, string> =
    check policy url |> Result.mapError _.Reason

// ─── The delivery transport ──────────────────────────────────────────

let private unbracket (host: string) = host.TrimStart('[').TrimEnd(']')

let private resolveAsync (host: string) (ct: CancellationToken) : Task<IPAddress[]> =
    match IPAddress.TryParse(unbracket host) with
    | true, address -> Task.FromResult [| address |]
    | _ -> Dns.GetHostAddressesAsync(host, ct)

/// Whether this connection is to the proxy the handler forwards the request
/// through, rather than to the request's own host. Judged against the proxy
/// the handler is configured with, never against the request, so a URL
/// cannot claim to be a proxy hop.
let private isProxyHop (handler: SocketsHttpHandler) (context: SocketsHttpConnectionContext) =
    let target = context.InitialRequestMessage.RequestUri

    let proxy =
        match handler.Proxy with
        | null -> HttpClient.DefaultProxy
        | configured -> configured

    if not handler.UseProxy || isNull proxy || isNull target || proxy.IsBypassed target then
        false
    else
        match proxy.GetProxy target with
        | null -> false
        | proxyUri when proxyUri = target -> false
        | proxyUri ->
            String.Equals(
                unbracket proxyUri.IdnHost,
                unbracket context.DnsEndPoint.Host,
                StringComparison.OrdinalIgnoreCase
            )
            && proxyUri.Port = context.DnsEndPoint.Port

let private connectFirst (endpoints: IPEndPoint list) (ct: CancellationToken) : Task<Stream> = task {
    let mutable connected: Stream = null
    let mutable lastError: exn = null
    let mutable remaining = endpoints

    while isNull connected && not (List.isEmpty remaining) do
        let endpoint = List.head remaining
        remaining <- List.tail remaining

        let socket =
            new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp, NoDelay = true)

        try
            do! socket.ConnectAsync(endpoint, ct)
            connected <- new NetworkStream(socket, true)
        with ex ->
            socket.Dispose()
            lastError <- ex

            // A cancellation ends the attempt; any other failure moves on to
            // the next address.
            if ex :? OperationCanceledException then
                remaining <- []

    if isNull connected then
        ExceptionDispatchInfo.Capture(lastError).Throw()

    return connected
}

/// `deliveryHandler` over a caller-supplied resolver — the seam a test uses
/// to resolve a name one way at validation and another at connection.
let internal deliveryHandlerWith
    (resolve: string -> CancellationToken -> Task<IPAddress[]>)
    (policy: WebhookUrlPolicy)
    (logger: ILogger)
    : SocketsHttpHandler =
    let handler = new SocketsHttpHandler(AllowAutoRedirect = false)

    handler.ConnectCallback <-
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>(fun context ct ->
            task {
                let host = context.DnsEndPoint.Host
                let port = context.DnsEndPoint.Port

                // The configured proxy is the operator's, and it resolves the
                // request's host itself; the validator's check is the guard
                // that remains in front of a proxied delivery.
                let trusted =
                    isProxyHop handler context
                    || isHostAllowed policy context.InitialRequestMessage.RequestUri.Host

                let! addresses = resolve host ct

                if Array.isEmpty addresses then
                    raise (HttpRequestException(sprintf "host '%s' did not resolve to any IP address" host))

                if not trusted then
                    match AddressClass.firstNonPublic addresses with
                    | Some(address, addressClass) ->
                        let refusal = connectRefusal host address addressClass

                        logger.Warn
                            $"[WebhookDispatcher] event=ssrf_blocked_at_connect host={host} port={port}: {refusal.Detail}"

                        raise (HttpRequestException refusal.Reason)
                    | None -> ()

                // An IPv4-mapped address is connected to as the IPv4 address
                // it carries, which is also what it was classified as.
                let endpoints = [
                    for address in addresses ->
                        IPEndPoint(
                            (if address.IsIPv4MappedToIPv6 then
                                 address.MapToIPv4()
                             else
                                 address),
                            port
                        )
                ]

                let! stream = connectFirst endpoints ct
                return stream
            }
            |> ValueTask<Stream>)

    handler

/// The primary handler webhook delivery runs on: redirects are not followed,
/// and every connection is made only to an address its connect step resolved
/// and classified public (or to the configured proxy, or to a host the policy
/// allowlists). The addresses are tried in the order DNS answered, so a
/// receiver behind several addresses is reached on the first that accepts.
/// A refusal is an `HttpRequestException` whose message is the tenant-facing
/// reason; the resolved address is logged through `logger`.
let deliveryHandler (policy: WebhookUrlPolicy) (logger: ILogger) : SocketsHttpHandler =
    deliveryHandlerWith resolveAsync policy logger