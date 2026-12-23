// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module CsrfClient

open Fable.Core
open Fable.Core.JsInterop
open ToolUp.Platform

// ─── Client-side request-header seam ─────────────────────────────────
//
// This module owns the SINGLE place the client attaches per-request
// dynamic headers. `installRequestGuard` wraps both `window.fetch`
// (ToolUp.Remoting's default transport, its batch envelopes, streaming,
// and the AI client-tool-result / cancel / audit-beacon POSTs) AND the
// `XMLHttpRequest` transport (the Remoting opt-out,
// `Http.useTransport Http.Transport.Xhr`), reading the live caches at
// *send* time. On the `fetch` path the headers are set on the request's
// own `Headers` object — no prototype patch is involved; the
// `XMLHttpRequest.prototype` wrap below serves only the XHR opt-out. It is
// therefore correct no matter how — or whether — the calling proxy or
// closure was constructed.
//
// The seam getters (`identityGetter`, `apiOriginGetter`) are explicit
// parameters. The caller (`SDK.Client.program`) composes the identity
// getter from `UserSession.identityHeaderPairs` +
// `config.RequestSeam.HeaderProviders` and supplies the api-origin getter
// from `config.RequestSeam.ApiOrigin`. The CSRF token is a fetch-result
// cache held by a `TokenSource`, not a registry.
//
//  * Identity (`Authorization` / `X-User-Id`) is attached on every
//    eligible request, GET included (reads are authenticated too).
//  * `X-CSRF-Token` is attached only on state-changing methods, and
//    only when the deployment declares an authenticated surface
//    (`csrfEnabled` — passed in from `ClientConfig.requiresAnyAuth`).
//    Anonymous-only deployments skip the entire CSRF branch: they never
//    ask for a token, anonymous-admitting routes are exempt from
//    `CsrfMiddleware` validation, and no `notoken` warning fires.
//  * The token endpoint answers in one of three ways, and the guard
//    tells them apart: a token (attached); `204 No Content`, which says
//    tokens are not in use on this deployment (`NoSecurityHardening`:
//    nothing attached, nothing logged); or anything else — a 404 from an
//    older server, a 503, a network failure, an unreadable body — which
//    keeps the `notoken` warning, because a hardened server will refuse
//    the call.
//  * Eligibility: path starts with `/api/` AND origin is same-origin
//    OR the explicitly-configured API origin. A `/api/`-looking
//    request to an excluded origin emits a one-time `console.warn`
//    instead of failing silently.
//  * Headers are added only when absent; the original transport is
//    always invoked; never throws; idempotent via sentinels.
//
/// Header the server's `CsrfMiddleware` validates.
[<Literal>]
let HeaderName = "X-CSRF-Token"

/// What the token endpoint said.
type internal TokenAnswer =
    /// A token to echo on state-changing calls.
    | Issued of token: string
    /// `204 No Content`: tokens are not in use on this deployment.
    | NotInUse
    /// Anything else: a non-success status, a network failure, or a body
    /// that carries no token. A hardened server will refuse the call.
    | Unavailable

[<Emit("JSON.parse($0)")>]
let private jsonParse (s: string) : obj = jsNative

/// Read the endpoint's answer from its status and body. Status `0` stands
/// for a network failure (no answer at all).
let internal readAnswer (status: int) (body: string) : TokenAnswer =
    if status = 204 then
        NotInUse
    elif status >= 200 && status < 300 && not (isNull (box body)) && body <> "" then
        try
            match (jsonParse body)?Token with
            | null -> Unavailable
            | t ->
                let s = string t

                if System.String.IsNullOrEmpty s then
                    Unavailable
                else
                    Issued s
        with _ ->
            Unavailable
    else
        Unavailable

// Same-origin GET so the cookie rides along. Resolves to
// `[status, body]`; a network failure resolves to `[0, null]`. Never
// rejects.
[<Emit("fetch('/api/csrf-token', { credentials: 'same-origin', headers: { 'Accept': 'application/json' } }).then(function(r){ return r.text().then(function(t){ return [r.status, t]; }, function(){ return [r.status, null]; }); }).catch(function(){ return [0, null]; })")>]
let internal fetchTokenRaw () : JS.Promise<int * string> = jsNative

