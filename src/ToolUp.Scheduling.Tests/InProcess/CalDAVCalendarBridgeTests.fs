module ToolUp.Scheduling.Tests.InProcess.CalDAVCalendarBridgeTests

open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Text
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Secrets
open ToolUp.Scheduling
open ToolUp.Scheduling.SchedulingTypes
open ToolUp.Scheduling.ICalendarBridge
open ToolUp.Calendar.CalDAV
open ToolUp.Scheduling.Tests.Contracts
open ToolUp.Platform.Compose

// ─── Binding 2 of the ICalendarBridge contract pack ─────────────────
//
// The REAL `CalDAVCalendarBridge`, over a stub `HttpMessageHandler`
// standing in for the CalDAV server: it answers `PROPFIND` /
// `REPORT calendar-query` / `PUT` / `DELETE` the way RFC 4791 says a
// server does, holding the collection in a dictionary. Every line of
// the bridge — request composition, multistatus parsing, status
// classification, the iCalendar payload — is exercised; only the
// socket is not.
//
// A live case against a real server rides the same harness, gated on
// `TOOLUP_CALDAV_URL` so a fresh checkout is green with no
// credentials (the Phase 161 `TOOLUP_TIMESCALE_CONN` precedent).

[<Literal>]
let private CollectionPath = "/dav/calendars/alice/work"

[<Literal>]
let private BaseUrl = "https://caldav.invalid"

[<Literal>]
let private Password = "app-password-value"

/// A minimal in-memory CalDAV server. Keyed by the href each event
/// occupies, exactly as a collection is.
type StubCalDAVServer() =
    let events = Dictionary<string, string * DateTimeOffset option>()

    /// Every request the stub saw, for the assertions that are about
    /// the REQUEST rather than the response.
    member val Requests = ResizeArray<string * string>() with get

    member _.Events = events

    member _.Put(href: string, ics: string) = events[href] <- (ics, None)

    member _.Set(href: string, ics: string, modified: DateTimeOffset option) = events[href] <- (ics, modified)

    member _.TryGet(href: string) =
        match events.TryGetValue href with
        | true, v -> Some v
        | _ -> None

    member _.Delete(href: string) = events.Remove href |> ignore

/// Normalise an absolute request URL to the path form a `multistatus`
/// href carries — which is the whole point of the stub answering in
/// path form: a server does, and the bridge has to cope.
let private pathOf (url: Uri) = url.AbsolutePath

let private isInCollection (path: string) =
    path.StartsWith(CollectionPath, StringComparison.OrdinalIgnoreCase)

let private xmlEscape (value: string) =
    value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")

let private timeRangeOf (body: string) =
    let m = Regex.Match(body, "start=\"([0-9TZ]+)\"\\s+end=\"([0-9TZ]+)\"")

    if not m.Success then
        None
    else
        let parse (v: string) =
            match
                DateTime.TryParseExact(
                    v.TrimEnd 'Z',
                    "yyyyMMddTHHmmss",
                    null,
                    Globalization.DateTimeStyles.AssumeUniversal
                )
            with
            | true, d -> Some(DateTimeOffset(d.ToUniversalTime(), TimeSpan.Zero))
            | _ -> None

        match parse m.Groups[1].Value, parse m.Groups[2].Value with
        | Some s, Some e -> Some(s, e)
        | _ -> None

/// The event's DTSTART, read back out of the stored ICS — the stub
/// filters on it exactly as a server's `time-range` does.
let private dtStartOf (ics: string) =
    match iCalendar.parse ics with
    | Ok calendar ->
        match calendar.Events with
        | v :: _ -> Some v.DtStart
        | [] -> None
    | Error _ -> None

