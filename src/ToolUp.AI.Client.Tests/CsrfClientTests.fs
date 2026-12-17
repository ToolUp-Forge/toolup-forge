// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AI.Client.Tests.CsrfClientTests

// ─── The request guard tells "tokens not in use" from "failed" ───────
//
// The token endpoint answers 204 on a deployment that does not use CSRF
// tokens. The guard reads that as "nothing to attach, nothing to report",
// and keeps its `notoken` warning for an answer that really failed: a 404
// from an older server, a 503, a network failure. A token is attached on
// both transports, and a save made while the fetch is still in flight waits
// for it and carries the token.
//
// Each case runs the real token fetch (`fetch` stubbed at the global, the
// answer read by the real code) into a fresh `TokenSource`, and the real
// guard installed on a fresh window-shaped host whose `fetch` and
// `XMLHttpRequest` record what was sent.

open Fable.Core
open Fable.Core.JsInterop
open ToolUp.AI.Client.Tests.NodeTest

// ─── The stubbed token endpoint ──────────────────────────────────────

/// A global `fetch` that answers `status` with `body`.
[<Emit("(function(s, b, ms){ return function(){ return new Promise(function(res){ setTimeout(function(){ res({ status: s, ok: s >= 200 && s < 300, text: function(){ return Promise.resolve(b); } }); }, ms); }); }; })($0, $1, $2)")>]
let private answering (status: int) (body: string) (delayMs: int) : obj = jsNative

/// A global `fetch` that fails as a network failure does.
[<Emit("(function(){ return Promise.reject(new TypeError('Failed to fetch')); })")>]
let private failingNetwork () : obj = jsNative

[<Emit("globalThis.fetch")>]
let private currentFetch () : obj = jsNative

[<Emit("globalThis.fetch = $0")>]
let private setFetch (f: obj) : unit = jsNative

/// Stub the global `fetch` for the running case, restored when it ends.
let private stubEndpoint (f: obj) : unit =
    let saved = currentFetch ()
    setFetch f
    atCaseEnd (fun () -> setFetch saved)

// ─── The recording host ──────────────────────────────────────────────

/// A window-shaped host: same-origin `location`, and a `fetch` and an
/// `XMLHttpRequest` that record each request's headers (lower-cased keys).
[<Emit("""(function(){
  var calls = [];
  function FakeXhr(){ this.headers = {}; }
  FakeXhr.prototype.open = function(m, u){ this.method = m; this.url = u; };
  FakeXhr.prototype.setRequestHeader = function(k, v){ this.headers[String(k).toLowerCase()] = v; };
  FakeXhr.prototype.send = function(){ calls.push({ via: 'xhr', headers: this.headers }); };
  return {
    location: { href: 'http://app.test/', origin: 'http://app.test' },
    XMLHttpRequest: FakeXhr,
    fetch: function(input, init){
      var o = {};
      var h = init && init.headers;
      if (h && typeof h.forEach === 'function') { h.forEach(function(v, k){ o[String(k).toLowerCase()] = v; }); }
      calls.push({ via: 'fetch', headers: o });
      return Promise.resolve({ ok: true, status: 200 });
    },
    calls: calls
  };
})()""")>]
let private recordingHost () : obj = jsNative

[<Emit("$0.fetch('/api/Module/Save', { method: 'POST', body: '[]' })")>]
let private saveByFetch (host: obj) : unit = jsNative

[<Emit("(function(h){ var x = new h.XMLHttpRequest(); x.open('POST', '/api/Module/Save'); x.send('[]'); })($0)")>]
let private saveByXhr (host: obj) : unit = jsNative

[<Emit("$0.calls.length")>]
let private sentCount (host: obj) : int = jsNative

[<Emit("($0.calls[0].headers['x-csrf-token'] || '')")>]
let private firstToken (host: obj) : string = jsNative

// ─── The case shape ──────────────────────────────────────────────────

type private Transport =
    | ByFetch
    | ByXhr

let private save transport host =
    match transport with
    | ByFetch -> saveByFetch host
    | ByXhr -> saveByXhr host