/// The token cache for one page: one shared round-trip to the token
/// endpoint, and what it answered. A JS promise is multicast, so the eager
/// prefetch and every later `Ensure` resolve from the same single request.
/// The answer lives as long as the page; a reload asks again.
type internal TokenSource(fetchRaw: unit -> JS.Promise<int * string>) =
    let mutable answer: TokenAnswer option = None
    let mutable inFlight: JS.Promise<int * string> option = None

    let fetchOnce () =
        match inFlight with
        | Some p -> p
        | None ->
            let p = fetchRaw ()
            inFlight <- Some p
            p

    /// The cached token, if the endpoint issued one.
    member _.Token: string option =
        match answer with
        | Some(Issued t) -> Some t
        | _ -> None

    /// True once the endpoint has said tokens are not in use here.
    member _.NotInUse: bool = answer = Some NotInUse

    /// Await the shared fetch. Completes once it has answered or failed;
    /// a failure leaves the cache empty. Never throws.
    member _.Ensure() : Async<unit> = async {
        match answer with
        | Some(Issued _)
        | Some NotInUse -> ()
        | _ ->
            try
                let! status, body = fetchOnce () |> Async.AwaitPromise
                answer <- Some(readAnswer status body)
            with _ ->
                ()
    }

    /// `Ensure` as a promise that never rejects, for the guard's wait.
    member this.EnsureForGuard() : JS.Promise<string> =
        Async.StartAsPromise(
            async {
                do! this.Ensure()
                return Option.defaultValue "" this.Token
            }
        )

/// Sanctioned process-singleton state for the request-guard concern —
/// this module's ambient mutables: the page's token source, and the
/// one-time-install sentinel for the XHR / fetch wrappers.
let private source = TokenSource fetchTokenRaw

let mutable private guardInstalled = false

/// The cached token, if the startup pre-fetch succeeded.
let currentToken () : string option = source.Token

/// Header pairs to splice into `Remoting.withCustomHeader`. Empty
/// until/unless a token has been fetched.
let headerPairs () : (string * string) list =
    match source.Token with
    | Some t -> [ HeaderName, t ]
    | None -> []

/// Await the token fetch. Completes once the token is cached, the server
/// has said tokens are not in use, or the fetch has definitively failed
/// (no header is attached then). Safe to await from several boot loaders;
/// they share one round-trip. Never throws.
let ensure () : Async<unit> = source.Ensure()

