# Reporting

*`ToolUp.Reporting.Core` / `ToolUp.Reporting.Server`.* Typed-template
document generation: a `ReportTemplate` (body bytes + a declared
placeholder schema) is rendered against a `Map<string, PlaceholderValue>`
by an `IReportRenderer` resolved from the template's `TemplateFormat`.

> Companion package — a deployment that composes no reporting surface
> pays nothing (GP 13).

## The render path

```fsharp skip=fragment
let registry =
    ReportingCompose.buildDefaultRegistry ()          // Markdown + Html, zero-dep
    |> ReportingCompose.withRenderer myPdfRenderer    // sub-companion renderers

let api =
    ReportApiHandler.createWithDisclosureGate wording gate principal templateStore registry storeBlob audit config scopeId
```

`wording` is what the notes the door writes into a narrative it serves are worded in
(`NarrativeNoteWording.forReader services access (NarrativeNoteWording.acceptLanguageOf ctx.Request)`: the reader's
locale, the deployment's translations). A scheduled report
reads for no reader and words them in the deployment's default locale (`ReportSubscriptionJobDeps.NoteWording`,
`NarrativeNoteWording.forDeployment services`); see
[grounded-narratives.md](grounded-narratives.md#the-notes-are-worded-in-the-readers-locale).

`IReportApi.Render` resolves the template, **routes** its format (below),
resolves any `NarrativeValue` placeholders through the `FactExport`
disclosure door ([facts.md](facts.md)), runs the renderer, and returns the
bytes inline or as a stored blob by byte budget.

**The door judges every citation kind.** The gate is an `ICitationDisclosureGate`: each citation a narrative carries
is judged by the authority that owns its kind (a Fact, a calculation, a forecast, a modelled fact, a view point, a
knowledge passage or a session commitment). Only a verdict that clears a citation serves it; a refused citation, a
kind with no resolver composed and a citation the gate gives no verdict for are each withheld, under the marker
`ReportApiHandler.markerRef` names. `CitationDisclosure.composedIn services` reads a deployment's gate, falling back to
a composed `IFactDisclosureGate` (Facts judged, every other kind withheld); every report door, the publication page
and the assistant's narrative tools share one judgement, `CitationDisclosure.withheldIn`
([the migration page](../migrations/1643-report-doors-judge-every-citation-kind.md)).

**With no disclosure gate, cited figures are withheld.** The handler built without a gate
(`ReportApiHandler.create`, or `resolveValuesFor` with no disclosure) has nothing that can clear a citation for
`FactExport`, so every figure a narrative cites is replaced by the marker naming
`FactDisclosureVerdict.NoDisclosureGateRef` and listed in the report's withheld-values section, never served. This
holds for the report API, the reporting AI tool , a scheduled report's file and the export bundle alike; a narrative citing
nothing renders as before. Compose a disclosure gate for figures to leave
([the migration page](../migrations/1642-report-rendering-withholds-with-no-disclosure-gate.md)).

| Format | Rendered by |
|---|---|
| `Markdown` / `Html` | in-process, zero-dependency renderers in `ToolUp.Reporting.Core` |
| `Pdf` | `ToolUp.Reporting.HtmlPdf` (HTML template → paginated PDF via headless Chromium) |
| `Docx` | `ToolUp.Reporting.Docx` (structural-model template fill; styles/numbering/tables preserved) |
| `Xlsx` | `ToolUp.Reporting.Xlsx` (token templates + cell-address-map writes into visually-authored workbooks) |
| `Pptx` | **nothing here — served by the deck export tier.** See below. |

## Deck export

**This SDK does not render decks, and that is a decision rather than a
gap.** `TemplateFormat` enumerates `Pptx`, and a render request for it
refuses with the typed `RenderError.FormatServedByDeckTier` — distinct
from `NoRendererForFormat`, which would send a reader looking for a
package that deliberately does not exist. Deck output for an application
built on this SDK is produced by a **downstream document-emission tier**:
a separate consumer that reads the deployment's exported result set and
emits typed deck parts.

The reason is that a useful deck is not a rendered template but a
*regenerable projection of governed results* — rebuild it after a number
is superseded and the slides move with it, because the slides reference
the results rather than containing a picture of them. A token-fill
renderer here (text into shapes, an image per chart) would close the gap
today and obsolete itself the day that tier ships, having in the meantime
become the thing consumers built against. So the format is routed, not
filled.

The routing is one decision function, `DeckExport.route`, called by
`RendererRegistry.Route`; it checks the deck-tier set *before* the
registry, so a deck renderer somebody registered anyway cannot silently
become the answer. The refusal is a value, not an exception — nothing
throws at composition, and a deployment that brings its own renderer is
told per render that this path does not route there.

### What the deck tier consumes

Everything an export tier binds against is already a wire surface; it
takes no dependency on the renderer stack:

| Input | Type / seam | Carries |
|---|---|---|
| Narrative | `NarrativeDocument` (`ToolUp.Platform.Core`) | the prose, sections, tables and `Metric` spans; crosses the client/server boundary already |
| Fact refs | `InlineSpan.Metric(label, value, factRef)` | an opaque fact id per quoted number — see [facts.md](facts.md) |
| Provenance (in-process) | `IProvenanceGraph` | the walkable `narrative -> fact -> result -> data object` chain, with each fact node's disclosure class — see [provenance-chain.md](provenance-chain.md) |
| Provenance (out-of-process) | `IProvenanceQueryApi` | the same chain as a typed read-only remoting contract, disclosure-filtered and cap-bounded, for a tier that does not compile the server assembly — see [provenance-chain.md](provenance-chain.md#out-of-process-consumers--the-read-only-wire-contract) |
| Egress policy | `ICitationDisclosureGate` at `FactExport` | the one gate deciding which cited values may leave as a document, each kind by its own authority |
| Charts | `ChartArtifact` (below) | deterministic, provenance-stamped rendered bytes |
| All of the above, paired | `ChartExportBundle` ([below](#the-export-bundle)) | one call: the disclosed document plus a block-keyed artifact per chart block, and a typed refusal for each block that produced none |

A consumer reads the narrative, resolves the fact refs it cites, checks
them at the export door, and asks for a chart artifact per chart it wants
to embed. The **export bundle** is that sequence as a single call, and is
the surface to reach for first — the rows above it are what to bind
against when a tier needs one piece rather than the set.

## The chart-artifact handoff

The one thing an export tier cannot reasonably re-derive is the
deployment's own **chart grammar** — the declared deterministic
server-side renderer that published pages and bounded server-rendered
views already draw through. A second renderer over there would be a second
grammar, and two grammars disagree slowly: the deck's chart and the page's
chart of the same series drift a scale, then a number. So the grammar
stays here and the **artifact** crosses.

```fsharp
// Composition wires the deployment's own renderer in as data — the
// grammar lives in another companion, and a companion never reaches
// into another (GP 1).
let renderer: ChartArtifactRenderer = {
    MediaType = "image/svg+xml"
    Render = NarrativeCharts.renderSvgDocument >> Encoding.UTF8.GetBytes
}

let artifact =
    ChartArtifact.render renderer {
        Kind = "bar"
        Title = Some "Revenue"
        Points = [ { Label = "Jan"; Value = 10.0 }; { Label = "Feb"; Value = 20.0 } ]
        Binding = {
            ArtifactKey = Some resultId          // which stored result the series came from
            DatasetVintage = Some datasetVersion // would it redraw the same today?
        }
    }
```

The artifact is a file, not a piece of a page. An export tier embeds the
bytes as they stand, so they must be what the media type says with nothing
around them: `svg` as the root element, in the SVG namespace, with its size,
its title and its colour stated inside it. That is
`NarrativeCharts.renderSvgDocument`. The grammar's page form,
`NarrativeCharts.renderChart`, is an HTML `figure` that takes its namespace
and its colour from the page, so it does not belong under `image/svg+xml`.
Both draw the same marks.

- **Colour.** The marks are drawn in `currentColor`. In the file that is
  black, whatever the page's text colour is.
- **Title.** It is the document's `title` element, which names the chart and
  is not drawn. A tier that wants a visible caption sets it from
  `Metadata.Title`.
- **No data.** An empty or malformed series, or one with no finite value,
  gives an SVG document that says "No chart data.", so the bytes always match
  the media type. One whose series was withheld names the policy instead.

A composition that wires `renderChart` keeps its bytes and its hashes until
it changes its own wiring. Changing it changes the hash of every chart
artifact once.

`ChartArtifact.render` draws nothing itself: it builds the prop bag the
grammar already reads and hands it to the supplied function. What keeps
that from drifting into a parallel grammar is `ChartArtifact.props`, which
emits the same prop keys and the same point encoding the grammar's own
projector emits — pinned by a conformance test rather than by this
paragraph.

The result carries:

- `Content` + `MediaType` — the embeddable bytes under the renderer's
  declared type;
- `ContentHash` — `sha256:` over those bytes, so a consumer regenerating a
  deck can tell "unchanged" from "unchanged so far as I can see";
- `Metadata` — the grammar identity and prop-format version, the kind,
  title and point count, and the two provenance fields. Both provenance
  fields are optional and neither is invented: a chart over an ad-hoc
  series honestly has no binding, and a metadata field filled with a
  plausible-looking value is worse than an absent one.
  `ChartArtifact.isBound` is the predicate to gate on when a deployment's
  policy requires a full binding — it demands *both* fields, because a key
  without a vintage says which computation drew the chart but not whether
  it would draw the same today, and a vintage without a key says the
  opposite.

Determinism is a property of the grammar, not a promise added here: the
same spec through the same renderer produces byte-identical content and an
identical hash.

### The binding rides the chart block

A chart in a narrative document declares its own binding, so an export
tier reading that document recovers the same two identifiers without a
side channel — and a chart says what it is a claim about exactly once,
whether it reaches a reader as a document block or as a rendered artifact.
`NarrativeFromData.chartWith` takes the binding and emits it as declared
props alongside the grammar's existing ones; `NarrativeFromData.chartBinding`
(narrative side) and `ChartArtifact.bindingOf` (artifact side) read it back
from any prop bag, and `ChartArtifact.props` emits the identical pair from a
spec's `Binding` — the conformance test pins the two halves against each
other across bound, half-bound and unbound cases.

| Prop | Carries |
|---|---|
| `chart.kind` | the grammar's kind token (`line` / `bar` / `area`) |
| `chart.title` | optional visible caption |
| `chart.points` | the series, `label=value;…`, invariant culture |
| `chart.artifactKey` | optional — which stored result the series came from |
| `chart.datasetVintage` | optional — the vintage of the dataset underneath it |

An absent member emits **no prop at all** rather than an empty one, so an
unbound chart's prop bag is byte-identical to the pre-binding form (GP 11)
and an absent prop reads as "declares no binding" rather than "bound to
nothing". A declared binding also changes no drawn byte: the chart renderer
reads the three grammar props and draws from those, because a binding is a
claim a reader resolves rather than a mark on the canvas. Half a binding is
a legitimate thing to declare — whether it is *sufficient* is the consuming
tier's policy, and `ChartArtifact.isBound` is the predicate that demands
both.

## The export bundle

A chart block in a narrative document gives a reader the chart *props*.
The grammar that turns props into pixels is server-side, so a tier holding
the document can read every chart in it and render none — and nothing
paired a block with its artifact even where it could. The bundle is that
pairing, in one call:

```fsharp skip=fragment
// With no gate composed: every cited figure is withheld, as at every door.
let! bundle = NarrativeExportBundle.create wording renderer document

// With a citation gate composed: the document goes through the SAME
// `FactExport` door a rendered report goes through, and the artifacts are
// paired with the disclosed document.
let! bundle =
    NarrativeExportBundle.createWithDisclosureGate wording gate principal renderer scopeId document

bundle.Document        // the (disclosed) document
bundle.Charts          // Map<"chart:N", ChartArtifact>
bundle.Gaps            // the blocks that produced no artifact, and why
```

`bundle.Charts` and `bundle.Gaps` partition the document's chart blocks
exactly: every block is in one or the other.

### Keys are positional, and the walk is public

A key is `"chart:N"` for the zero-based index of the block in document
order — sections in declared order, elements within a section in declared
order, and a container's nested body (`Card` / `Accordion` / `Tabs`)
walked depth-first *at the point the container appears*. Positional rather
than declared, because the chart grammar has no chart id and inventing one
here would be the second grammar the handoff exists not to be; and because
a document may legitimately draw the same chart twice, which a
content-derived key would collapse into one entry.

What makes that usable rather than merely deterministic is that the walk
is public: `ChartExportBundle.blocks document` yields the same keys in the
same order, so a consumer never reimplements the traversal. The failure
mode of positional keying is two walks that disagree, and there is only
one walk.

The caveat, stated once: **a key identifies a position in this document,
not a chart across revisions.** Insert a chart into an earlier section and
every later key shifts. A tier that needs identity across revisions keys
on the block's declared binding (`ChartArtifact.bindingOf`) — which is
what a binding is for. Keys index the bundle's own `Document` field, which
is the disclosed one wherever a gate ran, so the pairing holds after the
door rather than before it.

### A bundle is an export surface, not a side door

`createWithDisclosureGate` calls the report handler's own export door
rather than reproducing it, and the pin for that is the surface the gate
records: `FactExport`, the same one the render path checks at. A value
this principal may not egress is redacted in the bundle's document exactly
as it would be in a rendered report, and the withheld-values note travels
with it. A chart citing a withheld value keeps no series, so it is in
neither the document nor a picture: its block is a `ChartBlockHasNoSeries`
gap, and the block's `withheld` prop says why
([the rule](grounded-narratives.md#one-withholding-rule-at-every-door)).
`NarrativeExportBundle.create`, the entry with no gate, runs the same door
and withholds every citation under
`FactDisclosureVerdict.NoDisclosureGateRef`: with nothing to clear a
citation, none leaves. A document citing nothing bundles exactly as
`ChartExportBundle.ofDocument` bundles it, which stays the pure pairing for
a document that never leaves the deployment.

### Partial rather than failed

One unrenderable block does not fail the bundle. A tier that asked for
eleven charts is better served by ten plus a typed statement about the
eleventh than by an exception carrying none, so refusals are collected per
block:

| Refusal | Means |
|---|---|
| `ChartBlockHasNoSeries` | the block declares no usable series (`chart.points` absent, empty, or decoding to nothing), or its series was withheld. Deliberately stricter than the page grammar, which draws a "no data" placeholder — an export tier embedding a placeholder it did not ask for is worse off than one told the block is empty |
| `ChartRendererFailed reason` | the composition-supplied renderer raised. The renderer belongs to the deployment, so its own message is carried rather than an invented one |

Each gap carries the block's key, ordinal and section id, so it is
actionable without re-walking the document. `ChartExportBundle.isComplete`
is the predicate for a tier whose own policy is all-or-nothing.

Determinism runs end to end: the walk, the keys and every artifact's bytes
are functions of the document alone — nothing here reads a store or a
clock — so the same document through the same renderer yields a
byte-identical bundle.

## Capturing a chart from the browser

Everything above is the **server-side** path: a chart spec drawn through the
deployment's own grammar, content-addressed, regenerable. Two kinds of chart
are not on it. Some the deterministic projector does not draw — scatter,
sankey, a custom AG series. And some exports do not want it at all, because
what the user asked for was *this screen*, with its zoom, its filter and its
legend toggles.

`AgChartExport` (client tier) is the pragmatic leg for both: it captures a
mounted AG chart as image bytes and packages them as the `ImageValue`
placeholder a render call takes. The trade is explicit and worth stating
once — **a capture is not evidence the way a `ChartArtifact` is.** Its bytes
depend on the viewport, the theme and the fonts the machine had, so it
cannot answer "would this redraw the same today?". Reach for it where that
question is not being asked.

An Export button is then four calls, and no data-URL string-handling
anywhere in the module:

```fsharp
let onExport () = async {
    let charts = [
        "revenue_chart", AgChartExport.ChartElementId "revenue-chart"
        "spend_chart", AgChartExport.ChartElementId "spend-chart"
    ]

    match! AgChartExport.captureAll ImageValue AgChartExport.CaptureOptions.defaults charts with
    | Error reason -> return toast reason
    | Ok values ->
        let withNarrative = values |> Map.add "commentary" (NarrativeValue pageNarrative)

        match! reportApi.Render(templateId, withNarrative) with
        | Ok(RenderedInline(bytes, mimeType)) -> return saveToDisk "quarter-review.docx" bytes mimeType
        | Ok(RenderedToBlob(key, version, _)) -> return openStoredReport key version
        | Error _ -> return toast "The report could not be rendered."
}
```

`captureAll` fails on the first chart it cannot capture and names that
chart's key, because a report silently missing one of its figures is worse
for its reader than an export that did not happen and said which chart
stopped it. `AgChartExport.captureEach` is the partial view for a page whose
report is still worth rendering without one of them.

### What the options are for

`CaptureOptions.defaults` is print-quality PNG on white, which is what an
Export button wants. Both halves of that default are deliberate:

- **`ResolutionScale = 2.0`.** The chart is *re-rendered* at the scaled
  pixel size rather than its raster being stretched, so the scale buys real
  detail. Values above 8 are refused at the boundary rather than failing
  inside a canvas the browser will not allocate.
- **`BackgroundFill = Some "#ffffff"`.** A dark-theme chart captured as-is
  is light-on-dark, and light-on-dark on a white page is unreadable.
  `CaptureOptions.transparent` opts out where the destination is itself
  dark.

```fsharp
let deckCapture =
    AgChartExport.CaptureOptions.defaults
    |> AgChartExport.CaptureOptions.withScale 3.0
    |> AgChartExport.CaptureOptions.withBackground "#101317"
    |> AgChartExport.CaptureOptions.withBaseSize 1280 720
```

A chart handle is an element id (the shape a page already has), the element
itself, or the instance an `ag-charts-react` ref yields; the first two
resolve through `AgCharts.getInstance`, so a wrapper element works as well
as the chart's own container. A chart that is not mounted — not yet
rendered, already unmounted, or an id that matches nothing — comes back as
`Error` carrying a sentence fit to show a user. Nothing on this path throws.

## Scheduled reports

A report subscription renders a registered **report producer** on a cron schedule and emails its
recipients a pointer to the stored run (`ReportingCompose.withReportSubscriptions`). The email carries no
attachment: the artefact is a versioned object behind the scope's own read path. Without a digest, the pointer
is all the email carries.

**A schedule's time zone.** A subscription may name the IANA time zone its schedule is read in
(`TimeZone = Some "Europe/London"` on `NewReportSubscription`, `ReportSubscription` and
`StandingReportSubscription`), so `0 7 * * 1` stays 07:00 on that wall clock across a daylight-saving change.
With no zone the schedule is read in UTC, as it always was, and the job is the one it always was. A local time a
clock change skips fires once, when the change ends; a local time it repeats fires once, at its first occurrence.
A zone the host does not know as an IANA zone is refused when the subscription is created or updated
(`UnknownTimeZone`), and a standing subscription naming one refuses the host's start. A blank zone is no zone.
Changing the zone moves the subscription's job exactly as changing its cadence does: the old job is cancelled and
one on the new schedule takes its place.

**An audience instead of a list.** A subscription names its recipients (`RecipientUserIds`) or an **audience**
(`Audience = Some { Role = "board"; OperationalRecipientUserIds = [ "u-ops" ] }`). It never names both, and never
neither. The audience is the readers holding a role, read again at every send: the members of the directory groups
mapped to the role, through the composed `IAudienceDirectory`, together with the role's reader grants in the
subscription's scope. A reader removed from the group stops receiving the report on the next tick, and one added starts
receiving it, with no edit to the subscription. `SubscriptionAudiences.ofGroupAliases` builds the reader from the
sign-in's own `ClaimMapping.GroupAliases`, so the role a page admits and the groups a report goes to come from one map.
The same value goes on `ReportSubscriptionJobDeps.Audiences` and `ReportSubscriptionApiDeps.Audiences`, and composition
refuses two different ones.

The send fails closed:

- **A directory that cannot be read** sends nothing, and the run is retried. A list read earlier is never used in its
  place.
- **A role with no member with an address** sends nothing, and the run is skipped with a warning naming the audience.
- **A role nothing can read** is refused at create, at update and at a standing subscription's start, as
  `UnknownAudience`. This covers a blank role, no directory composed, and a role mapped to no group.

The addresses the directory returns are lent to the address book for that send only and stored nowhere. The run row
and its audit record carry the audience and the number reached. A failure notice goes to the operational recipients,
never to the audience; with none, the failure is on the job and the audit trail only.

**Operational recipients from a setting.** A composition may name the setting a deployment lists its operational
recipients in, rather than list them (`operationalRecipientsSetting`, server-app-host 8.10). The host reading the
composition resolves it when it starts, splitting the value at commas and dropping blanks, and stores the result in
`OperationalRecipientUserIds` exactly as a literal list is stored, so nothing in the reporting packages reads the
setting or changes for it. An absent setting, or one naming nobody, is a start-up finding naming the subscription and
the setting, not a refused start: the list is then empty, and a failure is on the job and the audit trail only, as
above. A change to the setting takes effect at the next start.

**Nothing new, nothing sent.** A producer may report the **edition** of what it resolved
(`ReportProducerRun.edition`): a value that is the same whenever the content is the same. The job records
each delivered run's edition in the artefact's metadata, and a run whose edition is the one the
subscription last delivered is **skipped**: nothing is rendered, persisted or sent, the subscription's last
run reads `RunSkipped` with the reason and the edition it last delivered, and the job row reads
`Succeeded` with `skipped: <reason>` beside it. A producer with nothing to deliver at all says so with
`ReportProducerRun.skip`, to the same effect. A skip is never retried and announces nothing. A failed run
records no edition, so the run after a failure delivers whatever the producer resolves. A producer that
reports no edition is delivered on every run.

**Where to read it.** A producer may name the page its report is read at, as a path
(`ReportProducer.withReadAt "/insights/latest"`, or `ReportProducerRun.readAt` inside its resolve). The
email then carries `ReportSubscriptionJobDeps.PublicBaseUrl` (the deployment's `ServerConfig.PublicBaseUrl`)
followed by that path. With no path the email is unchanged. A path with no base URL is not linked, since a host name is
never invented, and the run row's warning names the setting (`TOOLUP_PUBLIC_BASE_URL`); a whole URL named as the path
is not linked either, and the warning says why.

**A permalink to what was delivered.** `ReportProducer.withPermalink "insights/by-id/{id}" "id"` names a page whose
`{id}` segment is filled, on every run, with the id the delivered narrative is stored under
(`ReportProducerRun.narrativeId`; both grounded producers note it). Each email then links to the narrative it
announces, read by id on a declared permalink page, and keeps doing so after a newer narrative is published. A run that
notes no stored narrative carries no link, and its row says so. A route without the `{id}` segment is refused where the
producer is built. A composition asks for either link by naming the page on its subscription (`page`,
`server-app-host` 8.13).

**A delivery that reached nobody is visible.** A recipient with no address at the scope is skipped; when no
recipient has one, the run fails terminally, naming that. When the notification sink skips every recipient
(team preferences, vendor-side dedup) the run succeeds, and its row carries a warning naming the count.

### A digest: what leaves the platform, and what decides it

A subscription may declare a **digest** (`ReportSubscription.Digest`, a `ReportDigest`): which sections of the
narrative it delivers go into the email body, in order, and a character cap. It is an explicit opt-in per
subscription, because content in a mail provider's store sits outside the deployment's retention and audit
controls; absent, the email is the pointer above, byte for byte.

- **Which sections.** The ids a producer declares (`ReportProducer.withSections`; for a grounded narrative, its
  definition's section ids). A digest naming any other id is refused when the subscription is created or updated,
  and a standing subscription naming one refuses the host's start (`DigestSectionUndeclared`). A producer declaring
  no section admits no digest.
- **What leaves.** Paragraphs, headings, lists, key-value grids, callouts and quotations, as written, in plain text
  and in an HTML body. A table, a chart or component, media and nested layouts do not leave: each becomes one line
  pointing to the report. A section the published narrative does not carry, or that is left with nothing, is left
  out. Figures carry no citation markup.
- **What decides a figure.** Every figure is checked at the `FactEmail` disclosure surface, under the job's scope and
  for the least-privileged recipient. The surface is closed unless a policy names it: a policy permitting `FactExport`
  still withholds here, because permitting a download is not deciding to send figures through a mail provider. A
  withheld figure is replaced by the marker naming its policy, as at the export door, and the run's row says how many
  were withheld. Every citation kind is judged by its own authority through the composed citation gate, and a citation the gate gives
  no verdict for is withheld. A deployment that composes no disclosure gate withholds every cited figure
  (`SubscriptionDigest.NoDisclosureGateRef`).
- **The cap.** The digest's plain text ends at the last whole element that fits, and says it was shortened. A figure is
  never cut.
- **Withheld claims.** A narrative published with claims withheld says so, with the count, and points to the report;
  none of the claims is carried.
- **Further narratives.** `Further` names other registered producers. Each is resolved as the subscription's own is,
  and its narrative is included only when its edition differs from the one recorded when the subscription last
  delivered (`FurtherEditionMetadataPrefix` in the artefact's metadata). The first included one with a
  `SubjectPrefix` leads the subject. Nothing new from the subscription's own producer is still a skip, whatever a
  further producer holds. No model decides what is included.
- **No model call.** The digest is drawn from the narrative the producer already resolved
  (`ReportProducerRun.narrative`, noted by both grounded producers). A producer that notes none sends the pointer
  email, with a warning on the run.

A grounded narrative as a report has two producers, and
[grounded-narratives.md](grounded-narratives.md#the-triggers) says which to choose:
`GroundedNarrativeProducer.fromLatest` delivers the narrative the run last published, once per
publication, with no model call; `GroundedNarrativeProducer.create` runs the model on every tick.

## When a number in a table is a name

A narrative that is checked by the grounding gate may state no number without a reference
([grounded-narratives.md](grounded-narratives.md)). A subject's own name can hold one: a price band `30-50`, a product
`House Blend 500g Tin`, a code `4011`, a shop called `Twelve Oaks`. This section says exactly when such a number is read
as a name, and why that lets no figure through.

**The rule.** A label is a name only when all three hold:

1. **It sits where a name goes.** That is the first cell of a table row, a table's column header, or the key of a
   key/value grid, and the cell holds text and nothing else.
2. **The figures beside it are cited, and every one is about one subject.** The references are those of the same row,
   column or entry. The gate reads each one again for the narrative's reader, and takes the subject from what it read: a
   fact, a published model output, or a point of a registered view.
3. **The whole label is that subject's name.** It equals the subject's last member, or a run of whole members that ends
   with the last one, joined `a>b` or `a > b`. A fact's readable key, `hierarchy/a>b`, is its name too. Spacing aside,
   the match is exact.

Nothing about how a label looks is considered. `30-50` is a name in the row of the band `30-50`, and a figure
everywhere else.

**What an author would need to abuse it.** The author is whoever writes the document: a model, or code drawing for one.
To pass a figure as a name, the author would have to make the gate re-read, from the reference beside the figure, a
subject whose member is exactly that figure. An author controls the text and which references it cites. It does not
control what a reference reads back as:

- a fact's subject is written by the process that publishes the facts, and is part of what the fact's id is computed
  from, so a changed subject is a different fact;
- a published model output's subject is read from its stored record;
- a view point's subject is found by evaluating the registered view again. A reference naming a point the view does not
  answer resolves to nothing, and the whole document is refused.

So the only numbers that pass are names the deployment's own data already holds, beside that subject's own figures.
A view is the deployment's declaration, and its parameters are the requester's. **Declare no view that builds
`subject` or `subject_path` out of a parameter**: it would let whoever asks name a row.

**What is refused, attack by attack.**

| The attempt | Why it is refused |
|---|---|
| A figure beside the name in its cell, `30-50 1,250`, in one span or several | the whole cell is the label, and it is not the name |
| A figure appended to the name, or run onto it: `House Blend 500g Tin: £1,250`, `30-501` | the same |
| A label equal to no subject: `1,250` | it is no member of the cited subject |
| Another subject's name, including one drawn in the next row | the row's own references are about a different subject |
| A part of a member: `30` or `50` of `30-50`, `2` of `Tin 1/2` | only whole members count |
| The member under a parent it does not have: `north > 30-50` | the run is not the subject's |
| A name over a row or column that cites nothing | there is no subject to match |
| A name over a row or column that cites two subjects | it is not the name of both |
| The name in a sentence, a heading, a note, a metric's label, or a cell after the first | a name does not go there, so it is a figure |
| The name on a chart's `axis` | a tick has no references of its own to be checked against, so only a period is a key there |
| A count of subjects earned by citing views | a view point's subject names a label, and is not counted |

A reference to a calculation (`calc:`) or a forecast (`fcst:`) gives the gate no subject, so a row citing one passes
only when its label states no number.

**What this does not decide.** It decides that a label is a name, not that the name is a good one. A subject that really
is called `1250` is shown as `1250`, under a header saying what the column holds.

**Drawing your own table.** A caller that draws its own rows gets the same treatment, and only by saying which series
each row comes from. It says so in the cells: put the subject's name alone in the row's first cell, and in the cells
after it `Metric` spans that each cite a point of that subject's series, by `FactId`, or by the reference
`ViewRegistry.citationOf` mints for a view's point. Name the subject by the last entry of the point's `SubjectPath`, or
by all of them joined with ` > ` where two rows would otherwise read alike. There is no option to declare a label a
name. A row whose figures cannot be cited cannot carry a name that holds a number.

**Notes beside a table.** A note is prose, so a name that holds a number is refused in it. `PresentationNarrative`
therefore writes "a subject whose name holds a number" in a note in place of such a name, whether the number is in
digits or in words. A caller writing its own notes does the same.
## See also

- [facts.md](facts.md) — the fact store, disclosure classes, and the
  `FactExport` egress door the render path runs.
- [provenance-chain.md](provenance-chain.md) — walking a quoted number
  back to its source.
- [narrative-elements.md](narrative-elements.md) — the narrative document
  model and its `Component` block seam, which is where charts live.