/// Install the guard on a fresh host over a fresh token source reading the
/// stubbed endpoint, start the boot prefetch, then save. Returns the host and
/// the warning kinds the guard reported.
let private bootThenSave (endpoint: obj) (transport: Transport) =
    stubEndpoint endpoint
    let host = recordingHost ()
    let warnings = ResizeArray<string>()
    let tokens = CsrfClient.TokenSource CsrfClient.fetchTokenRaw

    CsrfClient.installGuardOn
        host
        tokens
        (fun () -> [||])
        (fun () -> "")
        (fun () -> "corr")
        (fun kind _ -> warnings.Add kind)
        true

    tokens.Ensure() |> Async.StartImmediate
    save transport host
    host, warnings

let private transports = [ "fetch", ByFetch; "XHR", ByXhr ]

/// Long enough for the stubbed answer and the guard's wait to settle; well
/// short of the guard's 2 s cap, so a case that passes did not time out.
let private settle = 300

let private answerCases = [
    for name, transport in transports do
        testCaseDeferred $"{name}: a 204 attaches nothing and warns nothing" settle (fun () ->
            let host, warnings = bootThenSave (answering 204 "" 0) transport

            fun () ->
                Expect.equal (sentCount host) 1 "the save went out"
                Expect.equal (firstToken host) "" "no token header"
                Expect.isEmpty (List.ofSeq warnings) "no warning: tokens are not in use")

        testCaseDeferred $"{name}: a 404 still warns" settle (fun () ->
            let host, warnings = bootThenSave (answering 404 "Not Found" 0) transport

            fun () ->
                Expect.equal (sentCount host) 1 "the save went out"
                Expect.equal (firstToken host) "" "no token header"
                Expect.equal (List.ofSeq warnings) [ "notoken" ] "an older server: warned")

        testCaseDeferred $"{name}: a 503 still warns" settle (fun () ->
            let host, warnings =
                bootThenSave (answering 503 """{"error":"csrf_unavailable"}""" 0) transport

            fun () ->
                Expect.equal (sentCount host) 1 "the save went out"
                Expect.equal (firstToken host) "" "no token header"
                Expect.equal (List.ofSeq warnings) [ "notoken" ] "the endpoint failed: warned")

        testCaseDeferred $"{name}: a network failure still warns" settle (fun () ->
            let host, warnings = bootThenSave (failingNetwork ()) transport

            fun () ->
                Expect.equal (sentCount host) 1 "the save went out"
                Expect.equal (firstToken host) "" "no token header"
                Expect.equal (List.ofSeq warnings) [ "notoken" ] "no answer: warned")

        testCaseDeferred $"{name}: a token is attached and nothing is warned" settle (fun () ->
            let host, warnings = bootThenSave (answering 200 """{"Token":"t0k"}""" 0) transport

            fun () ->
                Expect.equal (sentCount host) 1 "the save went out"
                Expect.equal (firstToken host) "t0k" "the token header"
                Expect.isEmpty (List.ofSeq warnings) "no warning")

        testCaseDeferred
            $"{name}: a save made while the fetch is in flight waits and carries the token"
            settle
            (fun () ->
                let host, warnings =
                    bootThenSave (answering 200 """{"Token":"late"}""" 100) transport

                Expect.equal (sentCount host) 0 "held while the token fetch is in flight"

                fun () ->
                    Expect.equal (sentCount host) 1 "sent once the token arrived"
                    Expect.equal (firstToken host) "late" "with the token"
                    Expect.isEmpty (List.ofSeq warnings) "no warning")
]

let private readCases = [
    testCase "204 reads as not in use"
    <| fun () -> Expect.equal (CsrfClient.readAnswer 204 "") CsrfClient.NotInUse "not in use"

    testCase "a token reads as issued"
    <| fun () -> Expect.equal (CsrfClient.readAnswer 200 """{"Token":"t"}""") (CsrfClient.Issued "t") "issued"

    testCase "404, 503 and no answer read as unavailable"
    <| fun () ->
        for status in [ 404; 503; 0 ] do
            Expect.equal (CsrfClient.readAnswer status "") CsrfClient.Unavailable $"{status}"

    testCase "a success with no token reads as unavailable"
    <| fun () ->
        for body in [ ""; "{}"; "not json"; """{"Token":""}""" ] do
            Expect.equal (CsrfClient.readAnswer 200 body) CsrfClient.Unavailable body
]

let tests =
    testList "CsrfClient — tokens not in use, or failed" [
        testList "reading the answer" readCases
        testList "the request guard" answerCases
    ]