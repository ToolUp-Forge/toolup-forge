# Relative and fixed periods on a presentation request — a stored page follows its reader's delivery

> **Valid as of SDK 0.45.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Facts.Presentation and ToolUp.Facts.Presentation.Server, the release after 0.45.0. The class is
breaking: `PresentationPeriod` and `PageRefusal` are closed unions that each gain a case, so an exhaustive match over
either must add it. Everything else is additions, and every existing request, request set and tool argument keeps
its canonical text byte for byte.

**Affected:** a stored page that treated a stored `Ending` as relative by convention, re-anchoring its day on the
reader's chosen delivery outside the contract, is the first adopter: the convention becomes the declared form, and a
stored `Ending` is fixed, as it says. Otherwise nobody until they write the new form; the one source-level effect is
an exhaustive match over `PresentationPeriod` or `PageRefusal` (FS0025, an error under warnings-as-errors).

## What changes

1. **`PresentationPeriod.EndingAtDelivery of rangeDays: int`**, written `{"anchor":"delivery","rangeDays":<n>}`:
   the `rangeDays` days ending on the delivery the reader chose. The validator holds the range to at least one day;
   `rangeDays` defaults to 1. A period naming `anchor` with `day` or `from` is refused naming `period`.
2. **Anchoring.** `PresentationRequest.atDelivery day request` (and `PageRequest.atDelivery`) makes it
   `Ending(day, rangeDays)` on the delivery's UTC day and leaves a fixed period as it is;
   `PresentationRequest.followsDelivery` says whether a request still needs it. Unanchored, `toQueries` asks for no
   read and the builders refuse it (`PresentationDefect.Request`, naming `period`): no block is drawn at a guessed
   day.
3. **The resolver.** `PageRequestResolver.atDelivery day resolver` anchors every entry point before the series read.
   A relative request resolved with no delivery chosen is refused with `PageRefusal.NoDelivery` (cause
   `no-delivery`). The session cache keys on the anchored request, so a moved delivery misses.
4. **The resolution route.** A posted set may carry `"delivery":"yyyy-MM-dd"` beside `requests`
   (`PageRequestSet.toJsonAt` / `ofJsonAt`, `PageRequestSet.DeliveryMember`); the route resolves the set at it. A
   set without it is written and read as before.
5. **The tools.** The shared period schema declares `anchor`. `render_chart` and `render_table` draw a relative
   period at their optional `delivery` argument (`RenderTools.DeliveryArgument`) and refuse it by name without one.
   Every layout tool but `layout_save` takes the same optional `delivery`, at which it resolves the page for its
   check and preview; `layout_set_request` is the carrier that writes the form into a stored request. A pipeline
   request reads fixed instants, so a relative period for one is refused by name.

## What to do

A stored page that re-anchored a stored `Ending` by hand writes the relative form instead, and passes the reader's
chosen delivery where it resolves:

```diff
- // re-anchor a stored Ending on the reader's delivery before resolving
- let request = { stored with Period = PresentationPeriod.Ending(chosen, rangeDaysOf stored) }
- let! answer = resolver.ResolvePresentation request
+ // stored as { "anchor": "delivery", "rangeDays": 28 }
+ let! answer = (PageRequestResolver.atDelivery chosen resolver).ResolvePresentation stored
```

A client page posts the delivery with its set:

```diff
- PageRequestSet.toJson requests
+ PageRequestSet.toJsonAt (Some chosen) requests
```

A stored request that should stay on its day keeps `Ending`; nothing about it changes.

If you match exhaustively over either union, add the case:

```diff
  match period with
  | PresentationPeriod.Ending(day, n) -> sprintf "%d days to %O" n day
  | PresentationPeriod.Between(a, b) -> sprintf "%O to %O" a b
+ | PresentationPeriod.EndingAtDelivery n -> sprintf "the %d days to the reader's delivery" n
```

```diff
  match refusal with
  …
+ | PageRefusal.NoDelivery -> "choose a delivery"
```