// One-time wrap of `XMLHttpRequest.prototype.{open,send,setRequestHeader}`
// and `fetch` on the host (`window` in a browser). $0 = the host,
// $1 = CSRF-token getter, $2 = identity-pairs getter (`[[k,v],...]`),
// $3 = configured-API-origin getter ("" = unset), $4 = per-request
// correlation-id getter (returns fresh string per call), $5 = warnOnce
// sink callback (called as `sink(kind, message)` on the first occurrence
// of each kind — routed through F#-side AuthDiagnostics + Logger),
// $6 = csrfEnabled boolean (false in anonymous-only deployments —
// short-circuits the state-changing branch so no token attempt is made
// and no `notoken` warn fires), $7 = ensure-token awaitable (returns the
// shared in-flight token fetch as a Promise — both paths await it up to
// 2s before a state-changing dispatch when the cache is still empty),
// $8 = not-in-use getter (true once the server has answered 204: no
// token is attached, nothing is awaited, nothing is logged).
// Reads the getters at send time, so it is correct regardless of when
// the calling proxy/closure was built. Never throws; the original
// transport is always invoked; idempotent via sentinels.
[<Emit("""(function(host, getTok, getIdent, getApiOrigin, getCorrId, warnOnceSink, csrfEnabled, getEnsure, getNotInUse){
  if (!host) { return; }
  var WARNED = {};
  function warnOnce(k, msg){
    if (!WARNED[k]) {
      WARNED[k] = true;
      try { console.warn('[ToolUp request-guard] ' + msg); } catch(e){}
      try { warnOnceSink(k, msg); } catch(e){}
    }
  }
  function notInUse(){
    try { return !!getNotInUse(); } catch(e){ return false; }
  }
  function eligible(method, urlStr){
    var u;
    try { u = new URL(String(urlStr), host.location.href); } catch(e){ return null; }
    if (u.pathname.indexOf('/api/') !== 0) { return null; }
    var ao = '';
    try { ao = getApiOrigin() || ''; } catch(e){}
    if (u.origin === host.location.origin || (ao && u.origin === ao)) {
      return { method: String(method || 'GET').toUpperCase() };
    }
    warnOnce('xorigin', 'request to ' + u.origin + u.pathname + ' is not same-origin and no matching ClientConfig.RequestSeam.ApiOrigin is configured; identity/CSRF headers were NOT attached. If this is a split-origin SPA/API deployment, set ClientConfig.RequestSeam.ApiOrigin from the composition root.');
    return null;
  }
  function applyHeaders(ctx, hasHeader, setHeader){
    var pairs;
    try { pairs = getIdent() || []; } catch(e){ pairs = []; }
    for (var i = 0; i < pairs.length; i++) {
      var k = pairs[i][0], v = pairs[i][1];
      if (k && v != null && !hasHeader(k)) { try { setHeader(k, v); } catch(e){} }
    }
    // x-correlation-id attached to every eligible request so server-side
    // observability can stitch client -> server traces. Each call to
    // getCorrId() returns a fresh value (the SDK default generates a
    // GUID per request; consumers can override via
    // ClientConfig.Composition.RequestSeam.CorrelationIdProvider).
    if (!hasHeader('x-correlation-id')) {
      var corrId = '';
      try { corrId = getCorrId() || ''; } catch(e){}
      if (corrId) { try { setHeader('x-correlation-id', corrId); } catch(e){} }
    }
    if (ctx.method === 'POST' || ctx.method === 'PUT' || ctx.method === 'PATCH' || ctx.method === 'DELETE') {
      // csrfEnabled === false in anonymous-only deployments: they never
      // ask for a token and anonymous-admitting routes are server-side
      // CSRF-exempt. Skip the token and the warning.
      if (!csrfEnabled) { return; }
      var tok = '';
      try { tok = getTok() || ''; } catch(e){}
      // A token always goes out when there is one; the server's 204 only
      // explains its absence.
      if (tok) { if (!hasHeader('X-CSRF-Token')) { try { setHeader('X-CSRF-Token', tok); } catch(e){} } }
      else if (!notInUse()) { warnOnce('notoken', 'a state-changing /api request was dispatched without a CSRF token. Both the fetch and XHR/Remoting paths wait up to 2s for the shared token fetch before dispatching, so this warning means the token was STILL unavailable after that wait — the /api/csrf-token endpoint failed, or is unreachable or slow. If it 403s, a manual retry after the token resolves will succeed.'); }
    }
  }
  // True when a state-changing dispatch should wait for the shared token
  // fetch: no token yet, and the server has not said tokens are unused.
  function shouldWait(ctx){
    var stateChanging = ctx.method === 'POST' || ctx.method === 'PUT' || ctx.method === 'PATCH' || ctx.method === 'DELETE';
    if (!csrfEnabled || !stateChanging) { return false; }
    var tok = '';
    try { tok = getTok() || ''; } catch(e){}
    return !tok && !notInUse();
  }

  var Xhr = host.XMLHttpRequest;
  if (typeof Xhr !== 'undefined' && Xhr && !Xhr.prototype.__toolupReqGuard) {
    var P = Xhr.prototype;
    P.__toolupReqGuard = true;
    var rawOpen = P.open;
    var rawSend = P.send;
    var rawSetHeader = P.setRequestHeader;
    P.open = function(){ try { this.__tuMethod = arguments[0]; this.__tuUrl = arguments[1]; this.__tuSet = {}; } catch (e) {} return rawOpen.apply(this, arguments); };
    P.setRequestHeader = function(k, v){
      // Record EVERY header write in __tuSet — including writes the
      // Remoting proxy or consumer code makes directly — so the
      // guard's hasHeader check at send time sees them. Without this,
      // a consumer using Remoting.withAuthorizationHeader got the
      // guard's identity Authorization APPENDED to the proxy's own
      // (XHR setRequestHeader appends rather than replaces), and the
      // server saw 'Bearer <stale>, Bearer <live>' — random-looking
      // 401s for consumers who did the extra-correct thing.
      try { if (this.__tuSet) { this.__tuSet[String(k).toLowerCase()] = true; } } catch (e) {}
      return rawSetHeader.apply(this, arguments);
    };
    P.send = function(){
      var sendArgs = arguments;
      try {
        var ctx = eligible(this.__tuMethod, this.__tuUrl);
        if (ctx) {
          var self = this;
          var hasHeader = function(k){ return !!(self.__tuSet && self.__tuSet[k.toLowerCase()]); };
          var setHeader = function(k, v){ self.setRequestHeader(k, v); };
          if (shouldWait(ctx)) {
            // First-dispatch protection for the XHR/Remoting path: the
            // token cache is empty (a fast click after paint can beat
            // the boot prefetch). The XHR is open()ed but not yet sent,
            // so we DEFER the actual dispatch until the SHARED in-flight
            // token fetch resolves (multicast — never a second
            // round-trip), capped at 2s, then apply headers (so the
            // now-resolved token attaches) and send. Returning from
            // send() before calling rawSend is valid — setRequestHeader
            // + send remain legal while the request is still OPENED.
            var waited = null;
            try { waited = getEnsure(); } catch(e){ waited = null; }
            if (waited && typeof waited.then === 'function') {
              var capped = new Promise(function(res){ setTimeout(res, 2000); });
              var go = function(){
                try { applyHeaders(ctx, hasHeader, setHeader); } catch(e){}
                rawSend.apply(self, sendArgs);
              };
              Promise.race([waited, capped]).then(go, go);
              return;
            }
          }
          // Token already present, tokens not in use, or not a
          // CSRF-relevant request: apply headers and dispatch at once.
          applyHeaders(ctx, hasHeader, setHeader);
        }
      } catch (e) {}
      return rawSend.apply(this, sendArgs);
    };
  }

  if (typeof host.fetch === 'function' && !host.fetch.__toolupReqGuard) {
    var rawFetch = host.fetch;
    var wrapped = function(input, init){
      try {
        var isReq = input && typeof input === 'object' && 'url' in input;
        var url = isReq ? input.url : input;
        var method = (init && init.method) || (isReq && input.method) || 'GET';
        var ctx = eligible(method, url);
        if (ctx) {
          var self = this;
          var dispatch = function(){
            var h = new Headers((init && init.headers) || (isReq && input.headers) || undefined);
            applyHeaders(ctx, function(k){ return h.has(k); }, function(k, v){ h.set(k, v); });
            var newInit = Object.assign({}, init || {}, { headers: h });
            return rawFetch.call(self, input, newInit);
          };
          if (shouldWait(ctx)) {
            // First-click protection: the token cache is empty (a fast
            // click after paint can beat the boot prefetch). Await the
            // SHARED in-flight token fetch — multicast, so this never
            // issues a second round-trip — capped at 2s, then dispatch
            // with whatever resolved. (The XHR branch above defers its
            // send the same way.)
            var waited;
            try { waited = getEnsure(); } catch(e){ waited = null; }
            if (waited && typeof waited.then === 'function') {
              var capped = new Promise(function(res){ setTimeout(res, 2000); });
              return Promise.race([waited, capped]).then(dispatch, dispatch);
            }
          }
          return dispatch();
        }
      } catch (e) {}
      return rawFetch.apply(this, arguments);
    };
    wrapped.__toolupReqGuard = true;
    host.fetch = wrapped;
  }
})($0, $1, $2, $3, $4, $5, $6, $7, $8)""")>]
let private installGuardJs
    (host: obj)
    (tokenGetter: unit -> string)
    (identityGetter: unit -> (string * string)[])
    (apiOriginGetter: unit -> string)
    (correlationGetter: unit -> string)
    (warnOnceSink: string -> string -> unit)
    (csrfEnabled: bool)
    (ensureToken: unit -> JS.Promise<string>)
    (notInUseGetter: unit -> bool)
    : unit =
    jsNative

