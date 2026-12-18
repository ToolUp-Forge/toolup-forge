# Migration — Phase 1319: webhook delivery connects only to the address it validated

> **Valid as of SDK 0.54.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive in the surface, narrowing in behaviour. Nothing is removed or retyped. A deployment whose
tenants register webhooks to public receivers needs no action; one that relied on a webhook reaching an internal
address, or on a receiver's redirect being followed, must act (below).

## What changes

1. **A receiver's redirect is not followed.** Delivery and test fires run on `WebhookUrlValidator.deliveryHandler`,
   a `SocketsHttpHandler` with redirects off. A `3xx` is recorded as the receiver's answer: a failed delivery, with
   its status, retried and dead-lettered as any other non-`2xx` is. Before, the client followed it, POSTs becoming
   GETs, to wherever the `Location` header pointed, internal hosts included.
2. **The connection is made only to an address the connect step classified.** The handler's connect step resolves
   the host itself, refuses when any address it resolved is not public, and connects only to those addresses, in the
   order DNS answered them. A name that resolved public when the URL was checked and internal when the connection was
   opened (DNS rebinding) is refused at the socket, as a failed attempt. A host on
   `ServerConfig.SecurityPosture.WebhookUrlAllowedHosts` skips the classification here as it does at the URL check.
3. **More ranges are refused.** One classifier, `AddressClass` in `ToolUp.Platform.Infra`, replaces the validator's
   own. Newly refused: `100.64.0.0/10` (carrier-grade NAT), the cloud metadata endpoints `168.63.129.16`,
   `100.100.100.200` and `fd00:ec2::254`, `fec0::/10`, multicast, `255.255.255.255`, the reserved, documentation and
   benchmarking ranges, the deprecated IPv4-compatible `::/96`, 6to4 (`2002::/16`, `192.88.99.0/24`), Teredo
   (`2001::/32`) and local-use NAT64 (`64:ff9b:1::/48`). An address under the well-known NAT64 prefix
   `64:ff9b::/96` is judged as the IPv4 address it carries, as an IPv4-mapped address already was, so an IPv6-only
   deployment behind DNS64 still reaches public receivers.
4. **A refusal names the class, never the resolved address.** The reason a registrar, a test fire and the delivery
   log see reads `TargetUrl host 'hooks.example.com' resolves to a private-network range (RFC 1918). …`; the address
   is in the server log's warning (`event=ssrf_blocked_at_delivery`, `ssrf_blocked_at_test_fire`,
   `ssrf_blocked_at_connect`, and the registration's `target rejected`).
5. **A failed delivery reads a bounded body.** The response headers are read first; a `2xx` body is not read at all,
   and a failure's body is read to at most 1,028 bytes for the delivery log's 256-character excerpt. Before, the
   whole body was buffered, up to 2 GiB, before it was trimmed.

## New surface

- `ToolUp.Platform.Infra.AddressClass` (a closed union) and its module: `classify : IPAddress -> AddressClass`,
  `isPublic : AddressClass -> bool`, `firstNonPublic : IPAddress seq -> (IPAddress * AddressClass) option` and
  `label : AddressClass -> string`. It is the classifier every guard on a connection to a host someone else named
  should ask.
- `WebhookUrlValidator.check : WebhookUrlPolicy -> string -> Result<unit, WebhookUrlRefusal>`, where
  `WebhookUrlRefusal = { Reason: string; Detail: string }`: `Reason` is for the caller, `Detail` (which adds the
  address) for a log. `validate` is unchanged in signature and answers `Reason`.
- `WebhookUrlValidator.deliveryHandler : WebhookUrlPolicy -> ILogger -> SocketsHttpHandler`.

## What a deployment does

- **A webhook to an internal receiver** (a staging service, a mock) names its host in
  `ServerConfig.SecurityPosture.WebhookUrlAllowedHosts`, as before. A host that resolved into one of the newly
  refused ranges, `100.64.0.0/10` most likely, needs the same entry.
- **A receiver that answers with a redirect** is given its final URL.
- **A host that builds `WebhookDispatcher.create` itself** builds its client over the handler to keep both
  guarantees: `new HttpClient(WebhookUrlValidator.deliveryHandler urlPolicy logger)`.
- **A deployment that sends outbound traffic through a forward proxy** (`HTTP_PROXY`, `HTTPS_PROXY`) still does: the
  handler connects to the configured proxy, and the proxy resolves the receiver. The connect-time classification
  cannot see that resolution, so only the URL check stands in front of a proxied delivery.
- **Text matching a refusal's resolved address** reads the server log instead; the reason no longer carries it.
