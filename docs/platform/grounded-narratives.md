# Grounded narratives — model-written reports whose every number is a Fact

A deployment with a fact tier can ask the model for a narrative report — a daily trading summary, a
period review — and **publish it only if every number in it is a reference to a Fact**. A model can
state a figure that is plausible, well formatted and wrong; a grounded narrative cannot reach a
reader that way, because the narrative is refused before publication and the refusal is logged.

Four parts take part, and they meet only through the seams in `ToolUp.Platform.Server`
(`GroundedNarrative.fs`), so no package references the AI, fact and reporting tiers together:

| Part | Lives in | What it does |
|---|---|---|
| The grounding gate | `ToolUp.Facts.Server` (`FactNarrativeGroundingGate`) | Checks a `NarrativeDocument`; certifies a published one |
| The generation run | `ToolUp.AI.Server` (`GroundedNarrativeRun`) | Runs the agent loop over the fact tools only, assembles, checks, publishes |
| The scheduled trigger | `ToolUp.Reporting.Server` (`GroundedNarrativeProducer`) | A grounded run as a report producer |
| The data-arrival trigger | `ToolUp.Facts.Server` (`GroundedNarrativeTrigger`) | Enqueues a run when the facts it depends on are invalidated |

## The gate

`INarrativeGroundingGate.Check` refuses a document when any numeric claim in its **content** is not
a `Metric` span whose reference:

1. **is of a kind the narrative admits** — when checked for a narrative (`GroundingCheckOptions.Narrative`),
   every cited kind must belong to `GroundedNarrativeDefinition.ReferenceKinds`
   (`GroundedNarrativeDefinition.defaultReferenceKinds` admits `"fact"`, `"calc"`, `"fcst"`, `"view"`
   and `"knowledge"`, excluding `"mfact"` and custom `ICitableReferenceKind`s unless declared with
   `withCitableReferenceKinds` or `withReferenceKinds`); an undeclared kind is refused under
   `GroundingOffenceReason.UndeclaredReferenceKind(narrativeKey, kind, reference)` across the draft
   check, requested projections, repair rounds, settlement and `CertifyWith` certificate sealing;
2. **resolves** — a Fact id the scope holds, or `<kind>:<id>` for a kind the deployment registered
   as an `ICitableReferenceKind`; an unregistered kind is refused by name;
