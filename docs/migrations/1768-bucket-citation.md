# Migration — Phase 1768: a week or month bucket of a view series is citable

> **Valid as of SDK 0.54.0 (next release).** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive. One public function is added, `ViewRegistry.bucketCitation`; no record, union or
signature changes. A `view:` reference at the table's own periods is byte-for-byte what it was, and it is
read again exactly as before.

## What changes

A narrative can cite a week or a month of a series read through a registered view at a coarser
period grain (`FactSeriesQuery.Grain = Some FactPeriodGrain.IsoWeek` or `CalendarMonth`). A bucket point
does not carry the periods it summed, so the reference comes from a reading mint and not from the
series:

```fsharp skip=fragment
// The series a page or a report reads, a week at a time.
let weekly = { query with Grain = Some FactPeriodGrain.IsoWeek }

// One week of one subject: the bucket's start names it.
let! reference =
    ViewRegistry.bucketCitation views deps scope principal FactNarrativePublication
        weekly [ "north"; "s1" ] monday
```

The mint reads, through the fact browse's view-input read and under the reader's gate at the surface
you name, the bucket at its grain and the bucket's periods at the table's own grain. Its reference is
the point's reference with two segments after the point's period: the grain, and the periods the
bucket summed.

```
view:unit_value@1.0.0/revenue//2026-10-05/2026-10-19/north%3Es1/2026-10-05/2026-10-12
    /@isoWeek/2026-10-05..2026-10-06,2026-10-06..2026-10-07,…,2026-10-11..2026-10-12
```

- **The periods are the ones present.** A day the view's own table holds no row for is not named, so a
  week with a day missing is still citable and the reference shows which day is absent.
- **Refused by name:** a metric whose registry declaration does not say it adds up (in the words the
  coarser-grain read already uses), a bucket holding a withheld day, a bucket with no number, a period
  that does not start a bucket of the grain, and a point at the table's own periods, which
  `ViewRegistry.citationOf` cites.
- **The gate re-derives it.** The `view:` kind reads the bucket at its grain and its periods at the
  table's own grain again for the narrative's reader. It refuses a reference whose periods are not the
  bucket's, naming each one that differs. It holds a stated figure to the bucket's, so a ratio is the
  quotient of its summed parts. A withheld day withholds the week. The certificate's inputs are the facts
  of the days summed, never a bucket's empty fact id.

`ViewRegistry.citationOf` stays pure and still refuses a bucket point; its refusal now names
`ViewRegistry.bucketCitation`. A test matching the old wording ("a bucket's figure is not citable") must
match the new one. The `calc:` grammar is unchanged, and the render tools, which read at the table's own
grain, mint what they minted before.

## What you do

Nothing, unless a narrative of yours states a week or month total read through a view. To cite one,
call `ViewRegistry.bucketCitation` with the same series request the page or report drew. Pass the reader
and the surface the narrative is published at, so the periods it names are the ones that reader may see.