/// Install the guard on `host` (a `window`-shaped object: `location`,
/// `fetch`, `XMLHttpRequest`) over `tokens`. `installRequestGuard` calls it
/// with the page's window and token source.
let internal installGuardOn
    (host: obj)
    (tokens: TokenSource)
    (identityGetter: unit -> (string * string)[])
    (apiOriginGetter: unit -> string)
    (correlationGetter: unit -> string)
    (warnOnceSink: string -> string -> unit)
    (csrfEnabled: bool)
    : unit =
    installGuardJs
        host
        (fun () -> Option.defaultValue "" tokens.Token)
        identityGetter
        apiOriginGetter
        correlationGetter
        warnOnceSink
        csrfEnabled
        tokens.EnsureForGuard
        (fun () -> tokens.NotInUse)

[<Emit("(typeof window !== 'undefined' ? window : undefined)")>]
let private pageWindow () : obj = jsNative

/// Install the one-time request-guard — the SINGLE client-side seam
/// for per-request dynamic headers (identity on every eligible
/// `/api/*` request, `X-CSRF-Token` on state-changing ones), over
/// both XHR and `fetch`. Reads the live caches at send time, so every
/// proxy/closure is correct regardless of when it was constructed.
///
/// `identityGetter` and `apiOriginGetter` are passed in by the caller
/// (`SDK.Client.program`):
///   * `identityGetter` = `UserSession.identityHeaderPairs ++
///     each provider in config.RequestSeam.HeaderProviders`
///   * `apiOriginGetter` = `config.RequestSeam.ApiOrigin >> Option.defaultValue ""`
///
/// `csrfEnabled` short-circuits the state-changing CSRF branch in
/// anonymous-only deployments (`ClientConfig.requiresAnyAuth = false`).
/// In that shape the boot prefetch is skipped and anonymous-admitting
/// routes are exempt from `CsrfMiddleware`, so the `notoken` console
/// warn would fire on every state-changing call with no actionable
/// signal. Identity + correlation headers still attach as normal.
///
/// SECURITY: this wrapper IS the CSRF synchroniser-token (and
/// identity) delivery path; see SECURITY.md.
///
/// Idempotent: subsequent calls are no-ops (the install sentinel
/// inside `installGuardJs` guards against double-wrapping).
let installRequestGuard
    (identityGetter: unit -> (string * string)[])
    (apiOriginGetter: unit -> string)
    (correlationGetter: unit -> string)
    (csrfEnabled: bool)
    : unit =
    if not guardInstalled then
        guardInstalled <- true

        // The JS `warnOnce` call also fans out to F# AuthDiagnostics
        // + Logger so structured observability (Datadog forwarder, audit
        // dashboards) sees the same one-time warnings devtools-only
        // operators read in `console.warn`.
        let warnSink (kind: string) (msg: string) =
            try
                let log = Logger.forCategory "client.auth.guard"
                log.Warn(sprintf "[%s] %s" kind msg)
            with _ ->
                ()

            try
                AuthDiagnostics.emitErr None (sprintf "csrf-guard:%s" kind) { Kind = kind; SubCause = None }
            with _ ->
                ()

        try
            installGuardOn (pageWindow ()) source identityGetter apiOriginGetter correlationGetter warnSink csrfEnabled
        with _ ->
            ()

/// Fire the one-shot token fetch eagerly. `SDK.Client.program` calls
/// this immediately after `installRequestGuard` to shrink the startup
/// race to the pre-first-paint window. Idempotent; never throws.
let prefetch () : unit =
    try
        ensure () |> Async.StartImmediate
    with _ ->
        ()