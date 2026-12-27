// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.KestrelRequestTargetTests

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Runtime.ExceptionServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Hosting.Server.Features
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging

// ─── What Kestrel hands a handler for a hostile request target ─────────
//
// A pin, not a rule. Each case writes one request line over a raw socket
// to a REAL Kestrel listener (loopback, port 0, the listener built the way
// the platform's default loopback listen plan builds it: the stock web
// application builder and a plain `http://` URL, every Kestrel limit and
// protocol at its default). The in-memory test server is deliberately not
// used: it never runs Kestrel's request-line parser, which is the thing
// being pinned.
//
// For each target the case records either the status Kestrel answered
// before any handler ran, or what the handler saw: `HttpRequest.Path`,
// `HttpRequest.PathBase` and `IHttpRequestFeature.RawTarget`. The expected
// values are literals below, one per case, so a runtime upgrade that
// changes any of them fails that case by name. docs/security/
// aspnetcore-advisories.md reads these results.

/// What a request produced: a status Kestrel answered without reaching the
/// handler, the three values the handler saw, or, when Kestrel answered with
/// an HTTP/2 GOAWAY frame, that frame's error code.
type Observed =
    | Refused of status: int
    | Seen of path: string * pathBase: string * rawTarget: string
    | Http2GoAway of errorCode: int

/// Control characters and anything outside printable ASCII are written as
/// `<XX>` (the UTF-16 code unit in hex), so a NUL or a replacement
/// character is visible in a literal and in a failure message.
let private visible (s: string) : string =
    let b = StringBuilder()

    for c in s do
        if c < ' ' || c > '~' then
            b.AppendFormat("<{0:X2}>", int c) |> ignore
        else
            b.Append c |> ignore

    b.ToString()

/// The handler's report, one value per line, each through `visible`.
let private report (ctx: HttpContext) : string =
    let raw = ctx.Features.Get<IHttpRequestFeature>().RawTarget

    String.concat "\n" [
        visible ctx.Request.Path.Value
        visible ctx.Request.PathBase.Value
        visible raw
    ]

/// Read Kestrel's answer: the status of a refusal, the handler's report on
/// a 200, or the error code of an HTTP/2 GOAWAY.
let private observe (bytes: byte[]) : Observed =
    let text = Encoding.UTF8.GetString bytes

    if text.StartsWith "HTTP/1.1 " then
        match int (text.Substring(9, 3)) with
        | 200 ->
            match text.Substring(text.IndexOf "\r\n\r\n" + 4).Split('\n') with
            | [| path; pathBase; raw |] -> Seen(path, pathBase, raw)
            | other -> failwithf "unexpected handler report: %A" other
        | status -> Refused status
    elif bytes.Length >= 17 && bytes.[3] = 7uy then
        // An HTTP/2 frame header is nine bytes and its fourth names the
        // type; a GOAWAY's payload is the last stream id, then the error
        // code, both big-endian.
        Http2GoAway(int (Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(ReadOnlySpan(bytes, 13, 4))))
    else
        failwithf "an answer that is neither HTTP/1.1 nor an HTTP/2 GOAWAY: %d bytes" bytes.Length

/// Send `requestBytes` to the listener on a raw socket and read the whole
/// answer: every request carries `Connection: close`, and Kestrel closes
/// after a refusal.
let private send (app: WebApplication) (requestBytes: byte[]) : Task<Observed> = task {
    do! app.StartAsync()

    let port =
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses
        |> Seq.head
        |> fun address -> Uri(address).Port

    // A bound on the whole exchange, not a wait: the read returns as soon
    // as Kestrel closes the connection.
    use bound = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)
    use client = new TcpClient()
    do! client.ConnectAsync(IPAddress.Loopback, port, bound.Token)
    use stream = client.GetStream()
    do! stream.WriteAsync(ReadOnlyMemory requestBytes, bound.Token)
    use answer = new MemoryStream()
    do! stream.CopyToAsync(answer, bound.Token)
    return observe (answer.ToArray())
}

/// Build a listener the way the default loopback listen plan does, run one
/// exchange against it, and dispose it on every path.
let private exchange (requestBytes: byte[]) : Task<Observed> = task {
    let builder = WebApplication.CreateBuilder()
    builder.Logging.ClearProviders() |> ignore
    builder.WebHost.UseUrls "http://127.0.0.1:0" |> ignore
    let app = builder.Build()

    app.Run(
        RequestDelegate(fun ctx ->
            let body = Encoding.UTF8.GetBytes(report ctx)
            ctx.Response.StatusCode <- 200
            ctx.Response.ContentType <- "text/plain; charset=utf-8"
            ctx.Response.ContentLength <- Nullable(int64 body.Length)
            ctx.Response.Body.WriteAsync(body, 0, body.Length))
    )

    let! outcome = task {
        try
            let! observed = send app requestBytes
            return Ok observed
        with failure ->
            return Error(ExceptionDispatchInfo.Capture failure)
    }

    do! app.DisposeAsync().AsTask()

    match outcome with
    | Ok observed -> return observed
    | Error failure ->
        failure.Throw()
        return Unchecked.defaultof<Observed>
}

