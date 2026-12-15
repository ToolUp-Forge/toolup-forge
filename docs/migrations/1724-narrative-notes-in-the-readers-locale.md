# Migration — Phase 1724: every note a narrative door writes is worded in the reader's locale

> **Valid as of SDK 0.52.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking, in source and in behaviour for a reader whose locale is not English. The notes a door writes
into a narrative it serves (the "Withheld values" note, the "Restated figures" note and the marker appended to a
restated figure) are worded through the message catalogue in the reader's locale. Every function that writes them
takes the wording, and no locale-free path remains. An English reader, and a read on a deployment that registers
nothing new and whose default locale is English, reads the same bytes as before.

## What breaks, and for whom

| Function or record | Change |
|---|---|
| `CitationDisclosure.withhold` | takes a `NarrativeNoteWording` first |
| `NarrativeSupersession.flag` | takes a `NarrativeNoteWording` first |
| `NarrativeSupersession.StaleMarker` | removed: the marker is the key `sdk.narrative.restated.marker` |
| `PublicationRead.latestNarrative`, `narrativeById`, `flagStale` | take a `NarrativeNoteWording` first |
| `PublicationRead.latestNarrativeIn`, `narrativeByIdIn` | take the request's `Accept-Language` header (`string option`) last |
| `ReportApiHandler.create`, `createWithDisclosureGate`, `applyExportDisclosure`, `resolveValuesFor` | take a `NarrativeNoteWording` first |
| `NarrativeExportBundle.create`, `createWithDisclosureGate` | take a `NarrativeNoteWording` first |
| `ReportSubscriptionJobDeps` | gains the field `NoteWording: NarrativeNoteWording` |

`DeclaredPages`, the reporting AI tool and the assistant's narrative tools build the wording themselves from the
request they serve, and need no change.

## The render cache

With a render cache composed (`withRenderCache`), a `Publication` page's render is cached and coalesced per locale its
notes read in. `IRenderCache`, `IRenderCacheInvalidation`, `IRenderCoalescer` and `RenderKey` do not change, and a
custom cache needs nothing new:

- A request whose notes read as the deployment's default locale's, including one in a locale the translations do not
  word, reads and writes the partition's key exactly as before (content version `""`).
- Any other request reads and writes that key with the content version `notes:<locale>`, where the locale is one the
  deployment's translations word the notes in (`NarrativeNoteWording.wordedIn`), never the request's header, so the
  entries are bounded by the table's locales.
- A page that is not a `Publication` page, and the shared anonymous partition, keep one entry for every locale.
- `PurgeSlug` still purges every locale of a slug. **An exact `IRenderCache.Invalidate` of a `Publication` page's
  `(slug, scope, "")` key no longer reaches its other locales**: purge the slug instead.
- Every render the page handler runs carries the request's language as a value, the stale-while-revalidate refresh
  included. A deployment's own `IPublicContentApi` that words content per locale reads it with
  `RenderLanguage.acceptLanguageIn services`.

## What to change

Build the wording where the reader is known:

```fsharp skip=fragment
// A request in hand: the reader's locale from its Accept-Language header, through the composed ILocaleResolver,
// over the services the caller already holds.
let wording =
    NarrativeNoteWording.forReader services access (NarrativeNoteWording.acceptLanguageOf ctx.Request)

// A read for no reader, such as a scheduled run: the deployment's default locale.
let wording = NarrativeNoteWording.forDeployment services
```

- **A caller of the report API or the export bundle** passes `forReader services access (acceptLanguageOf ctx.Request)` where it serves a request, and
  `forDeployment services` where it does not.
- **A `ReportSubscriptionJobDeps` record expression** adds `NoteWording = NarrativeNoteWording.forDeployment services`.
- **A caller of `latestNarrativeIn` / `narrativeByIdIn`** passes `NarrativeNoteWording.acceptLanguageOf ctx.Request`, or
  `None` to read in the deployment's default locale.
- **A caller of `latestNarrative` / `narrativeById` / `flagStale`, `withhold` or `flag`** passes the wording.
- **A deployment with its own translations** registers them once, merged over the SDK's seed:

  ```fsharp skip=fragment
  ServerApp.addServiceConfig (fun services ->
      services.AddSingleton<DeploymentTranslations>(DeploymentTranslations.over myTranslations))
  ```

  With none registered the seed alone is read. The default locale is the composed `ILocaleResolver`'s fallback; the
  SDK's default resolver falls back to English.

## The new keys

`I18nDefaults.sdkTranslations` seeds each in English and French. A value goes in by its `{name}` placeholder
(`ApiError.applyPlaceholders`), so a translation may place the values in any order.

| Key | English |
|---|---|
| `sdk.narrative.withheld.heading` | `Withheld values` |
| `sdk.narrative.withheld.fact` | `Fact {reference} — computed, but not disclosable under policy {policy}.` |
| `sdk.narrative.withheld.citation` | `Citation {reference} — computed, but not disclosable under policy {policy}.` |
| `sdk.narrative.restated.marker` | ` (restated)` (a leading space, appended to the stated value) |
| `sdk.narrative.restated.heading` | `Restated figures` |
| `sdk.narrative.restated.withHead` | `Fact {fact} has since been restated; the current figure is Fact {head}.` |
| `sdk.narrative.restated.noHead` | `Fact {fact} has since been restated.` |

What does not move: what is withheld or flagged, the section ids `withheld-values` and `restated-figures`, the marker
replacing a withheld value (`[not disclosable under policy <ref>]`), and `FactDisclosureVerdict.refusalText`, which the
assistant's typed `status` and the other refusal surfaces read.

## A deployment with a third locale

The keys are SDK-required keys (`I18nCoverage.sdkRequiredKeys`). Before upgrading, a deployment that requires a locale
other than English and French adds a wording for each of the seven keys above in that locale to the translations it
registers. One that audits coverage with `I18nCoverage.validator` under `FailOnMissing` is otherwise refused at
preflight, the refusal naming each missing key; under `WarnOnMissing` it is warned. A key its locale does not word
falls back as the catalogue falls back, to the language, then to the default locale, so the note is still written,
never dropped or blank.

## Rollback

Revert the release. The stored narratives are never rewritten; the notes are written at read time only.
