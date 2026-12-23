# Migration — Phase 1426: `RemoteEffect.legacy` is obsolete

> **Valid as of SDK 0.45.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive for the SDK, a build failure for a consumer that treats warnings as errors. Released in
0.43.1, and in every release since (0.44.0 included). `RemoteEffect.legacy` still compiles and still runs, but it
is marked:

```fsharp
[<System.Obsolete("Use RemoteEffect.delay, RemoteEffect.readFile or RemoteEffect.await, each a value a test can state. Removed in a future major.")>]
let legacy (site: string) (body: Dispatch<'msg> -> unit) : RemoteEffect<'msg>
```

A call site now raises FS0044, which `TreatWarningsAsErrors` turns into an error. Nothing in the SDK calls
`legacy` any more. It goes at a future major, in the window of `docs/platform/deprecation-policy.md`.

## The replacements

All three build the existing `Await` case of `RemoteEffect<'msg>`, so two effects are equal when they name the same
operation with an equal argument, and a test can read the message an outcome answers with without performing it.

```fsharp
// A one-shot asynchronous operation that is not a remote call (a plain HTTP read, a resolver).
val await    : name: string -> operation: ('a -> Async<'result>) -> arg: 'a -> reply: (Result<'result, exn> -> 'msg) -> RemoteEffect<'msg>
// `elapsed`, sent once after `milliseconds`; an interrupted wait sends it too.
val delay    : name: string -> milliseconds: int -> elapsed: 'msg -> RemoteEffect<'msg>
// The text of a file the reader chose, or the reader's failure.
val readFile : name: string -> file: Browser.Types.File -> reply: (Result<string, exn> -> 'msg) -> RemoteEffect<'msg>
```

The name takes the place of `legacy`'s site label: keep it unique to the operation.

## The rewrite

A poll wait becomes `delay`:

```diff
-Do(
-    RemoteEffect.legacy ("JobsAdminUI.poll " + string jobId) (fun dispatch ->
-        Async.StartImmediate(
-            async {
-                do! Async.Sleep pollIntervalMs
-                dispatch (PollJob jobId)
-            }
-        ))
-)
+Do(RemoteEffect.delay ("JobsAdminUI.poll " + string jobId) pollIntervalMs (PollJob jobId))
```

A fetch, or any other asynchronous operation whose body awaited a value and dispatched once, becomes `await`: the
operation and its argument move out of the body, and the dispatch becomes the `reply` constructor, which receives a
thrown exception as `Error` rather than leaving it to the body:

```diff
-Do(
-    RemoteEffect.legacy "Prices.fetch" (fun dispatch ->
-        Async.StartImmediate(
-            async {
-                let! prices = fetchPrices url
-                dispatch (PricesLoaded(Ok prices))
-            }
-        ))
-)
+Do(RemoteEffect.await "Prices.fetch" fetchPrices url PricesLoaded)
```

A `FileReader` body becomes `readFile file reply`, with `reply` mapping `Ok text` and `Error ex` to the module's
messages. Code that dispatches nothing (a redirect, a beacon) was never `legacy`'s case: it is `RemoteEffect.signal`.

## Verification

`dotnet build` of the consumer's client project with warnings as errors shows no FS0044 naming
`RemoteEffect.legacy`.

## Rollback

Suppressing FS0044 (`<NoWarn>` or `<WarningsNotAsErrors>FS0044</WarningsNotAsErrors>`) keeps a `legacy` call site
building until the major that removes it. Pinning a release before 0.43.1 is not needed.