type StubHandler(server: StubCalDAVServer) =
    inherit HttpMessageHandler()

    let respond (status: HttpStatusCode) (body: string) (contentType: string) =
        let response = new HttpResponseMessage(status)
        response.Content <- new StringContent(body, Encoding.UTF8, contentType)
        response

    let multistatus (rows: (string * string * DateTimeOffset option) list) =
        let entries =
            rows
            |> List.map (fun (href, ics, modified) ->
                let lastModified =
                    match modified with
                    | Some m -> sprintf "<D:getlastmodified>%s</D:getlastmodified>" (m.ToString "R")
                    | None -> ""

                sprintf
                    "<D:response><D:href>%s</D:href><D:propstat><D:prop><D:getetag>\"%d\"</D:getetag>%s<C:calendar-data>%s</C:calendar-data></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>"
                    (xmlEscape href)
                    (abs (ics.GetHashCode()))
                    lastModified
                    (xmlEscape ics))
            |> String.concat ""

        sprintf
            """<?xml version="1.0" encoding="utf-8"?><D:multistatus xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav">%s</D:multistatus>"""
            entries

    override _.SendAsync(request: HttpRequestMessage, _ct: CancellationToken) : Task<HttpResponseMessage> = task {
        let path = pathOf request.RequestUri
        let method = request.Method.Method
        server.Requests.Add(method, path)

        let! body =
            match request.Content with
            | null -> Task.FromResult ""
            | content -> content.ReadAsStringAsync()

        match method with
        | "PROPFIND" ->
            if path.TrimEnd '/' = CollectionPath then
                return respond (enum<HttpStatusCode> 207) (multistatus []) "application/xml"
            else
                return respond HttpStatusCode.NotFound "not found" "text/plain"

        | "REPORT" ->
            if path.TrimEnd '/' <> CollectionPath then
                return respond HttpStatusCode.NotFound "not found" "text/plain"
            else
                let range = timeRangeOf body

                let rows =
                    server.Events
                    |> Seq.choose (fun kvp ->
                        let href = kvp.Key
                        let ics, modified = kvp.Value

                        let inRange =
                            match range, dtStartOf ics with
                            | Some(rangeStart, rangeEnd), Some start -> start >= rangeStart && start <= rangeEnd
                            | _ -> true

                        if inRange then Some(href, ics, modified) else None)
                    |> List.ofSeq

                return respond (enum<HttpStatusCode> 207) (multistatus rows) "application/xml"

        | "PUT" ->
            if not (isInCollection path) then
                return respond HttpStatusCode.NotFound "no such collection" "text/plain"
            else
                server.Put(path, body)
                return respond HttpStatusCode.Created "" "text/plain"

        | "DELETE" ->
            match server.TryGet path with
            | None -> return respond HttpStatusCode.NotFound "gone already" "text/plain"
            | Some _ ->
                server.Delete path
                return respond HttpStatusCode.NoContent "" "text/plain"

        | other -> return respond HttpStatusCode.MethodNotAllowed other "text/plain"
    }

/// An `ISecretStore` serving one password in every scope — the shape
/// the bridge reads on every call. Read-only: the bridge only ever
/// gets, so the write half refuses rather than pretending.
type private FixedSecretStore(password: string option) =
    interface ISecretStore with
        member _.GetSecret(_scopeId, key) = async {
            if key = CalDAVSettings.SecretKey then
                return password
            else
                return None
        }

        member _.SetSecret(_scopeId, _key, _value) = async { return Error "the CalDAV test secret store is read-only" }

        member _.DeleteSecret(_scopeId, _key) = async { return Error "the CalDAV test secret store is read-only" }

        member _.ListKeys(_scopeId) = async {
            return
                match password with
                | Some _ -> [ CalDAVSettings.SecretKey ]
                | None -> []
        }

let private settings: CalDAVSettings = {
    CalDAVSettings.defaults with
        BaseUrl = BaseUrl
        Username = "alice"
        PullWindowDays = 3650
        PullLookbackDays = 3650
}

