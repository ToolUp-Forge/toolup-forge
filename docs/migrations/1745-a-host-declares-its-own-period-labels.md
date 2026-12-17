# Phase 1745 — a host declares its own period labels to the grounding gate

> **Valid as of SDK 0.53.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Class:** breaking on the 0.53.0 draft for code that builds `FactsComposeOptions` as a full record; additive for
everyone else. A composition that declares no period label is judged exactly as before.

## What changes

- **`FactsComposeOptions` gains `PeriodLabels: PeriodLabelForm list`**, empty in `FactsComposeOptions.defaults`.
  The composed narrative grounding gate reads a label in a key position (a table's column header or row label, a
  key/value grid's key, a chart's axis tick) that one declared form matches whole as a period, beside the
  calendar forms. Prose, headings, callouts, metric labels and grid values are judged as before.
- **A typed declaration, not a regular expression.** `PeriodLabelForm` is a list of `PeriodLabelPart`s:
  `LabelText` (a marker: letters, spaces, `/` and `-`; adjacent text parts are read joined), `LabelYear(digits, first, last)` (1900 to 2199, 4 or 2
  digits), `LabelPeriod(last, written)` (at most 13) and `LabelWeek(last, written)` (at most 53), with
  `PeriodNumberText` saying how a number is written (`Unpadded`, `ZeroPadded`, `PaddedOrNot`). Numbers match in
  ASCII digits only, inside their bounds, and without backtracking.
- **A form that could admit a figure is refused at composition**, by `FactsComposeOptions.refusals` and by
  `FactsCompose.withOptions` (`InvalidDeclaration("FactsComposeOptions.PeriodLabels", …)`, naming the form): no
  parts, no number, empty text, a character other than a letter, a space, `/` or `-`, a number word, a number with
  no marker before it, a number run into what follows it, a bound out of range. A number that reads as money,
  a percentage or a magnitude is refused too: one whose marker ends in an ISO 4217 currency code, in any case, or
  a currency noun (`GBP `, ` pounds `), and one followed by text that opens with a currency code or noun, a
  percentage word (`percent`, `percentage`, `pct`, `per cent`, `bp`, `bps`) or a magnitude suffix (`k`, `m`,
  `mm`, `mn`, `mln`, `b`, `bn`, `bln`, `tn`, `trn`). A word that runs straight into the next number is that
  number's marker, not a unit: ` M` in `FY2026 M3` declares. A second `withOptions` that declares labels is
  refused: declare them all in one list.
- **`NarrativeGrounding.withPeriodLabels forms policy`** is the same declaration for a hand-built gate, returning
  `Error` naming the first malformed form. `PeriodLabelForm.describe`, `malformed` and `refusal` read a form.
  `withPeriodPatterns` is unchanged and unchecked.

## Adopting it

A full record construction of the options adds the field; prefer copying the default. A host that keyed its
tables by fiscal period, and kept them out of published narratives because the gate refused the labels, declares
its forms:

```fsharp skip=fragment
FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        EnableStore = true
        PeriodLabels = [
            PeriodLabelForm.create [ LabelText "FY"; LabelYear(2, 2020, 2035); LabelText " P"; LabelPeriod(13, ZeroPadded) ]
            PeriodLabelForm.create [ LabelText "FY"; LabelYear(4, 2020, 2035); LabelText " W"; LabelWeek(53, ZeroPadded) ]
        ]
}
```

A hand-built gate that declared patterns with `withPeriodPatterns` can move to the checked form:

```fsharp skip=fragment
match NarrativeGrounding.withPeriodLabels forms NarrativeGrounding.defaultPolicy with
| Ok policy -> FactNarrativeGroundingGate.createWithPolicy policy store disclosure registry kinds issuer
| Error problem -> failwith problem
```

A report names its day's fiscal week in a key position: a key/value grid entry whose key is the label. A heading
or a grid's value holding the label is still a figure.

## Verification

`dotnet run --project src/ToolUp.Platform.Tests -- --filter-test-list "Phase 1745 L"` runs the cases: a host that
declares nothing gets the verdicts it got before; a declared label is a key in every key position and admits
nothing; in prose, a heading, a callout, a metric label or a grid value it is a figure; a figure beside it is
refused at its cell; a label one digit out of bounds, written in other digits or with a figure appended is
refused before and after the declaration; a long label is judged in linear time; every form that could admit a
figure, or that reads as money, a percentage or a magnitude, is refused by name, reading split text joined; and
the composed gate judges under the declaration and refuses a second one.

## Rollback

Pin the previous SDK version. Nothing is persisted in a new shape: the certificate seals no key, so an issued
narrative is unaffected by a change of declaration.