3. **may be disclosed** at the publishing surface (through `IFactDisclosureGate` — the deny is
   audited like every other door's);
4. **is current** — the head of its lineage, never a superseded Fact;
5. **states its value** — compared by number at the precision stated, so `1.25m` for 1,248,300
   passes and `1.3m` does not. A verbatim rendering always passes.

The value a number must hold to be emitted is a **`GroundedRead`** whose `Verdict` is
`FactDisclosable`: the disclosure gate's one answer per fact (`FactDisclosureGate.Read`), carrying
what the verdict was decided from — the fact's own classification, the purpose, the taint walk of
its derivation and the declassification budget. Condition 3 is that read's verdict, asked through
`IFactDisclosureGate.Check`, which is its projection; no door re-derives it (see the fact store
guide, "Four stages, one read, and an index the writes keep").

A numeral anywhere in prose is a claim (any Unicode number character), and so is a number in words
(`twelve`, `million`, `doubled`; the list is `GroundingPolicy.NumberWords`). A metric's label is
prose, too — only its value may carry a figure. Every element is checked recursively: tables cell
by cell, lists, captions, alt text, code. A `Component` block's props are prose, except `factRefs`
— a comma-separated list of references a chart draws from, checked as citations. The document
title, subtitle and section headings are structure the deployment authors, and are not inspected;
the grounded run never lets the model write them.

### Keys: a period or a subject in a key position is not a figure

A label in a **key position** names what the figures beside it are about. There are four key
positions: a table's column header, the first cell of a table row (when it holds text alone), a
key/value grid's key, and each tick of a chart component's `axis` prop (a comma-separated list,
`NarrativeGrounding.AxisProp`). A label there is a **key**, and passes without a reference, in two
cases:

- **It is a period** in the deployment's period grammar (`NarrativeGrounding.isPeriodLabel`). The
  whole label must be the period. The calendar forms are always periods: a day (`2026-08-03`,
  `3 Aug 2026`), an ISO week (`2026-W32`, `Week 32`), a month (`2026-08`, `August 2026`), a quarter
  (`2026-Q3`, `Q3 2026`) and a year from 1900 to 2199. A deployment declares its own periods, such
  as a fiscal period, where it composes the fact tier ([below](#a-hosts-own-period-labels)).
- **It names the subject** of every reference its row, column or entry cites, each a Fact, a published
  model output or a view's point: a trailing run of its members, joined `member>member` or spaced
  (`member > member`), or a Fact's whole readable subject (`hierarchy/member>member`). So a product row
  labelled `House Blend 500g Tin` keeps its row when the row's cells cite that product's figures, and so
  does the row of a band labelled `30-50`. Only whole members count, and the gate takes them from what it
  re-read, never from how a label looks:
  [when a number in a table is a name](reporting.md#when-a-number-in-a-table-is-a-name) gives the rule in
  full, and why no figure passes by it.

Anything else in a key position is prose and is judged as prose. That covers a free number
(`1250`), a currency figure (`£40`), a percentage, a month that does not exist (`2026-13`), and a
product label over another product's Fact. A period stated in prose ("in week 32 we sold…") is
judged exactly as before, and so is a metric's label. A key is **not an admission**: the verdict
records nothing for it and [the certificate](#the-grounding-certificate) seals nothing for it,
because the figures beside it still each need their reference.

### A host's own period labels

A host that reports by fiscal period declares its labels in `FactsComposeOptions.PeriodLabels`,
and the composed gate reads a label in a key position that one of them matches whole as a period,
beside the calendar forms. The declaration is typed, not a regular expression, so it cannot be
written wider than a period. A `PeriodLabelForm` is its parts in the order they are written:

| Part | Holds | Bounds |
|---|---|---|
| `LabelText` | a marker or a separator (`FY`, ` P`, ` / W`), matched ignoring case and repeated spaces; adjacent text parts are read as one text | letters, spaces, `/` and `-` only; no number word |
| `LabelYear(digits, first, last)` | a year, written with 4 digits or its last 2 | 1900 to 2199; two-digit years span at most 100 years |
| `LabelPeriod(last, written)` | a period of the year: a fiscal period, a month, a quarter (`last` 4) | 1 to `last`, at most 13 |
| `LabelWeek(last, written)` | a week of the year | 1 to `last`, at most 53 |

`written` is `Unpadded` (`P3`), `ZeroPadded` (`P03`) or `PaddedOrNot`. Three common forms:

```fsharp skip=fragment
FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        PeriodLabels = [
            // FY26 P05
            PeriodLabelForm.create [ LabelText "FY"; LabelYear(2, 2020, 2035); LabelText " P"; LabelPeriod(13, ZeroPadded) ]
            // FY2025 / P3 / W9
            PeriodLabelForm.create [
                LabelText "FY"; LabelYear(4, 2020, 2035)
                LabelText " / P"; LabelPeriod(13, Unpadded)
                LabelText " / W"; LabelWeek(53, Unpadded)
            ]
            // FY2025 W09
            PeriodLabelForm.create [ LabelText "FY"; LabelYear(4, 2020, 2035); LabelText " W"; LabelWeek(53, ZeroPadded) ]
        ]
}
```

**What a declared label admits, and what it does not.** A label matches only when the whole of
it is one declared form, with every number inside its bounds and written as declared: `FY26 P14`,
`FY26 P5` under `ZeroPadded`, `FY36 P05` past the last year, `P3` alone where the form is fiscal,
and `FY26 P05 1250` are figures, as they were before. Numbers match in ASCII digits only, so a
label written in other digits (`FY٢٦ P05`, `FY２６ P05`) is a figure too. A label is matched
without backtracking, so a long one costs linear time. The declaration changes nothing outside a
key position: the same label in a paragraph, a heading, a callout, a metric's label or a key/value
grid's value is prose, and is judged exactly as before.

**A form that could admit a figure is refused when the fact tier composes**, by
`FactsComposeOptions.refusals` and `withOptions`, as `InvalidDeclaration("FactsComposeOptions.PeriodLabels", …)`
naming the form (`period label 'P{period 1-14}': part 2 (…): a period runs from 1 to at most 13`).
Refused: a form with no parts, or no year, period or week; empty text; text holding anything but
letters, spaces, `/` and `-` (so a digit in any script, a currency sign, `%`, `.`, `*`, `|`, `\`
and `(`); text holding a number word (`million`, `percent`); a number with no marker carrying a
letter before it, which would let the label be a bare figure; a number run into what follows it
(`P5m`, `P5%`); and a number out of its bounds. A number that reads as money, a percentage or a
magnitude is refused as well, with adjacent text parts read joined, so splitting a word across
parts (`G` + `BP `) changes nothing:

- a number whose marker's last word is an ISO 4217 currency code, in any case, since a label is
  matched ignoring case (`GBP `, `usd `), or a currency noun (`pounds `, `Euro `); `FY`, `Qtr`,
  `Wk` and `Per` are not codes and declare;
- a number followed by text whose first word is a currency code or noun (` GBP`, ` pence`), a
  percentage word (`percent`, `percentage`, `pct`, `per cent`, `bp`, `bps`) or a magnitude suffix
  (`k`, `m`, `mm`, `mn`, `mln`, `b`, `bn`, `bln`, `tn`, `trn`), in any case. A word that runs
  straight into the next number is that number's marker, not a unit: ` M` + a period, reading
  `FY2026 M3`, declares.

The currency nouns are the grounding grammar's own (`pound`, `pence`, `dollar`, `euro`, ...,
read in either number); the codes and unit words are fixed English lists. Two `withOptions` calls
that both declare labels are refused too: declare them all in one list.

**What the typed form cannot express**, so a host that needs one of these keeps its label out of
key positions or builds its gate by hand: a split fiscal year (`FY2025/26`, whose second year has
no marker), a number with no marker (`2025.03`), a number followed directly by a letter
(`P5a`, `5th`), a day of a period, and a year outside 1900 to 2199. A half or a quarter of a
fiscal year is writable as a period with `last` 2 or 4 (`H` + a period + ` FY` + a year reads
`H1 FY27`). It cannot judge whether a marker reads as prose either: a host that declared
` up ` before a period would admit `up 5` in a key position, so markers are the host's own text and
the host's responsibility.

**Where the reported week is named.** A report that must name its day's fiscal week once does so in
a key position: a key/value grid entry whose key is the label (`FY2025 W09` → "the reported
week"), a table's header or row label, or a chart's axis. A heading element or a grid's value is
not a key position, and the declaration does not make it one: either would admit a period in a
place that holds running text, and would change what a host that declares nothing is told about
the calendar forms there. The title and section headings are the deployment's structure and are
not inspected at all.

**One declaration, one judgement.** The composed gate is the one judge of a narrative's numbers:
the run's check, the repair loop's checks and the check `CertifyWith` makes again before it issues
all read the same declaration. A served narrative is judged again for its citations only
(disclosure, withholding, restatement), never for its keys, and the certificate seals no key. So
an issued narrative keeps its certificate and is still served when the declaration later changes;
the next run is judged under the new declaration. A hand-built gate declares labels through its
policy: `NarrativeGrounding.withPeriodLabels forms NarrativeGrounding.defaultPolicy` (an `Error`
naming the first malformed form) passed to `FactNarrativeGroundingGate.createWithPolicy`. The other
static constructors declare none. `NarrativeGrounding.withPeriodPatterns` still takes raw
expressions for a hand-built gate, unchecked: an expression wider than a period (`.*`, `\d+`) admits
figures in every key position. The assistant's chat answer check keeps its own fixed fiscal forms
for answers in conversation; it is not a narrative gate and does not read this declaration. The
migration is `docs/migrations/1745-a-host-declares-its-own-period-labels.md`.

### What counts as a number, and the two that pass without a Fact

Two kinds of number are grounded without a Fact, because a reader never mistakes them for a
figure: the number the deployment asked for, and a count of what the report itself lists. The gate
admits each only as a **whole number** — digits alone, or an English cardinal up to ninety-nine.
A percentage, a currency amount, a fraction, a decimal, a grouped or signed figure, an ordinal, a
scale word (`million`) and a multiplicative (`doubled`) are never whole numbers, so they stay
refused in every stage unless they are a `Metric` span. Every number in a prose run must be
admitted: "the top three categories made 40% of sales" is still refused for the `40%`.

1. **The instruction echo — admitted on the first draft.** A whole number passes when the wording
   in force states the same number counting the same noun. The wording in force is the narrative's
   prompt plus the guidance of the section the number sits in, as the run resolved them (an
   administrator's saved version, or the declaration). Each side pairs the number with the words
   that follow it, up to punctuation, a function word or the fourth word, lower-cased and read in
   the singular. The noun the instruction counts is the last of its words, and it must be among the
   words that follow the prose number. So, when the prompt says "report on the top three
   categories", "the three largest categories" and "3 categories" pass, and "three markets" and
   "four categories" do not. The echo is cited `instruction:<wording version>#<section id>`, so once
   an administrator rewords "top three" to "top five", "three" is refused on the next run.
2. **The structural count — admitted only at the repair loop's late stage.** A whole number passes
   when it equals the distinct subjects the `Metric` spans of the same element cite, or the items
   of the list or rows of the table that immediately follows that element. On a first draft it is
   refused as before, so the model is first asked to cite or rephrase. Only when the
   [repair loop](#the-repair-loop-and-the-publication-rule) has run at least one round and stopped
   with offences standing does the run check the best document again at the late stage. A run that
   repairs nothing (`MaxRepairRounds = 0`) has no late stage. "Four brands" beside three cited
   brands is refused at every stage. The count is cited `structural-count:<location>`.

The gate takes the wording and the stage through `IInstructedNarrativeGroundingGate.CheckWith` and
`GroundingCheckOptions`. The fact tier's gate offers it, and resolves each current Fact's subject for
the count. `Check` is `CheckWith` under `GroundingCheckOptions.none` and admits neither number;
`GroundingCheck.run` falls back to it for a gate that does not offer `CheckWith`. The pure form is
`NarrativeGrounding.checkWith`, beside the matcher it uses (`NarrativeGrounding.mentions`,
`NarrativeGrounding.echoes`). Both admissions are recorded beside the Fact citations on the
verdict and the audit row, and the published certificate seals each one inside its signed body
([the certificate](#the-grounding-certificate)).

A refusal is `Ungrounded` with **every** offending claim, in document order:

| Reason | When |
|---|---|
| `UnreferencedNumber` | a figure in prose, or in a metric's label |
| `MetricWithoutReference` | a metric span with no reference |
| `UnresolvedReference` | the reference names nothing the scope holds |
| `SupersededReference` | the Fact has a newer head (named) |
| `UndisclosableReference` | the surface may not disclose it (policy named, value never) |
| `MisstatedValue` | the stated value is not the reference's value |
| `UnregisteredReferenceKind` | `<kind>:` names a kind nobody registered |
| `IncompleteForecast` | a declared forecast stated without its label, its period or its accuracy ([Declared forecasts](#declared-forecasts)) |

**A percentage the model computed from two Facts is refused.** As prose it is an unreferenced
number; as a span citing one of its inputs it misstates that input. A derived figure is admitted
only as an [authorised calculation](#authorised-calculations): a `calc:` reference the server
computed by a formula the deployment declared, which the gate derives again before it admits it. A
deployment that declares none can still assert a derived figure as a Fact first (a `Computed` method
naming its inputs).

## Authorised calculations

A reader of a report wants a change on last week, a share of the total, an average for a group: a
figure derived from Facts, not a Fact itself. A grounded report may state one when the SERVER
computed it, deterministically, by a formula the deployment declared, and the gate can derive it
again on its own. The model asks; it never calculates.

**Why the model never computes.** A model can state a figure that is plausible, well formatted and
wrong, and arithmetic is where it does so most fluently. A figure it typed has no Fact behind it and
no formula a reader can trace. So the model is given a tool that computes, and the gate admits only
the figures that tool could have produced: the same inputs, the same declared formula and rounding,
the same result, derived again at publication.

**Declaring.** A deployment declares its calculations, each from a CLOSED set of operators:

| Operator | Inputs, in order | Result | Formats |
|---|---|---|---|
| `percentChange` | from, to | (to − from) ÷ the magnitude of from | percent, number |
| `difference` | from, to | to − from | currency, scaled, number |
| `ratio` | numerator, denominator | numerator ÷ denominator | percent, number |
| `share` | part, whole | part ÷ whole | percent, number |
| `sum` | two to fifty | the sum | currency, scaled, number |
| `mean` | two to fifty | the arithmetic mean | currency, scaled, number |

```fsharp skip=fragment
let calculations =
    NarrativeCalculations.declare [
        {
            Name = "revenue-change"
            Version = 1
            Operator = CalculationOperator.PercentChange
            Metrics = [ "revenue" ]
            Rounding = { Places = 1; Mode = CalculationRoundingMode.HalfEven }
            Format = CalculationFormat.Percent
        }
    ]
    |> Result.defaultWith (fun refusals -> failwith (String.concat "; " refusals))

app
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        NarrativeCalculations = Some calculations
}

let options =
    GroundedNarrativeRunOptions.create (NarrativeGrounding.factTools @ NarrativeCalculations.tools calculations)
```

`NarrativeCalculations.declare` refuses, by name, a malformed name, a version below 1, no metric,
places outside 0 to 10, a currency that is not ISO 4217, a format the operator cannot be shown in and
a name declared twice. `CalculationOperator.tryParse` refuses anything outside the closed set (there is
no rank operator, so an ordinal stays refused). Declaring nothing changes nothing: no tool, no kind,
and a `calc:` reference is an unregistered kind exactly as before (GP 13).

**Requesting.** A run given `NarrativeCalculations.tools` has the `calculate` tool, and its
instruction gains one line telling the model to request a derived figure rather than compute it. The
tool takes a declaration name and its input Fact ids, nothing else. It checks every input through the
disclosure gate at the tool-result and the narrative-publication surfaces, and requires each to be
current, a single number, of a declared metric and, with a metric registry composed, in one unit (the
declared currency, for a currency calculation; a currency calculation with no registry is refused).
It then evaluates the formula over the inputs' exact decimal values through `Fuaran.Compute`'s column
operations, rounding once at the declared places under the declared mode, and answers with the
rendering and the reference:

    calc:<declaration>@<version>/<input fact id>/…/<content address>

The content address is the SHA-256 of the canonical (declaration, version, inputs in order, result)
tuple. The model cites it as `[[Revenue change|2.7%|calc:revenue-change@1/…]]`.

**Re-deriving.** The fact tier's gate resolves a `calc:` reference itself; a deployment never
registers an `ICitableReferenceKind` named `calc`. It reads the inputs again at the publishing
surface, derives the result through the declaration's own evaluation (exact rational arithmetic, not
the tool's code path), and recomputes the address. The refusals, in the gate's own wording, so the
repair loop feeds them back:

| Case | Offence |
|---|---|
| the stated value differs at its stated precision | `MisstatedValue`, naming the rendering the gate derived |
| an input was superseded, or the declaration's version moved | `SupersededReference`, naming the reference the calculation has now |
| an input may not be disclosed here | `UndisclosableReference`, naming the policy |
| an undeclared calculation, a missing input, a wrong metric or unit, a zero denominator, or an address that does not match | `UnresolvedReference` |

A declaration changed without a version bump no longer matches the addresses issued under it, so
its old references are refused rather than re-read under new rules.

**Two evaluations, held equal.** The tool's path and the gate's path are independent
implementations. A differential test runs every operator over a generated corpus (zero
denominators, negatives, rounding ties, the largest magnitudes a `decimal` holds) through both and
requires identical answers. Neither path uses floating point. A zero denominator, and a result no
`decimal` holds exactly, is a declared refusal on both, never infinity or NaN.

**Signing.** Each `calc:` reference a published narrative cites is sealed into its certificate's
signed body as an admission of kind `calc`, at its location, with its declaration, version,
operator, inputs, rounding, format, result and address as attributes; its inputs join the Facts the
certificate's chain cites. Editing any of it fails verification.

Recipe: [`docs/migrations/1180-authorised-narrative-calculations.md`](../migrations/1180-authorised-narrative-calculations.md).

## Declared forecasts

A forecast is neither a Fact nor a calculation, and a conjecture may hold no digit, so a report could
not state one. A **declared forecast** is the third kind of number the gate admits, on the
calculation's rule: the model chooses the forecast and never computes it. The deployment declares its
forecasts; the model names a declaration, a series and a horizon to the `forecast` tool; the server
reads the series, fits, predicts and backtests it; and the gate fits it again from the cited Facts
before it admits it, and refuses it stated differently or stated without what makes it read as a
forecast.

**Declaring.** Three methods, from a closed set. `linearTrend` is the declared trend y = a + b·t over
the period index t, fitted by least squares in closed form,
b = (nΣty − ΣtΣy) / (nΣt² − (Σt)²) and a = (ΣyΣt² − ΣtΣty) / (nΣt² − (Σt)²). `linearTrendSeasonal`
and `linearTrendWithEvents` add calendar features to the trend and are fitted by `Fuaran.Compute`'s
`Fit` (see [Seasonal and event forecasts](#seasonal-and-event-forecasts) below).

```fsharp skip=fragment
let forecasts =
    NarrativeForecasts.declare [
        {
            Name = "weekly-trend"
            Version = 1
            Method = ForecastMethod.LinearTrend
            Metrics = [ "revenue" ]
            Period = ForecastPeriod.IsoWeek
            MinimumHistory = 8
            MaximumHorizon = 4
            MaximumHorizonFraction = 0.25m
            StructuralBreaks = [ "2026-W14" ]
            ErrorMeasure = ForecastErrorMeasure.Mae
            Label = "Forecast"
            Rounding = { Places = 0; Mode = CalculationRoundingMode.HalfEven }
            Format = CalculationFormat.Number
            Events = []
            IntervalLevel = None // linearTrend states no interval
        }
    ]
    |> Result.defaultWith (fun refusals -> failwith (String.concat "; " refusals))

app
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        NarrativeForecasts = Some forecasts
}

let options =
    GroundedNarrativeRunOptions.create (NarrativeGrounding.factTools @ NarrativeForecasts.tools forecasts)
```

A series is read in one calendar grain (`Day`, `IsoWeek`, `Month`, `Quarter`, `Year`), and its periods
are labelled the way the gate reads a period key (`2026-08-03`, `2026-W32`, `2026-08`, `2026-Q3`,
`2026`), so a forecast table's rows pass as keys. `NarrativeForecasts.declare` refuses, by name, a
malformed name, a version below 1, no metric, a minimum history outside 3 to 366 periods, a horizon
below 1, a horizon fraction outside (0, 1], a break that is not a period of the grain, a label that is
not words, places outside 0 to 10, a currency that is not ISO 4217, an interval level outside (0, 1)
or on `linearTrend`, an event named twice or on `linearTrend`, a fitted method without calendar features,
and a name declared twice. Declaring nothing changes nothing: no tool, no kind, and a `fcst:` reference is an unregistered kind
(GP 13).

**Requesting.** The `forecast` tool takes a declaration, the series (`metric`, `subject_hierarchy`,
`subject_path`), the history's first and last periods (`from`, `to`) and a `horizon`. It takes no
numbers, and an argument it does not name is refused. It refuses, by name: an undeclared forecast, a
metric the declaration does not cover, too little history, a history over 366 periods, a horizon over
either cap, a declared break inside the history, a gap in it, a point that is not a number, two points
for one period, and a point the caller may not read at the tool-result or the narrative-publication
surface (a withheld point is never filled in, and one is admitted only as [a forecast over a withheld
input](#a-forecast-over-an-input-its-surface-withholds) says). A design whose periods are all equal, a zero actual
under MAPE and a result no `decimal` holds are declared refusals, never infinity or NaN. It answers
with the reference, each period ahead's rendering, the inputs and as-of, the backtest and the fit's
summary (n, R² and the residual standard error, which are for the reader of the answer and are not
citable):

    fcst:<declaration>@<version>/<metric>~<hierarchy>~<path>/<from>..<to>/<horizon>/<as-of ticks>/<content address>

The as-of is the latest transaction time among the inputs; the content address is the SHA-256 of the
canonical (declaration, version, method, series, history, horizon, as-of, inputs in period order,
points, backtest) tuple.

**Keeping a forecast.** Beside `FactsComposeOptions.ForecastFacts = true`, the tool also takes `assert: true`, and
the forecast is kept as `Computed` facts of the series' own metric and judged later against the actual:
[facts.md](facts.md#a-forecast-kept-as-a-fact-and-how-accurate-it-was).

**The backtest** is rolling-origin and one period ahead: from the third point on, the trend is fitted
over the points before each one and predicted at it, rounded as it would have been stated. MAE is the
mean absolute error of those predictions, rounded once at the declared places; MAPE is the mean of each
origin's absolute percentage error, each rounded at the declared places, rounded once more.

**Always shown as a forecast.** A span states one period ahead exactly as the tool rendered it, with
its label word, its period, its value, its interval where the declaration states one, and its backtest
error:

    [[forecast|Forecast for 2026-W32: 412 (backtest MAE 18)|fcst:weekly-trend@1/…]]
    [[forecast|Forecast for 2026-W32: 412 (80% interval 371–453, backtest MAE 18)|fcst:weekly-seasonal@1/…]]

| Case | Offence |
|---|---|
| the value is stated without its label, its period or its backtest error | `IncompleteForecast`, naming each missing part |
| a chart cites the forecast in `factRefs`, with no words to carry the label | `IncompleteForecast` |
| the value, an interval bound, or the backtest error, is not the one the gate fits | `MisstatedValue`, naming the rendering the gate fitted |
| a point was revised since the as-of, or the declaration's version moved | `SupersededReference`, naming the reference the forecast has now |
| a point may not be disclosed here | `UndisclosableReference`, naming the policy |
| an undeclared forecast, a request the declaration refuses, or an address that does not match | `UnresolvedReference` |

**Published reports need an interval.** A forecast may be stated with its backtest error in a tool
result or retrieved context: a chat answer, or an internal report whose definition checks at
`FactToolResult`. At every surface that publishes beyond the conversation (a published narrative, an
export, a webhook, a peer) it must carry a prediction interval: a fitted method's forecast declared
with an `IntervalLevel`, stated as rendered, is admitted there; one stated without its interval, and
every `linearTrend` forecast, is refused as `IncompleteForecast` naming the interval.

**Two fits, held equal.** The tool fits through `Fuaran.Compute`'s exact decimal column operations
(`Derive`d t·y and t², a `GroupBy` of decimal `Sum`s, one `Quotient` per prediction); the gate through
exact rational arithmetic. A differential test runs both over a generated corpus (flat, rising,
single-point, tied and huge-magnitude series, under every format and measure) and requires identical
answers. A fitted method has one evaluation, the pinned `Fuaran.Compute` kernel: the gate re-evaluates
it from the cited Facts as they are now, and its bytes must equal the tool's.

**Signing.** Each forecast a narrative cites is sealed into its certificate as an admission of kind
`forecast`, at its location, with its declaration, version, method, inputs, as-of, history, horizon,
points (each with its interval, where it has one), backtest and address as attributes; its inputs join
the Facts the chain cites. Editing any of it fails verification.

### Seasonal and event forecasts

A straight line over seasonal trade is often wrong, and leaving a 53rd week or a moveable event for a
seasonal indicator to absorb misaligns the years. So the calendar is **declared as data**: one row per
period, labelled in the forecasts' grain, giving its position in the cycle, whether it is a long
cycle's extra period (the 53rd week of a 53-week year), and the event flags set at it. The fit's frame
joins it by the period's label.

```fsharp skip=fragment
let calendar: ForecastCalendarFeatures = {
    Period = ForecastPeriod.IsoWeek
    CycleLength = 52
    Events = [ "promo" ]
    Periods = [
        // one row per week the forecasts may read or reach
        { Period = "2026-W52"; PeriodIndex = 52; LongCycle = false; Events = [] }
        { Period = "2026-W53"; PeriodIndex = 52; LongCycle = true; Events = [] }
        { Period = "2027-W01"; PeriodIndex = 1; LongCycle = false; Events = [ "promo" ] }
    ]
}

let forecasts =
    NarrativeForecasts.declareWithCalendar calendar [
        { weeklyTrend with // the linearTrend declaration above, by name
            Name = "weekly-seasonal"
            Method = ForecastMethod.LinearTrendSeasonal
            MinimumHistory = 104 // more than the design's columns
            Events = [ "promo" ]
            IntervalLevel = Some 0.8m }
    ]
```

- **`linearTrendSeasonal`**: the trend, a period-of-cycle indicator (the position, as a categorical
  term), the long-cycle flag, and any declared events.
- **`linearTrendWithEvents`**: the trend and the declared events, at least one.

A long cycle's extra period keeps the indicator of the position the deployment gives it and has the
long-cycle flag's coefficient of its own, so the years stay aligned. Both methods are fitted by `Fit`
and scored by `Predict`, which states the prediction interval at `IntervalLevel` from the t quantile;
each figure is rounded once, in decimal, from the kernel's float.

Declaring refuses, by name: calendar features with a cycle below 2, an event name that is not letters,
digits, `-` and `_` or is declared twice, no period, a period that is not of the grain or is given twice,
a position outside the cycle, a period setting an undeclared event; a fitted method without calendar
features, in another grain, naming an event the calendar does not declare, or with a minimum history no
larger than its design; and `linearTrendWithEvents` naming no event. A request is refused, by name, for
a period of the history or the horizon the calendar does not label, a period ahead with a feature the
history never has (its effect cannot be fitted), a design with a term the history does not separate
from the others, and a fit that did not converge. A feature the history never sets, and no period ahead
sets, is simply not a term.

The backtest is rolling-origin and one period ahead, from every origin whose earlier points hold each
feature of the period it predicts and outnumber the design's columns; an origin that does not is not
scored.

Recipes: [`docs/migrations/1218-declared-forecasts.md`](../migrations/1218-declared-forecasts.md) and
[`docs/migrations/1219-seasonal-forecasts-and-intervals.md`](../migrations/1219-seasonal-forecasts-and-intervals.md).

### Forecasts from an approved model

A deployment may also let the assistant forecast with a **model line** whose current artifact is approved
and was fitted by the Compute fit provider. It allowlists the line on `FactsComposeOptions.ModelForecasts`
(default deny: no line, no tool), and the assistant gains `forecast_with_model`: it names an allowed line,
the series and how many periods after a given one, and passes no numbers. The server resolves the line at
the request's as-of, reads the model's inputs as the facts of the series' subject at each period ahead
(through the disclosure gate), and scores them with `Predict` over the artifact's stored coefficients.
Approval is the authorisation, and only an artifact the gate can score again ever states a number: an
artifact of any other provider is refused even when approved and allowlisted.

**The tool declares what it does.** Its effects are `ReadFacts`, `ComputeFacts` and `Spend ComputeBudget.Domain`
(`spend(compute-budget)`): each scoring call is charged to the compute budget where a guard is composed
(`ModelForecastDeps.Budget`, at the surface `forecast-with-model`), and a budget that refuses it is refused by name.
The spend is declared whether or not a guard is composed, because a tool that may spend declares it. A tool policy
bounded to the read-only classes (`ToolPolicy.readOnly`) therefore neither lists nor dispatches it; a bounded policy
that should offer it names `ToolEffectClass.Spend`. The plain `forecast` tool charges nothing and declares `ReadFacts`
and `ComputeFacts` only, and the gate's re-score below is never charged. A deployment may hold each tool to the spend
it declares (`DeclaredSpend.enforce`, off by default); this one declares the compute budget it charges, so it is
admitted exactly as it is without enforcement.

The answer is a `fcst:` reference naming the line and the promotion that made the artifact current, and
each point is stated with its label, its period and the fit's residual standard error (`fit sigma`). The
gate scores the reference again through the same function, from the line and the inputs as they are now,
and its bytes must equal the tool's. It refuses a misquoted value, a retired artifact, an artifact no
longer approved, and a line taken off the allowlist; a forecast valid at its as-of whose line has since
moved to another artifact, or whose input was revised, is superseded, naming the reference it has now.
The stored coefficients carry no covariance, so a model-backed forecast states no interval and a published
report refuses it: it belongs to chat and internal reports. The certificate's `forecast` admission names
the line, the artifact's composite key, the as-of and the support its inputs lay inside (`support`).

**A model is never extrapolated.** A Compute fit records its **support** in the artifact
(`fuaran.compute.fit/v2`): for every dataset column its score reads, the least and greatest value the
training vintage held of a number, the levels it held of a category (a categorical, text or boolean
column, the series' `subject` among them when the pipeline reads it), and no bound on a timestamp, since a
forecast reaches past the training periods by its nature. The values are exact, never rounded, and a
column with no non-missing training value is a fit refusal by name. `forecast_with_model` refuses a value
outside the support, naming the line, the input, its value and the bound it crossed (`below the minimum 7`,
`above the maximum 14`, or a level never trained); a value on a bound is served. For an input its surface
withholds, the refusal states the direction and not the bound (below). An artifact in the earlier
format (`fuaran.compute.fit/v1`) declares no support: it still loads and scores through the provider, and
the tool refuses its line by name, saying it needs a refit. The gate's re-score goes through the same
check, so a quoted forecast whose inputs have since left the support, or whose line now names an artifact
that declares none, is refused with the same case.

Recipe: [`docs/migrations/1222-forecast-with-model.md`](../migrations/1222-forecast-with-model.md); the
refit of an existing line: [`docs/migrations/1450-model-fit-support.md`](../migrations/1450-model-fit-support.md);
offering the tool under a bounded policy: [`docs/migrations/1460-forecast-tool-spend.md`](../migrations/1460-forecast-tool-spend.md);
holding tools to their declared spend: [`docs/migrations/1492-optional-spend-enforcement.md`](../migrations/1492-optional-spend-enforcement.md).

### A forecast over an input its surface withholds

A forecast is decided as a fact derived from its inputs would be ([facts.md, a figure derived from facts
and never stored](facts.md#a-figure-derived-from-facts-and-never-stored-is-decided-as-a-derived-fact)). Both tools read
every input through the disclosure gate at each surface they judge (the tools at the tool-result and the
narrative-publication surfaces, the gate's re-score at the surface it is asked about). An input the surface
withholds is admitted to the score when a declassification routine is declared for the forecast's operation,
`toolup.facts.forecast` (`NarrativeForecasts.FactOperationId`, the operation a kept forecast is asserted under),
and that routine clears every policy a figure derived from the input would inherit, through
`DisclosureTaintConfig.routineClears` and nothing else: an unscoped policy is cleared by the routine, and a
party-scoped one only when the routine's `AcceptingScopes` names the party. A routine that names
`Versions` clears only at a version it names: a declared forecast crosses at `<name>@<version>` of its
declaration, a model-backed forecast at `<line>@<promotion>` (`ForecastDeclaration.methodVersion`), so a
re-declared method or a new promotion is admitted only once the routine names it ([facts.md, a routine can
name the versions of its operation it
clears](facts.md#a-routine-can-name-the-versions-of-its-operation-it-clears)). The rule is one function,
`DerivedFigure.judgeAt`, which both tools and both re-scores call.

Of the inputs the surface withholds, only one withheld by taint its own derivation carries, or by its own
`TaintPropagating` policy, can be admitted. An input withheld as `Internal`, under a `Plain` or an unregistered policy, for the claimed purpose,
for its viewer or by a declassification budget is refused exactly as before, with the same case and wording
(`InputWithheld`, `PointWithheld`). A `Plain` policy does not taint a derived fact at all, so a fact computed
from such an input discloses where a forecast from it is still refused: the forecast keeps the stricter rule.
A deployment that declares no routine for the operation sees nothing change.

An admitted forecast is released as a derived fact is: at each surface that admitted an input, the gate walks
the forecast as a node whose evidence names the admitted inputs and whose operation is the routine's, reserves
its crossings from the declassification budget where one is composed, and writes a `FactDisclosureDeclassified`
row per crossing and a `FactDisclosureAccessed` row where a contributing party's data left, each naming the
forecast's `fcst:` reference as the disclosed figure. A budget that refuses is a refusal under its own ref
(`declassification-budget-exhausted:toolup.facts.forecast`). The input's own denial row is written as before:
the input did not leave, the forecast did. The record names what was cleared (`ForecastRecord.Declassified`: each
input's fact id, metric, the policies cleared and the routine), and so does the certificate's `forecast`
admission (`declassified`, one value per input, `<metric> <fact id> cleared <policy>+<policy> by <routine>`).
No input's value is stated in the answer, a refusal, an audit row or the certificate.

**A withheld input's support states no value.** The support of a model-backed forecast's input is the least and
greatest value (or the levels) its training vintage held, which for a withheld input are values of a series the
surface may not disclose. So the support check runs unchanged (a model is never extrapolated, whether or not the
bound is stated), and only its wording follows the surface: where the answering surface withholds the input and
the routine admitted it, a refusal names the line, the input and which way it lay outside (below the least
value, above the greatest, a level never trained, or not of the trained kind) and the policies it is withheld
under (`FitSupportBreach.Withheld`, worded by `FitSupport.describe`), and neither its value nor the bound. The
certificate's `support` attribute states, for an input the `declassified` attribute names as withheld
(`InputWithheld`), only that it lay inside and the policies (`spend=inside (withheld under <policy>)`), never its range or its levels. The rule keys
on what the disclosure gate admitted at that surface and on nothing a caller supplies. The surface is the
answer's own: the tool answers in the conversation, so an input the conversation may see is refused there with
its bound and range as before, and the gate's re-score at a publishing surface that withholds it states neither.
An input the surface may show is stated as it always was.

A forecast kept as facts (`ForecastFacts`) is asserted under the same operation with every input named as a
`fact:` evidence entry, so the kept fact's own disclosure is the taint walk's, unaided: the routine clears it at
every door, and a gate declaring no routine withholds it.

Recipe: [`docs/migrations/1535-forecasts-over-withheld-inputs.md`](../migrations/1535-forecasts-over-withheld-inputs.md);
the support of a withheld input: [`docs/migrations/1536-support-over-a-withheld-input.md`](../migrations/1536-support-over-a-withheld-input.md).

### A forecast over an input its surface permits

A `TaintPropagating` policy may permit its facts at a surface and still taint whatever is derived from them. A
forecast over such an input inherits that restriction exactly as a kept forecast of the same inputs does ([facts.md,
a figure inherits the restriction of an input its surface
permits](facts.md#a-figure-inherits-the-restriction-of-an-input-its-surface-permits)). Both tools, and the gate's
re-score of each, judge every input by what the forecast would inherit from it:

- with no routine declared for `toolup.facts.forecast`, a party that did not accept it, or a routine narrowed to
  another version, the forecast is refused naming the input and the ref the kept forecast's denial names: the
  policy, or `multi-party-unsatisfied:<party>` for a party that did not accept (`InputWithheld`, `PointWithheld`,
  or `ModelForecastWithheld` / `ForecastWithheld` on a re-score), and no value. The gate writes one
  `FactDisclosureDenied` row per refusing surface, as the kept forecast's denial does; a refused forecast has no
  `fcst:` reference yet, so the row names `derived:toolup.facts.forecast@<method version>` and no metric ([facts.md,
  a refused figure is refused as the stored fact
  is](facts.md#a-refused-figure-is-refused-as-the-stored-fact-is)). The same ref and row follow an input the
  surface withholds under a party's policy;
- with a routine that clears the policy, the forecast is admitted, and its release is walked, budgeted and audited
  at each surface as the section above describes: one `FactDisclosureDeclassified` row per crossing naming the
  forecast, and a `FactDisclosureAccessed` row where a party's data left. The input itself was shown, so no denial
  row is written for it.

The record and the certificate's `declassified` attribute name every input the routine cleared, whether the surface
withholds it or not; `DeclassifiedInput.InputWithheld` says which. The support of a model-backed forecast's input
is worded by what the surface does with the input itself: only an input with `InputWithheld` has its bound and
range kept out of a refusal and out of the certificate's `support` attribute. An input the surface may show is
stated as it always was, even where the routine cleared it for the forecast.

The refusal keeps its case and wording: `InputWithheld` and `PointWithheld` say the input "is withheld under" the
ref for an input the surface shows as well, and a case of its own for the inherited restriction is not added. A
gate decorator that does not offer the derived-figure entry admits no forecast over any input.

A `Plain` policy taints nothing derived, so a forecast over an input it permits is admitted with nothing crossed,
as before; so is a forecast over inputs with no restriction. Recipe:
[`docs/migrations/1553-forecast-inherits-permitted-taint.md`](../migrations/1553-forecast-inherits-permitted-taint.md).

### A model line monitored, and suspended when it stops working

A live model can stop being trustworthy while still producing numbers. A deployment declares a **monitor** per
model line (`ModelLineMonitor`): the series it watches, how far ahead it forecasts them, a trailing window, a
**band** (the most the rolling mean absolute error may be, in the line's display units), the fewest landed pairs
before the accuracy is judged, and how a breach clears. Each **assessment** (`ModelLineAccuracy.assess`, run by the
`ModelLineMonitorJob` a deployment schedules):

- **keeps** the line's forecast of every watched series as forecast facts, from the period before the one in
  progress, through `forecast_with_model`'s own path. Each fact's method names `<line>@<promotion>`;
- **measures** the forecasts in force kept in the window against the actuals that landed for their periods, and
  judges the mean error against the band;
- **reads the line's staleness** under its refresh policy's staleness limit, where a policy is declared: the age of
  the data the current artifact was fitted on (`ModelLineRefresh.freshness`);
- **records** all of it as a `ModelLineAssessment`, with the flag it leaves. A breach flags the line; the flag stays
  until a person clears it (`ModelLineMonitoring.clear`, naming the person and the reason), or, where the monitor
  declares `ByPersonOrRecovery`, until an assessment finds the accuracy back inside the band.

A flagged or stale line is **suspended** (`ModelLineMonitoring.status`). Its model-backed `fcst:` reference is
withheld at every surface that publishes beyond the conversation, the refusal naming the suspension as its policy
(`model-line-suspended:demand: accuracy outside band since 2026-04-05`, `model last refreshed 2026-01-15`). In the
conversation it is admitted only as stated with the warning beside it: `forecast_with_model`'s renderings carry it,
its answer states it as `warning`, and the gate refuses the rendering without it. The suspension is never silent.
Staleness is judged against the clock at every read, so a line goes stale with no assessment; a refresh that moves
the line ends the staleness the last assessment measured. With no monitoring store composed
(`ModelForecastDeps.Monitoring = None`), no line is suspended.

Both acts that change what a line answers write an audit row: the monitor's suspension of a line it flags afresh
(`ModelLineSuspended`, attributed to the monitor) and a person's clearing of the flag (`ModelLineCleared`, attributed
to that person). The rows and what each names: [`docs/migrations/1489-monitoring-audit-rows.md`](../migrations/1489-monitoring-audit-rows.md).

**Supersession is a read-time selection by the line's history.** The forecasts in force are those made under a
promotion of the artifact the line names now (`ModelLine.promotionsOf`). A promotion of a new artifact takes the
earlier one's forecasts out of force without writing anything, and a rollback, which promotes the earlier artifact
anew, brings them back. Nothing kept is retracted, so the **forecast evolution** (`ModelLineAccuracy.evolution`)
answers "how has our forecast for 2026-W32 changed?": every forecast of one period, one point per as-of, each naming
the promotion and artifact that made it and whether it is in force.

**The assessment is the evaluation record.** An evaluation run is keyed by an artifact and a scored holdout vintage;
the rolling accuracy pairs kept forecast facts with actual facts and is scored over no vintage. So the assessment is
its own record kind: it names the artifact in force and its promotion, the window, every forecast and actual fact it
paired with the error, and the mean, which the fact base re-derives.

Recipe: [`docs/migrations/1228-model-line-monitoring.md`](../migrations/1228-model-line-monitoring.md).

## Declared citable references

A narrative may cite dated references other than Facts — a calendar event, a published price list.
Register one `ICitableReferenceKind` per kind; a span cites it as `<kind>:<id>`:

```fsharp skip=fragment
let calendar =
    { new ICitableReferenceKind with
        member _.Kind = "calendar"
        member _.Resolve(scopeId, principal, id) = async {
            match! events.TryGet(scopeId, id) with
            | Some e -> return CitableReferenceCurrent([ e.Date.ToString "d MMM" ], None)
            | None -> return CitableReferenceUnresolved
        } }

services.AddSingleton<ICitableReferenceKind>(calendar)
```

The fact tier's gate picks up every registered kind, and each narrative declares whether it may
cite that kind (`GroundedNarrativeDefinition.withCitableReferenceKinds [ "calendar" ]`): a
narrative using `defaultReferenceKinds` refuses `"calendar"` under `UndeclaredReferenceKind`. Give
only the declaring narratives a tool to look the references up with
`GroundedNarrativeRun.sourceForKind "calendar" [ calendarTool ]`.

### A week or month of a view series

A figure a page draws through a registered view is cited by a `view:` reference
(`ViewRegistry.withCitations` registers the kind). A point at the table's own periods is cited by
the reference `ViewRegistry.citationOf` mints from the series. A bucket of a series read at a
coarser grain (`FactSeriesQuery.Grain`, a week or a month) is a sum of the days it holds, and
the series does not say which days those were, so the reference comes from a reading mint:

```fsharp skip=fragment
let! reference =
    ViewRegistry.bucketCitation views deps scope "reporter" FactNarrativePublication
        weeklyQuery [ "north"; "s1" ] monday
// view:unit_value@1.0.0/revenue//2026-10-05/2026-10-19/north%3Es1/2026-10-05/2026-10-12
//   /@isoWeek/2026-10-05..2026-10-06,2026-10-06..2026-10-07,…
```

The mint reads, under the reader's gate, the bucket at its grain and the bucket's periods at the
table's own grain, and names the grain and those periods. A day the view's own table holds no row
for is not named, so a reader can see the week is short. The gate reads both again for the
narrative's reader and admits the figure only when:

- the bucket's figure is the stated one, re-derived from the summed parts, so a ratio is the
  quotient of its sums and never the mean of its days' ratios;
- the periods the bucket sums are exactly the ones the reference names, and a refusal names each
  period that differs;
- no period it sums is withheld from the reader. A withheld day withholds the week.

**The series is read over whole buckets.** A week or a month is cited only from a request whose
`PeriodFrom` and `PeriodTo` both start a bucket of its grain: Mondays for a week, firsts of a month
for a month. Over any other range a bucket at the edge would sum only its days in range, while its
reference named every day it holds. So both mints refuse the whole request, before anything is read,
in the words the series read (`QuerySeries`) refuses it in, and the gate refuses a reference whose
range cuts a bucket, whichever bucket it cites. The refusal names the range to ask for:

```text
A series at the period grain 'isoWeek' reads whole buckets, and 2026-10-07T00:00:00.0000000Z..2026-10-19T00:00:00.0000000Z
does not start and end on its bucket boundaries: ask for 2026-10-05T00:00:00.0000000Z..2026-10-19T00:00:00.0000000Z.
```

A point at the table's own periods has no bucket to cut, so it is cited over any range.

A report that cites a whole column of buckets asks for them in one call.
`ViewRegistry.bucketCitations` takes the same reader and series request, with no subject and no
bucket, and returns the series with a reference for each of its points or the reason a point has
none:

```fsharp skip=fragment
let! column =
    ViewRegistry.bucketCitations views deps scope "reporter" FactNarrativePublication weeklyQuery
// Ok { Series = …; Points = [ { Point = …; Reference = Ok "view:…" }; { Point = …; Reference = Error "…" } ] }
```

- **The same references.** Each is the text `bucketCitation` returns for that subject and bucket,
  and each refusal is the one it gives. A refused point refuses no other.
- **Two view reads, whatever the number of subjects and buckets:** the series at its grain, and the
  buckets' periods at the table's own grain, from the first bucket's start to the last one's end.
  `bucketCitation` makes two for every call. The gate is asked, and writes its audit rows, for two
  reads and not for two per point.
- **A refusal of a read is answered once, for the column.** The second read holds every bucket's
  periods together, so it can pass the server's ceiling on what a view's read holds
  (`FactBrowseHandler.MaxViewInputCells`) where one bucket's would not. The call is then refused,
  naming the ceiling, and does not go back to reading a bucket at a time: narrow the range or the
  subject prefix. The cap on a view's result (`FactBrowseApi.MaxSliceCells`) is held to one bucket at
  a time, so a long column is not refused for its length in days.
- **Without a view list.** An app composed with `ViewRegistry.withCitations` holds the mint as the
  service `ViewRegistry.IViewBucketCitations`, whose `Cite(scope, principal, surface, request)`
  reads the views that call registered.

#### What a pass of the gate reads

Checking a draft, certifying it, disclosing a stored narrative's citations to a reader and inspecting
them for restatement are each one pass over a document's references. References in one pass that name
the same series, meaning the same view, arguments, column, subject prefix, range and grain, are
re-checked from the same view reads:

| A narrative citing, of one series | View reads, each reference alone | View reads in one pass | Asks of the disclosure gate |
|---|---|---|---|
| N subjects by W weeks | 2 × N × W | 2 | 2 × N × W |
| N subjects by D days, at the table's own periods | N × D | 1 | N × D |

- **Only the store reads are shared.** The disclosure gate is still asked for each reference, about
  the facts that reference's own read holds. Every verdict, withheld figure, audit row and charge to a
  declassification budget is the one the reference gets alone, in the same order.
- **The weeks' days are one read**, from the first cited week's start to the last one's end. Where
  that read is refused, as when it would pass `FactBrowseHandler.MaxViewInputCells`, each week reads
  its own days instead, so a week that grounds alone grounds in any document.
- **A shared read is one moment.** Its rows, and a refusal of it, stand for every reference that
  shares it, so a run that commits during a pass is not seen by some of a series' references and
  missed by others. The next pass reads again.
- **Nothing outlives the pass.** What was read is held in memory until the pass ends, for one reader,
  scope and surface, and no other pass sees it.
- **A view kind of your own is asked a reference at a time**, through `IViewCitationKind.Recheck`. That
  includes one that wraps the kind `ViewRegistry.citations` returns.

A metric whose registry declaration does not say it adds up is refused by either mint, in the words
the coarser-grain read uses. A reference at the table's own periods is unchanged. See
`docs/migrations/1768-bucket-citation.md`.

## Published model outputs

A model's published output is a `ModelledFact` in `IModelledFactStore`
([modelled facts](../migrations/1525-modelled-fact-store.md)), never a Fact. A narrative cites one as
`mfact:<modelled fact id>`, and only as that:

```fsharp skip=fragment
InlineSpan.Metric("Modelled revenue", "1.25m", Some(ModelledFactCitation.reference published))
```

The kind exists when a modelled fact store is composed (`FactsCompose.withModelledFactStore`, or the
Postgres companion's `withPostgresModelledFactStore`); without one the gate refuses the prefix as a
kind nobody registered. Composing the store does **not** admit `mfact:` in every narrative:
`GroundedNarrativeDefinition.defaultReferenceKinds` (`"fact"`, `"calc"`, `"fcst"`, `"view"`,
`"knowledge"`) excludes `"mfact"`, so a narrative opts in explicitly with
`GroundedNarrativeDefinition.withCitableReferenceKinds [ ModelledFactCitation.ReferenceKind ]` (see
`docs/migrations/1776-narrative-reference-kinds.md`). A narrative that does not declare `"mfact"` is
not offered `query_modelled_facts` or `list_modelled_fact_models`, its instruction tells the model
which kinds the report may cite (`GroundedNarrativeRun.referenceKindsRule`), and any `mfact:`
citation it emits is refused before store lookup under
`GroundingOffenceReason.UndeclaredReferenceKind(narrativeKey, "mfact", reference)` across the draft
check, requested projections, repair rounds and `CertifyWith` certificate sealing (dropping the
citation while keeping the number in repair is refused as `UnreferencedNumber` or
`MetricWithoutReference`). For a narrative that declares `"mfact"` (or on a bare `Check`), the gate
reads every `mfact:` reference again, as it reads a view figure:

1. **From the modelled fact store, in the caller's scope.** A scope that publishes nothing under the
   id does not resolve it.
2. **As its own record.** The id recomputed from the record's members, the model's provenance among
   them, must be the id cited, so a store that answers another record grounds nothing.
3. **Through the one disclosure predicate.** The record's own classification is judged at the
   narrative's surface by the composed disclosure gate's row form. A gate that cannot judge a row is
   asked by id, which knows no modelled fact and withholds it.
4. **Against the surface's admitted run modes.** `promoted` and `frozen` are approved outputs;
   `extendedPreview` and `refitPreview` are previews. By default (`ModelledRunModePolicy.defaults`),
   a published narrative admits approved outputs only, and a preview cited there is refused under
   `GroundingOffenceReason.UnapprovedModelledRunMode(reference, runMode)` (and withheld by
   `ICitationDisclosureGate` at commit and retrieval). A composition that wants published narratives
   to cite preview runs opts in explicitly with `FactsCompose.withModelledRunModes` (or
   `"narrativeRunModes": "includingPreviews"` on the composition profile's `modelledFacts` node).
5. **At its value.** The stated figure is compared at the precision it is stated to, as a Fact's is,
   so "1.25m" for 1,248,300 passes and "1.3m" is refused as misstated.

A modelled fact is never superseded: a model re-run is a new vintage with an id of its own.

**The two kinds never stand in for each other.** The ids are domain-separated and the stores
type-separated, so a modelled fact id cited bare (as a Fact) names no Fact, and a Fact id cited as
`mfact:` names no modelled fact. Each is refused as a reference that does not resolve, and
`ModelledFactCitation.describe` says how each kind is cited. A narrative may cite both in one
document: an observed figure by its Fact id, a modelled one by `mfact:`.

**The certificate.** Each cited modelled fact is sealed as an admission of kind `modelled-fact`
(`ModelledFactCitation.AdmissionKind`), beside the Facts: its subject, metric and period, when it was
produced, the model's id and version, its specification and dataset-vintage hashes, its provider and
run mode, its value as rendered, its evidence hashes, and its uncertainty when it states one. Its id
is not added to the chain's Fact ids, so the chain walks only observed Facts.

## Knowledge cited for context

A narrative can say *why* a figure moved when the reason is written down: "orders fell at the north
site after the trading policy capped desk exposure". The passage it read is cited as a `knowledge`
reference, and the figure is still a Fact's. Declare the collections the knowledge base answers from
(`AICompose.withCollections`, [knowledge-portal.md](knowledge-portal.md#declared-knowledge-collections)),
then say which of them each narrative reads:

```fsharp skip=fragment
ServerApp.empty
|> ToolUp.KnowledgeBase.Server.AICompose.withCollections [ policies ]
|> GroundedNarratives.compose (GroundedNarrativeRunOptions.create NarrativeGrounding.factTools) [ dailyReport ]
|> ToolUp.KnowledgeBase.Server.AICompose.withKnowledgeReads dailyReport.Key [ "policies" ]
```

- **The run.** A narrative that reads knowledge is given one more tool, `read_knowledge`, which searches
  the declared files of those collections alone and returns passages, each with the reference to cite
  it by and the citation to state: `[[the trading policy|trading.md|knowledge:policies/<document>@1#4]]`.
  Its instruction gains one line saying a passage explains and is never a figure. The tool comes from an
  `IGroundedNarrativeToolSource` the run reads when it is composed, so a narrative that reads no
  knowledge is given exactly the composition's tools and instruction, as before.
- **The reference.** `knowledge:<collection id>/<document id>@<version>#<locator>`: the passage at
  `locator` (its chunk) in that version of the document. `AICompose.withCollections` registers the kind
  (`KnowledgeCitableReferenceKind`) when a collection is declared, and the gate resolves it like any
  declared reference: **current** while the composition declares that version's bytes, stated as the
  document's file name; **superseded** when the document moved to a later version, or the composition now
  pins other bytes for the file, naming the version that replaced it; **withheld** when the collection's
  audience does not admit the principal the narrative runs as; **unresolved** otherwise. Only a
  collection's declared files are cited: a citation names bytes the composition pins, so it can be
  found again. The users' own uploads are not cited.
- **A passage grounds no figure.** A number whose only citation is a `knowledge` reference is refused
  as `KnowledgeGroundsNoFigure`, however the reference resolves, and so is a chart whose `factRefs`
  name one. Stating the passage's citation (its file name) is citing it, not stating a figure.
- **The certificate.** Each cited passage is sealed as an admission of kind `knowledge`, with its
  reference and where it is cited, beside the Facts the narrative cites.
- **The start.** It is refused, naming the narrative and the collection, when a narrative reads a
  collection the composition does not declare, one that declares no files, or one whose audience does
  not admit the surface the narrative is published at (`KnowledgeReads.problems`): a `Public` collection
  admits every surface, an `Authenticated` one each surface that keeps the narrative among the
  deployment's identified users, and a collection confined to roles, a relationship or a publication's
  readers admits none.

The gate resolves a citation against the deployment's collections, not against the narrative's
reads; the reads decide what the model is offered. Migration:
[`docs/migrations/1379-knowledge-citations.md`](../migrations/1379-knowledge-citations.md).

## Uploaded documents cited for context

The documents that explain a move are often a client's own: a trading calendar, the notes of a call. Since profile
8.3 a narrative may cite a passage of a document its users uploaded, where the section above cites only a
collection's declared files. The narrative's `knowledgeReads` names the uploads collection, and that read is the whole
declaration:

```fsharp skip=fragment
ServerApp.empty
|> ToolUp.KnowledgeBase.Server.AICompose.withCollections [ policies; teamDocuments ]
|> GroundedNarratives.compose (GroundedNarrativeRunOptions.create NarrativeGrounding.factTools) [ dailyReport ]
|> ToolUp.KnowledgeBase.Server.AICompose.withKnowledgeReads dailyReport.Key [ "policies"; "team-documents" ]
```

- **The pin is in the citation.** The composition pins no uploaded bytes, so the reference carries the content hash
  the upload recorded: `knowledge:<collection id>/<document id>@<version>~<content hash>#<locator>`, the hash in 64
  lower-case hexadecimal digits. `read_knowledge` returns it with each passage
  (`PinnedKnowledgeReference.cite`).
- **The documents read** are the uploaded files of the scope the narrative runs in: live, not a note and not a stored
  narrative, and pinned by a hash their upload recorded (an upload made with document dedup off records none and is
  not offered). The tool reads the run's own scope, as a member of its team; nothing outside that scope is read.
- **The resolution.** **Current** while a live uploaded document of that id holds the pinned bytes at that version;
  **superseded** when a later version replaced them, naming that version with its hash; **unresolved** when the
  document was removed or never there; **withheld** when the collection's audience does not admit the principal the
  narrative runs as. A citation of replaced or removed bytes is never current, and the gate refuses it.
- **Unchanged:** the start check judges an uploads collection's audience against the narrative's surface exactly as
  a files collection's, a passage grounds no figure (`KnowledgeGroundsNoFigure`), and the certificate seals a cited
  passage as an admission of kind `knowledge`. A narrative whose uploads collection holds nothing is given the tool,
  finds nothing to cite, and publishes as before.

The bullet above that says the users' own uploads are not cited describes a files collection read. Migration:
[`docs/migrations/1529-citable-uploads.md`](../migrations/1529-citable-uploads.md).

## The run

A deployment registers runs; neither trigger names a report.

```fsharp skip=fragment
let tradingSummary =
    GroundedNarrativeDefinition.create
        "daily-trading-summary"            // the key both triggers address
        "Daily trading summary"
        "trading"                          // the module the narrative is attributed to
        "narrator"                         // the principal it reads and publishes as
        "Daily trading summary"            // the title — the model never writes it
        "Summarise yesterday's trading by brand."
        [ { Id = "summary"; Heading = "Summary"; Guidance = "Revenue and units by brand." } ]
    |> GroundedNarrativeDefinition.dependingOn [ "revenue"; "units" ]
    |> GroundedNarrativeDefinition.withProjection (fun scopeId -> async {
        // Tables are projected deterministically from Facts —
        // NarrativeFromData's fact-bearing grids — never written by the model
        // (see "Projections" below for the context form and requested tables).
        let! grid = brandRevenueGrid scopeId
        return Ok [ "summary", [ grid ] ] })

app
|> RAGCompose.withRAG (
    RagOptions.create factory providerProfile embedder
    |> RagOptions.withFacts (
        FactsCompose.withOptions {
            FactsComposeOptions.defaults with
                EnableStore = true
                FactTableWriter = true
        }
    )
)
|> GroundedNarratives.compose
    (GroundedNarrativeRunOptions.create NarrativeGrounding.factTools)
    [ tradingSummary ]
```

`IGroundedNarrativeRun.Run` takes the run key and a **resolved** scope. The model is offered exactly
the tools passed in — the fact tier's `NarrativeGrounding.factTools` (`query_facts`,
`query_metric_population`, `list_metric_coverage`, `list_fact_tables`, `aggregate_metric`) plus any reference tools — and answers in a fixed format:

```json
{"sections":[{"id":"summary","paragraphs":["Acme revenue was [[Revenue|1,250|<fact id>]] yesterday."]}]}
```

Each `[[label|value|reference]]` becomes a `Metric` span. The run appends the projections, stamps
provenance, and checks the document at the run's surface (`FactNarrativePublication` by default).
Then:

- **Grounded** — published through `NarrativePublisher.publishForScope` (tagged `grounded` and with the run's own
  tag, `GroundedNarrativeTags.run`, plus the addressed tag when the run has an
  [address](#addresses-a-narrative-for-each-day)), indexed
  into the knowledge base through `INarrativeIngestor` when one is composed, and certified: the
  gate issues a grounding certificate rooted at the narrative (a `NarrativeDocument` node) with a
  `CitesFact` edge to every cited Fact, and every number admitted without a Fact sealed beside the
  chain, verifiable offline ([the certificate](#the-grounding-certificate)). Because the narrative's
  spans carry their Fact ids, superseding a cited Fact flags it stale through
  `NarrativeSupersession.findStaleNarratives` (the Phase 521 join).
- **Ungrounded** — the run repairs the draft (below). What it cannot repair is withheld, and the
  grounded remainder is published as above, with a note naming what was withheld. Only when the
  definition's repair policy does not publish a remainder, or nothing of the report survives, is the
  run `GroundedNarrativeRefused` with every offence, publishing and indexing nothing.
- **Anything else** (no gate composed, no provider, the anonymous scope, output not in the format)
  — `GroundedNarrativeFailed`; nothing is published.

Every outcome writes one audit row, source `_narratives` (a repaired run also writes a row per round,
below): `GroundedNarrativePublished`,
`GroundedNarrativeRefused` (naming each offence) or `GroundedNarrativeFailed` (whose outcome field
also tells `unfunded` and `over-budget` apart).

**A row that cannot be written is reported, and ends nothing.** When the event store refuses a row, raises, or is not
composed, the run logs a Warning naming the run key, the narrative and the cause, and its outcome says which rows are
missing:

- a published and a refused outcome carry it as `audit`: `Ok ()` when every row of the run was written, otherwise
  `Error` naming the lost outcome row and each lost repair round;
- a failed, unfunded or over-budget outcome has no such member and says it at the end of its `reason`, in brackets
  that close with `was not written)`.

The outcome never carries the store's own error text, which stays in the log. A published narrative stays published:
the row records the narrative's id and certificate, so it is written after the publication. Its job is a success with a
warning, never retried, since another attempt would publish a second narrative. A deployment that must not act on an
unrecorded narrative refuses it from the outcome:

```fsharp
open ToolUp.Platform.Compose

let requireRecord (outcome: GroundedNarrativeOutcome) : Result<GroundedNarrativeOutcome, string> =
    match outcome with
    | GroundedNarrativePublished(narrativeId = narrativeId; audit = Error lost) ->
        Error $"narrative {narrativeId} has no complete audit record: {lost}"
    | outcome -> Ok outcome
```

**What ends a run without a retry.** A triggered run is a job, and a job is attempted again only when
another attempt could end differently (`GroundedNarrativeOutcome.toJobResult`). These end it once:

- a scope with no AI provider the deployment's funding policy admits (`unfunded`);
- a reply cut at the run's call budget (`over-budget`), and a refusal by the gate;
- for the data-arrival job, a store that answers its fact read with a refusal (`FactStoreError.Refused`),
  named on the job record;
- for the data-arrival job, a stored fact the store cannot trust (`FactStoreError.IntegrityFault`: its
  bytes do not read as its own fact), the run and the fact's id named on the job record.

The composed run is started in two steps (`IGroundedNarrativeStart`; narrative learning passes it
through): first its definition, gate, scope, wording and provider, then the run with its moves. The
data-arrival job starts it before it reads a fact, so a run that cannot be funded writes its one
`unfunded` row and reads nothing. A run that does not implement `IGroundedNarrativeStart` is read for
and run as before. A storage fault (`FactStoreError.StorageFault`) is retried: the store could not be
reached, or a read timed out, and another attempt can pass (`FactStoreError.isTransient`). A damaged fact
is read the same on every attempt, so it ends the job once; repairing it is the deployment's decision
([migration note](../migrations/1554-a-typed-integrity-fault.md)).

### Addresses: a narrative for each day

A run can publish each narrative under an address the deployment computes, so a page can serve "the report for the day
in this URL" rather than only the latest one:

```fsharp skip=fragment
let dailyReport =
    tradingSummary
    |> GroundedNarrativeDefinition.withAddress (fun context -> async {
        // The day the data is for, read when the run starts: a briefing published on Tuesday
        // for Monday's trading is addressed by Monday.
        let! day = latestTradingDay context
        return Ok(day.ToString("yyyy-MM-dd")) })
```

The run computes the address under its projection context when it **starts**, before the model drafts anything, so a
run that the next delivery overtakes still publishes under the day it started for. The narrative carries
`GroundedNarrativeTags.addressed key address` beside the run's own tag. An address the function cannot compute, or a
blank one, fails the run (`GroundedNarrativeFailed`, "the run's address failed") and nothing is published. A definition
with no address publishes as before, with the run's own tag beside `grounded`.

A declared page reads it by a route capture: `ServedNarrative.Capture` names the capture whose value is the address
(`NarrativeCapture.ByAddress`).

```fsharp skip=fragment
{
    Id = "daily-report"
    Route = "reports/{date}"
    Title = "Daily report"
    Layout = LayoutName "report"
    Audience = PageAudience.Publication { Readers = [ "board" ]; PublishingScope = "team-board" }
    Captures = [ "date", DeclaredPages.Capture.date ]
    Body = fun _ -> Html ""
    Narrative = Some {
        Run = "daily-trading-summary"
        Capture = Some(NarrativeCapture.ByAddress "date")
        Body = fun _ document -> Narrative document
        PublishingPrincipal = Some "svc-publisher"
        Listing = None
    }
}
```

The read goes through the same publication read and audience gate as a page serving the latest narrative. A day with
nothing published answers as a missing page does, to a reader the audience admits; a reader it refuses is refused as on
any page, so the answer never says whether anything was published for that day. Compose refuses a `Capture` the route
does not have. The page's `Id` reaches its layout as frontmatter (`DeclaredPages.idOf`), so a layout knows which page
it frames without matching the route. In the composition profile these are `groundedNarrative.address` and
`pageCapture` (§P3.4, §P4.23) and a `pageRef`'s `id` (§P3.3).

A page can also serve one narrative by its stored id, so every published report keeps an address of its own when a
newer one is published, including a narrative published before its run had an address. `Capture = Some(NarrativeCapture.ById "id")`
on a route such as `reports/by-id/{id}` reads the capture's value as the `NarrativeId` the store assigned, written as
`string id` writes it. The read is the same one: on a `Publication` page `PublicationRead.narrativeByIdIn` judges the
audience, reads the publishing scope, re-checks disclosure and audits the read, and on any other page the reader's own
scope is read once the audience admits the reader. The narrative must be the page's run's. An id stored in another
scope, one of another run, one naming nothing and one not well-formed all answer as a missing page does, and each is
audited as `nothing-published`, so no answer says which it was. Compose refuses a `ById` capture the route does not
have. The migration is `docs/migrations/1602-a-declared-page-serves-a-narrative-by-id.md`.

Both lookups judge the narrative's citations in the publishing scope, with the reader as the principal, and serve it
to every reader the audience admits under [the one withholding rule](#one-withholding-rule-at-every-door). The audit
row tells the two reads apart:
`read` withheld nothing, and `withheld` names each withheld citation as the algebra writes it, with its policy or
reason, never a value. The migrations are `docs/migrations/1644-published-pages-judge-every-citation-kind.md` and
`docs/migrations/1674-published-pages-withhold-and-name.md`.

### A served narrative citing a restated figure (Phase 1677)

A narrative is served long after the run that wrote it, and a Fact it cites may have been restated since. Both
lookups flag each such citation stale, after the disclosure judgement above and without rewriting the stored narrative
(plan D4). The fact tier registers `IFactLineageHeads` with its store: of the Facts a served narrative cites, it names
each that is no longer the head of its lineage in the publishing scope, and the head that superseded it, read through
the store's existing supersession chain. `PublicationRead.flagStale` asks it about every Fact citation the read served,
and `NarrativeSupersession.flag` marks each superseded one: the span keeps its stated value with ` (restated)` appended,
and a "Restated figures" note names the fact and, by id, the fact that now states the figure. The marker and the note
are worded in the reader's locale ([below](#the-notes-are-worded-in-the-readers-locale)); the English is shown here. The other citations are
untouched and the narrative is still served. `flagStale` returns the flags beside the narrative
(`NarrativeFacts.StaleNarrativeFlag`, one per superseded citation), and the `…In` reads a declared page uses apply it
whenever `IFactLineageHeads` is composed and the publishing scope resolved; with no fact tier composed nothing is known
superseded and nothing is flagged. A withheld citation is never asked about and never flagged, because no figure of it
was served. The walk is `NarrativeSupersession.staleIn`, a pure application of `NarrativeFacts.staleFlags`, the same
flagging `NarrativeSupersession.findStaleNarratives` applies across a scope's stored narratives.

### The grounding certificate

A published narrative's certificate is a `grounding-certificate/v2`: a canonical JSON body sealed by
a detached JWS over its exact bytes, checkable with the deployment's public key alone
(`GroundingCertificate.verify`). The body is the v1 body — the chain rooted at the narrative, a
`CitesFact` edge to each cited Fact, withheld Facts reduced to id and policy — plus an `Admissions`
array: every number the narrative states without a Fact, in document order. Each entry carries:

| Field | Holds |
|---|---|
| `Kind` | `instruction`, `structural-count`, or the kind of a reference sealed where it is cited (`calc`, `forecast`, `knowledge`) |
| `Reference` | the reference as the gate cited it (`instruction:2#summary`, `structural-count:<location>`) |
| `Location` | where the number sits (`section 'summary' › element 1 › span 1`) |
| `Attributes` | the kind's own details, ordered by name: an instruction echo's `section` and `wordingVersion` |

The admissions are under the signature, so editing, adding, removing or reordering one fails
verification exactly as editing the chain does. The run hands the verdict's citations to the gate
through `GroundingCertification.run`; the gate (`IInstructedNarrativeGroundingGate.CertifyWith`)
checks the document again under the same options, derives the admissions with their locations
(`NarrativeGrounding.admissionsWith`), refuses when they are not the ones the verdict recorded, and
issues. A gate that offers only `Certify` certifies the Facts alone, and refuses a narrative that
cites an admission it could not have made.

**Both versions verify.** The canonical rules are v1's. A body with no admissions signs v1's shape,
so an empty array is omitted and a v2 body that admitted nothing differs from v1's only in its format
string; a v1 certificate verifies under v1's rules, unchanged, and is never re-issued. Admissions
added to a v1 certificate change the signed bytes and fail. `GroundingCertificate.Formats` lists the
formats a verifier reads; the envelope reader (`CertificateEnvelope`) accepts both. The attested
path's signing purpose stays `grounding-certificate/v1`: it names the kind of payload, and the version
is inside the body. Migration: [`docs/migrations/1179-grounding-certificate-v2-signs-admissions.md`](../migrations/1179-grounding-certificate-v2-signs-admissions.md).

**A new kind of admission is a new entry, not a new field.** Every kind uses the four fields above,
and anything kind-specific goes in `Attributes`. A field added to the entry would change the signed
bytes of every certificate already issued.

### The repair loop and the publication rule

A refused draft is repaired, not dropped: one unreferenced word in a nine-section report must not
cost the day's report. Each definition carries a `GroundedRepairPolicy` (`RepairPolicy`, set with
`GroundedNarrativeDefinition.withRepairPolicy`; `GroundedRepairPolicy.defaults` unless set):

| Field | Default | Meaning |
|---|---|---|
| `MaxRepairRounds` | 12 | The most repair rounds a run takes — a ceiling, not the expected case. |
| `MaxRoundsWithoutProgress` | 3 | Consecutive rounds without progress after which the loop stops. |
| `MaxRunTokens` | 500,000 | The tokens (prompt plus output, as the provider reports them) the run's model calls may spend. A provider that reports no usage never reaches it. |
| `PublishGroundedRemainder` | `true` | Whether a run that ends with refused claims publishes what is grounded. |

1. **A repair round.** The run continues the SAME conversation with the gate's offences: for each
   prose element holding a refused claim, its place, the element as the model wrote it, and every
   claim refused in it with its reason — a misstated value's reason names the recorded value. The
   model answers `{"repairs":[{"section":"<id>","element":<n>,"text":"<rewrite>"}]}`. Each rewrite
   replaces its own element and nothing else (a projection is never rewritten), and the gate
   re-checks the WHOLE document, because a rewrite can break a neighbour.
2. **Progress.** A round is progress when the offence set is smaller, or the same size with
   different members. A round that is not progress is not kept: the next round starts from the best
   document, in the conversation as it now stands. The loop stops when no offence is left, or at the
   first limit above, or when no refused claim sits in the model's prose, or when a repair call fails.
3. **Publication.** What is still refused is cut away at the smallest unit that holds it — a span,
   else a list item, table row or key-value entry, else the element; an empty paragraph, list or
   table goes with its last part. A `withheld-claims` section is appended naming each withheld
   claim's place (the section by its heading, the kind of unit cut) and its reason — never its value,
   so the note states no number and passes the gate on its own. The result goes through the gate
   again and is published only if it passes; every number in a published report is still a Fact.
4. **Record.** Every round writes a `GroundedNarrativeRepairRound` row beside the outcome row:
   offences in, offences out, whether it made progress, and the tokens spent so far. The publication
   row's outcome is `published` or `published-with-withheld`, with the rounds taken and each
   withheld claim; the outcome itself carries a `GroundedRepairSummary` (`Rounds`, `Withheld`).

**On the job.** `GroundedNarrativeOutcome.toJobResult` maps a publication with withheld claims to
`JobResult.SuccessWithWarning`: the run row is `Succeeded` with `JobRun.Warning`, the definition's
`LastRunWarning` is set, and the jobs view (`JobsAdminUI`) shows the warning — the count of withheld
claims, the rounds taken and each claim with its reason — beside the status, listing failed jobs
first and warned jobs next. A publication whose [audit row was not written](#the-run) is mapped the same way, and its
warning says so. A report published whole, with its rows written, is a plain `Success`, which clears the warning.

**The old behaviour.** `GroundedRepairPolicy.refuseOnOffence` (`MaxRepairRounds = 0`,
`PublishGroundedRemainder = false`) refuses on the first offence and writes the single refusal row a
run wrote before the loop existed.

**The run's call budget (Phase 1109).** No client waits on a run, so it is not held to the
interactive assistant's 50-second call cap. Every model call the run makes runs under
`GroundedNarrativeRunOptions.CallBudget` — by default `defaultCallBudget`: 300 s a call and a
16,384-token reply, passed through the call as `AIProviderCallOptions.MaxTokens`. A deployment sets
its own at composition:

```fsharp skip=fragment
GroundedNarrativeRunOptions.create NarrativeGrounding.factTools
|> GroundedNarrativeRunOptions.withCallBudget
    { CallTimeout = TimeSpan.FromSeconds 600.0; MaxTokens = Some 32_000; RaiseWith = None }
```

The timeout is clamped to the transport's 600 s per-call ceiling, so the budget stays finite. A
reply still streaming when a call reaches the budget is `GroundedNarrativeOverBudget`, whose reason
names the budget and how to raise it. It is written to the audit trail as a failed row with the
outcome `over-budget`. A trigger treats it as permanent, because another attempt over the same facts
meets the same budget and pays for another partial reply.

**Why the scope must be resolved.** The model reads facts through the request-path fact tools,
which take only a scope the platform resolved (Phase 797). A run is handed one — a job passes its
`JobContext.Scope` — and the anonymous scope is refused rather than read.

## One withholding rule at every door

This is the one statement of what a door does with a narrative's citations when it serves the narrative to a
reader. Every other page points here.

**The doors.** Each judges at one surface, with the reader as the principal:

| Door | Surface |
|---|---|
| The report API (`ReportApiHandler.create` / `createWithDisclosureGate`) | `FactExport` |
| The scheduled report's file (`ReportSubscriptionJobHandler`) | `FactExport` |
| The scheduled report's e-mail digest | `FactEmail` |
| The chart export bundle (`NarrativeExportBundle`) | `FactExport` |
| The reporting AI tool `render_report`, in the turn and as its background job | `FactExport` |
| The published page, latest and by id (`PublicationRead.latestNarrativeIn` / `narrativeByIdIn`) | `FactNarrativePublication` |
| The assistant's `get_narrative` and `get_narrative_section` | `FactToolResult` |

`list_narratives` lists every narrative in the reader's scope whatever it withholds, and serves no figure.

**The rule.** A door judges every citation the narrative carries, of every kind, through
`CitationDisclosure.withheldIn`, with the gate the deployment composed (`CitationDisclosure.composedIn`: the
`ICitationDisclosureGate`, else the `IFactDisclosureGate` judging Facts alone through
`CitationDisclosure.ofFactGate`). Only a `Disclosable` verdict serves a citation. Every other citation is withheld and
named, and the narrative is still served:

- its value is replaced by the marker `[not disclosable under policy P]`;
- a chart, or any other `Component`, whose `factRefs` names it loses its whole series, whatever else it cites: no
  point says which reference it came from, so what was cleared cannot be told from what was not. The block stays in
  its place with its kind and title (`chart.kind`, `chart.title`), the references that were cleared, and a `withheld`
  prop holding the marker; every other prop goes, `chart.points` and a custom component's own props included. A page
  shows the marker where the chart would be, and an export bundle names the block in its `Gaps`. An author who wants
  part of a chart to survive a refusal draws one chart for each reference;
- the "Withheld values" note appended to the narrative lists it, as `Fact <id> — computed, but not disclosable under
  policy P.` or `Citation <reference> — …` in English, worded in the reader's locale
  ([below](#the-notes-are-worded-in-the-readers-locale)), never with its value;
- where the door answers in a typed form, the answer carries the same entries: `PublicationNarrative.Served` carries
  each withheld reference with its verdict, and the assistant's answers a `withheld` list of `reference`,
  `policyRef` and `status`.

`P` is `CitationDisclosure.markerRef` of the verdict: the policy the gate gave, `superseded`, `unresolved` (no
verdict, or a reference of no citable kind), `no-resolver:<kind>` (no resolver composed for the kind), or
`no-session-verifier`. `CitationDisclosure.withhold` builds the marker and the note for every door.

- **No gate composed:** every citation is withheld under `no-disclosure-gate`.
- **Every citation cleared:** the narrative is served as written, with no note.
- **Nothing cited:** no gate is asked, and the narrative is served as written.
- **A published page whose publishing scope does not resolve** (no reading principal, or one resolving to another
  scope): the gate is not asked, and every citation is withheld as `unresolved`.
- **The e-mail digest** is an excerpt with its citation markup removed. It withholds the same citations with the same
  marker, carries no note, and points at the report, whose file names them. The run's warning counts what the digest
  withheld.

Three acts refuse a narrative rather than serving it withheld. `publish_narrative` refuses a narrative any of whose
citations is not cleared at `FactNarrativePublication`, and names none of them. The knowledge-base commit refuses a
narrative with a citation it does not clear, and retrieval drops a chunk carrying one.

[`NarrativeDoorConsistencyTests.fs`](../../src/ToolUp.Platform.Tests/InProcess/NarrativeDoorConsistencyTests.fs)
holds the doors to this rule. It runs one narrative and one reader through every door, and compares what each served:
each figure served or replaced by a marker, the policy each marker names, the note's entries, the typed entries, and
the reader and surface each gate was asked about. It runs one refused citation among cleared ones, every citation
cleared, a narrative citing nothing, and no gate composed. It also runs view citations judged by the real composed
gate (`ViewRegistry.withCitations` and the grounding gate's `ICitationDisclosureGate`), for a reader the gate admits
and for one it refuses, and an undeclared view. It counts the doors it ran, and one door departing from the rule
turns it red, naming that door. Migrations:
[`1643`](../migrations/1643-report-doors-judge-every-citation-kind.md),
[`1644`](../migrations/1644-published-pages-judge-every-citation-kind.md),
[`1645`](../migrations/1645-ai-narrative-tools-judge-every-citation-kind.md),
[`1673`](../migrations/1673-assistant-narrative-tools-withhold-and-name.md),
[`1674`](../migrations/1674-published-pages-withhold-and-name.md).

### The notes are worded in the reader's locale

The "Withheld values" note, the "Restated figures" note and the marker appended to a restated figure are worded through
the message catalogue, under the keys `sdk.narrative.withheld.*` and `sdk.narrative.restated.*` that
`I18nDefaults.sdkTranslations` seeds in English and French. A value goes into a line by the catalogue's `{name}`
placeholders (`ApiError.applyPlaceholders`), so a translation may place them in any order. What is withheld or
flagged, the section ids (`withheld-values`, `restated-figures`) and the marker replacing a withheld value
(`[not disclosable under policy P]`) do not change with the locale, and neither does `FactDisclosureVerdict.refusalText`,
which the assistant's typed `status` and the other refusal surfaces read.

Every door is handed a `NarrativeNoteWording`: the deployment's translations, the reader's locale and the deployment's
default locale. A deployment registers its own translations as a `DeploymentTranslations` singleton
(`DeploymentTranslations.over myTranslations`, through `ServerApp.addServiceConfig`), merged over the seed; with none
registered the seed alone is read. The reader's locale is what the composed `ILocaleResolver` (the default
`LocaleResolver.create ()` when none is) answers for the reader and the request's `Accept-Language` header, and the
default locale is its answer with no header. `NarrativeNoteWording.forReader services access acceptLanguage` builds it
for a reader (`acceptLanguageOf request` reads the header off a request), and `forDeployment services` for a read with
no reader, which reads in the default locale.

| Door | Locale it words its notes in |
|---|---|
| The report API, the chart export bundle | the `wording` its caller hands it |
| The reporting AI tool, in the turn and as its background job | the requesting reader's, read when the request is served |
| The scheduled report's file | the deployment's default locale (`ReportSubscriptionJobDeps.NoteWording`) |
| The published page, latest and by id | the reader's: `latestNarrativeIn` / `narrativeByIdIn` take the `Accept-Language` header, and `DeclaredPages` reads the render's (`RenderLanguage.acceptLanguageIn`): the request being served, carried as a value through every render the page handler runs |
| The assistant's `get_narrative` and `get_narrative_section` | the requesting reader's |

With a render cache composed, a `Publication` page's render is cached and coalesced per locale its notes read in, so
a cached page is served only to a request whose notes read alike. A request whose notes read as the default locale's
(a locale the translations do not word included) reads and writes the partition's key as before; any other is keyed by
the locale the translations word its notes in (`NarrativeNoteWording.wordedIn`), never by the header itself, as the
key's content version `notes:<locale>`, so the entries are as few as the table's locales. A page that words no notes,
and every page in the shared anonymous partition (no anonymous request is admitted to a `Publication` page), keeps one
entry for every locale. The stale-while-revalidate refresh renders in the language of the request that found the entry
stale, carried as a value (`RenderLanguage.carrying`), never read from a request that has ended, and `PurgeSlug` purges
every locale of a slug.

A key the reader's locale does not word falls back as the catalogue falls back: to the locale's language, then to the
default locale, then to the key itself, so a note is never dropped and never blank. A deployment requiring a third
locale and auditing coverage with `I18nCoverage.validator` under `FailOnMissing` is refused at preflight, naming each
`sdk.narrative.*` key it does not word. The migration is
[`1724`](../migrations/1724-narrative-notes-in-the-readers-locale.md).

## Projections: the tables a report draws (Phase 1136)

A narrative's tables are never the model's rows. They come from Facts by one of two routes, and both
routes are built under the same **projection context** (`GroundedProjectionContext`):

- `Scope`, the run's resolved scope;
- `Principal`, the definition's principal;
- `Surface`, the surface the narrative is checked at;
- `Request`, the run's request context. This is the context the model's fact tools read through
  (the resolved scope carried, the principal as the request's user, the run's own DI scope). It is the
  **gated fact reader**. A projection reads through the fact tier's per-request API over it,
  `(FactBrowseHandler.factBrowseApi context.Request).QuerySeries`. The disclosure gate judges every
  point for the narrative's principal, and a withheld point arrives marked as withheld, never as a
  number.

**Deterministic projections** are deployment code that runs on every run. They are appended after
the section's prose. `withProjectionContext` hands the hook the context. `withProjection` keeps the
scope-id form unchanged for hooks that read nothing:

```fsharp skip=fragment
|> GroundedNarrativeDefinition.withProjectionContext (fun context -> async {
    let read = (FactBrowseHandler.factBrowseApi context.Request).QuerySeries
    let! table = PresentationNarrative.project read dailyBySiteRequestJson
    return table |> Result.map (fun elements -> [ "summary", elements ]) })
```

**Requested projections** let the model ask for the table a finding calls for. It can see that
yesterday's drop sits in one category at one site, and it can ask for that breakdown. A section in
the run's answer may carry `"projections"`. Each entry is a presentation request in Phase 1129's
shape: a kind, a fact table, its metrics, a subject level and a period, and never a row. The
deployment registers a builder per kind it allows:

```fsharp skip=fragment
|> GroundedNarrativeDefinition.withRequestBuilder "breakdown" (fun context request ->
    PresentationNarrative.project (FactBrowseHandler.factBrowseApi context.Request).QuerySeries request.Json)
```

A definition with a registered builder tells the model the request form and the registered kinds.
The deployment's own prompt names the tables, metrics and levels the model may ask for, as it names
the metrics a report is written from. Each request is built through its kind's builder under the
projection context. Then it is checked by the grounding gate **on its own**. Only a grounded table
is appended, after the deterministic projections. A request is refused by name on the run's audit
row (`ProjectionRefusals`), and the rest of the run still publishes, when:

- its kind has no registered builder (the refusal names the registered kinds);
- the builder could not draw it (malformed, a refused read, annotations, nothing in the period);
- the gate refuses what was drawn. This includes a table whose facts the narrative's disclosure
  policy does not permit at `FactNarrativePublication`, which is refused like an ungrounded figure.
  The refusal names each offence by location and reason, never by the value drawn;
- the run asked for more than `MaxRequestedProjections` (eight).

The row also counts what was drawn (`Projections`).

**A projected number must survive the gate, so a projected section is a `Table`.**
`PresentationNarrative` draws a request as a heading, a `Table` and a note per point it leaves
out. Each cell is a `Metric` span that cites the Fact it states, so the gate checks each one as it
checks the model's citations. A withheld point leaves its cell empty, and the note names the subject
and metric with the reason, never a day, a count or a value. A row's first cell and each column
header are [key positions](#keys-a-period-or-a-subject-in-a-key-position-is-not-a-figure), so a
day there is a key, and so is a subject's label, which the gate checks against the subject of the
Facts its row or column cites. That label is the subject's last member where no other subject in the
table has it, and its members from the root, `A > UK`, where one does. A **trend** is drawn as a
table with a row per day the period holds a fact for and a column per subject; a gap is named by
subject and reason, never by day, because a date in a note is prose. A subject whose
name holds a number is not named in a note either, for the same reason: the note says so instead, and the
table's blank cell shows which one. A subject nothing is drawn of has no row and no column. A chart is **not** projected into a narrative: the gate checks a chart
component's `factRefs` as citations with no stated value, so a drawn figure goes in a table cell,
where its value is checked. A metric whose name contains a digit draws a table that the gate
refuses, and annotations are refused before any read, because they would be drawn as notes.

**Why one context, and why it carries a request rather than a typed reader.** The deterministic
hook and the request builders take the same context. Two mechanisms would diverge in what a read
is judged under. The context names no fact-tier type, like every seam in `GroundedNarrative.fs`.
The reader is the fact tier's existing per-request API over the run's own request, the one the
model's tools and a reader's browser use, so nothing new decides disclosure. Two alternatives were
rejected:

- A typed series reader on the context would put the fact tier's types in `ToolUp.Platform.Server`.
- A static holder filled from another seam would be a service locator. It also breaks after a
  restart when a scheduled run precedes any request.

## Conjecture (Phase 1136)

The model writes facts and never conjecture, unless it marks the conjecture as conjecture. A
conjecture can be a whole paragraph, written `{"conjecture":"..."}` in place of the paragraph
string, or a span, written `{{...}}` inside a paragraph. Either form renders as a callout labelled
*Conjecture — not a recorded fact* (`ConjectureLabel`). A span is lifted out of its paragraph and
placed after it.

**A conjecture carries no number.** Its text stays plain text, so a citation token inside it is not
read as a figure. Any digit in it reaches the gate as an `UnreferencedNumber`, and so does a number
in words. The narrative is then refused, because a number is either a fact or it is not written.
`GroundedNarrativeDefinition.withConjecture` tells the model it may write a conjecture; it is off by
default. Whatever the setting, the run renders a conjecture the model writes as a labelled callout,
never as plain prose. The audit row counts the conjectures (`Conjectures`).

A definition with no request builder and no conjecture gets the instruction it always had, byte for
byte (`rulesFor`), and renders exactly as before.

## Templates: a narrative a module publishes

A module is usually written for the reports it feeds: a trading module knows what its daily brief
asks the model and which sections the brief has. Until profile 7.10 a composition could only restate
that prompt and section plan in every application that composed the module. Now a
`groundedNarrative` in the [composition profile](composition-profile.md) can name a **template** the
module publishes instead, as `<moduleId>/<templateId>` (§P3.4 of `spec/composition-profile.md`).

**What is the module's.** A template holds a prompt and a section plan, each section an id, a heading
and a guidance. It is published and versioned with the module, so a second deployment of the module
gets its narratives by naming them, and a new version of the module brings its templates with it.
The template's body is not in the composition: an evaluator resolves the reference against the
version of the module the application composes, and refuses a template that version does not publish
(`narrative-template-unresolved`, §P4.97). A narrative names only its own module's templates
(`narrative-template-foreign-module`, §P4.96).

**What stays the application's.** Everything a deployment decides: the display name, the title, the
principal the run reads and publishes as, the metrics and tables that enqueue it, the tolerance
triggers, the cadence and `runsAs`, the page that serves it, the surface it is checked at, its tags,
whether it may conjecture, and the AI funding that pays for it.

**A wording override.** The application may re-word a template, never restructure it. A `prompt`
beside `template` replaces the template's prompt. A `sections` beside it lists the sections whose
guidance the application re-words, each under the id and heading the template gives it; every section
the template declares stays, in its order, and one the application does not list keeps the
template's guidance. A section the template does not declare, or one under another heading, is an
override the template does not admit and is refused as `narrative-template-unresolved`.

**What forge runs.** The reduction expands the template into the `GroundedNarrativeDefinition` a
hand-written narrative registers, and applies the override with `GroundedNarrativeDefinition.reword`,
the same builder an administrator's approved wording goes through (below):

```fsharp skip=fragment
// The module version the application composes publishes `trade/daily-brief`:
// its prompt and section plan become the definition's, and the composition's
// re-wording is applied on top (Ok, or Error naming a section the template
// does not declare). Nothing else about the run changes.
let dailyBrief =
    GroundedNarrativeDefinition.create
        "daily-insights" "Daily insights" "trade" "narrator" "Daily insights"
        template.Prompt
        template.Sections
    |> GroundedNarrativeDefinition.reword
        "Summarise yesterday's orders by site for the board."
        [ "summary", "Lead with the largest movement." ]
```

So the run, the gate, the repair loop and the grounding certificate are exactly as above, and every
composition rule about a narrative (§P4.21–§P4.24) is checked on the expanded narrative: a template
supplies the prompt and the sections a narrative without one carries itself. What a deployment moving
a narrative to a template does: [`docs/migrations/1378-narrative-template.md`](../migrations/1378-narrative-template.md).

## The triggers

Every trigger is live, and each runs the narrative under a scope the platform resolved — never one
it was told.

| Trigger | Runs under |
|---|---|
| Scheduled report | the scope of the request that created the subscription, re-minted by the scheduler on every run |
| Standing report | the scope the deployment's resolver resolves the subscription's declared principal to, at startup |
| Data arrival | the scope of the request whose write invalidated the facts |
| Once per delivery | the scope the platform resolved for the delivery: its request's, or its job's |
| Beyond a tolerance | the scope the platform resolved for the unit of work: its request's, or its job's |

**What a run records as its trigger.** Every run's audit row and last-run view carry the
`GroundedNarrativeRequest.Trigger` that started it, named for what enqueued the work:

| Recorded trigger | Enqueued by |
|---|---|
| `report-subscription` | a scheduled or standing report (`GroundedNarrativeProducer.TriggerName`) |
| `data-arrival` | a change that invalidated the run's facts (`GroundedNarrativeTrigger.TriggerName`) |
| `tolerance` | a figure that moved beyond a tolerance (`GroundedNarrativeTrigger.ToleranceTriggerName`) |
| `cadence` | a cron job on the grounded-run handler (`GroundedNarrativeTrigger.HandlerName`) that a deployment registers |
| `admin-regenerate` | an administrator's regeneration (`NarrativePromptHandler`) |

The grounded-run handler reads the name from the job it runs: a job on a cron trigger records
`cadence` however the attempt was fired (a tick, a retry, an operator's run-now from the jobs admin), a
job whose change names a move records `tolerance`, and every other job records `data-arrival`, as it
always has (Phase 1045; until then a cron job's runs also recorded `data-arrival`).

**Scheduled report.** Register a producer over the run; the narrative fills a template placeholder
as a `NarrativeValue`, so the render goes through the ordinary pipeline and its export door. There are
two producers, and the choice is whether the subscription runs the model.

- **`GroundedNarrativeProducer.fromLatest` — the narrative the run last published.** Choose it whenever
  the narrative already runs on a trigger of its own (data arrival, a cadence, a tolerance). It reads the
  newest narrative carrying the run's tag (`GroundedNarrativeDefinition.withTags`) from the narrative
  store, in the subscription job's resolved scope, and makes no model call and publishes nothing: the
  report is the narrative its readers already see, and its cost does not grow with its schedule. Its
  edition is the narrative's id, so a tick with nothing published since the subscription last delivered is
  skipped and sends nothing, and a new publication is sent once (see
  [reporting.md](reporting.md#scheduled-reports)). Nothing published yet is a skip, not an error; a job
  running under the anonymous scope is refused.
- **`GroundedNarrativeProducer.create` — a fresh run on every tick.** Each tick runs the model under the
  job's scope and publishes a new version, recorded with the trigger `report-subscription`. Choose it only
  when the subscription is what should produce the narrative; beside a narrative that runs on its own
  trigger it pays twice and replaces the version readers saw. A refused narrative is the producer's
  `Error`, recorded on the subscription's last-run outcome.

Either way a narrative published with claims withheld is a success with a warning: the producer reports
it through `ReportProducerWarning`, and the subscription's job row reads `Succeeded` with the warning
beside it, exactly as the narrative's own job does. `fromLatest` recognises such a narrative by the
withheld-claims note it was published with (`GroundedRepairSummary.WithheldSectionId`). Any producer may
report a warning the same way; one that reports none is unchanged.

**What the email carries.** Without a digest, only where to read the report. A subscription that declares a
digest (`ReportSubscription.Digest`) also carries the narrative's named sections, and the subscription's
producer declares which sections those may be: `ReportProducer.withSections (definition.Sections |> List.map _.Id)`.
Every figure in a digest is checked again where it leaves, at the `FactEmail` surface, which a disclosure policy
must name: a narrative whose facts may be published may still not be emailed, and its figures are then withheld in
the email exactly as at the export door. What a digest carries, and what decides it, is
[reporting.md](reporting.md#a-digest-what-leaves-the-platform-and-what-decides-it).

```fsharp skip=fragment
GroundedNarrativeProducer.fromLatest
    "daily-trading-summary" "Daily trading summary"
    narratives "daily-trading-summary" "trading-summary-template" "body"
|> ReportProducer.withReadAt "/insights/latest"
|> producers.Register
```

`ReportingCompose.withReportSubscriptions` hands out the subscription API factory, and since Phase
991 that factory carries the scope the platform resolved for the managing request — there is nothing
to opt in to:

```fsharp skip=fragment
let handler, subscriptionsFor = ReportingCompose.withReportSubscriptions missing jobDeps apiDeps
// per request:
subscriptionsFor principal (ScopeResolution.forRequest ctx) scopeId
```

The factory is `ReportSubscriptionApiHandler.createUnder`. Saving a subscription through it schedules
its job through the typed `IJobScheduler.Schedule(scope, …)` overload: the scheduler persists a token
the platform's `ScopeCarrier` issued for that job (Phase 935), and every run re-mints the scope from it
onto `JobContext.Scope`, which the subscription job hands to the producer on the async chain
(`ReportProducerScope`). So a subscription created by a request resolved to a team produces its
narrative from that team's Facts, publishes it to that team's narrative store, and certifies it there;
a subscription created for another team runs under that team's scope and can read none of the first
team's Facts.

The scope is carried only when it names the shard the subscription is stored in. A subscription
created under the anonymous scope, or with a resolved scope for some other shard, runs **anonymous**,
and the grounded producer refuses it rather than run over the anonymous shard. The one way to build an
API that never carries a scope is to ask for it by name — `ReportSubscriptionApiHandler.create`, the
explicit opt-out, for subscriptions whose producers read nothing scoped. Producers that read no Facts
are unaffected either way.

**Re-saving a subscription re-stamps its job.** A job found again by its idempotency key keeps the
token it was first issued — that is what makes a second submission a no-op — so an UPDATE through
`createUnder` re-issues the job's carried scope explicitly, through the scheduler's re-issue verb
(`JobScopeReissue.reissue`, the `IJobScopeReissue` capability the in-process scheduler and the Quartz
companion implement and the quota decorator forwards). The job keeps its id, its schedule and its run
history; only its token changes. A save that changes the CADENCE is the exception: a scheduler never
changes a job's cron, so the job on the old cadence is cancelled and one on the new cadence scheduled
under the same scope (Phase 1005 — before it, the stored schedule changed and the job kept firing on the
old one). The verb takes a `ResolvedScope` — which only the platform's scope
resolution mints, never a string — and refuses (`ScopeReissueError.ScopeDoesNotOwnJob`) the anonymous
scope or a scope resolved for another shard than the job's, before it reads the job. A scheduler that
cannot re-issue answers `Unsupported`; the save then refuses with
`ReportSubscriptionApiHandler.SubscriptionScopeNotReissued` when the job carries no token at all, so a
re-save never reports success over a job it left anonymous.

**When the scope can no longer be re-minted, the run fails closed and says why.** A token issued over
a key ring the deployment no longer holds, a scheduler restarted with no carrier bound to the
deployment's ring, or a job first scheduled before subscriptions carried their scope (before Phase
990, or through `create`) all run under the anonymous scope, read nothing scoped, and record a
last-run failure carrying `ReportSubscriptionJobHandler.ScopeNotReMinted`. Save the subscription
again from a request resolved to the scope it reports on: the save re-stamps the job in place. The
upgrade is [`docs/migrations/991-scoped-report-subscriptions-by-default.md`](../migrations/991-scoped-report-subscriptions-by-default.md).

### Standing subscriptions — declared, not created

A subscription created on a request needs somebody to sign in and create it, per scope, after every
fresh deployment. A **standing** subscription is declared in the composition instead (Phase 1005):
"run report R on cadence C as principal P, and deliver to D". It names a **principal**, never a scope.
At startup the deployment's own scope resolver — the one every request goes through — resolves that
principal exactly as it would a request signed in as it, and the subscription's job is scheduled under
that resolution through the same typed `Schedule` and carrier as a request-created one. In a team-mode
deployment the principal resolves to its active team, and only while it is a member, so a principal
names no team it does not belong to. Its run is audited as it: the row's `CreatedBy`, the artefact's
author and the run audit's `RunAs` are the principal's user id.

```fsharp skip=fragment
let standing: ReportingCompose.StandingSubscriptions = {
    Principals = [ { Name = "trading"; UserId = "svc-trading"; DisplayName = "Trading reports" } ]
    Subscriptions = [ {
        Key = "daily-trading-summary"
        DisplayName = "Daily trading summary"
        ProducerKey = "daily-trading-summary"
        TemplateId = "trading-summary-template"
        Parameters = Map.empty
        Schedule = "0 6 * * 1,2,3,4,5"
        Principal = "trading"
        RecipientUserIds = [ "alice"; "bob" ]
        Format = Markdown
        Digest = None                                    // or Some { Sections = …; MaxCharacters = …; Further = [] }
    } ]
}

let standingDeps: ReportingCompose.StandingSubscriptionDeps = {
    Api = apiDeps                                        // the deps withReportSubscriptions was given
    Templates = templates
    Ledger = ReportSubscriptionStore.standingLedger blobs
}

services.AddSingleton<IHostedService>(
    Func<IServiceProvider, IHostedService>(ReportingCompose.withStandingSubscriptions standing standingDeps))
```

It sits **alongside** `withReportSubscriptions`, never instead of it: request-created subscriptions are
served and stored exactly as before, and the job handler that runs both is the one
`withReportSubscriptions` returns.

**Refused at startup, never at the first tick.** Before anything is written, every declaration is
checked, and any failure fails the host's start with `StandingSubscriptionsRefused`, naming each
failing subscription and what it lacks (`StandingSubscriptionRefusal`): a principal the deployment
does not declare; a principal its resolver does not resolve, with the grant it lacks (an active team,
membership of a team, an identity the resolver accepts); a principal resolving to a scope whose data
does not persist; a template absent at the principal's scope; or an invalid subscription (unknown
producer, cadence, parameters, format, recipients). A deployment not composed through the platform has
no `DeclaredPrincipalResolver` and refuses any declaration. None of them runs anonymous.

**Seeding the template is the deployment's job.** The declared `TemplateId` must already exist at the
scope the principal resolves to — save it there (an `IReportTemplateStore.Save` in a startup step, or
a template store that serves it at every scope) before the standing subscriptions start. Declare the
template the producer renders: the startup check reads the declaration, and a producer rendering some
other template fails its run terminally if that template is absent.

**Idempotent.** A declaration's row is keyed on its `Key` (`standing.<key>`) at its principal's scope.
Re-deploying the same declaration updates that row and re-issues its job's carried scope, never adds
a second; a changed declaration updates the row (and, for a new cadence, replaces the job); a
declaration removed from the composition — or whose principal now resolves to another scope — has its
old row retired, job cancelled and row deleted. The standing-subscription ledger records where rows
were seeded, so retirement works even when the principal itself is gone. An operator's pause through
the management API survives a re-deploy. Rows a request created never carry the `standing.` prefix and
are never touched. Moving a hand-created subscription to a declared one is
[`docs/migrations/1005-standing-report-subscriptions.md`](../migrations/1005-standing-report-subscriptions.md).

**Data arrival.** Where the fact tier is composed, the reactive data-change hook also enqueues every
registered run whose `DependsOnMetrics` include the metric of a fact the change invalidated. Only a
change made under a resolved scope enqueues a run (the job is scheduled under it); a carried change
— a boot seed, an import job's write — has no resolved scope to give the run, and enqueues nothing.
A metric whose recompute policy is `Eager` recomputes in its own job; the narrative job waits for
it (a transient failure, backed off by its retry policy), and on its last attempt runs regardless.

**Once per delivery.** The data-arrival trigger reads metrics: every change that invalidates a run's
facts enqueues it. A report over a daily table wants something else: once per delivery, over the newest
period, however many tables the delivery carries. `FactsComposeOptions.DeliveryTrigger` decorates the composed
`IFactTableWriter` to do that. It needs a table writer (`FactTableWriter` or `DelegateFacts`), whose registration it
decorates; without one, `withOptions` refuses the record naming the field.

```fsharp skip=fragment
app
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        FactTableWriter = true
        DeliveryTrigger =
            Some(function
                | "trade.site" -> [ "narrative-daily-insights" ]
                | _ -> [])
}
```

A delivery is the runs one unit of work opens naming the same delivery (`FactTableRunOptions.withDelivery`), or,
for runs that name none, the same inputs (`FactTableRunOptions`). A producer that declares one input per period
names its delivery, so the periods it brings in one unit are one delivery rather than one each:

```fsharp skip=fragment
FactTableRunOptions.none
|> FactTableRunOptions.withInputs [ inputHashOf day ]
|> FactTableRunOptions.forSlice day
|> FactTableRunOptions.withDelivery "daily-report"
```

Runs that name a delivery and runs that name none are never one delivery, whatever the name. When the
unit completes, each run named by those tables fires at most once, through `GroundedNarrativeTrigger`, with
the job's idempotency keyed on the delivery and its period. It fires when the delivery's newest period is not
older than one the tables already hold, and a commit of that period brought it or changed it (`New + Changed +
Removed > 0`):

| The delivery | Fires |
|---|---|
| A new period, in one table or several | once |
| A correction of the newest period, one row or many | once, so the report citing it regenerates |
| The same content again | nothing |
| A restatement of an earlier period, alone or beside an unchanged newer one | nothing |
| A run opened as a history load | nothing, and the log says why |

A named delivery is told from the one it corrects by the inputs its newest period's runs declare, and a delivery
that declares no inputs by its content, so a correction never coalesces onto that job. The name enters no fact
and is kept on the run's record (`RunOptions.Delivery`); a record written before it was kept names none. The table's held periods are read from its committed runs' slices, so a period held
only through a whole-table run, whose record names no period, does not count as held. A run opened with no
options keeps a per-commit trigger, on the request path only.

Every refusal on the path is logged at Warning with the run key and the table, and none reaches the commit: no
scheduler composed, a schedule or trigger refused, and a commit with no resolved scope to carry the run.

**Loading history.** Loaded in date order, each past period is the newest the table holds when it arrives, so
every one would fire as a delivery does, and every tolerance trigger on the table would ask again after it. A
deployment that loads past periods opens each run as a history load, and the load then enqueues nothing:

```fsharp skip=fragment
FactTableRunOptions.none
|> FactTableRunOptions.withInputs [ inputHash ]
|> FactTableRunOptions.forSlice day
|> FactTableRunOptions.asHistory
```

The run commits exactly as any other, and its period counts as held. The delivery trigger fires nothing for its
commit. It logs one Warning when a load of a table begins, naming the runs the table names, and one Information line
per commit after that, so a load of years of days warns once; the next commit of the table that is not a history load
ends the load, and a later load warns again. A tolerance trigger does not ask about a table the unit moved only
through history runs, and logs it the same way; in a unit that also
delivered a run unmarked, it asks about that run's table as it always has. The newest period delivered after the
load fires as any new period does, and so does a correction of the last period the load brought, since the
correction is not marked. The writer keeps the mark on the run's record (`RunOptions.History`), which the trigger
already reads, so a history load costs the store what a delivery costs. How the load is written is
[fact-tables.md](fact-tables.md#loading-history).

**A delivery trigger and a completed-delivery hook count different events.** Use each for what it counts:

| | `ServerModule.withDeliveryCompleted` | `FactsComposeOptions.DeliveryTrigger` |
|---|---|---|
| The event | one unit of work's ingestion finished | one delivery's newest period moved in a watched fact table |
| A re-delivery that changed nothing | fires: the ingestion ran | nothing |
| A request that commits a fact table and ingests nothing | nothing: no ingestion run to report | fires |
| One request with two sets of inputs | once | once per set |
| What it hands over | every table's run, committed or failed | a job for each named run |
| Use it for | work owed for the arrival itself: a notification, a reconciliation, a partial-delivery alarm | regenerating a narrative that cites the table |

They share a signal. Where a unit is a platform delivery, the trigger holds its commits on it
(`DeliveryCompleted.tryDeliveryState`) and fires after the hooks have run: every ingestion job attempt, which
fires under the scope the job carried, and a request where a hook mounted the seam. Otherwise it is the request
itself, and fires on the response's completion under the request's resolved scope. A commit off both fires nothing,
and the log says why.

**Beyond a tolerance.** A report that is news only when a figure has moved far enough is a standing question.
`FactsComposeOptions.ToleranceTriggers` takes it as data, decorates the composed `IFactTableWriter`, and asks it when
a unit of work that moved the table completes. It needs a table writer (`FactTableWriter` or `DelegateFacts`).

```fsharp skip=fragment
app
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        FactTableWriter = true
        ToleranceTriggers = [
            {
                RunKey = "reading-change"
                Table = "sensor.reading"
                Metric = "temperature"
                Figure = ToleranceFigure.Cell
                Subjects = None
                Comparison = ToleranceComparison.PreviousDelivery
                Tolerance = Tolerance.Relative 0.10m
            }
        ]
}
```

**The figure a trigger compares.** `Figure` names what moves, and a subject is a path in the table's hierarchy:

| `Figure` | The figure at a period | Its subjects |
|---|---|---|
| `Cell` | the metric's fact, as the table states it | the table's own |
| `RollUp level` | the metric summed over the table's subjects under each subject at `level` | the subjects at `level` |
| `Ratio (denominator, None)` | the metric over the `denominator` metric, subject by subject | the table's own |
| `Ratio (denominator, Some level)` | each summed to `level`, then divided | the subjects at `level` |

The level is one of the table's hierarchy's declared levels, above the table's own, and a summed metric is one the
metric registry declares `RollUp.Additive`; a denominator is a scalar metric of the same table, never the metric
itself. A recorded gap among the facts a figure sums leaves no figure, exactly as a gap does for a cell. **A
denominator of zero, or one no fact states, leaves the ratio undefined, never a zero:** that subject did not move, and
an Info line names it with the reason. A derived figure is stated by no one fact, so the move names it by the period
it was observed at and the run reads it through the facts it is derived from.

The newest period is the newest the table holds a fact of the metric for, over any subject. It is compared with:

| `Comparison` | The period compared against |
|---|---|
| `PreviousDelivery` | the latest earlier period the table holds any fact of the metric for |
| `DaysBefore n` | exactly `n` days before the newest, from 1 to 3660 |

These are the cases and the bound of a presented comparison's `PresentationCompareTo`. The fact tier sits below the
presentation tier and cannot name its type, so a test holds the two together.

A figure moves beyond a tolerance only when strictly greater, so zero admits any move:

| `Tolerance` | The move's size |
|---|---|
| `Absolute limit` | the difference, in the metric's own unit |
| `Relative limit` | the difference over the compared figure's magnitude; `0.10m` is ten per cent |

**Under a relative tolerance a compared figure of zero is defined, not a division.** Any move from zero is beyond the
tolerance, whatever its limit, and zero to zero is no move.

| The unit of work | What happens |
|---|---|
| A selected subject moved beyond the tolerance | the run is enqueued once, naming every subject that moved |
| Every move is within the tolerance | nothing, and nothing is logged: it is not a refusal |
| A first delivery, or no period `n` days back | nothing, and an Info line says there was nothing to compare |
| A subject with no fact at either period | that subject did not move |
| A recorded gap (`Absent`) at either period | that subject did not move: a gap is never a zero |
| The same figures again, whichever facts state them | nothing, because the run's newest job already says so |
| A correction of the newest figure | enqueued again, even back to a figure an earlier job named |
| A commit that changed nothing | not asked |

Several triggers may name one run. It is enqueued at most once per unit of work, however many tables they watch.

**What a trigger reads.** A trigger asks the fact store for its metric from where the slices of the unit's delivered
commits begin, read off the runs' records (`FactTableRunOptions.forSlice`); the newest period is the newest from
there on. The period it compares against is read on its own: `n` days back as that day, the previous delivery by
windows below the slice that double from the newest period's length, a dozen at most before every earlier period is
read. A ratio's denominator is read at the two compared periods only. So the facts a delivery of the newest period
reads are those of the two periods compared, however many periods the table holds, and a restatement of an earlier
period reads from that period on. A run with no slice states every period, and its commit reads every period, as does
one whose slice holds no fact of the metric. The reading is the one the whole history would give. Whether the run
already says the change reads the run's own jobs, the narrative handler's under the run's shard key
(`IJobScheduler.ListJobsUnderKey`), never the scope's job list: ten thousand other jobs in the scope cost what ten do.

The job's change set names each move as `move:<table>:<metric>:<subject>:<from fact>-><to fact>`, with the period it
was observed at and a digest of the figures. A derived figure's entry names the figure in place of the metric
(`revenue summed to region`) and each side as `@` and the start of its period, since no one fact states it. It carries no figure itself, because a job's payload is not a disclosure
surface. The run reads its figures through the fact tools, under each fact's disclosure stance, as every run does.

**What the run is told moved.** The job hands the run its moves on `GroundedNarrativeRequest.Moves`, one
`GroundedNarrativeMove` per subject: its table, metric and subject, and the two facts, each read as it stands when the
job runs. The run names them after its instruction, as a block of their own in the model input, by fact id and never by
figure: the model reads each figure through its tools and cites it, so a claim about a move passes the gate like any
other claim.

| A fact the move named, when the run starts | `GroundedNarrativeMoveFact` | What the model is told |
|---|---|---|
| Still the head of its lineage | `Current` | the fact, by id |
| Superseded since the trigger named it | `Restated (fact, head)` | the head, by id, and that it supersedes the named fact |
| No longer readable in the run's scope | `Withdrawn` | that no fact states the figure |
| A derived figure, named by its period | `Derived period` | the period, and that it reads the facts the figure is derived from |

A superseded or unreadable fact is never handed to the model as the figure. The run's audit row names each one in
`Overtaken`, beside its outcome. A run given no moves (a data arrival, a cadence, a regeneration, a report schedule)
builds its instruction byte for byte as before.

A trigger written wrongly is refused at the call: a roll-up naming no level, a ratio naming no denominator, or a
metric divided by itself. A table no module declares, a metric or denominator the table does not carry, a column that
is not `Scalar`, a level the table's hierarchy does not declare or that is not above the table's own, and a sum of a
metric not declared additive are refused by the `fact-tolerance-triggers` preflight at startup. Every other refusal on
the path is logged at Warning with the run key and the table, and none reaches the commit: no scheduler composed, a
schedule or trigger refused, a fault reading the facts, and a commit with no resolved scope to carry the run. A fault
is never read as nothing having moved.

It is not raised through `IFactTableChangeSignal`. A listener on that signal hears table ids in a scope it already
named, on every replica the channel reaches, and a run needs the resolved scope of the one write. The composed member
is `groundedNarrative.triggers` in the [composition profile](composition-profile.md).

**The publication's reading principal.** A publication read re-checks disclosure in the publishing scope, so it
needs a principal to resolve that scope. A read a deployment writes itself binds one per publishing scope, naming
the setting that holds the user id, and asks for it by scope:

```fsharp skip=fragment
app |> FactPublication.withPublicationPrincipals [ "team-publishing", "PUBLICATION_PRINCIPAL_BOARD" ]

// in the read:
let! publishing = FactPublication.declaredPrincipal audience.PublishingScope services
```

`None` is a refusal, logged at Warning with its reason, and the read then serves the narrative as
[the one withholding rule](#one-withholding-rule-at-every-door) says of a publishing scope that does not resolve. The
reasons are no binding, a setting with no value, no `DeclaredPrincipalResolver`, a principal lacking a grant, or one
resolving to another scope. A declared page names its principal on the page instead
(`ServedNarrative.PublishingPrincipal`).

Binding a principal composes the narrative publication read, so the disclosure reach finding
(`FACTS-DISCLOSURE-CANNOT-TAINT`) counts it. A deployment serving declared pages binds no principal here and
`ToolUp.PublicRendering` takes no dependency on the fact tier, so its composition root says so itself:

```fsharp skip=fragment
app
|> FactsCompose.addWithholdingSurface FactPublication.NarrativePublicationRead FactNarrativePublication
```

## The learning loop: refusals that recur, and a wording an admin approves

The repair loop makes a refused claim cost a round instead of a report, but a model that makes the
same mistake every morning pays that round every morning. The fix for a recurring mistake is the
wording. `NarrativeOffenceLearning.compose` (in `ToolUp.AI.Server`, module
`NarrativeOffenceHistory`) gives a narrative the evidence that a class of refusal recurs, and a
proposed sentence an Owner or Admin can approve.

**The history.** After every run that reaches the gate, each claim the gate refused, in the first
draft or in any repair round, is kept with:

- its class (below);
- its section and element kind (`prose`, `list`, `table`, `entry` or `element`), read from the gate's
  location;
- the claim text;
- whether a repair round fixed it, or it was withheld or refused the run;
- the run's date and the wording version in force.

A run whose first draft passed is kept too, with no claims: it counts toward the window. The source
is the run's audit trail, read after the run. The outcome row names the wording version, and the
repair-round rows name every claim refused along the way. A run that failed before the gate (no
provider, unreadable output) is not counted. The history is one blob per narrative in the scope's own
container, `narrative-learning/<run key>`, beside the wording history. It keeps the newest
`MaxRunsKept` runs.

**The classes.** Each `GroundingOffenceReason` maps to one class:

| Gate reason | Class |
|---|---|
| a number in prose, written in digits (or a metric with no reference) | unreferenced number |
| a number in prose, written in words | number word |
| a number in prose that is part of a name ("Q3", "B2B") | name read as a figure |
| an unresolved reference, or an unregistered reference kind | misattributed reference |
| a stated value that is not the fact's | misstated value |
| a superseded reference | superseded |
| a reference the surface may not disclose | withheld |

**Recurrence.** A class recurs when it was refused on `Threshold` of the last `Window` runs of the
narrative under ONE wording version: 3 of 5 by default. A new wording version starts the count
afresh, because the evidence was gathered under the old one.

**Proposal.** When a class recurs, the run's own provider is asked for one sentence to add to the
instruction, aimed at that class. The provider is resolved exactly as the run resolves it, under the
team's funding. The model is given the class, up to `MaxEvidence` of the refused claims, the wording
in force, and any sentence approved before for the same class that did not stop it, so it does not
repeat one. The grounding gate then checks the sentence as prose. A sentence the gate would refuse,
one that states a figure, is discarded and not saved. A kept sentence is saved as an OPEN proposal
with its evidence. At most one proposal per class is open per narrative.

**A proposal is never in force.** Proposals live in the learning blob, never in the wording history
the run reads (`narrative-prompts/<run key>`), so no run can use one. Only an approval puts a sentence
in force:

- **Approve** (`NarrativePromptApi.ApproveProposal`) appends the sentence to the instruction in force,
  keeping its section guidance, and saves the result as a new wording version. The next run uses that
  version. The approval is refused when the wording in force has changed since the proposal was
  drafted, or when the result would exceed `MaxPromptLength`.
- **Dismiss** (`DismissProposal`) records the decision and who made it. The same class is not proposed
  again until it recurs under a later wording version.
- An open proposal whose wording changed before it was decided **lapses**. Once a proposal is
  approved or dismissed, its class is not proposed again under that version.

Each approval and dismissal is audited under the team (`Custom:NarrativeProposalApproved`,
`Custom:NarrativeProposalDismissed`).

**Follow-through.** `ListProposals` returns, for each approved proposal, how its class has fared
under the version it made, and so whether the sentence stopped the class recurring. If the class
recurs under the new version, it is proposed again, with the earlier sentence named. The page also
lists each class refused under the wording in force, with its count over the window.

**The report admin.** The narrative's page in the report admin (`NarrativePromptAdminUI`) shows a
"Proposed wording" panel when the server composes the loop: each proposal's sentence, its evidence,
the wording it would produce, its state, and Approve and Dismiss for an Owner or Admin. A deployment
that does not compose the loop shows no panel.

**The knobs** are `NarrativeLearningPolicy`, passed to `compose`:

| Field | Default |
|---|---|
| `Window` | 5 |
| `Threshold` | 3 |
| `MaxEvidence` | 5 |
| `MaxRunsKept` | 50 |
| `MaxSentenceLength` | 400 |

```fsharp skip=fragment
app
|> GroundedNarratives.compose options definitions
|> NarrativePromptHandler.withPromptAdmin
|> NarrativeOffenceLearning.compose NarrativeLearningPolicy.defaults
```

`compose` wraps the run that `GroundedNarratives.compose` registered, so it must come after that
call; composed before it, the start fails naming the order. The loop needs the audit trail (an
`IEventStore`) and blob storage. Without either, a run records nothing and proposes nothing.
Recording or drafting never changes a run's outcome: a failure to learn is logged. Runs of one
narrative are read off the trail between one outcome row and the previous one for the same trigger,
so two runs of the same narrative overlapping under the same trigger could share their repair-round
rows.

Recipe: [`docs/migrations/1177-narrative-offence-learning.md`](../migrations/1177-narrative-offence-learning.md).

## In conversation

The same fact tools answer the assistant in a chat turn, under the scope the platform resolved for
the chat request. The turn's agent loop runs on a background context built from the request, which
carries the request's `ResolvedScope` (`ScopeResolution.carry`); a request the platform resolved no
scope for reads the anonymous shard, exactly as the request itself would.

## Tests

[`GroundedNarrativeTests.fs`](../../src/ToolUp.Platform.Tests/InProcess/GroundedNarrativeTests.fs)
tries to defeat the gate claim by claim, runs the fact-tier gate and certificate over a real store,
drives the run end to end on a RAG app composed with `RagOptions.withFacts` over `FactsComposeOptions.EnableStore` and `FactTableWriter`
(a scripted model that reads a fact, then writes each defeat case — every one refused, unpublished
and logged), and exercises both triggers.
[`ReportSubscriptionScopeTests.fs`](../../src/ToolUp.Platform.Tests/InProcess/ReportSubscriptionScopeTests.fs)
runs subscriptions on the shipped in-process scheduler: each runs under the scope that created it,
an anonymous or foreign scope is never carried, a token that no longer redeems fails closed with
its reason, and the scheduled grounded report runs end to end under its team's scope and reads none
of another team's Facts. Its Phase 991 cases compose through `withReportSubscriptions` alone: the
subscription runs under its creator's scope, a pre-990 (anonymous-token) job is re-stamped in place by
a save and then reads its team's Fact, and the re-issue verb — on the in-process scheduler and the
Quartz companion — refuses a cross-shard or anonymous scope and leaves the job as it was. Its Phase
1005 cases seed standing subscriptions over the shipped team resolver: a declared subscription fires on
its cadence (the scheduler's tick) under its principal's team and is audited as the principal; the
grounded producer reads that team's Fact and no other; seeding is idempotent across a re-deploy, a
change, a removal and a principal that moved team, with request-created rows untouched; each refusal
fails the start naming the subscription and what it lacks; and neither the principal resolver nor the
reporting tier can build a resolved scope from a string.
[`AssistantFactScopeTests.fs`](../../src/ToolUp.Platform.Tests/InProcess/AssistantFactScopeTests.fs)
drives a chat turn whose `query_facts` call reads the requesting team's Fact and no other.
[`NarrativeDoorConsistencyTests.fs`](../../src/ToolUp.Platform.Tests/InProcess/NarrativeDoorConsistencyTests.fs)
holds every narrative door to [the one withholding rule](#one-withholding-rule-at-every-door).
[`NarrativeCalculationTests.fs`](../../src/ToolUp.Platform.Tests/InProcess/NarrativeCalculationTests.fs)
covers authorised calculations: the declaration refusals, the two evaluations held equal over a
generated corpus, the tool and the gate over a real store with each refusal, the run's instruction,
and the sealed calculation admission and its tamper check.
[`KnowledgeCitationTests.fs`](../../src/ToolUp.Platform.Tests/InProcess/KnowledgeCitationTests.fs)
covers knowledge cited for context: the current, superseded, withheld and unresolved resolutions and
the kind `withCollections` registers, a figure citing only knowledge refused with its own reason, the
sealed knowledge admission, the tool and its rule given only to a narrative that reads knowledge, and
each refusal of the start.
[`NarrativeOffenceHistoryTests.fs`](../../src/ToolUp.Platform.Tests/InProcess/NarrativeOffenceHistoryTests.fs)
covers the learning loop. It table-tests the classifier against every gate reason and its audit-trail
line, and the recurrence rule. It also runs the composed loop: a proposal appears on the third
refused run, and a run made after a proposal is saved sends the wording in force until an Owner
approves it.