/// Out-of-band edit against the stub's own collection: parse the stored
/// ICS, transform the booking, re-emit, stamp `getlastmodified`.
let private externalEdit
    (server: StubCalDAVServer)
    (href: string)
    (transform: Booking -> Booking)
    (at: DateTimeOffset)
    =
    let defaults: Booking = {
        ICalendarBridgeContract.makeBooking "" "" DateTimeOffset.MinValue with
            Title = ""
            Metadata = Map.empty
    }

    match server.TryGet href with
    | None -> failwithf "stub CalDAV server has no event at %s" href
    | Some(ics, _) ->
        match iCalendar.parse ics with
        | Error e -> failwithf "stored ICS at %s is unparseable: %s" href e
        | Ok calendar ->
            match calendar.Events with
            | [] -> failwithf "stored ICS at %s has no VEVENT" href
            | vevent :: _ ->
                let edited = transform (iCalendar.vEventToBooking defaults vevent)

                let reemitted =
                    iCalendar.emit {
                        calendar with
                            Events = [ iCalendar.bookingToVEvent edited ]
                    }

                server.Set(href, reemitted, Some at)

let private harness () : ICalendarBridgeContract.BridgeHarness =
    let server = StubCalDAVServer()

    let bridge =
        CalDAVCalendarBridge(FixedSecretStore(Some Password), settings, new StubHandler(server))

    {
        Bridge = bridge
        Link = {
            ScopeId = "team-" + Guid.NewGuid().ToString("N").Substring(0, 8)
            ResourceId = "room-101"
            ExternalCalendarId = CollectionPath
            UserId = UserId "alice"
        }
        MissingCalendarId = "/dav/calendars/alice/nowhere"
        ExternalEdit = externalEdit server
    }

// ─── The env-gated live case ────────────────────────────────────────
//
// Runs only when `TOOLUP_CALDAV_URL` is set, so a fresh checkout is
// green without a server. When it IS set the bridge is exercised
// against the real thing over the same contract pack, with
// `TOOLUP_CALDAV_USERNAME` and the password from the environment
// secret shape.

let private liveEnv (name: string) =
    match Environment.GetEnvironmentVariable name with
    | null
    | "" -> None
    | v -> Some v

let private liveTests =
    match liveEnv ConfigKeys.Names.calDavUrl, liveEnv "TOOLUP_SECRET_PLATFORM_CALDAV_PASSWORD" with
    | Some url, Some password ->
        let liveSettings = {
            CalDAVSettings.defaults with
                BaseUrl = url
                Username = liveEnv ConfigKeys.Names.calDavUsername |> Option.defaultValue "test"
                EndpointOverride = liveEnv ConfigKeys.Names.calDavEndpoint
        }

        let collection = liveEnv "TOOLUP_CALDAV_COLLECTION" |> Option.defaultValue "/"

        testList "CalDAV (live)" [
            testAsync "the configured collection answers a PROPFIND" {
                let bridge =
                    CalDAVCalendarBridge(FixedSecretStore(Some password), liveSettings) :> ICalendarBridge

                let link: CalendarLinkRef = {
                    ScopeId = "_platform"
                    ResourceId = "live-probe"
                    ExternalCalendarId = collection
                    UserId = UserId liveSettings.Username
                }

                match! bridge.LinkResource link with
                | Ok() -> ()
                | Error e -> failtestf "live CalDAV server refused the link: %s" (BridgeError.message e)
            }
        ]
    | _ ->
        testList "CalDAV (live)" [
            // Pending, not absent: the list stays in the registered set
            // so a checkout that DOES have a server runs it, and one that
            // does not can see why it did not.
            ptestCase "skipped — set TOOLUP_CALDAV_URL and TOOLUP_SECRET_PLATFORM_CALDAV_PASSWORD to run"
            <| fun _ -> ()
        ]

