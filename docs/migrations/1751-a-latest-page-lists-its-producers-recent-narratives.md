# Migration — Phase 1751: a latest page lists its producer's recent narratives

> **Valid as of SDK 0.54.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking for code that constructs a `ServedNarrative` record; additive otherwise. The composition profile
moves to `server-app-host` 8.20. Ships in the release after 0.53.0.

**Affected:** code that declares a page serving a grounded narrative (`DeclaredPage.Narrative`); an evaluator that
reduces a composition's narrative `pages` to forge; a tool that reads `spec/` pinned at 8.19.

## What changes

- **`ServedNarrative` gains `Listing: NarrativeListing option`** (`ToolUp.PublicRendering`). A record expression that
  builds a `ServedNarrative` no longer compiles until it sets the field. `None` serves the page exactly as before.
- **A latest page may list its run's recent narratives.** On a page that serves the run's latest narrative (`Capture =
  None`), `Listing = Some { Bound = n; Body = fun captures document listed -> ... }` gives the body the run's `n`
  newest narratives, newest first, as `ListedNarrative` values: `Slug`, the path of the page that serves it; `Address`,
  the address it was published under, if any; `PublishedAt`. Nothing the narrative says is in an entry. Each entry
  leads to the run's dated page (`NarrativeCapture.ByAddress`) at its address, or, where the run has no such page, its
  permalink page (`NarrativeCapture.ById`) at its stored id; the page it leads to has one capture, and the entry is
  listed only where that page answers the path. An address published twice is listed once, for the newest narrative,
  the one its dated page serves.
- **Through the same gates as the narrative.** The list is read where the page's narrative is read: in the reader's
  own scope once the page's audience admits the reader, or, on a `Publication` page, in its publishing scope once its
  readers admit the reader. A publication page's list is audited in that scope as `PublicationNarrativesListed`
  (`PublicationAudit.ListedType`), naming each page listed. A refused reader is read and recorded nothing. A narrative
  of another scope or another run is never listed and never counted.
- **The read costs the bound.** The store is asked for the run's `n` newest narratives and, only while superseded
  addresses leave the list short, for a wider window, never more than `4n`. A run whose newest `4n` narratives hold
  fewer than `n` addresses lists fewer than `n`.
- **New refusals at compose.** `DeclaredPages.shapeRefusals` (and so `withDeclaredPages`) refuses a listing on a page
  that selects its narrative by a capture, a `Bound` outside 1 to `NarrativeListing.Ceiling` (50), a run with no dated
  or permalink page of one capture to lead to, and a lead page whose `Audience` is not the listing page's.
- **The profile.** §P3.4 registers `recent`, a count string from 1 to 50 on a `latest` entry of a narrative's `pages`;
  §P4.128 refuses it under `narrative-page-recent-unfit`, `-invalid`, `-unlinked` and `-audience`. Every 8.19
  composition is unchanged.

## What to do

Add `Listing = None` to each `ServedNarrative` record you build:

```fsharp skip=fragment
Narrative = Some { Run = "daily"; Capture = None; Body = body; PublishingPrincipal = None; Listing = None }
```

To list, give a latest page a listing and declare the run's dated (or permalink) page with the same audience:

```fsharp skip=fragment
Listing = Some { Bound = 10; Body = fun _ document listed -> Html (render document listed) }
```

`DeclaredPages.over`, which takes no list read, gives a listing page an empty list; the composed content API reads it.
