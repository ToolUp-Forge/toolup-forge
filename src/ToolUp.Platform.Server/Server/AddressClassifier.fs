// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform.Infra

open System.Net
open System.Net.Sockets

// ─── The one address classifier for outbound calls to a chosen host ──
//
// A server that connects to a host someone else named (a tenant's webhook,
// a user's push endpoint, a tenant-authored data source) must not become a
// way into the network it runs in. Every such guard asks the same question
// of an IP address, "is this a routable public address, and if not, what
// is it?", and answers it here, once, so two guards cannot disagree about a
// range. The answer is a class, never the address: a refusal that echoes
// the resolved address lets a caller enumerate internal DNS.
//
// Ranges are those the IANA special-purpose registries mark as not
// globally reachable, plus the cloud instance-metadata endpoints that sit
// inside ranges a deployment might otherwise allow. An IPv4 address carried
// inside IPv6 (IPv4-mapped, and the well-known NAT64 prefix a DNS64
// resolver synthesises) is classified by the IPv4 address it carries, so
// `::ffff:127.0.0.1` is loopback and a NAT64 name for a public host stays
// public.

/// What kind of address an IP is, for a guard deciding whether a server
/// may connect to it. Only `Public` is routable on the public internet.
[<RequireQualifiedAccess>]
type AddressClass =
    /// Globally routable.
    | Public
    /// `0.0.0.0/8` and `::` — "this network", which reaches the host itself.
    | Unspecified
    /// `127.0.0.0/8` and `::1`.
    | Loopback
    /// The RFC 1918 ranges `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`.
    | PrivateNetwork
    /// `100.64.0.0/10`, the carrier-grade NAT shared range (RFC 6598).
    | SharedAddressSpace
    /// `169.254.0.0/16` and `fe80::/10`.
    | LinkLocal
    /// A cloud instance-metadata or platform-agent endpoint:
    /// `169.254.169.254`, `168.63.129.16`, `100.100.100.200`, `fd00:ec2::254`.
    | CloudMetadata
    /// `fc00::/7`.
    | UniqueLocal
    /// `fec0::/10`, the deprecated IPv6 site-local range.
    | SiteLocal
    /// `224.0.0.0/4` and `ff00::/8`.
    | Multicast
    /// `255.255.255.255`.
    | Broadcast
    /// Reserved, documentation, benchmarking, protocol-assignment and
    /// discard ranges: `192.0.0.0/24`, `192.0.2.0/24`, `198.18.0.0/15`,
    /// `198.51.100.0/24`, `203.0.113.0/24`, `240.0.0.0/4`, the deprecated
    /// IPv4-compatible `::/96`, `100::/64`, `2001:db8::/32`.
    | Reserved
    /// IPv6 transition mechanisms whose far end the server cannot judge:
    /// 6to4 `2002::/16` and its relay `192.88.99.0/24`, Teredo `2001::/32`,
    /// and the local-use NAT64 prefix `64:ff9b:1::/48`.
    | TransitionTunnel
    /// Neither IPv4 nor IPv6.
    | UnknownFamily