/// Serves one canned response to every request, counting the requests, the
/// responses disposed and the body bytes the client pulled.
type private CannedHandler(contentLength: int64, body: byte[] option) =
    inherit HttpMessageHandler()

    member val Requests = 0 with get, set
    member val Disposed = 0 with get, set
    member val Served = 0L with get, set

    override this.SendAsync(_request, _ct) =
        this.Requests <- this.Requests + 1

        // Chunk by chunk, with no declared length, so nothing but the reader's
        // own limit can stop an oversized body.
        let content =
            { new HttpContent() with
                override _.SerializeToStreamAsync(stream, _context) = task {
                    match body with
                    | Some bytes ->
                        this.Served <- int64 bytes.Length
                        do! stream.WriteAsync(bytes, 0, bytes.Length)
                    | None ->
                        let chunk = Array.create 65536 (byte ' ')

                        while this.Served < contentLength do
                            do! stream.WriteAsync(chunk, 0, chunk.Length)
                            this.Served <- this.Served + int64 chunk.Length
                }

                override _.TryComputeLength(length: byref<int64>) =
                    length <- 0L
                    false

                override _.Dispose(disposing: bool) =
                    if disposing then
                        this.Disposed <- this.Disposed + 1
            }

        Task.FromResult(new HttpResponseMessage(enum<HttpStatusCode> 207, Content = content))

let private linkTo (calendarId: ExternalCalendarId) : CalendarLinkRef = {
    ScopeId = "team-containment"
    ResourceId = "room-101"
    ExternalCalendarId = calendarId
    UserId = UserId "alice"
}

let private someBooking =
    ICalendarBridgeContract.makeBooking "bk-pin" "room-101" (DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero))

let private bridgeOver (handler: HttpMessageHandler) =
    CalDAVCalendarBridge(FixedSecretStore(Some Password), settings, handler) :> ICalendarBridge

/// Every bridge verb that sends a request, against one calendar id.
let private everyVerb (bridge: ICalendarBridge) (calendarId: ExternalCalendarId) = [
    "link", bridge.LinkResource(linkTo calendarId)
    "pull",
    async {
        let! pulled = bridge.Pull(linkTo calendarId, None, someBooking)
        return Result.map ignore pulled
    }
    "push",
    async {
        let! pushed = bridge.Push(linkTo calendarId, someBooking, None)
        return Result.map ignore pushed
    }
    "cancel",
    async {
        let! cancelled = bridge.Push(linkTo calendarId, { someBooking with Status = Cancelled }, None)
        return Result.map ignore cancelled
    }
]

/// A loopback HTTP server on a free port answering every request through
/// `respond`; the caller disposes it.
let private loopback (respond: HttpListenerContext -> unit) =
    let probe = new Sockets.TcpListener(IPAddress.Loopback, 0)
    probe.Start()
    let port = (probe.LocalEndpoint :?> IPEndPoint).Port
    probe.Stop()

    let listener = new HttpListener()
    listener.Prefixes.Add(sprintf "http://localhost:%d/" port)
    listener.Start()

    let serve = async {
        try
            while listener.IsListening do
                let! context = listener.GetContextAsync() |> Async.AwaitTask
                respond context
                context.Response.Close()
        with _ ->
            ()
    }

    Async.Start serve
    listener, sprintf "http://localhost:%d" port