/// One HTTP/1.1 request with `target` as its request target. `prefix` and
/// `suffix` are raw bytes placed around the target, for the cases that
/// need a byte no string literal here should carry (a NUL, a lone 0xC0).
let private requestFor (prefix: byte[]) (target: string) (suffix: byte[]) (host: string) : byte[] =
    Array.concat [
        Encoding.ASCII.GetBytes "GET "
        prefix
        Encoding.ASCII.GetBytes target
        suffix
        Encoding.ASCII.GetBytes $" HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n"
    ]

let private request (target: string) = requestFor [||] target [||] "127.0.0.1"

/// A named case: what goes on the wire, and the literal it must produce.
type private Case = {
    Name: string
    Request: byte[]
    Expected: Observed
}

// ── The expected values, one literal per case ─────────────────────────

/// `%2F` stays encoded in the path: the decoder leaves it alone, so a
/// segment rule over `Path` sees one segment `a%2Fb`.
let encodedSlashExpected = Seen("/a%2Fb", "", "/a%2Fb")

/// A plain dot segment is removed before the handler: the path no longer
/// shows `..`; only the raw target does.
let dotSegmentExpected = Seen("/b", "", "/a/../b")

/// An encoded dot segment is decoded and then removed, exactly as the plain
/// one: the path shows neither the encoding nor the `..`.
let encodedDotSegmentExpected = Seen("/b", "", "/a/%2E%2E/b")

/// A literal backslash is not a separator to Kestrel: it reaches the path
/// as one character inside a segment.
let backslashExpected = Seen(@"/a\b", "", @"/a\b")

/// An encoded backslash is decoded into the path: the path shows a
/// backslash where the client sent `%5C`.
let encodedBackslashExpected = Seen(@"/a\b", "", "/a%5Cb")

/// A raw NUL in the request line is refused before any handler runs.
let nulExpected = Refused 400

/// An encoded NUL is refused too.
let encodedNulExpected = Refused 400

/// An overlong UTF-8 encoding of `/` is not decoded: the invalid sequence
/// stays percent-encoded in the path, so it never becomes a separator.
let overlongExpected = Seen("/a%C0%AFb", "", "/a%C0%AFb")

/// Raw non-ASCII bytes forming an overlong encoding are refused.
let rawOverlongExpected = Refused 400

/// A doubled slash is kept: the path shows an empty segment.
let doubledSlashExpected = Seen("/a//b", "", "/a//b")

/// A trailing dot on a segment name is kept as part of the name.
let trailingDotExpected = Seen("/a/b.", "", "/a/b.")

/// A trailing `.` segment is removed, leaving the trailing slash.
let trailingDotSegmentExpected = Seen("/a/", "", "/a/.")

/// An absolute-form target is accepted when its authority is the Host
/// header's: the path is the target's path, the raw target the whole URI.
let absoluteFormExpected = Seen("/a/b", "", "http://127.0.0.1/a/b")

/// An absolute-form target whose authority differs from the Host header is
/// refused.
let absoluteFormOtherHostExpected = Refused 400

/// The HTTP/2 connection preface sent in clear: Kestrel recognises it and
/// answers with a GOAWAY whose error code is HTTP_1_1_REQUIRED (0x0d), so
/// the default plain-HTTP listener never serves a request over HTTP/2.
let h2cPrefaceExpected = Http2GoAway 0x0d

let private cases: Case list = [
    {
        Name = "encoded slash"
        Request = request "/a%2Fb"
        Expected = encodedSlashExpected
    }
    {
        Name = "dot segment"
        Request = request "/a/../b"
        Expected = dotSegmentExpected
    }
    {
        Name = "encoded dot segment"
        Request = request "/a/%2E%2E/b"
        Expected = encodedDotSegmentExpected
    }
    {
        Name = "backslash"
        Request = request @"/a\b"
        Expected = backslashExpected
    }
    {
        Name = "encoded backslash"
        Request = request "/a%5Cb"
        Expected = encodedBackslashExpected
    }
    {
        Name = "NUL"
        Request = requestFor [||] "/a" [| 0uy; byte 'b' |] "127.0.0.1"
        Expected = nulExpected
    }
    {
        Name = "encoded NUL"
        Request = request "/a%00b"
        Expected = encodedNulExpected
    }
    {
        Name = "overlong UTF-8"
        Request = request "/a%C0%AFb"
        Expected = overlongExpected
    }
    {
        Name = "raw overlong UTF-8"
        Request = requestFor [||] "/a" [| 0xC0uy; 0xAFuy; byte 'b' |] "127.0.0.1"
        Expected = rawOverlongExpected
    }
    {
        Name = "doubled slash"
        Request = request "/a//b"
        Expected = doubledSlashExpected
    }
    {
        Name = "trailing dot"
        Request = request "/a/b."
        Expected = trailingDotExpected
    }
    {
        Name = "trailing dot segment"
        Request = request "/a/."
        Expected = trailingDotSegmentExpected
    }
    {
        Name = "absolute-form"
        Request = request "http://127.0.0.1/a/b"
        Expected = absoluteFormExpected
    }
    {
        Name = "absolute-form naming another host"
        Request = request "http://other.example/a/b"
        Expected = absoluteFormOtherHostExpected
    }
    {
        Name = "HTTP/2 preface in clear"
        Request = Encoding.ASCII.GetBytes "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"
        Expected = h2cPrefaceExpected
    }
]

let tests =
    testList "KestrelRequestTarget" [
        for case in cases do
            testTask case.Name {
                let! observed = exchange case.Request
                Expect.equal observed case.Expected $"what Kestrel handed over for the {case.Name} target"
            }
    ]