[<RequireQualifiedAccess>]
module AddressClass =

    let private classifyV4 (b: byte[]) : AddressClass =
        match b[0], b[1], b[2], b[3] with
        | 255uy, 255uy, 255uy, 255uy -> AddressClass.Broadcast
        | 169uy, 254uy, 169uy, 254uy
        | 168uy, 63uy, 129uy, 16uy
        | 100uy, 100uy, 100uy, 200uy -> AddressClass.CloudMetadata
        | 0uy, _, _, _ -> AddressClass.Unspecified
        | 10uy, _, _, _ -> AddressClass.PrivateNetwork
        | 100uy, b1, _, _ when b1 &&& 0xC0uy = 64uy -> AddressClass.SharedAddressSpace
        | 127uy, _, _, _ -> AddressClass.Loopback
        | 169uy, 254uy, _, _ -> AddressClass.LinkLocal
        | 172uy, b1, _, _ when b1 >= 16uy && b1 <= 31uy -> AddressClass.PrivateNetwork
        | 192uy, 0uy, 0uy, _
        | 192uy, 0uy, 2uy, _ -> AddressClass.Reserved
        | 192uy, 88uy, 99uy, _ -> AddressClass.TransitionTunnel
        | 192uy, 168uy, _, _ -> AddressClass.PrivateNetwork
        | 198uy, b1, _, _ when b1 = 18uy || b1 = 19uy -> AddressClass.Reserved
        | 198uy, 51uy, 100uy, _
        | 203uy, 0uy, 113uy, _ -> AddressClass.Reserved
        | b0, _, _, _ when b0 >= 224uy && b0 <= 239uy -> AddressClass.Multicast
        | b0, _, _, _ when b0 >= 240uy -> AddressClass.Reserved
        | _ -> AddressClass.Public

    let private zeroes (b: byte[]) (from: int) (until: int) =
        seq { from..until } |> Seq.forall (fun i -> b[i] = 0uy)

    let private classifyV6 (b: byte[]) : AddressClass =
        if zeroes b 0 15 then
            AddressClass.Unspecified
        elif zeroes b 0 14 && b[15] = 1uy then
            AddressClass.Loopback
        elif zeroes b 0 9 && b[10] = 0xFFuy && b[11] = 0xFFuy then
            // ::ffff:0:0/96, IPv4-mapped: the socket reaches the IPv4 address.
            classifyV4 b[12..15]
        elif zeroes b 0 11 then
            AddressClass.Reserved
        elif b[0] = 0x00uy && b[1] = 0x64uy && b[2] = 0xFFuy && b[3] = 0x9Buy then
            // 64:ff9b::/96 is the well-known NAT64 prefix: the translator
            // reaches the IPv4 address in the last four bytes. The local-use
            // 64:ff9b:1::/48 places it by a prefix length only the network knows.
            if zeroes b 4 11 then
                classifyV4 b[12..15]
            elif b[4] = 0uy && b[5] = 1uy then
                AddressClass.TransitionTunnel
            else
                AddressClass.Reserved
        elif b[0] = 0x01uy && zeroes b 1 7 then
            AddressClass.Reserved
        elif b[0] = 0x20uy && b[1] = 0x01uy && b[2] = 0x00uy && b[3] = 0x00uy then
            AddressClass.TransitionTunnel
        elif b[0] = 0x20uy && b[1] = 0x01uy && b[2] = 0x0Duy && b[3] = 0xB8uy then
            AddressClass.Reserved
        elif b[0] = 0x20uy && b[1] = 0x02uy then
            AddressClass.TransitionTunnel
        elif
            b[0] = 0xFDuy
            && b[1] = 0x00uy
            && b[2] = 0x0Euy
            && b[3] = 0xC2uy
            && zeroes b 4 13
            && b[14] = 0x02uy
            && b[15] = 0x54uy
        then
            AddressClass.CloudMetadata
        elif b[0] &&& 0xFEuy = 0xFCuy then
            AddressClass.UniqueLocal
        elif b[0] = 0xFEuy && b[1] &&& 0xC0uy = 0x80uy then
            AddressClass.LinkLocal
        elif b[0] = 0xFEuy && b[1] &&& 0xC0uy = 0xC0uy then
            AddressClass.SiteLocal
        elif b[0] = 0xFFuy then
            AddressClass.Multicast
        else
            AddressClass.Public

    /// The class of one address. Total: every address has exactly one.
    let classify (address: IPAddress) : AddressClass =
        match address.AddressFamily with
        | AddressFamily.InterNetwork -> classifyV4 (address.GetAddressBytes())
        | AddressFamily.InterNetworkV6 -> classifyV6 (address.GetAddressBytes())
        | _ -> AddressClass.UnknownFamily

    /// Whether a server may connect to an address of this class on a caller's
    /// behalf without an operator having named the host.
    let isPublic (addressClass: AddressClass) : bool = addressClass = AddressClass.Public

    /// The first address of `addresses` that is not public, with its class:
    /// the guard's verdict over every address a name resolved to, since a
    /// connection may be made to any of them.
    let firstNonPublic (addresses: IPAddress seq) : (IPAddress * AddressClass) option =
        addresses
        |> Seq.map (fun address -> address, classify address)
        |> Seq.tryFind (snd >> isPublic >> not)

    /// The class as a phrase for a refusal a caller reads. It names the
    /// range, never the address, so a refusal cannot be used to map
    /// internal DNS.
    let label (addressClass: AddressClass) : string =
        match addressClass with
        | AddressClass.Public -> "a public address"
        | AddressClass.Unspecified -> "the unspecified (this-network) range"
        | AddressClass.Loopback -> "a loopback address"
        | AddressClass.PrivateNetwork -> "a private-network range (RFC 1918)"
        | AddressClass.SharedAddressSpace -> "the carrier-grade NAT shared range (100.64.0.0/10)"
        | AddressClass.LinkLocal -> "a link-local address"
        | AddressClass.CloudMetadata -> "a cloud instance-metadata address"
        | AddressClass.UniqueLocal -> "a unique-local IPv6 range (fc00::/7)"
        | AddressClass.SiteLocal -> "the site-local IPv6 range (fec0::/10)"
        | AddressClass.Multicast -> "a multicast range"
        | AddressClass.Broadcast -> "the broadcast address"
        | AddressClass.Reserved -> "a reserved or documentation range"
        | AddressClass.TransitionTunnel -> "an IPv6 transition-tunnel range"
        | AddressClass.UnknownFamily -> "an address family other than IPv4 or IPv6"