let private containmentTests =
    testList "containment" [
        for calendarId in
            [
                "https://attacker.invalid/dav/calendars/alice/work"
                "https://caldav.invalid.attacker.invalid/work"
                "https://caldav.invalid@attacker.invalid/work"
                "http://caldav.invalid/dav/calendars/alice/work"
                "https://caldav.invalid:8443/dav/calendars/alice/work"
            ] do
            testAsync (sprintf "an off-origin calendar id is refused before any request: %s" calendarId) {
                let handler = new CannedHandler(0L, Some [||])

                for verb, call in everyVerb (bridgeOver handler) calendarId do
                    match! call with
                    | Error(ExternalRejected(0, _)) -> ()
                    | other -> failtestf "%s: expected a refusal, got %A" verb other

                Expect.equal handler.Requests 0 "no request, so no credential, left the bridge"
            }

        testAsync "an off-origin stored event id is refused before any request" {
            let handler = new CannedHandler(0L, Some [||])
            let bridge = bridgeOver handler
            let existing = Some "https://attacker.invalid/bk-pin.ics"

            for booking in [ someBooking; { someBooking with Status = Cancelled } ] do
                match! bridge.Push(linkTo CollectionPath, booking, existing) with
                | Error(ExternalRejected(0, _)) -> ()
                | other -> failtestf "expected a refusal, got %A" other

            Expect.equal handler.Requests 0 "no request, so no credential, left the bridge"
        }

        testAsync "an absolute calendar id on the configured origin is accepted however it is spelled" {
            for origin in [ BaseUrl; "https://CALDAV.invalid"; "https://caldav.invalid:443" ] do
                match!
                    (bridgeOver (new StubHandler(StubCalDAVServer()))).LinkResource(linkTo (origin + CollectionPath))
                with
                | Ok() -> ()
                | Error e -> failtestf "%s was refused: %s" origin (BridgeError.message e)
        }

        testAsync "a redirect is handed back, not followed to another origin" {
            let mutable elsewhereRequests = 0

            let elsewhere, elsewhereUrl =
                loopback (fun context ->
                    elsewhereRequests <- elsewhereRequests + 1
                    context.Response.StatusCode <- 207)

            use _ = elsewhere

            let configured, configuredUrl =
                loopback (fun context ->
                    context.Response.StatusCode <- 307
                    context.Response.RedirectLocation <- elsewhereUrl + CollectionPath)

            use _ = configured

            // The production constructor: the transport it builds is the subject.
            let bridge =
                CalDAVCalendarBridge(
                    FixedSecretStore(Some Password),
                    {
                        settings with
                            BaseUrl = configuredUrl
                    }
                )
                :> ICalendarBridge

            match! bridge.LinkResource(linkTo CollectionPath) with
            | Error(ExternalRejected(307, _)) -> ()
            | other -> failtestf "expected the 307 itself, got %A" other

            Expect.equal elsewhereRequests 0 "the redirect target was never contacted"
        }

        testAsync "a multistatus carrying a DTD is malformed, and its entities are never expanded" {
            let payload =
                """<?xml version="1.0"?><!DOCTYPE m [<!ENTITY e "BEGIN:VCALENDAR">]><D:multistatus xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav"><D:response><D:href>/x.ics</D:href><C:calendar-data>&e;</C:calendar-data></D:response></D:multistatus>"""

            let handler = new CannedHandler(0L, Some(Encoding.UTF8.GetBytes payload))

            match! (bridgeOver handler).Pull(linkTo CollectionPath, None, someBooking) with
            | Error(MalformedPayload message) ->
                Expect.stringContains message "multistatus could not be parsed" "refused by the XML reader"
            | other -> failtestf "expected MalformedPayload, got %A" other
        }

        testAsync "a response past the byte limit is refused, terminally, without reading the rest" {
            let offered = 256L * 1024L * 1024L
            let handler = new CannedHandler(offered, None)

            match! (bridgeOver handler).Pull(linkTo CollectionPath, None, someBooking) with
            | Error(MalformedPayload _) -> ()
            | other -> failtestf "expected MalformedPayload, got %A" other

            Expect.isLessThan handler.Served (offered / 4L) "reading stopped at the limit"
            Expect.equal handler.Disposed 1 "the refused response was disposed"
        }

        testAsync "every verb disposes its response" {
            let handler =
                new CannedHandler(0L, Some(Encoding.UTF8.GetBytes """<D:multistatus xmlns:D="DAV:"/>"""))

            for verb, call in everyVerb (bridgeOver handler) CollectionPath do
                match! call with
                | Ok() -> ()
                | Error e -> failtestf "%s failed: %s" verb (BridgeError.message e)

            Expect.equal handler.Requests 4 "each verb sent one request"
            Expect.equal handler.Disposed 4 "and disposed its response"
        }
    ]

let tests =
    testList "CalDAVCalendarBridge" [
        ICalendarBridgeContract.tests "CalDAV over a stub server" harness

        testAsync "a missing secret is an authentication failure, not a crash" {
            let server = StubCalDAVServer()

            let bridge =
                CalDAVCalendarBridge(FixedSecretStore None, settings, new StubHandler(server)) :> ICalendarBridge

            let link: CalendarLinkRef = {
                ScopeId = "team-no-secret"
                ResourceId = "room-101"
                ExternalCalendarId = CollectionPath
                UserId = UserId "alice"
            }

            match! bridge.LinkResource link with
            | Error(AuthenticationFailed message) ->
                Expect.stringContains message CalDAVSettings.SecretKey "the failure names the secret it wanted"
            | Error e -> failtestf "expected AuthenticationFailed, got %s" (BridgeError.message e)
            | Ok() -> failtest "linking without a credential reported success"
        }

        testAsync "push issues a PUT at the collection-relative .ics href" {
            let server = StubCalDAVServer()

            let bridge =
                CalDAVCalendarBridge(FixedSecretStore(Some Password), settings, new StubHandler(server))
                :> ICalendarBridge

            let link: CalendarLinkRef = {
                ScopeId = "team-put"
                ResourceId = "room-101"
                ExternalCalendarId = CollectionPath
                UserId = UserId "alice"
            }

            let booking =
                ICalendarBridgeContract.makeBooking
                    "bk-put"
                    "room-101"
                    (DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero))

            match! bridge.Push(link, booking, None) with
            | Error e -> failtestf "push refused: %s" (BridgeError.message e)
            | Ok _ ->
                let methods = server.Requests |> Seq.map fst |> List.ofSeq
                Expect.contains methods "PUT" "the push went out as a PUT"

                let hrefs = server.Events.Keys |> List.ofSeq
                Expect.equal (List.length hrefs) 1 "one event was written"

                Expect.stringEnds
                    (List.head hrefs)
                    "/bk-put.ics"
                    "the href is the booking id, which is what makes the push idempotent"
        }

        testAsync "a 401 from the server is an authentication failure" {
            let refusing =
                { new HttpMessageHandler() with
                    member _.SendAsync(_request, _ct) = task {
                        let response = new HttpResponseMessage(HttpStatusCode.Unauthorized)
                        response.Content <- new StringContent("nope", Encoding.UTF8, "text/plain")
                        return response
                    }
                }

            let bridge =
                CalDAVCalendarBridge(FixedSecretStore(Some Password), settings, refusing) :> ICalendarBridge

            let link: CalendarLinkRef = {
                ScopeId = "team-401"
                ResourceId = "room-101"
                ExternalCalendarId = CollectionPath
                UserId = UserId "alice"
            }

            match! bridge.LinkResource link with
            | Error(AuthenticationFailed _) -> ()
            | Error e -> failtestf "expected AuthenticationFailed, got %s" (BridgeError.message e)
            | Ok() -> failtest "a 401 reported success"
        }

        // Phase 972 — `Async.AwaitTask` wraps the transport's exception in an
        // AggregateException; before the shared ProviderException pattern the
        // `HttpRequestException` arm never fired and the failure escaped.
        testAsync "a refused connection is Unreachable, not an escaped exception" {
            let refused =
                { new HttpMessageHandler() with
                    member _.SendAsync(_request, _ct) =
                        Task.FromException<HttpResponseMessage>(HttpRequestException "connection refused")
                }

            let bridge =
                CalDAVCalendarBridge(FixedSecretStore(Some Password), settings, refused) :> ICalendarBridge

            let link: CalendarLinkRef = {
                ScopeId = "team-refused"
                ResourceId = "room-101"
                ExternalCalendarId = CollectionPath
                UserId = UserId "alice"
            }

            match! Async.Catch(bridge.LinkResource link) with
            | Choice1Of2(Error(Unreachable message)) ->
                Expect.stringContains message "connection refused" "the transport's own message"
            | Choice1Of2 other -> failtestf "expected Unreachable, got %A" other
            | Choice2Of2 escaped -> failtestf "the failure ESCAPED as %s" (escaped.GetType().Name)
        }

        containmentTests
        liveTests
    ]